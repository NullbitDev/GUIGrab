// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows.Media.Imaging;

namespace UiGifExtractor.Core;

public interface IMediaDocument : IDisposable
{
    string FilePath { get; }
    string FileName { get; }
    string MediaKind { get; }
    int LogicalWidth { get; }
    int LogicalHeight { get; }
    int TotalDurationMs { get; }
    int FrameCount { get; }
    IReadOnlyList<FrameAnalysis> Frames { get; }

    BitmapSource GetFullFrameImage(int frameIndex);
    byte[] GetFullFrameBgra(int frameIndex);

    void StreamFrames(
        IReadOnlyList<int> requestedIndices,
        Action<int, byte[]> onFrameReady,
        CancellationToken ct = default);
}
