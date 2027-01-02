// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace UiGifExtractor.Core;

/// <summary>
/// Unified media entry point: routes .gif files to the zero-dependency GifDocument compositor,
/// and .mp4/.webm/.mov/.wmv/.m4v/.avi screen recordings to native Windows Media Foundation (IMFSourceReader).
/// </summary>
public static class MediaLoader
{
    public static readonly string[] SupportedExtensions =
    {
        ".gif", ".mp4", ".webm", ".mov", ".wmv", ".m4v", ".avi"
    };

    public static readonly string[] VideoExtensions =
    {
        ".mp4", ".webm", ".mov", ".wmv", ".m4v", ".avi"
    };

    public static bool IsSupportedFile(string path)
    {
        string ext = Path.GetExtension(path);
        return SupportedExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsVideoFile(string path)
    {
        string ext = Path.GetExtension(path);
        return VideoExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase));
    }

    public static Task<IMediaDocument> LoadAsync(
        string filePath,
        double videoSampleFps = 4.0,
        IProgress<(int current, int total, string status)>? progress = null,
        CancellationToken ct = default)
    {
        if (IsVideoFile(filePath))
            return VideoMediaDocument.LoadAsync(filePath, videoSampleFps, progress, ct);

        return LoadGifWrapperAsync(filePath, progress, ct);
    }

    private static async Task<IMediaDocument> LoadGifWrapperAsync(
        string filePath,
        IProgress<(int current, int total, string status)>? progress,
        CancellationToken ct)
    {
        return await GifDocument.LoadAsync(filePath, progress, ct).ConfigureAwait(false);
    }

    public static void CleanupStaleVideoCaches()
    {
        try
        {
            string root = VideoMediaDocument.CacheRoot;
            if (!Directory.Exists(root)) return;

            DateTime cutoff = DateTime.UtcNow.AddHours(-12);
            foreach (string file in Directory.GetFiles(root, "frames_*.zcache"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch
                {
                    // Skip files still open by another instance
                }
            }
        }
        catch
        {
            // Non-fatal
        }
    }
}

/// <summary>
/// Native Windows Media Foundation (MFSourceReader) video sampler with compressed temp-file frame store
/// and LRU full-resolution cache. Requires zero external ffmpeg binaries.
/// </summary>
public sealed class VideoMediaDocument : IMediaDocument
{
    internal static readonly string CacheRoot = Path.Combine(Path.GetTempPath(), "UiGifExtractor_VideoCache");
    private const int MaxFullCacheEntries = 20;
    private const int MaxSampledFrames = 2400; // Safety guard (e.g. 10 min @ 4 fps)

    private readonly string _cacheFilePath;
    private readonly long[] _frameOffsets;
    private readonly int[] _frameLengths;
    private readonly LinkedList<int> _lruOrder = new();
    private readonly Dictionary<int, (byte[] Bgra, BitmapSource Image)> _fullCache = new();
    private readonly object _cacheLock = new();
    private bool _disposed;

    public string FilePath { get; }
    public string FileName { get; }
    public string MediaKind => "VIDEO";
    public double SampleFps { get; }
    public int LogicalWidth { get; }
    public int LogicalHeight { get; }
    public int TotalDurationMs { get; }
    public int FrameCount => Frames.Count;
    public IReadOnlyList<FrameAnalysis> Frames { get; }

