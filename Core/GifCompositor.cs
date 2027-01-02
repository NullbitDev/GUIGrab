// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UiGifExtractor.Core;

/// <summary>
/// Full spec-compliant GIF logical-canvas compositor with checkpointed on-demand frame rendering.
/// Handles sub-rectangle delta frames, transparency, and all 4 GIF disposal methods without
/// retaining hundreds of uncompressed full-res frames in RAM.
/// </summary>
public sealed class GifDocument : IMediaDocument
{
    private const int CheckpointInterval = 32;
    private const int MaxFullCacheEntries = 24;
    private const int MaxInMemoryGifBytes = 100 * 1024 * 1024;

    private readonly byte[]? _rawGifBytes;
    private readonly Dictionary<int, byte[]> _checkpoints = new();
    private readonly LinkedList<int> _lruOrder = new();
    private readonly Dictionary<int, (byte[] Bgra, BitmapSource Image)> _fullCache = new();
    private readonly object _renderLock = new();

    public string FilePath { get; }
    public string FileName { get; }
    public string MediaKind => "GIF";
    public int LogicalWidth { get; }
    public int LogicalHeight { get; }
    public int TotalDurationMs { get; }
    public int FrameCount => Frames.Count;
    public IReadOnlyList<FrameAnalysis> Frames { get; }

