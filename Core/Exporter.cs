// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace UiGifExtractor.Core;

public static class FrameExporter
{
    public static Task<ExportReport> ExportAsync(
        IMediaDocument doc,
        IReadOnlyList<int> selectedIndices,
        IReadOnlyList<FrameEvaluation> evaluations,
        ExportOptions options,
        IProgress<(int current, int total, string status)>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() => ExportCore(doc, selectedIndices, evaluations, options, progress, ct), ct);
    }

    private static ExportReport ExportCore(
        IMediaDocument doc,
        IReadOnlyList<int> selectedIndices,
        IReadOnlyList<FrameEvaluation> evaluations,
        ExportOptions options,
        IProgress<(int current, int total, string status)>? progress,
        CancellationToken ct)
    {
        if (selectedIndices.Count == 0)
            throw new InvalidOperationException("No frames are selected for export.");

        string safePrefix = SanitizePrefix(options.Prefix, Path.GetFileNameWithoutExtension(doc.FileName));
        string targetDir = options.CreateSubfolder
            ? Path.Combine(options.DestinationFolder, safePrefix)
            : options.DestinationFolder;

        Directory.CreateDirectory(targetDir);

        var ordered = selectedIndices.Distinct().OrderBy(i => i).ToList();
        string ext = options.Format == OutputImageFormat.Jpg ? ".jpg" : ".png";
        var savedFiles = new List<string>(ordered.Count);
        var manifestEntries = new List<object>(ordered.Count);

        int seq = 0;
        doc.StreamFrames(ordered, (frameIdx, bgra) =>
        {
            seq++;
            ct.ThrowIfCancellationRequested();

            var frameInfo = doc.Frames[frameIdx];
            string baseName = options.IncludeTimestampInFilename
                ? $"{safePrefix}_{seq:D3}_{FormatCompactTime(frameInfo.TimestampMs)}"
                : $"{safePrefix}_{seq:D3}";

            string outPath = ResolveCollisionFreePath(targetDir, baseName, ext);

            var bmp = GifDocument.CreateFrozenBitmapFromBgra(bgra, doc.LogicalWidth, doc.LogicalHeight);
            SaveBitmap(bmp, outPath, options.Format, options.JpegQuality);

            savedFiles.Add(outPath);

            var eval = frameIdx < evaluations.Count ? evaluations[frameIdx] : null;
            manifestEntries.Add(new
            {
                file = Path.GetFileName(outPath),
                frameIndex = frameIdx,
                timestampMs = frameInfo.TimestampMs,
                changeScore = eval?.ScoreFromAnchor ?? 0,
                reason = eval?.Reason ?? "Selected"
            });

            progress?.Report((seq, ordered.Count, $"Saved {Path.GetFileName(outPath)} ({seq}/{ordered.Count})"));
        }, ct);

        string? summaryPath = null;
        if (options.WriteSummaryJson)
        {
            summaryPath = ResolveCollisionFreePath(targetDir, $"{safePrefix}_manifest", ".json");
            var payload = new
            {
                sourceGif = doc.FilePath,
                exportedAtUtc = DateTime.UtcNow.ToString("O"),
                resolution = $"{doc.LogicalWidth}x{doc.LogicalHeight}",
                totalGifFrames = doc.FrameCount,
                exportedCount = savedFiles.Count,
                frames = manifestEntries
            };
            string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(summaryPath, json);
        }

        return new ExportReport
        {
            OutputDirectory = targetDir,
            SavedFiles = savedFiles,
            SummaryJsonPath = summaryPath
        };
    }

    public static string SanitizePrefix(string? input, string fallback)
    {
        string raw = string.IsNullOrWhiteSpace(input) ? fallback : input.Trim();
        raw = Regex.Replace(raw, @"[^\w\-]+", "_").Trim('_');
        if (string.IsNullOrWhiteSpace(raw))
            raw = "ui_frame";
        return raw.Length > 48 ? raw[..48] : raw;
    }

    private static string FormatCompactTime(int ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"{(int)ts.TotalMinutes:D2}m{ts.Seconds:D2}s{ts.Milliseconds / 100:D1}";
    }

    private static string ResolveCollisionFreePath(string dir, string baseName, string ext)
    {
        string candidate = Path.Combine(dir, baseName + ext);
        if (!File.Exists(candidate))
            return candidate;

        int suffix = 2;
        while (true)
        {
            candidate = Path.Combine(dir, $"{baseName}_v{suffix}{ext}");
            if (!File.Exists(candidate))
                return candidate;
            suffix++;
        }
    }

    private static void SaveBitmap(BitmapSource bitmap, string path, OutputImageFormat format, int jpegQuality)
    {
        BitmapEncoder encoder = format == OutputImageFormat.Jpg
            ? new JpegBitmapEncoder { QualityLevel = Math.Clamp(jpegQuality, 60, 100) }
            : new PngBitmapEncoder();

        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
    }
}
