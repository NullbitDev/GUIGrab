// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows.Media.Imaging;

namespace UiGifExtractor.Core;

/// <summary>
/// UI-aware visual change detector combining pixel-change coverage, spatial macro-tile coverage
/// (for mouse-cursor and caret jitter immunity), Sobel structural edge delta, settle-window locking,
/// global perceptual deduplication for revisited screens, and normalized Ignore Region Masks.
/// </summary>
public static class ChangeDetector
{
    private const int TileCols = 16;
    private const int TileRows = 10;

    public readonly record struct FrameDistance(
        double CombinedScore,
        double ChangedPixelRatio,
        double ChangedTileRatio,
        double EdgeDeltaScore);

    public static DetectionResult Analyze(IReadOnlyList<FrameAnalysis> frames, ExtractionOptions options)
    {
        int n = frames.Count;
        if (n == 0)
        {
            return new DetectionResult
            {
                Evaluations = Array.Empty<FrameEvaluation>(),
                SelectedIndices = Array.Empty<int>(),
                PeakScore = 0,
                RevisitedSkippedCount = 0
            };
        }

        // Precompute pixel-level ignore mask once for the entire timeline
        bool[]? pixelMask = BuildAnalysisPixelMask(frames[0].Width, frames[0].Height, options.IgnoreRegions);

        var evals = new FrameEvaluation[n];
        for (int i = 0; i < n; i++)
        {
            evals[i] = new FrameEvaluation
            {
                Index = i,
                TimestampMs = frames[i].TimestampMs
            };
        }

        // 1) Precompute frame-to-frame motion curve (consecutive frame deltas)
        evals[0].MotionFromPrev = 0;
        for (int i = 1; i < n; i++)
        {
            var m = CompareFramesCore(frames[i - 1], frames[i], options.PixelNoiseFloor, options.IgnoreCursorJitter, pixelMask);
            evals[i].MotionFromPrev = m.CombinedScore;
        }

        var selected = new List<int>();
        int revisitedSkipped = 0;

        // 2) Pick opening settled frame (usually frame 0 unless there's an immediate opening transition)
        int firstIndex = 0;
        if (options.WaitForSettle && n > 1 && evals[1].MotionFromPrev > options.SettleMotionLimit * 1.5)
        {
            int limit = Math.Min(n - 1, Math.Max(3, options.MaxSettleFrames / 2));
            for (int k = 1; k <= limit; k++)
            {
                if (evals[k].MotionFromPrev <= options.SettleMotionLimit)
                {
                    firstIndex = k;
                    break;
                }
            }
        }

        selected.Add(firstIndex);
        evals[firstIndex].AutoSelected = true;
        evals[firstIndex].ScoreFromAnchor = 100.0;
        evals[firstIndex].AnchorIndex = -1;
        evals[firstIndex].Reason = "Opening State";

        int anchorIndex = firstIndex;
        int lastSelectedTimestamp = frames[firstIndex].TimestampMs;
        double peakScore = 0;

        // 3) Walk forward through the timeline
        int iCursor = firstIndex + 1;
        while (iCursor < n)
        {
            var dist = CompareFramesCore(frames[anchorIndex], frames[iCursor], options.PixelNoiseFloor, options.IgnoreCursorJitter, pixelMask);
            evals[iCursor].ScoreFromAnchor = dist.CombinedScore;
            evals[iCursor].TileChangeRatio = dist.ChangedTileRatio;
            evals[iCursor].AnchorIndex = anchorIndex;
            if (dist.CombinedScore > peakScore)
                peakScore = dist.CombinedScore;

            bool gapOk = (frames[iCursor].TimestampMs - lastSelectedTimestamp) >= options.MinGapMs;

            if (dist.CombinedScore >= options.Threshold && gapOk)
            {
                int candidate = iCursor;

                if (options.WaitForSettle)
                {
                    candidate = FindSettledFrame(frames, evals, iCursor, anchorIndex, options, pixelMask);
                    for (int t = iCursor + 1; t <= candidate; t++)
                    {
                        var td = CompareFramesCore(frames[anchorIndex], frames[t], options.PixelNoiseFloor, options.IgnoreCursorJitter, pixelMask);
                        evals[t].ScoreFromAnchor = td.CombinedScore;
                        evals[t].TileChangeRatio = td.ChangedTileRatio;
                        evals[t].AnchorIndex = anchorIndex;
                        evals[t].Reason = "Transitioning";
                        if (td.CombinedScore > peakScore)
                            peakScore = td.CombinedScore;
                    }
                }

                var finalDist = CompareFramesCore(frames[anchorIndex], frames[candidate], options.PixelNoiseFloor, options.IgnoreCursorJitter, pixelMask);
                evals[candidate].ScoreFromAnchor = finalDist.CombinedScore;
                evals[candidate].TileChangeRatio = finalDist.ChangedTileRatio;
                evals[candidate].AnchorIndex = anchorIndex;

                if (finalDist.CombinedScore < options.Threshold * 0.72)
                {
                    evals[candidate].Reason = "Transient Reverted";
                    iCursor = candidate + 1;
                    continue;
                }

                // Global perceptual deduplication
                int matchedPrior = -1;
                if (options.DeduplicateRevisited && selected.Count > 1)
                {
                    double bestMatchDist = double.MaxValue;
                    for (int s = 0; s < selected.Count - 1; s++)
                    {
                        int priorIdx = selected[s];
                        var priorDist = CompareFramesCore(frames[priorIdx], frames[candidate], options.PixelNoiseFloor, options.IgnoreCursorJitter, pixelMask);
                        if (priorDist.CombinedScore < options.DeduplicateThreshold && priorDist.CombinedScore < bestMatchDist)
                        {
                            bestMatchDist = priorDist.CombinedScore;
                            matchedPrior = priorIdx;
                        }
                    }
                }

                if (matchedPrior >= 0)
                {
                    evals[candidate].IsRevisited = true;
                    evals[candidate].RevisitedOfIndex = matchedPrior;
                    evals[candidate].Reason = $"Revisited #{matchedPrior + 1}";
                    revisitedSkipped++;
                    anchorIndex = candidate;
                    lastSelectedTimestamp = frames[candidate].TimestampMs;
                }
                else
                {
                    selected.Add(candidate);
                    evals[candidate].AutoSelected = true;
                    evals[candidate].Reason = candidate > iCursor ? "Settled UI State" : "New UI State";
                    anchorIndex = candidate;
                    lastSelectedTimestamp = frames[candidate].TimestampMs;
                }

                iCursor = candidate + 1;
            }
            else
            {
                evals[iCursor].Reason = !gapOk && dist.CombinedScore >= options.Threshold
                    ? "Within Min Gap"
                    : "Below Gate";
                iCursor++;
            }
        }

        return new DetectionResult
        {
            Evaluations = evals,
            SelectedIndices = selected,
            PeakScore = Math.Max(peakScore, 10.0),
            RevisitedSkippedCount = revisitedSkipped
        };
    }

