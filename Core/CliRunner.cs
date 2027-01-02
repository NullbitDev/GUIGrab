// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UiGifExtractor.Core;

public static class CliRunner
{
    public static int Run(string[] args)
    {
        if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
        {
            int idx = Array.FindIndex(args, a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase));
            string workDir = (idx + 1 < args.Length && !args[idx + 1].StartsWith("--"))
                ? args[idx + 1]
                : Path.Combine(Path.GetTempPath(), "UiGifExtractor_SelfTest");
            return RunSelfTest(workDir);
        }

        string? input = GetArg(args, "--input");
        string? output = GetArg(args, "--output") ?? AppSettings.DefaultUiRefsFolder;
        string presetStr = GetArg(args, "--preset") ?? "balanced";
        string? thresholdStr = GetArg(args, "--threshold");
        string? fpsStr = GetArg(args, "--fps");
        string formatStr = GetArg(args, "--format") ?? "png";
        bool subfolder = args.Contains("--subfolder", StringComparer.OrdinalIgnoreCase);
        bool manifest = args.Contains("--manifest", StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(input))
        {
            Console.Error.WriteLine(
                "Usage: UiGifExtractor.exe --cli --input <media-or-folder> [--output <dir>] " +
                "[--preset major|balanced|detailed] [--threshold <pct>] [--fps <rate>] " +
                "[--ignore x,y,w,h] [--format png|jpg] [--subfolder] [--manifest]");
            return 2;
        }

        var preset = presetStr.ToLowerInvariant() switch
        {
            "major" => ExtractionPreset.Major,
            "detailed" => ExtractionPreset.Detailed,
            _ => ExtractionPreset.Balanced
        };

        var options = ExtractionOptions.FromPreset(preset);
        if (double.TryParse(thresholdStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double customThreshold))
            options.Threshold = Math.Clamp(customThreshold, 1.0, 90.0);

        double sampleFps = 4.0;
        if (double.TryParse(fpsStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedFps))
            sampleFps = Math.Clamp(parsedFps, 0.5, 30.0);