    private GifDocument(
        string filePath,
        byte[]? rawGifBytes,
        int logicalWidth,
        int logicalHeight,
        int totalDurationMs,
        IReadOnlyList<FrameAnalysis> frames,
        Dictionary<int, byte[]> checkpoints)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        _rawGifBytes = rawGifBytes;
        LogicalWidth = logicalWidth;
        LogicalHeight = logicalHeight;
        TotalDurationMs = totalDurationMs;
        Frames = frames;
        _checkpoints = checkpoints;
    }

    public static Task<GifDocument> LoadAsync(
        string filePath,
        IProgress<(int current, int total, string status)>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() => LoadCore(filePath, progress, ct), ct);
    }

    private static GifDocument LoadCore(
        string filePath,
        IProgress<(int current, int total, string status)>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("GIF file not found.", filePath);

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length == 0)
            throw new InvalidDataException("The selected file is empty.");

        byte[]? rawBytes = null;
        Stream stream;
        if (fileInfo.Length <= MaxInMemoryGifBytes)
        {
            rawBytes = File.ReadAllBytes(filePath);
            stream = new MemoryStream(rawBytes, writable: false);
        }
        else
        {
            stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }

        using (stream)
        {
            var decoder = new GifBitmapDecoder(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            int frameCount = decoder.Frames.Count;
            if (frameCount == 0)
                throw new InvalidDataException("No image frames were found in this GIF.");

            var (logicalW, logicalH) = ResolveLogicalSize(decoder);
            if (logicalW <= 0 || logicalH <= 0 || logicalW > 16384 || logicalH > 16384)
                throw new InvalidDataException($"Unsupported GIF dimensions: {logicalW}x{logicalH}.");

            int stride = logicalW * 4;
            byte[] canvas = new byte[stride * logicalH];
            byte[] previousCanvas = new byte[stride * logicalH];

            int analysisW = Math.Min(PixelUtils.AnalysisMaxWidth, logicalW);
            int analysisH = Math.Max(16, (int)Math.Round(logicalH * (analysisW / (double)logicalW)));
            int thumbW = Math.Min(PixelUtils.ThumbnailMaxWidth, logicalW);
            int thumbH = Math.Max(16, (int)Math.Round(logicalH * (thumbW / (double)logicalW)));

            var frames = new List<FrameAnalysis>(frameCount);
            var checkpoints = new Dictionary<int, byte[]>();

            int timestampMs = 0;

            for (int i = 0; i < frameCount; i++)
            {
                ct.ThrowIfCancellationRequested();

                if (i % CheckpointInterval == 0)
                {
                    var cp = new byte[canvas.Length];
                    Buffer.BlockCopy(canvas, 0, cp, 0, canvas.Length);
                    checkpoints[i] = cp;
                }

                var frame = decoder.Frames[i];
                var meta = ReadFrameMeta(frame, logicalW, logicalH);

                if (meta.Disposal == 3)
                    Buffer.BlockCopy(canvas, 0, previousCanvas, 0, canvas.Length);

                CompositeFrameOntoCanvas(frame, meta.Left, meta.Top, logicalW, logicalH, canvas);

                // Extract compact analysis fingerprint & thumbnail directly from the composited canvas
                byte[] rgbSmall = PixelUtils.DownsampleBgraToRgb24(canvas, logicalW, logicalH, analysisW, analysisH);
                byte[] edgeMap = PixelUtils.ComputeSobelEdges(rgbSmall, analysisW, analysisH);
                BitmapSource thumb = PixelUtils.CreateDownscaledThumbnail(canvas, logicalW, logicalH, thumbW, thumbH);

                frames.Add(new FrameAnalysis
                {
                    Index = i,
                    TimestampMs = timestampMs,
                    DelayMs = meta.DelayMs,
                    Width = analysisW,
                    Height = analysisH,
                    RgbSmall = rgbSmall,
                    EdgeMap = edgeMap,
                    Thumbnail = thumb
                });

                timestampMs += meta.DelayMs;

                // Apply post-frame GIF disposal rule
                if (meta.Disposal == 2)
                {
                    ClearRect(canvas, logicalW, logicalH, meta.Left, meta.Top, meta.Width, meta.Height);
                }
                else if (meta.Disposal == 3)
                {
                    Buffer.BlockCopy(previousCanvas, 0, canvas, 0, canvas.Length);
                }

                if (i % 4 == 0 || i == frameCount - 1)
                    progress?.Report((i + 1, frameCount, $"Decoding frame {i + 1} / {frameCount}"));
            }

            return new GifDocument(filePath, rawBytes, logicalW, logicalH, timestampMs, frames, checkpoints);
        }
    }

    public BitmapSource GetFullFrameImage(int frameIndex)
    {
        return GetOrRenderFullFrame(frameIndex).Image;
    }

    public byte[] GetFullFrameBgra(int frameIndex)
    {
        return GetOrRenderFullFrame(frameIndex).Bgra;
    }

    private (byte[] Bgra, BitmapSource Image) GetOrRenderFullFrame(int targetIndex)
    {
        if (targetIndex < 0 || targetIndex >= FrameCount)
            throw new ArgumentOutOfRangeException(nameof(targetIndex));

        lock (_renderLock)
        {
            if (_fullCache.TryGetValue(targetIndex, out var cached))
            {
                _lruOrder.Remove(targetIndex);
                _lruOrder.AddFirst(targetIndex);
                return cached;
            }

            int startCheckpoint = (targetIndex / CheckpointInterval) * CheckpointInterval;
            int stride = LogicalWidth * 4;
            byte[] canvas = new byte[stride * LogicalHeight];
            byte[] previousCanvas = new byte[stride * LogicalHeight];

            if (_checkpoints.TryGetValue(startCheckpoint, out var cp))
            {
                Buffer.BlockCopy(cp, 0, canvas, 0, canvas.Length);
            }
            else
            {
                startCheckpoint = 0;
            }

            using Stream stream = OpenGifStream();
            var decoder = new GifBitmapDecoder(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnDemand);

            for (int i = startCheckpoint; i <= targetIndex; i++)
            {
                var frame = decoder.Frames[i];
                var meta = ReadFrameMeta(frame, LogicalWidth, LogicalHeight);

                if (meta.Disposal == 3)
                    Buffer.BlockCopy(canvas, 0, previousCanvas, 0, canvas.Length);

                CompositeFrameOntoCanvas(frame, meta.Left, meta.Top, LogicalWidth, LogicalHeight, canvas);

                if (i == targetIndex)
                    break;

                if (meta.Disposal == 2)
                    ClearRect(canvas, LogicalWidth, LogicalHeight, meta.Left, meta.Top, meta.Width, meta.Height);
                else if (meta.Disposal == 3)
                    Buffer.BlockCopy(previousCanvas, 0, canvas, 0, canvas.Length);
            }

            var bmp = CreateFrozenBitmapFromBgra(canvas, LogicalWidth, LogicalHeight);
            var entry = (canvas, bmp);

            _fullCache[targetIndex] = entry;
            _lruOrder.AddFirst(targetIndex);
            while (_lruOrder.Count > MaxFullCacheEntries)
            {
                int oldest = _lruOrder.Last!.Value;
                _lruOrder.RemoveLast();
                _fullCache.Remove(oldest);
            }

            return entry;
        }
    }

    /// <summary>
    /// Streams through the GIF once and invokes the callback for every requested frame index in ascending order.
    /// Avoids loading all full-resolution frames into RAM during batch export.
    /// </summary>
    public void StreamFrames(
        IReadOnlyList<int> requestedIndices,
        Action<int, byte[]> onFrameReady,
        CancellationToken ct = default)
    {
        if (requestedIndices.Count == 0)
            return;

        var wanted = new HashSet<int>(requestedIndices);
        int maxWanted = requestedIndices.Max();

        int stride = LogicalWidth * 4;
        byte[] canvas = new byte[stride * LogicalHeight];
        byte[] previousCanvas = new byte[stride * LogicalHeight];

        using Stream stream = OpenGifStream();
        var decoder = new GifBitmapDecoder(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnDemand);

        for (int i = 0; i <= maxWanted && i < decoder.Frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var frame = decoder.Frames[i];
            var meta = ReadFrameMeta(frame, LogicalWidth, LogicalHeight);

            if (meta.Disposal == 3)
                Buffer.BlockCopy(canvas, 0, previousCanvas, 0, canvas.Length);

            CompositeFrameOntoCanvas(frame, meta.Left, meta.Top, LogicalWidth, LogicalHeight, canvas);

            if (wanted.Contains(i))
            {
                onFrameReady(i, canvas);
            }

            if (i == maxWanted)
                break;

            if (meta.Disposal == 2)
                ClearRect(canvas, LogicalWidth, LogicalHeight, meta.Left, meta.Top, meta.Width, meta.Height);
            else if (meta.Disposal == 3)
                Buffer.BlockCopy(previousCanvas, 0, canvas, 0, canvas.Length);
        }
    }

    private Stream OpenGifStream()
    {
        if (_rawGifBytes != null)
            return new MemoryStream(_rawGifBytes, writable: false);

        return new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }

    public static BitmapSource CreateFrozenBitmapFromBgra(byte[] bgra, int width, int height) =>
        PixelUtils.CreateFrozenBitmapFromBgra(bgra, width, height);

    public void Dispose()
    {
        lock (_renderLock)
        {
            _fullCache.Clear();
            _lruOrder.Clear();
            _checkpoints.Clear();
        }
    }

    private static (int width, int height) ResolveLogicalSize(GifBitmapDecoder decoder)
    {
        int w = 0;
        int h = 0;
        if (decoder.Metadata is BitmapMetadata globalMeta)
        {
            w = TryGetMetaInt(globalMeta, "/logscrdesc/Width", 0);
            h = TryGetMetaInt(globalMeta, "/logscrdesc/Height", 0);
        }

        if (w <= 0 || h <= 0)
        {
            foreach (var f in decoder.Frames)
            {
                var meta = f.Metadata as BitmapMetadata;
                int left = TryGetMetaInt(meta, "/imgdesc/Left", 0);
                int top = TryGetMetaInt(meta, "/imgdesc/Top", 0);
                w = Math.Max(w, left + f.PixelWidth);
                h = Math.Max(h, top + f.PixelHeight);
            }
        }

        return (w, h);
    }

    private readonly record struct FrameMeta(int Left, int Top, int Width, int Height, int Disposal, int DelayMs);

    private static FrameMeta ReadFrameMeta(BitmapFrame frame, int logicalW, int logicalH)
    {
        var meta = frame.Metadata as BitmapMetadata;
        int left = Math.Clamp(TryGetMetaInt(meta, "/imgdesc/Left", 0), 0, Math.Max(0, logicalW - 1));
        int top = Math.Clamp(TryGetMetaInt(meta, "/imgdesc/Top", 0), 0, Math.Max(0, logicalH - 1));
        int width = TryGetMetaInt(meta, "/imgdesc/Width", frame.PixelWidth);
        int height = TryGetMetaInt(meta, "/imgdesc/Height", frame.PixelHeight);
        if (width <= 0) width = frame.PixelWidth;
        if (height <= 0) height = frame.PixelHeight;

        int disposal = TryGetMetaInt(meta, "/grctlext/Disposal", 0);
        int delayCs = TryGetMetaInt(meta, "/grctlext/Delay", 10);
        // Standard browser behavior: 0 or 1 centisecond delays default to 100ms (or 20ms for 1cs)
        int delayMs = delayCs <= 0 ? 100 : delayCs * 10;

        return new FrameMeta(left, top, width, height, disposal, delayMs);
    }

    private static int TryGetMetaInt(BitmapMetadata? meta, string query, int fallback)
    {
        if (meta == null) return fallback;
        try
        {
            if (meta.ContainsQuery(query))
            {
                object? value = meta.GetQuery(query);
                if (value != null)
                    return Convert.ToInt32(value);
            }
        }
        catch
        {
            // Ignore malformed metadata chunks
        }
        return fallback;
    }

    private static void CompositeFrameOntoCanvas(
        BitmapFrame frame,
        int left,
        int top,
        int logicalW,
        int logicalH,
        byte[] canvas)
    {
        BitmapSource source = frame.Format == PixelFormats.Bgra32
            ? frame
            : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

        int srcW = source.PixelWidth;
        int srcH = source.PixelHeight;
        int srcStride = srcW * 4;
        byte[] srcPixels = new byte[srcStride * srcH];
        source.CopyPixels(srcPixels, srcStride, 0);

        int copyW = Math.Min(srcW, logicalW - left);
        int copyH = Math.Min(srcH, logicalH - top);
        if (copyW <= 0 || copyH <= 0) return;

        int dstStride = logicalW * 4;

        for (int y = 0; y < copyH; y++)
        {
            int srcRow = y * srcStride;
            int dstRow = (top + y) * dstStride + left * 4;

            for (int x = 0; x < copyW; x++)
            {
                int si = srcRow + x * 4;
                byte sa = srcPixels[si + 3];
                if (sa == 0)
                    continue;

                int di = dstRow + x * 4;
                if (sa == 255)
                {
                    canvas[di] = srcPixels[si];
                    canvas[di + 1] = srcPixels[si + 1];
                    canvas[di + 2] = srcPixels[si + 2];
                    canvas[di + 3] = 255;
                }
                else
                {
                    int inv = 255 - sa;
                    canvas[di] = (byte)((srcPixels[si] * sa + canvas[di] * inv) / 255);
                    canvas[di + 1] = (byte)((srcPixels[si + 1] * sa + canvas[di + 1] * inv) / 255);
                    canvas[di + 2] = (byte)((srcPixels[si + 2] * sa + canvas[di + 2] * inv) / 255);
                    canvas[di + 3] = (byte)Math.Min(255, sa + (canvas[di + 3] * inv) / 255);
                }
            }
        }
    }

    private static void ClearRect(byte[] canvas, int logicalW, int logicalH, int left, int top, int width, int height)
    {
        int x0 = Math.Clamp(left, 0, logicalW);
        int y0 = Math.Clamp(top, 0, logicalH);
        int x1 = Math.Clamp(left + width, 0, logicalW);
        int y1 = Math.Clamp(top + height, 0, logicalH);
        int rowBytes = (x1 - x0) * 4;
        if (rowBytes <= 0 || y1 <= y0) return;

        int stride = logicalW * 4;
        for (int y = y0; y < y1; y++)
        {
            Array.Clear(canvas, y * stride + x0 * 4, rowBytes);
        }
    }
}