    private static int FindSettledFrame(
        IReadOnlyList<FrameAnalysis> frames,
        FrameEvaluation[] evals,
        int triggerIndex,
        int anchorIndex,
        ExtractionOptions options,
        bool[]? pixelMask)
    {
        int n = frames.Count;
        int maxLook = Math.Min(n - 1, triggerIndex + Math.Max(1, options.MaxSettleFrames));
        if (triggerIndex == n - 1) return triggerIndex;

        int quietStreak = 0;
        int bestCandidate = triggerIndex;
        double lowestMotionAfterPeak = double.MaxValue;

        for (int k = triggerIndex; k < maxLook; k++)
        {
            double nextMotion = evals[k + 1].MotionFromPrev;

            if (nextMotion <= options.SettleMotionLimit)
            {
                quietStreak++;
                if (quietStreak >= 1)
                    return k;
            }
            else
            {
                quietStreak = 0;
                if (nextMotion < lowestMotionAfterPeak)
                {
                    lowestMotionAfterPeak = nextMotion;
                    bestCandidate = k;
                }
            }
        }

        double anchorScoreAtBest = CompareFramesCore(frames[anchorIndex], frames[bestCandidate], options.PixelNoiseFloor, options.IgnoreCursorJitter, pixelMask).CombinedScore;
        double anchorScoreAtMax = CompareFramesCore(frames[anchorIndex], frames[maxLook], options.PixelNoiseFloor, options.IgnoreCursorJitter, pixelMask).CombinedScore;
        return anchorScoreAtMax >= anchorScoreAtBest * 1.15 ? maxLook : bestCandidate;
    }