    private VideoMediaDocument(
        string filePath,
        double sampleFps,
        int width,
        int height,
        int totalDurationMs,
        IReadOnlyList<FrameAnalysis> frames,
        string cacheFilePath,
        long[] frameOffsets,
        int[] frameLengths)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        SampleFps = sampleFps;
        LogicalWidth = width;
        LogicalHeight = height;
        TotalDurationMs = totalDurationMs;
        Frames = frames;
        _cacheFilePath = cacheFilePath;
        _frameOffsets = frameOffsets;
        _frameLengths = frameLengths;
    }

    public static Task<IMediaDocument> LoadAsync(
        string filePath,
        double sampleFps,
        IProgress<(int current, int total, string status)>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run<IMediaDocument>(() => LoadCore(filePath, sampleFps, progress, ct), ct);
    }

    private static VideoMediaDocument LoadCore(
        string filePath,
        double sampleFps,
        IProgress<(int current, int total, string status)>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Video file not found.", filePath);

        sampleFps = Math.Clamp(sampleFps, 0.5, 30.0);
        long stepTicks = (long)Math.Round(10_000_000.0 / sampleFps);

        Directory.CreateDirectory(CacheRoot);
        string cachePath = Path.Combine(CacheRoot, $"frames_{Guid.NewGuid():N}.zcache");

        bool mfStarted = false;
        MfInterop.IMFSourceReader? reader = null;
        MfInterop.IMFAttributes? readerAttrs = null;
        MfInterop.IMFMediaType? reqType = null;
        MfInterop.IMFMediaType? curType = null;

        try
        {
            int hr = MfInterop.MFStartup(MfInterop.MF_VERSION, MfInterop.MFSTARTUP_LITE);
            if (hr < 0)
                throw new InvalidOperationException($"Windows Media Foundation startup failed (0x{hr:X8}).");
            mfStarted = true;

            hr = MfInterop.MFCreateAttributes(out readerAttrs, 1);
            CheckHr(hr, "MFCreateAttributes");
            hr = readerAttrs.SetUINT32(MfInterop.MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1);
            CheckHr(hr, "Enable video processing");

            hr = MfInterop.MFCreateSourceReaderFromURL(filePath, readerAttrs, out reader);
            if (hr < 0)
            {
                string ext = Path.GetExtension(filePath).ToLowerInvariant();
                if (ext == ".webm")
                {
                    throw new NotSupportedException(
                        $"Windows Media Foundation could not decode this .webm file (0x{hr:X8}). " +
                        "Install the free 'VP9 Video Extensions' or 'Web Media Extensions' from the Microsoft Store, or convert the clip to .mp4 / .gif.");
                }
                throw new InvalidDataException($"Windows Media Foundation could not open this video file (0x{hr:X8}).");
            }

            // Select only the first video stream
            reader.SetStreamSelection(MfInterop.MF_SOURCE_READER_ALL_STREAMS, false);
            hr = reader.SetStreamSelection(MfInterop.MF_SOURCE_READER_FIRST_VIDEO_STREAM, true);
            CheckHr(hr, "Select video stream");

            // Request uncompressed RGB32 (BGRA layout in memory)
            hr = MfInterop.MFCreateMediaType(out reqType);
            CheckHr(hr, "MFCreateMediaType");
            CheckHr(reqType.SetGUID(MfInterop.MF_MT_MAJOR_TYPE, MfInterop.MFMediaType_Video), "Set video major type");
            CheckHr(reqType.SetGUID(MfInterop.MF_MT_SUBTYPE, MfInterop.MFVideoFormat_RGB32), "Set RGB32 subtype");

            hr = reader.SetCurrentMediaType(MfInterop.MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, reqType);
            CheckHr(hr, "SetCurrentMediaType(RGB32)");

            hr = reader.GetCurrentMediaType(MfInterop.MF_SOURCE_READER_FIRST_VIDEO_STREAM, out curType);
            CheckHr(hr, "GetCurrentMediaType");

            CheckHr(curType.GetUINT64(MfInterop.MF_MT_FRAME_SIZE, out ulong frameSizePacked), "Get frame size");
            int width = (int)(frameSizePacked >> 32);
            int height = (int)(frameSizePacked & 0xFFFFFFFF);
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
                throw new InvalidDataException($"Unsupported video dimensions: {width}x{height}.");

            int defaultStride = width * 4;
            if (curType.GetUINT32(MfInterop.MF_MT_DEFAULT_STRIDE, out uint strideU) == 0)
            {
                defaultStride = unchecked((int)strideU);
            }

            long totalDurationTicks = 0;
            if (reader.GetPresentationAttribute(MfInterop.MF_SOURCE_READER_MEDIASOURCE, MfInterop.MF_PD_DURATION, out MfInterop.PropVariant durVar) == 0)
            {
                try
                {
                    if (durVar.vt == 21) // VT_UI8
                        totalDurationTicks = unchecked((long)durVar.uhVal);
                    else if (durVar.vt == 20) // VT_I8
                        totalDurationTicks = durVar.hVal;
                }
                finally
                {
                    MfInterop.PropVariantClear(ref durVar);
                }
            }

            int estimatedFrames = totalDurationTicks > 0
                ? Math.Clamp((int)Math.Ceiling(totalDurationTicks / (double)stepTicks), 1, MaxSampledFrames)
                : 100;

            int analysisW = Math.Min(PixelUtils.AnalysisMaxWidth, width);
            int analysisH = Math.Max(16, (int)Math.Round(height * (analysisW / (double)width)));
            int thumbW = Math.Min(PixelUtils.ThumbnailMaxWidth, width);
            int thumbH = Math.Max(16, (int)Math.Round(height * (thumbW / (double)width)));

            var frames = new List<FrameAnalysis>();
            var offsets = new List<long>();
            var lengths = new List<int>();
            byte[] bgra = new byte[width * height * 4];

            long nextSampleTick = 0;
            long lastTimestampTicks = 0;
            int prevFrameMs = 0;

            using var cacheStream = new FileStream(cachePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);

            while (frames.Count < MaxSampledFrames)
            {
                ct.ThrowIfCancellationRequested();

                hr = reader.ReadSample(
                    MfInterop.MF_SOURCE_READER_FIRST_VIDEO_STREAM,
                    0,
                    out _,
                    out uint flags,
                    out long timestampTicks,
                    out MfInterop.IMFSample? sample);

                if (hr < 0)
                    CheckHr(hr, "ReadSample");

                if ((flags & MfInterop.MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                {
                    if (sample != null) Marshal.ReleaseComObject(sample);
                    break;
                }

                if ((flags & MfInterop.MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0)
                {
                    if (curType != null) Marshal.ReleaseComObject(curType);
                    if (reader.GetCurrentMediaType(MfInterop.MF_SOURCE_READER_FIRST_VIDEO_STREAM, out curType) == 0 &&
                        curType.GetUINT32(MfInterop.MF_MT_DEFAULT_STRIDE, out uint newStrideU) == 0)
                    {
                        defaultStride = unchecked((int)newStrideU);
                    }
                }

                if (sample == null)
                    continue;

                try
                {
                    lastTimestampTicks = Math.Max(lastTimestampTicks, timestampTicks);

                    if (frames.Count > 0 && timestampTicks < nextSampleTick)
                        continue;

                    if (!ExtractBgraFromSample(sample, width, height, defaultStride, bgra))
                        continue;

                    int timestampMs = (int)Math.Max(0, timestampTicks / 10_000);
                    int delayMs = frames.Count == 0
                        ? (int)Math.Round(1000.0 / sampleFps)
                        : Math.Max(20, timestampMs - prevFrameMs);
                    prevFrameMs = timestampMs;

                    // Write compressed lossless frame to temp cache file
                    long offset = cacheStream.Position;
                    using (var z = new ZLibStream(cacheStream, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        z.Write(bgra, 0, bgra.Length);
                    }
                    int compLen = (int)(cacheStream.Position - offset);
                    offsets.Add(offset);
                    lengths.Add(compLen);

                    byte[] rgbSmall = PixelUtils.DownsampleBgraToRgb24(bgra, width, height, analysisW, analysisH);
                    byte[] edgeMap = PixelUtils.ComputeSobelEdges(rgbSmall, analysisW, analysisH);
                    BitmapSource thumb = PixelUtils.CreateDownscaledThumbnail(bgra, width, height, thumbW, thumbH);

                    frames.Add(new FrameAnalysis
                    {
                        Index = frames.Count,
                        TimestampMs = timestampMs,
                        DelayMs = delayMs,
                        Width = analysisW,
                        Height = analysisH,
                        RgbSmall = rgbSmall,
                        EdgeMap = edgeMap,
                        Thumbnail = thumb
                    });

                    nextSampleTick = frames.Count == 1
                        ? timestampTicks + stepTicks
                        : Math.Max(nextSampleTick + stepTicks, timestampTicks + stepTicks / 2);

                    if (frames.Count % 2 == 0)
                    {
                        progress?.Report((
                            Math.Min(frames.Count, estimatedFrames),
                            Math.Max(frames.Count, estimatedFrames),
                            $"Sampling video @ {sampleFps:0.#} fps ({frames.Count} frames)"));
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(sample);
                }
            }

            if (frames.Count == 0)
                throw new InvalidDataException("No decodable video frames were found in this file.");

            int totalMs = totalDurationTicks > 0
                ? (int)(totalDurationTicks / 10_000)
                : Math.Max(frames[^1].TimestampMs + (int)Math.Round(1000.0 / sampleFps), (int)(lastTimestampTicks / 10_000));

            progress?.Report((frames.Count, frames.Count, $"Sampled {frames.Count} video frames"));

            return new VideoMediaDocument(
                filePath,
                sampleFps,
                width,
                height,
                totalMs,
                frames,
                cachePath,
                offsets.ToArray(),
                lengths.ToArray());
        }
        catch
        {
            TryDeleteFile(cachePath);
            throw;
        }
        finally
        {
            if (curType != null) Marshal.ReleaseComObject(curType);
            if (reqType != null) Marshal.ReleaseComObject(reqType);
            if (reader != null) Marshal.ReleaseComObject(reader);
            if (readerAttrs != null) Marshal.ReleaseComObject(readerAttrs);
            if (mfStarted) MfInterop.MFShutdown();
        }
    }

    private static bool ExtractBgraFromSample(
        MfInterop.IMFSample sample,
        int width,
        int height,
        int defaultStride,
        byte[] dstBgra)
    {
        int hr = sample.ConvertToContiguousBuffer(out MfInterop.IMFMediaBuffer? buffer);
        if (hr < 0 || buffer == null) return false;

        try
        {
            hr = buffer.Lock(out IntPtr ptr, out _, out int currentLen);
            if (hr < 0 || ptr == IntPtr.Zero) return false;

            try
            {
                int rowBytes = width * 4;
                int absStride = Math.Abs(defaultStride);
                if (absStride < rowBytes) absStride = rowBytes;
                if (currentLen < absStride * height) return false;

                bool bottomUp = defaultStride < 0;
                for (int y = 0; y < height; y++)
                {
                    int srcRow = bottomUp ? (height - 1 - y) : y;
                    IntPtr rowPtr = IntPtr.Add(ptr, srcRow * absStride);
                    int dstOffset = y * rowBytes;
                    Marshal.Copy(rowPtr, dstBgra, dstOffset, rowBytes);

                    // RGB32 from Media Foundation often leaves alpha byte = 0; force opaque 255
                    for (int a = dstOffset + 3; a < dstOffset + rowBytes; a += 4)
                        dstBgra[a] = 255;
                }

                return true;
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            Marshal.ReleaseComObject(buffer);
        }
    }

    public BitmapSource GetFullFrameImage(int frameIndex) => GetOrLoadFullFrame(frameIndex).Image;
    public byte[] GetFullFrameBgra(int frameIndex) => GetOrLoadFullFrame(frameIndex).Bgra;

    private (byte[] Bgra, BitmapSource Image) GetOrLoadFullFrame(int frameIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frameIndex < 0 || frameIndex >= FrameCount)
            throw new ArgumentOutOfRangeException(nameof(frameIndex));

        lock (_cacheLock)
        {
            if (_fullCache.TryGetValue(frameIndex, out var cached))
            {
                _lruOrder.Remove(frameIndex);
                _lruOrder.AddFirst(frameIndex);
                return cached;
            }

            byte[] bgra = ReadFrameFromDisk(frameIndex);
            var img = PixelUtils.CreateFrozenBitmapFromBgra(bgra, LogicalWidth, LogicalHeight);
            var entry = (bgra, img);

            _fullCache[frameIndex] = entry;
            _lruOrder.AddFirst(frameIndex);
            while (_lruOrder.Count > MaxFullCacheEntries)
            {
                int oldest = _lruOrder.Last!.Value;
                _lruOrder.RemoveLast();
                _fullCache.Remove(oldest);
            }

            return entry;
        }
    }

    public void StreamFrames(
        IReadOnlyList<int> requestedIndices,
        Action<int, byte[]> onFrameReady,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (requestedIndices.Count == 0) return;

        using var fs = new FileStream(_cacheFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] bgra = new byte[LogicalWidth * LogicalHeight * 4];

        foreach (int idx in requestedIndices.Distinct().OrderBy(i => i))
        {
            ct.ThrowIfCancellationRequested();
            if (idx < 0 || idx >= FrameCount) continue;

            ReadFrameFromStream(fs, idx, bgra);
            onFrameReady(idx, bgra);
        }
    }

    private byte[] ReadFrameFromDisk(int frameIndex)
    {
        byte[] bgra = new byte[LogicalWidth * LogicalHeight * 4];
        using var fs = new FileStream(_cacheFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        ReadFrameFromStream(fs, frameIndex, bgra);
        return bgra;
    }

    private void ReadFrameFromStream(FileStream fs, int frameIndex, byte[] bgra)
    {
        fs.Position = _frameOffsets[frameIndex];
        byte[] compressed = new byte[_frameLengths[frameIndex]];
        fs.ReadExactly(compressed, 0, compressed.Length);

        using var ms = new MemoryStream(compressed, writable: false);
        using var z = new ZLibStream(ms, CompressionMode.Decompress);
        int readTotal = 0;
        while (readTotal < bgra.Length)
        {
            int n = z.Read(bgra, readTotal, bgra.Length - readTotal);
            if (n <= 0) break;
            readTotal += n;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_cacheLock)
        {
            _fullCache.Clear();
            _lruOrder.Clear();
        }
        TryDeleteFile(_cacheFilePath);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Cleaned up on next startup
        }
    }

    private static void CheckHr(int hr, string op)
    {
        if (hr < 0)
            throw new InvalidOperationException($"Media Foundation '{op}' failed (HRESULT 0x{hr:X8}).");
    }
}

/// <summary>
/// Minimal, strictly-verified P/Invoke and COM vtable bindings for Windows Media Foundation SourceReader.
/// </summary>
internal static class MfInterop
{
    public const uint MF_VERSION = 0x00020070;
    public const uint MFSTARTUP_LITE = 0x1;

    public const uint MF_SOURCE_READER_ALL_STREAMS = 0xFFFFFFFE;
    public const uint MF_SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC;
    public const uint MF_SOURCE_READER_MEDIASOURCE = 0xFFFFFFFF;

    public const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;
    public const uint MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED = 0x00000020;

    public static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("FB394F3D-CCF1-42EE-BBB3-F9B845D5681D");
    public static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    public static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    public static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    public static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    public static readonly Guid MF_PD_DURATION = new("6C990D33-BB8E-477A-8598-0D5D96FCD88A");

    public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int MFCreateSourceReaderFromURL(
        string pwszURL,
        IMFAttributes? pAttributes,
        out IMFSourceReader ppSourceReader);

    [DllImport("ole32.dll", ExactSpelling = true)]
    public static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Explicit)]
    public struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public long hVal;
        [FieldOffset(8)] public ulong uhVal;
        [FieldOffset(8)] public IntPtr ptr;
    }

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFAttributes
    {
        [PreserveSig] int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
        [PreserveSig] int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
        [PreserveSig] int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
        [PreserveSig] int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaType : IMFAttributes
    {
        // IMFAttributes methods redeclared explicitly for exact COM vtable ordering in .NET
        [PreserveSig] new int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
        [PreserveSig] new int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        // IMFMediaType own methods
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(int cbCurrentLength);
        [PreserveSig] int GetMaxLength(out int pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
        [PreserveSig] new int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        // IMFSample own methods
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
        [PreserveSig] int SetCurrentPosition([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidTimeFormat, IntPtr varPosition);
        [PreserveSig] int ReadSample(
            uint dwStreamIndex,
            uint dwControlFlags,
            out uint pdwActualStreamIndex,
            out uint pdwStreamFlags,
            out long pllTimestamp,
            out IMFSample? ppSample);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidService, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppvObject);
        [PreserveSig] int GetPresentationAttribute(uint dwStreamIndex, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidAttribute, out PropVariant pvarAttribute);
    }
}