        // Optional repeatable --ignore x,y,w,h (normalized 0..1)
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--ignore", StringComparison.OrdinalIgnoreCase))
            {
                var parts = args[i + 1].Split(',');
                if (parts.Length == 4 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double w) &&
                    double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
                {
                    var rect = new NormalizedRect(x, y, w, h).Clamped();
                    if (rect.IsValid) options.IgnoreRegions.Add(rect);
                }
            }
        }

        var files = new List<string>();
        if (File.Exists(input))
            files.Add(input);
        else if (Directory.Exists(input))
            files.AddRange(Directory.GetFiles(input, "*.*", SearchOption.TopDirectoryOnly)
                .Where(MediaLoader.IsSupportedFile)
                .OrderBy(f => f));
        else
        {
            Console.Error.WriteLine($"Input not found: {input}");
            return 1;
        }

        if (files.Count == 0)
        {
            Console.Error.WriteLine($"No supported GIF/video files found at: {input}");
            return 1;
        }

        int totalExported = 0;
        foreach (string media in files)
        {
            using var doc = MediaLoader.LoadAsync(media, sampleFps).GetAwaiter().GetResult();
            var det = ChangeDetector.Analyze(doc.Frames, options);
            var report = FrameExporter.ExportAsync(doc, det.SelectedIndices, det.Evaluations, new ExportOptions
            {
                DestinationFolder = output,
                Prefix = FrameExporter.SanitizePrefix(Path.GetFileNameWithoutExtension(media), "ui"),
                CreateSubfolder = subfolder,
                WriteSummaryJson = manifest,
                Format = formatStr.Equals("jpg", StringComparison.OrdinalIgnoreCase)
                    ? OutputImageFormat.Jpg
                    : OutputImageFormat.Png
            }).GetAwaiter().GetResult();

            totalExported += report.SavedFiles.Count;
            Console.WriteLine($"[OK] {Path.GetFileName(media)} ({doc.MediaKind}): {doc.FrameCount} frames -> {report.SavedFiles.Count} extracted ({det.RevisitedSkippedCount} revisited skipped) -> {report.OutputDirectory}");
        }

        Console.WriteLine($"Total exported: {totalExported}");
        return 0;
    }

    private static int RunSelfTest(string workDir)
    {
        Directory.CreateDirectory(workDir);
        var lines = new List<string>();

        // ==================== TEST 1: MULTI-SCREEN UI WALKTHROUGH GIF ====================
        string gifPath = Path.Combine(workDir, "synthetic_ui_walkthrough.gif");
        string outDir = Path.Combine(workDir, "extracted_out");
        if (Directory.Exists(outDir)) Directory.Delete(outDir, true);

        const int w = 640;
        const int h = 360;
        var encoder = new GifBitmapEncoder();

        // Dashboard + cursor move (frames 0..4)
        for (int f = 0; f < 5; f++)
            encoder.Frames.Add(CreateUiFrame(w, h, screenMode: 0, modalProgress: 0, cursorX: 80 + f * 18, cursorY: 120 + f * 6, meterSeed: -1));
        // Modal slide-in (frames 5..8) + settled hold (frames 9..13)
        for (int step = 1; step <= 4; step++)
            encoder.Frames.Add(CreateUiFrame(w, h, screenMode: 0, modalProgress: step / 4.0, cursorX: 300, cursorY: 180, meterSeed: -1));
        for (int hold = 0; hold < 5; hold++)
            encoder.Frames.Add(CreateUiFrame(w, h, screenMode: 0, modalProgress: 1.0, cursorX: 300 + hold * 5, cursorY: 180, meterSeed: -1));
        // Close modal back to Dashboard (frames 14..18) — should be skipped as Revisited
        for (int f = 0; f < 5; f++)
            encoder.Frames.Add(CreateUiFrame(w, h, screenMode: 0, modalProgress: 0, cursorX: 110 + f * 8, cursorY: 90, meterSeed: -1));
        // Switch to Mixer view (frames 19..24)
        for (int f = 0; f < 6; f++)
            encoder.Frames.Add(CreateUiFrame(w, h, screenMode: 1, modalProgress: 0, cursorX: 400 + f * 6, cursorY: 220, meterSeed: -1));

        using (var fs = new FileStream(gifPath, FileMode.Create, FileAccess.Write))
            encoder.Save(fs);

        using var doc1 = MediaLoader.LoadAsync(gifPath).GetAwaiter().GetResult();
        var opts1 = ExtractionOptions.FromPreset(ExtractionPreset.Balanced);
        var det1 = ChangeDetector.Analyze(doc1.Frames, opts1);

        var report1 = FrameExporter.ExportAsync(doc1, det1.SelectedIndices, det1.Evaluations, new ExportOptions
        {
            DestinationFolder = outDir,
            Prefix = "synthetic_ui",
            CreateSubfolder = false,
            WriteSummaryJson = true,
            Format = OutputImageFormat.Png
        }).GetAwaiter().GetResult();

        bool test1Pass = doc1.FrameCount == 25
                         && det1.SelectedIndices.Count == 3
                         && det1.SelectedIndices[0] == 0
                         && det1.SelectedIndices[1] >= 8 && det1.SelectedIndices[1] <= 12
                         && det1.SelectedIndices[2] >= 19
                         && det1.RevisitedSkippedCount >= 1
                         && report1.SavedFiles.Count == 3
                         && report1.SavedFiles.All(File.Exists);

        lines.Add($"[TEST 1 - UI Walkthrough GIF] {(test1Pass ? "PASS" : "FAIL")} | selected=[{string.Join(",", det1.SelectedIndices)}] dupSkipped={det1.RevisitedSkippedCount}");

        // ==================== TEST 2: IGNORE REGION MASK SUPPRESSION ====================
        // Build a GIF where the bottom waveform visualizer (x: 158..618, y: 178..340) animates wildly every frame,
        // and at frame 8 a new unmasked header/top modal appears in the top half!
        string maskGifPath = Path.Combine(workDir, "synthetic_noisy_meter.gif");
        var maskEnc = new GifBitmapEncoder();
        for (int f = 0; f < 8; f++)
            maskEnc.Frames.Add(CreateUiFrame(w, h, screenMode: 0, modalProgress: 0, cursorX: 80, cursorY: 120, meterSeed: f + 1));
        for (int f = 8; f < 14; f++)
            maskEnc.Frames.Add(CreateUiFrame(w, h, screenMode: 0, modalProgress: 0.45, cursorX: 80, cursorY: 120, meterSeed: f + 1));

        using (var fs = new FileStream(maskGifPath, FileMode.Create, FileAccess.Write))
            maskEnc.Save(fs);

        using var doc2 = MediaLoader.LoadAsync(maskGifPath).GetAwaiter().GetResult();

        // Without mask: animated meter produces large delta between frame 0 and frame 2
        var unmaskedDist = ChangeDetector.CompareFrames(doc2.Frames[0], doc2.Frames[2], 16, true, null);

        // With mask over the noisy bottom waveform region (normalized: x=0.24, y=0.49, w=0.73, h=0.46)
        var ignoreMask = new List<NormalizedRect> { new(0.24, 0.49, 0.73, 0.46) };
        var maskedNoisyDist = ChangeDetector.CompareFrames(doc2.Frames[0], doc2.Frames[2], 16, true, ignoreMask);

        var optsMasked = ExtractionOptions.FromPreset(ExtractionPreset.Balanced);
        optsMasked.IgnoreRegions = ignoreMask;
        var detMasked = ChangeDetector.Analyze(doc2.Frames, optsMasked);

        // Verify heatmap also runs cleanly with ignore regions
        var heatmap = ChangeDetector.BuildDiffHeatmapOverlay(
            doc2.GetFullFrameBgra(8), doc2.GetFullFrameBgra(0), doc2.LogicalWidth, doc2.LogicalHeight, 16, ignoreMask);

        bool test2Pass = unmaskedDist.CombinedScore >= 12.0
                         && maskedNoisyDist.CombinedScore <= 0.5
                         && detMasked.SelectedIndices.Count == 2
                         && detMasked.SelectedIndices[0] == 0
                         && detMasked.SelectedIndices[1] >= 8
                         && heatmap.PixelWidth == w;

        lines.Add($"[TEST 2 - Ignore Region Mask] {(test2Pass ? "PASS" : "FAIL")} | unmaskedDelta={unmaskedDist.CombinedScore:F1}% -> maskedDelta={maskedNoisyDist.CombinedScore:F2}% | selected=[{string.Join(",", detMasked.SelectedIndices)}]");

        bool allPass = test1Pass && test2Pass;
        File.WriteAllText(Path.Combine(workDir, "selftest_report.txt"), string.Join("\n", lines));
        File.WriteAllText(Path.Combine(workDir, "selftest_status.txt"), allPass ? "PASS" : "FAIL");
        return allPass ? 0 : 1;
    }

    private static BitmapFrame CreateUiFrame(int w, int h, int screenMode, double modalProgress, int cursorX, int cursorY, int meterSeed)
    {
        byte[] bgra = new byte[w * h * 4];

        FillRect(bgra, w, h, 0, 0, w, h, 20, 24, 30);
        FillRect(bgra, w, h, 0, 0, w, 36, 30, 36, 44);
        FillRect(bgra, w, h, 16, 10, 90, 16, 57, 160, 255);

        if (screenMode == 0)
        {
            FillRect(bgra, w, h, 0, 36, 140, h - 36, 24, 29, 36);
            for (int r = 0; r < 6; r++)
                FillRect(bgra, w, h, 14, 52 + r * 28, 110, 14, r == 0 ? (byte)200 : (byte)55, r == 0 ? (byte)216 : (byte)64, r == 0 ? (byte)234 : (byte)78);

            for (int c = 0; c < 3; c++)
            {
                int cx = 158 + c * 156;
                FillRect(bgra, w, h, cx, 52, 144, 110, 34, 41, 52);
                FillRect(bgra, w, h, cx + 12, 66, 70, 12, 124, 217, 68);
                FillRect(bgra, w, h, cx + 12, 92, 120, 54, 18, 22, 28);
            }

            // Bottom live visualizer panel
            FillRect(bgra, w, h, 158, 178, 460, 162, 28, 34, 42);
            for (int b = 0; b < 32; b++)
            {
                int bh = meterSeed < 0
                    ? 24 + (b * 19 % 90)
                    : 18 + (((b * 37 + meterSeed * 53) & 0x7FFF) % 128);
                byte r = meterSeed < 0 ? (byte)57 : (byte)((meterSeed % 2 == 0) ? 240 : 57);
                byte g = meterSeed < 0 ? (byte)160 : (byte)((meterSeed % 2 == 0) ? 90 : 210);
                byte bl = meterSeed < 0 ? (byte)255 : (byte)((meterSeed % 2 == 0) ? 70 : 255);
                FillRect(bgra, w, h, 174 + b * 13, 322 - bh, 8, bh, r, g, bl);
            }
        }
        else
        {
            FillRect(bgra, w, h, 0, 36, w, h - 36, 36, 42, 52);
            for (int ch = 0; ch < 8; ch++)
            {
                int x = 24 + ch * 74;
                FillRect(bgra, w, h, x, 56, 62, 280, 22, 26, 33);
                FillRect(bgra, w, h, x + 6, 64, 50, 18, ch % 2 == 0 ? (byte)240 : (byte)124, ch % 2 == 0 ? (byte)164 : (byte)217, 68);
                int faderY = 120 + (ch * 23 % 130);
                FillRect(bgra, w, h, x + 28, 100, 6, 180, 12, 15, 19);
                FillRect(bgra, w, h, x + 16, faderY, 30, 16, 215, 225, 238);
            }
        }

        if (modalProgress > 0.001)
        {
            int modalW = 340;
            int modalH = 155;
            int mx = (w - modalW) / 2;
            int targetY = (h - modalH) / 2;
            int my = (int)(-modalH + (targetY + modalH) * modalProgress);

            FillRect(bgra, w, h, mx, my, modalW, modalH, 48, 56, 70);
            FillRect(bgra, w, h, mx + 2, my + 2, modalW - 4, 32, 240, 164, 59);
            FillRect(bgra, w, h, mx + 20, my + 48, modalW - 40, 24, 18, 22, 28);
            FillRect(bgra, w, h, mx + 20, my + 82, modalW - 40, 24, 18, 22, 28);
            FillRect(bgra, w, h, mx + modalW - 115, my + modalH - 38, 96, 24, 200, 216, 234);
        }

        FillRect(bgra, w, h, cursorX, cursorY, 7, 10, 245, 248, 252);

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
        var indexed = new FormatConvertedBitmap(bmp, PixelFormats.Indexed8, BitmapPalettes.Halftone256, 0);
        return BitmapFrame.Create(indexed);
    }

    private static void FillRect(byte[] bgra, int imgW, int imgH, int x, int y, int rw, int rh, byte r, byte g, byte b)
    {
        int x0 = Math.Clamp(x, 0, imgW);
        int y0 = Math.Clamp(y, 0, imgH);
        int x1 = Math.Clamp(x + rw, 0, imgW);
        int y1 = Math.Clamp(y + rh, 0, imgH);
        int stride = imgW * 4;

        for (int py = y0; py < y1; py++)
        {
            int row = py * stride;
            for (int px = x0; px < x1; px++)
            {
                int idx = row + px * 4;
                bgra[idx] = b;
                bgra[idx + 1] = g;
                bgra[idx + 2] = r;
                bgra[idx + 3] = 255;
            }
        }
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