    public static FrameDistance CompareFrames(
        FrameAnalysis a,
        FrameAnalysis b,
        int pixelNoiseFloor,
        bool ignoreCursorJitter,
        IReadOnlyList<NormalizedRect>? ignoreRegions = null)
    {
        bool[]? mask = BuildAnalysisPixelMask(a.Width, a.Height, ignoreRegions);
        return CompareFramesCore(a, b, pixelNoiseFloor, ignoreCursorJitter, mask);
    }

    private static bool[]? BuildAnalysisPixelMask(int w, int h, IReadOnlyList<NormalizedRect>? ignoreRegions)
    {
        if (ignoreRegions == null || ignoreRegions.Count == 0)
            return null;

        bool[] mask = new bool[w * h];
        bool any = false;

        foreach (var raw in ignoreRegions)
        {
            var r = raw.Clamped();
            if (!r.IsValid) continue;

            // Pad by 1 pixel in analysis space so Sobel 3x3 edge kernel along mask borders never leaks motion out
            int x0 = Math.Clamp((int)Math.Floor(r.X * w) - 1, 0, w - 1);
            int y0 = Math.Clamp((int)Math.Floor(r.Y * h) - 1, 0, h - 1);
            int x1 = Math.Clamp((int)Math.Ceiling((r.X + r.Width) * w) + 1, 0, w);
            int y1 = Math.Clamp((int)Math.Ceiling((r.Y + r.Height) * h) + 1, 0, h);

            for (int y = y0; y < y1; y++)
            {
                int row = y * w;
                for (int x = x0; x < x1; x++)
                {
                    mask[row + x] = true;
                    any = true;
                }
            }
        }

        return any ? mask : null;
    }

    private static FrameDistance CompareFramesCore(
        FrameAnalysis a,
        FrameAnalysis b,
        int pixelNoiseFloor,
        bool ignoreCursorJitter,
        bool[]? pixelMask)
    {
        int w = a.Width;
        int h = a.Height;
        byte[] rgbA = a.RgbSmall;
        byte[] rgbB = b.RgbSmall;
        byte[] edgeA = a.EdgeMap;
        byte[] edgeB = b.EdgeMap;

        int activePixels = 0;
        int changedPixels = 0;
        long edgeDiffSum = 0;
        int edgeActivePixels = 0;

        int tileW = Math.Max(1, (w + TileCols - 1) / TileCols);
        int tileH = Math.Max(1, (h + TileRows - 1) / TileRows);
        int actualCols = (w + tileW - 1) / tileW;
        int actualRows = (h + tileH - 1) / tileH;
        int tileCount = actualCols * actualRows;

        Span<int> tileChanged = tileCount <= 256 ? stackalloc int[tileCount] : new int[tileCount];
        Span<int> tileTotal = tileCount <= 256 ? stackalloc int[tileCount] : new int[tileCount];

        for (int y = 0; y < h; y++)
        {
            int ty = (y / tileH) * actualCols;
            int rowIdx = y * w;
            for (int x = 0; x < w; x++)
            {
                int pi = rowIdx + x;
                if (pixelMask != null && pixelMask[pi])
                    continue;

                activePixels++;
                int ci = pi * 3;

                int dr = Math.Abs(rgbA[ci] - rgbB[ci]);
                int dg = Math.Abs(rgbA[ci + 1] - rgbB[ci + 1]);
                int db = Math.Abs(rgbA[ci + 2] - rgbB[ci + 2]);
                int maxDelta = Math.Max(dr, Math.Max(dg, db));

                int tIdx = ty + (x / tileW);
                tileTotal[tIdx]++;

                if (maxDelta > pixelNoiseFloor)
                {
                    changedPixels++;
                    tileChanged[tIdx]++;
                }

                int eDiff = Math.Abs(edgeA[pi] - edgeB[pi]);
                if (eDiff > 18)
                {
                    edgeDiffSum += eDiff;
                    edgeActivePixels++;
                }
            }
        }

        if (activePixels == 0)
            return new FrameDistance(0, 0, 0, 0);

        int activeTiles = 0;
        int changedTiles = 0;
        for (int t = 0; t < tileCount; t++)
        {
            if (tileTotal[t] > 0)
            {
                activeTiles++;
                if (tileChanged[t] * 100 >= tileTotal[t] * 10)
                    changedTiles++;
            }
        }

        double pixelRatio = changedPixels / (double)activePixels;
        double tileRatio = changedTiles / (double)Math.Max(1, activeTiles);
        double edgeScore = Math.Min(1.0, (edgeActivePixels / (double)activePixels) * 3.8 + (edgeDiffSum / (double)(activePixels * 255.0)) * 4.5);

        if (ignoreCursorJitter && changedTiles <= 2 && pixelRatio < 0.018)
        {
            double damped = (pixelRatio * 40.0) + (edgeScore * 4.0);
            return new FrameDistance(Math.Round(damped, 2), pixelRatio, tileRatio, Math.Round(edgeScore * 100.0, 2));
        }

        double score = (tileRatio * 52.0) + (pixelRatio * 34.0) + (edgeScore * 24.0);
        score = Math.Clamp(score, 0.0, 100.0);

        return new FrameDistance(Math.Round(score, 2), pixelRatio, tileRatio, Math.Round(edgeScore * 100.0, 2));
    }

