// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using UiGifExtractor.Core;

namespace UiGifExtractor.UI;

/// <summary>
/// Studio oscilloscope-style delta energy timeline.
/// Displays frame-to-frame UI change scores, kept/revisited frame LED markers,
/// a scrubbable playhead, and a draggable horizontal threshold gate line.
/// </summary>
public sealed class DeltaTimelineControl : FrameworkElement
{
    private const double PadLeft = 36;
    private const double PadRight = 14;
    private const double PadTop = 14;
    private const double PadBottom = 18;
    private const double GateHitRadius = 7.0;

    private IReadOnlyList<FrameEvaluation> _evaluations = Array.Empty<FrameEvaluation>();
    private HashSet<int> _effectiveKept = new();
    private double _threshold = 13.0;
    private double _yMax = 60.0;
    private int _currentFrame = -1;
    private int _totalDurationMs;

    private bool _draggingGate;
    private bool _scrubbingFrame;

    public event Action<int>? FrameScrubbed;
    public event Action<double>? ThresholdChanged;

    private static readonly Brush BgBrush = Freeze(new SolidColorBrush(Color.FromRgb(13, 16, 20)));
    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(30, 36, 45)), 1));
    private static readonly Pen BorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(43, 50, 61)), 1));
    private static readonly Brush BarBelowBrush = Freeze(new SolidColorBrush(Color.FromRgb(42, 92, 145)));
    private static readonly Brush BarAboveBrush = Freeze(new SolidColorBrush(Color.FromRgb(57, 160, 255)));
    private static readonly Brush BarKeptBrush = Freeze(new SolidColorBrush(Color.FromRgb(124, 217, 68)));
    private static readonly Brush BarRevisitedBrush = Freeze(new SolidColorBrush(Color.FromRgb(240, 164, 59)));
    private static readonly Pen MotionPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(110, 165, 205, 245)), 1));
    private static readonly Pen GatePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(240, 164, 59)), 1.5)
    {
        DashStyle = new DashStyle(new double[] { 4, 3 }, 0)
    });
    private static readonly Brush GatePillBg = Freeze(new SolidColorBrush(Color.FromRgb(240, 164, 59)));
    private static readonly Brush GatePillText = Freeze(new SolidColorBrush(Color.FromRgb(17, 21, 27)));
    private static readonly Pen PlayheadPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(230, 236, 244)), 1.5));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(108, 120, 138)));
    private static readonly Typeface MonoFace = new("Consolas");

    public DeltaTimelineControl()
    {
        ClipToBounds = true;
    }

    public void UpdateData(
        IReadOnlyList<FrameEvaluation> evaluations,
        HashSet<int> effectiveKept,
        double threshold,
        int currentFrame,
        int totalDurationMs)
    {
        _evaluations = evaluations;
        _effectiveKept = effectiveKept;
        _threshold = threshold;
        _currentFrame = currentFrame;
        _totalDurationMs = totalDurationMs;

        double maxScore = Math.Max(threshold * 1.45, 35.0);
        for (int i = 1; i < evaluations.Count; i++)
        {
            if (evaluations[i].ScoreFromAnchor > maxScore)
                maxScore = evaluations[i].ScoreFromAnchor;
        }
        _yMax = Math.Min(100.0, Math.Ceiling(maxScore / 10.0) * 10.0);

        InvalidateVisual();
    }

    public void SetCurrentFrame(int frameIndex)
    {
        if (_currentFrame == frameIndex) return;
        _currentFrame = frameIndex;
        InvalidateVisual();
    }

    private Rect PlotRect => new(
        PadLeft,
        PadTop,
        Math.Max(10, ActualWidth - PadLeft - PadRight),
        Math.Max(10, ActualHeight - PadTop - PadBottom));

    private double ScoreToY(double score, Rect plot)
    {
        double ratio = Math.Clamp(score / _yMax, 0.0, 1.0);
        return plot.Bottom - ratio * plot.Height;
    }

    private double YToScore(double y, Rect plot)
    {
        double ratio = Math.Clamp((plot.Bottom - y) / plot.Height, 0.0, 1.0);
        return Math.Clamp(Math.Round(ratio * _yMax, 1), 2.0, 60.0);
    }

    private double FrameToX(int index, Rect plot)
    {
        if (_evaluations.Count <= 1) return plot.Left;
        return plot.Left + (index / (double)(_evaluations.Count - 1)) * plot.Width;
    }

    private int XToFrame(double x, Rect plot)
    {
        if (_evaluations.Count <= 1) return 0;
        double ratio = Math.Clamp((x - plot.Left) / plot.Width, 0.0, 1.0);
        return (int)Math.Round(ratio * (_evaluations.Count - 1));
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        dc.DrawRectangle(BgBrush, BorderPen, new Rect(0.5, 0.5, w - 1, h - 1));

        var plot = PlotRect;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Horizontal grid lines + Y-axis labels
        int[] gridPercents = { 0, 25, 50, 75, 100 };
        foreach (int gp in gridPercents)
        {
            double score = _yMax * (gp / 100.0);
            double y = Math.Round(ScoreToY(score, plot)) + 0.5;
            dc.DrawLine(GridPen, new Point(plot.Left, y), new Point(plot.Right, y));

            if (gp == 0 || gp == 50 || gp == 100)
            {
                var ft = new FormattedText(
                    $"{(int)Math.Round(score)}%",
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    MonoFace,
                    9.5,
                    LabelBrush,
                    dpi);
                dc.DrawText(ft, new Point(4, y - ft.Height / 2));
            }
        }

        if (_evaluations.Count == 0)
        {
            var emptyTxt = new FormattedText(
                "DELTA ENERGY TIMELINE — LOAD A GIF TO INSPECT FRAME CHANGES",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                MonoFace,
                10.5,
                LabelBrush,
                dpi);
            dc.DrawText(emptyTxt, new Point(plot.Left + (plot.Width - emptyTxt.Width) / 2, plot.Top + (plot.Height - emptyTxt.Height) / 2));
            return;
        }

        int n = _evaluations.Count;
        double slotWidth = plot.Width / Math.Max(1, n);
        double barWidth = Math.Clamp(slotWidth * 0.72, 1.5, 8.0);

        // Motion envelope polyline (consecutive frame motion)
        var motionGeom = new StreamGeometry();
        using (var ctx = motionGeom.Open())
        {
            for (int i = 0; i < n; i++)
            {
                double x = FrameToX(i, plot);
                double y = ScoreToY(_evaluations[i].MotionFromPrev, plot);
                if (i == 0) ctx.BeginFigure(new Point(x, y), false, false);
                else ctx.LineTo(new Point(x, y), true, false);
            }
        }
        motionGeom.Freeze();
        dc.DrawGeometry(null, MotionPen, motionGeom);

        // Delta bars + top rail LED markers
        for (int i = 0; i < n; i++)
        {
            var ev = _evaluations[i];
            double x = FrameToX(i, plot);
            // Frame 0 is opening anchor; show a clean short bar so it doesn't dominate visually
            double displayScore = i == 0 ? Math.Min(_yMax * 0.65, _threshold * 1.15) : ev.ScoreFromAnchor;
            double barTop = ScoreToY(displayScore, plot);
            double barH = Math.Max(1.0, plot.Bottom - barTop);

            bool isKept = _effectiveKept.Contains(i);
            Brush barBrush = isKept
                ? BarKeptBrush
                : ev.IsRevisited
                    ? BarRevisitedBrush
                    : ev.ScoreFromAnchor >= _threshold
                        ? BarAboveBrush
                        : BarBelowBrush;

            dc.DrawRectangle(barBrush, null, new Rect(x - barWidth / 2, barTop, barWidth, barH));

            // Top rail LED markers for kept & revisited frames
            if (isKept)
            {
                dc.DrawRectangle(BarKeptBrush, null, new Rect(x - 2.5, 4, 5, 5));
            }
            else if (ev.IsRevisited)
            {
                dc.DrawRectangle(BarRevisitedBrush, null, new Rect(x - 2, 5, 4, 3));
            }
        }

        // Draggable Threshold Gate Line
        double gateY = Math.Round(ScoreToY(_threshold, plot)) + 0.5;
        dc.DrawLine(GatePen, new Point(plot.Left, gateY), new Point(plot.Right, gateY));

        var gateLabel = new FormattedText(
            $"GATE {_threshold:F1}%",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoFace,
            9.5,
            GatePillText,
            dpi);
        double pillW = gateLabel.Width + 10;
        double pillH = gateLabel.Height + 4;
        var pillRect = new Rect(plot.Right - pillW - 2, Math.Clamp(gateY - pillH / 2, 2, plot.Bottom - pillH), pillW, pillH);
        dc.DrawRoundedRectangle(GatePillBg, null, pillRect, 2, 2);
        dc.DrawText(gateLabel, new Point(pillRect.Left + 5, pillRect.Top + 2));

        // Playhead crosshair for active frame
        if (_currentFrame >= 0 && _currentFrame < n)
        {
            double px = Math.Round(FrameToX(_currentFrame, plot)) + 0.5;
            dc.DrawLine(PlayheadPen, new Point(px, plot.Top - 4), new Point(px, plot.Bottom + 2));
        }

        // Time markers along bottom rail
        int tickCount = 5;
        for (int t = 0; t <= tickCount; t++)
        {
            double frac = t / (double)tickCount;
            double tx = plot.Left + frac * plot.Width;
            int ms = (int)Math.Round(_totalDurationMs * frac);
            var ts = TimeSpan.FromMilliseconds(ms);
            string label = $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100:D1}";
            var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoFace, 9.5, LabelBrush, dpi);
            double lx = t == tickCount ? tx - ft.Width : (t == 0 ? tx : tx - ft.Width / 2);
            dc.DrawText(ft, new Point(lx, plot.Bottom + 3));
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_evaluations.Count == 0) return;

        var pos = e.GetPosition(this);
        var plot = PlotRect;

        if (_draggingGate)
        {
            double newThreshold = YToScore(pos.Y, plot);
            if (Math.Abs(newThreshold - _threshold) >= 0.1)
            {
                _threshold = newThreshold;
                InvalidateVisual();
                ThresholdChanged?.Invoke(_threshold);
            }
            return;
        }

        if (_scrubbingFrame)
        {
            int idx = XToFrame(pos.X, plot);
            if (idx != _currentFrame)
            {
                _currentFrame = idx;
                InvalidateVisual();
                FrameScrubbed?.Invoke(idx);
            }
            return;
        }

        double gateY = ScoreToY(_threshold, plot);
        Cursor = Math.Abs(pos.Y - gateY) <= GateHitRadius && pos.X >= plot.Left
            ? Cursors.SizeNS
            : Cursors.Hand;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_evaluations.Count == 0) return;

        var pos = e.GetPosition(this);
        var plot = PlotRect;
        double gateY = ScoreToY(_threshold, plot);

        if (Math.Abs(pos.Y - gateY) <= GateHitRadius && pos.X >= plot.Left)
        {
            _draggingGate = true;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        _scrubbingFrame = true;
        CaptureMouse();
        int idx = XToFrame(pos.X, plot);
        _currentFrame = idx;
        InvalidateVisual();
        FrameScrubbed?.Invoke(idx);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_draggingGate || _scrubbingFrame)
        {
            _draggingGate = false;
            _scrubbingFrame = false;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
