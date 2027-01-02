// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows.Media.Imaging;

namespace UiGifExtractor.Core;

public enum ExtractionPreset
{
    Major,
    Balanced,
    Detailed,
    Custom
}

public enum OutputImageFormat
{
    Png,
    Jpg
}

public enum DestinationMode
{
    UiRefs,
    NextToGif,
    Custom
}

public readonly record struct NormalizedRect(double X, double Y, double Width, double Height)
{
    public bool IsValid => Width > 0.005 && Height > 0.005;

    public NormalizedRect Clamped()
    {
        double x0 = Math.Clamp(X, 0.0, 1.0);
        double y0 = Math.Clamp(Y, 0.0, 1.0);
        double x1 = Math.Clamp(X + Width, 0.0, 1.0);
        double y1 = Math.Clamp(Y + Height, 0.0, 1.0);
        return new NormalizedRect(x0, y0, Math.Max(0.0, x1 - x0), Math.Max(0.0, y1 - y0));
    }
}

public sealed class ExtractionOptions
{
    /// <summary>Primary gate score (0-100) required to register a meaningful UI change.</summary>
    public double Threshold { get; set; } = 13.0;

    /// <summary>When true, waits for mid-transition motion (slides/fades/scrolls) to settle before locking the keyframe.</summary>
    public bool WaitForSettle { get; set; } = true;

    /// <summary>Consecutive frame motion below this score counts as settled.</summary>
    public double SettleMotionLimit { get; set; } = 3.2;

    /// <summary>Maximum frames to wait for an animation to settle before capturing anyway (handles looping animations).</summary>
    public int MaxSettleFrames { get; set; } = 14;

    /// <summary>Minimum elapsed milliseconds between consecutive extracted keyframes.</summary>
    public int MinGapMs { get; set; } = 300;

    /// <summary>Skips states that visually match an already-extracted earlier screen (e.g. closing a modal or returning to a prior tab).</summary>
    public bool DeduplicateRevisited { get; set; } = true;

    /// <summary>Similarity distance ceiling below which a candidate counts as a revisited screen.</summary>
    public double DeduplicateThreshold { get; set; } = 9.5;

    /// <summary>Uses spatial tile filtering so tiny local changes (mouse cursor, blinking caret) are ignored.</summary>
    public bool IgnoreCursorJitter { get; set; } = true;

    /// <summary>Per-channel delta floor (0-255) to ignore GIF dithering and palette quantization noise.</summary>
    public int PixelNoiseFloor { get; set; } = 16;

    /// <summary>Normalized (0..1) rectangular regions excluded from motion, anchor delta, revisit deduplication, and diff heatmap.</summary>
    public List<NormalizedRect> IgnoreRegions { get; set; } = new();

    public static ExtractionOptions FromPreset(ExtractionPreset preset) => preset switch
    {
        ExtractionPreset.Major => new ExtractionOptions
        {
            Threshold = 22.0,
            WaitForSettle = true,
            SettleMotionLimit = 3.5,
            MaxSettleFrames = 18,
            MinGapMs = 600,
            DeduplicateRevisited = true,
            DeduplicateThreshold = 13.0,
            IgnoreCursorJitter = true,
            PixelNoiseFloor = 18
        },
        ExtractionPreset.Detailed => new ExtractionOptions
        {
            Threshold = 6.5,
            WaitForSettle = true,
            SettleMotionLimit = 2.4,
            MaxSettleFrames = 10,
            MinGapMs = 150,
            DeduplicateRevisited = true,
            DeduplicateThreshold = 5.5,
            IgnoreCursorJitter = true,
            PixelNoiseFloor = 14
        },
        _ => new ExtractionOptions
        {
            Threshold = 13.0,
            WaitForSettle = true,
            SettleMotionLimit = 3.2,
            MaxSettleFrames = 14,
            MinGapMs = 300,
            DeduplicateRevisited = true,
            DeduplicateThreshold = 9.5,
            IgnoreCursorJitter = true,
            PixelNoiseFloor = 16
        }
    };

    public ExtractionOptions Clone() => new()
    {
        Threshold = Threshold,
        WaitForSettle = WaitForSettle,
        SettleMotionLimit = SettleMotionLimit,
        MaxSettleFrames = MaxSettleFrames,
        MinGapMs = MinGapMs,
        DeduplicateRevisited = DeduplicateRevisited,
        DeduplicateThreshold = DeduplicateThreshold,
        IgnoreCursorJitter = IgnoreCursorJitter,
        PixelNoiseFloor = PixelNoiseFloor,
        IgnoreRegions = new List<NormalizedRect>(IgnoreRegions)
    };
}

public sealed class FrameAnalysis
{
    public required int Index { get; init; }
    public required int TimestampMs { get; init; }
    public required int DelayMs { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    /// <summary>Compact RGB24 downscaled image (Width * Height * 3) for fast perceptual comparison.</summary>
    public required byte[] RgbSmall { get; init; }
    /// <summary>Compact Sobel edge magnitude map (Width * Height) for structural UI comparison.</summary>
    public required byte[] EdgeMap { get; init; }
    /// <summary>Frozen preview thumbnail safe to bind directly in WPF.</summary>
    public required BitmapSource Thumbnail { get; init; }
}

public sealed class FrameEvaluation
{
    public int Index { get; init; }
    public int TimestampMs { get; init; }
    public double MotionFromPrev { get; set; }
    public double ScoreFromAnchor { get; set; }
    public double TileChangeRatio { get; set; }
    public int AnchorIndex { get; set; } = -1;
    public bool AutoSelected { get; set; }
    public bool IsRevisited { get; set; }
    public int RevisitedOfIndex { get; set; } = -1;
    public string Reason { get; set; } = "Below Gate";
}

public sealed class DetectionResult
{
    public required IReadOnlyList<FrameEvaluation> Evaluations { get; init; }
    public required IReadOnlyList<int> SelectedIndices { get; init; }
    public required double PeakScore { get; init; }
    public required int RevisitedSkippedCount { get; init; }
}

public sealed class ExportOptions
{
    public required string DestinationFolder { get; init; }
    public required string Prefix { get; init; }
    public bool CreateSubfolder { get; init; }
    public bool IncludeTimestampInFilename { get; init; }
    public bool WriteSummaryJson { get; init; }
    public OutputImageFormat Format { get; init; } = OutputImageFormat.Png;
    public int JpegQuality { get; init; } = 92;
}

public sealed class ExportReport
{
    public required string OutputDirectory { get; init; }
    public required IReadOnlyList<string> SavedFiles { get; init; }
    public string? SummaryJsonPath { get; init; }
}
