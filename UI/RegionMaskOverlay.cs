// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using UiGifExtractor.Core;

namespace UiGifExtractor.UI;

/// <summary>
/// Interactive studio overlay drawn over the Frame Inspector viewport allowing users to
/// draw, view, and remove rectangular "Ignore Region Masks" (stored in normalized 0..1 image coordinates).
/// Maps pixel-accurately to the letterboxed/pillarboxed Uniform-stretched image inside the viewport.
/// </summary>
public sealed class RegionMaskOverlay : FrameworkElement
{
    private readonly List<NormalizedRect> _regions = new();
    private int _imageWidth;
    private int _imageHeight;
    private bool _isDrawMode;
    private bool _showMasks = true;

    private bool _isDragging;
    private Point _dragStartViewport;
    private Point _dragCurrentViewport;
    private int _hoveredDeleteIndex = -1;

    public event Action<IReadOnlyList<NormalizedRect>>? RegionsChanged;

    private static readonly Brush MaskFillBrush = CreateHatchBrush();
    private static readonly Brush DragFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(62, 240, 164, 59)));
    private static readonly Pen MaskBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(240, 164, 59)), 1.5));
    private static readonly Pen DragBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(255, 200, 96)), 1.5)
    {
        DashStyle = new DashStyle(new double[] { 4, 3 }, 0)
    });
    private static readonly Brush TagBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(240, 164, 59)));
    private static readonly Brush DeleteHoverBg = Freeze(new SolidColorBrush(Color.FromRgb(226, 90, 90)));
    private static readonly Brush DarkTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(17, 21, 27)));
    private static readonly Brush LightTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(245, 248, 252)));
    private static readonly Typeface MonoFace = new("Consolas");

    public IReadOnlyList<NormalizedRect> Regions => _regions;

    public bool IsDrawMode
    {
        get => _isDrawMode;
        set
        {
            if (_isDrawMode == value) return;
            _isDrawMode = value;
            IsHitTestVisible = value;
            Cursor = value ? Cursors.Cross : Cursors.Arrow;
            if (!value)
            {
                _isDragging = false;
                _hoveredDeleteIndex = -1;
            }
            InvalidateVisual();
        }
    }

    public bool ShowMasks
    {
        get => _showMasks;
        set
        {
            if (_showMasks == value) return;
            _showMasks = value;
            InvalidateVisual();
        }
    }

    public RegionMaskOverlay()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    public void SetImageDimensions(int width, int height)
    {
        _imageWidth = width;
        _imageHeight = height;
        InvalidateVisual();
    }

    public void ClearRegions()
    {
        if (_regions.Count == 0) return;
        _regions.Clear();
        _hoveredDeleteIndex = -1;
        InvalidateVisual();
        RegionsChanged?.Invoke(_regions);
    }

    public void SetRegions(IEnumerable<NormalizedRect> regions)
    {
        _regions.Clear();
        _regions.AddRange(regions.Select(r => r.Clamped()).Where(r => r.IsValid));
        InvalidateVisual();
    }

    private Rect GetImageDisplayRect()
    {
        if (_imageWidth <= 0 || _imageHeight <= 0 || ActualWidth <= 1 || ActualHeight <= 1)
            return Rect.Empty;

        double scale = Math.Min(ActualWidth / _imageWidth, ActualHeight / _imageHeight);
        double dispW = _imageWidth * scale;
        double dispH = _imageHeight * scale;
        double left = (ActualWidth - dispW) / 2.0;
        double top = (ActualHeight - dispH) / 2.0;
        return new Rect(left, top, dispW, dispH);
    }

    private Rect NormalizedToViewport(NormalizedRect norm, Rect imgRect)
    {
        return new Rect(
            imgRect.Left + norm.X * imgRect.Width,
            imgRect.Top + norm.Y * imgRect.Height,
            norm.Width * imgRect.Width,
            norm.Height * imgRect.Height);
    }

    private static Rect GetDeleteChipRect(Rect maskBox)
    {
        const double size = 16;
        return new Rect(Math.Max(maskBox.Left + 2, maskBox.Right - size - 3), maskBox.Top + 3, size, size);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if ((!_showMasks && !_isDrawMode) || _imageWidth <= 0 || _imageHeight <= 0)
            return;

        // Invisible hit-test surface when draw mode is active
        if (_isDrawMode)
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

        Rect imgRect = GetImageDisplayRect();
        if (imgRect.IsEmpty) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        if (_showMasks || _isDrawMode)
        {
            for (int i = 0; i < _regions.Count; i++)
            {
                Rect box = NormalizedToViewport(_regions[i], imgRect);
                dc.DrawRectangle(MaskFillBrush, MaskBorderPen, box);

                // Label pill in top-left of mask
                var label = new FormattedText(
                    $"IGNORE {i + 1}",
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    MonoFace,
                    9.5,
                    DarkTextBrush,
                    dpi);

                if (box.Width >= label.Width + 10 && box.Height >= 18)
                {
                    var tagRect = new Rect(box.Left + 3, box.Top + 3, label.Width + 8, label.Height + 2);
                    dc.DrawRoundedRectangle(TagBgBrush, null, tagRect, 2, 2);
                    dc.DrawText(label, new Point(tagRect.Left + 4, tagRect.Top + 1));
                }

                // Close "x" handle when draw mode is active
                if (_isDrawMode && box.Width >= 24 && box.Height >= 22)
                {
                    Rect delRect = GetDeleteChipRect(box);
                    bool hovered = _hoveredDeleteIndex == i;
                    dc.DrawRoundedRectangle(hovered ? DeleteHoverBg : TagBgBrush, null, delRect, 2, 2);
                    var xTxt = new FormattedText(
                        "×",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        MonoFace,
                        11,
                        hovered ? LightTextBrush : DarkTextBrush,
                        dpi);
                    dc.DrawText(xTxt, new Point(delRect.Left + (delRect.Width - xTxt.Width) / 2, delRect.Top + (delRect.Height - xTxt.Height) / 2 - 0.5));
                }
            }
        }

        if (_isDragging)
        {
            Rect dragBox = MakeClampedDragRect(_dragStartViewport, _dragCurrentViewport, imgRect);
            if (dragBox.Width >= 2 && dragBox.Height >= 2)
            {
                dc.DrawRectangle(DragFillBrush, DragBorderPen, dragBox);
                int pctW = (int)Math.Round((dragBox.Width / imgRect.Width) * 100);
                int pctH = (int)Math.Round((dragBox.Height / imgRect.Height) * 100);
                var dims = new FormattedText(
                    $"MASK {pctW}% × {pctH}%",
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    MonoFace,
                    9.5,
                    DarkTextBrush,
                    dpi);
                var pill = new Rect(dragBox.Left + 3, dragBox.Top + 3, dims.Width + 8, dims.Height + 2);
                dc.DrawRoundedRectangle(TagBgBrush, null, pill, 2, 2);
                dc.DrawText(dims, new Point(pill.Left + 4, pill.Top + 1));
            }
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!_isDrawMode) return;

        Rect imgRect = GetImageDisplayRect();
        if (imgRect.IsEmpty) return;

        Point pos = e.GetPosition(this);

        // Check if clicking an existing mask's delete button
        for (int i = _regions.Count - 1; i >= 0; i--)
        {
            Rect box = NormalizedToViewport(_regions[i], imgRect);
            if (box.Width >= 24 && box.Height >= 22 && GetDeleteChipRect(box).Contains(pos))
            {
                _regions.RemoveAt(i);
                _hoveredDeleteIndex = -1;
                InvalidateVisual();
                RegionsChanged?.Invoke(_regions);
                e.Handled = true;
                return;
            }
        }

        if (!imgRect.Contains(pos)) return;

        _isDragging = true;
        _dragStartViewport = pos;
        _dragCurrentViewport = pos;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (!_isDrawMode) return;

        Rect imgRect = GetImageDisplayRect();
        if (imgRect.IsEmpty) return;
        Point pos = e.GetPosition(this);

        for (int i = _regions.Count - 1; i >= 0; i--)
        {
            if (NormalizedToViewport(_regions[i], imgRect).Contains(pos))
            {
                _regions.RemoveAt(i);
                _hoveredDeleteIndex = -1;
                InvalidateVisual();
                RegionsChanged?.Invoke(_regions);
                e.Handled = true;
                return;
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isDrawMode) return;

        Point pos = e.GetPosition(this);
        if (_isDragging)
        {
            _dragCurrentViewport = pos;
            InvalidateVisual();
            return;
        }

        Rect imgRect = GetImageDisplayRect();
        int newHover = -1;
        if (!imgRect.IsEmpty)
        {
            for (int i = _regions.Count - 1; i >= 0; i--)
            {
                Rect box = NormalizedToViewport(_regions[i], imgRect);
                if (box.Width >= 24 && box.Height >= 22 && GetDeleteChipRect(box).Contains(pos))
                {
                    newHover = i;
                    break;
                }
            }
        }

        Cursor = newHover >= 0 ? Cursors.Hand : Cursors.Cross;
        if (newHover != _hoveredDeleteIndex)
        {
            _hoveredDeleteIndex = newHover;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_isDragging) return;

        _isDragging = false;
        ReleaseMouseCapture();

        Rect imgRect = GetImageDisplayRect();
        if (!imgRect.IsEmpty)
        {
            Rect box = MakeClampedDragRect(_dragStartViewport, e.GetPosition(this), imgRect);
            if (box.Width >= 8 && box.Height >= 8)
            {
                var norm = new NormalizedRect(
                    (box.Left - imgRect.Left) / imgRect.Width,
                    (box.Top - imgRect.Top) / imgRect.Height,
                    box.Width / imgRect.Width,
                    box.Height / imgRect.Height).Clamped();

                if (norm.IsValid)
                {
                    _regions.Add(norm);
                    _showMasks = true;
                    RegionsChanged?.Invoke(_regions);
                }
            }
        }

        InvalidateVisual();
        e.Handled = true;
    }

    private static Rect MakeClampedDragRect(Point a, Point b, Rect bounds)
    {
        double x0 = Math.Clamp(Math.Min(a.X, b.X), bounds.Left, bounds.Right);
        double y0 = Math.Clamp(Math.Min(a.Y, b.Y), bounds.Top, bounds.Bottom);
        double x1 = Math.Clamp(Math.Max(a.X, b.X), bounds.Left, bounds.Right);
        double y1 = Math.Clamp(Math.Max(a.Y, b.Y), bounds.Top, bounds.Bottom);
        return new Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    private static DrawingBrush CreateHatchBrush()
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromArgb(46, 240, 164, 59)),
            null,
            new RectangleGeometry(new Rect(0, 0, 10, 10))));
        group.Children.Add(new GeometryDrawing(
            null,
            new Pen(new SolidColorBrush(Color.FromArgb(92, 240, 164, 59)), 1),
            new LineGeometry(new Point(0, 10), new Point(10, 0))));

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 10, 10),
            ViewportUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        return brush;
    }

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