    /// <summary>
    /// Creates a crisp visual diff overlay image showing which pixels changed between anchor and current frame.
    /// Masked ignore regions are visually hatched out and excluded from the highlight.
    /// </summary>
    public static BitmapSource BuildDiffHeatmapOverlay(
        byte[] currentBgra,
        byte[] anchorBgra,
        int width,
        int height,
        int pixelNoiseFloor = 16,
        IReadOnlyList<NormalizedRect>? ignoreRegions = null)
    {
        byte[] outBuf = new byte[currentBgra.Length];

        var pixelMasks = new List<(int x0, int y0, int x1, int y1)>();
        if (ignoreRegions != null)
        {
            foreach (var raw in ignoreRegions)
            {
                var r = raw.Clamped();
                if (!r.IsValid) continue;
                pixelMasks.Add((
                    (int)Math.Floor(r.X * width),
                    (int)Math.Floor(r.Y * height),
                    (int)Math.Ceiling((r.X + r.Width) * width),
                    (int)Math.Ceiling((r.Y + r.Height) * height)));
            }
        }

        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            for (int x = 0; x < width; x++)
            {
                int idx = (rowBase + x) * 4;

                bool masked = false;
                for (int m = 0; m < pixelMasks.Count; m++)
                {
                    var b = pixelMasks[m];
                    if (x >= b.x0 && x < b.x1 && y >= b.y0 && y < b.y1)
                    {
                        masked = true;
                        break;
                    }
                }

                if (masked)
                {
                    bool stripe = ((x + y) % 10) < 2;
                    outBuf[idx] = (byte)(stripe ? 36 : currentBgra[idx] * 25 / 100);
                    outBuf[idx + 1] = (byte)(stripe ? 70 : currentBgra[idx + 1] * 25 / 100);
                    outBuf[idx + 2] = (byte)(stripe ? 110 : currentBgra[idx + 2] * 25 / 100);
                    outBuf[idx + 3] = 255;
                    continue;
                }

                int db = Math.Abs(currentBgra[idx] - anchorBgra[idx]);
                int dg = Math.Abs(currentBgra[idx + 1] - anchorBgra[idx + 1]);
                int dr = Math.Abs(currentBgra[idx + 2] - anchorBgra[idx + 2]);
                int maxD = Math.Max(dr, Math.Max(dg, db));

                if (maxD > pixelNoiseFloor)
                {
                    double strength = Math.Clamp((maxD - pixelNoiseFloor) / 90.0, 0.25, 0.72);
                    outBuf[idx] = (byte)Math.Min(255, currentBgra[idx] * (1.0 - strength) + 255 * strength);
                    outBuf[idx + 1] = (byte)Math.Min(255, currentBgra[idx + 1] * (1.0 - strength) + 178 * strength);
                    outBuf[idx + 2] = (byte)Math.Min(255, currentBgra[idx + 2] * (1.0 - strength) + 46 * strength);
                    outBuf[idx + 3] = 255;
                }
                else
                {
                    outBuf[idx] = (byte)(currentBgra[idx] * 45 / 100);
                    outBuf[idx + 1] = (byte)(currentBgra[idx + 1] * 45 / 100);
                    outBuf[idx + 2] = (byte)(currentBgra[idx + 2] * 45 / 100);
                    outBuf[idx + 3] = 255;
                }
            }
        }

        return PixelUtils.CreateFrozenBitmapFromBgra(outBuf, width, height);
    }
}
