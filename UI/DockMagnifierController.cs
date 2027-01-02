// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace UiGifExtractor.UI;

/// <summary>
/// GPU-composited macOS Dock magnification wave controller for a horizontal ListBox filmstrip.
/// Tracks cursor X continuously, drives smooth Gaussian scale + vertical lift + horizontal neighbor parting
/// via CompositionTarget.Rendering at display refresh rate, and reports the hovered item for instant preview pop-up.
/// </summary>
public sealed class DockMagnifierController : IDisposable
{
    private const double MaxScale = 1.34;
    private const double MaxLiftY = 12.0;
    private const double MaxSpreadX = 34.0;
    private const double InfluenceRadiusPx = 240.0;
    private const double SmoothingSpeed = 16.0;

    private readonly ListBox _listBox;
    private readonly Dictionary<ListBoxItem, ItemAnimState> _states = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private bool _isPointerInside;
    private double _mouseXInListBox;
    private double _lastTimestampSec;
    private bool _animLoopActive;
    private FrameCardItem? _lastHoveredItem;

    public event Action<FrameCardItem?>? HoveredItemChanged;

    private sealed class ItemAnimState
    {
        public double Scale = 1.0;
        public double TranslateX;
        public double TranslateY;
        public ScaleTransform? ScaleTx;
        public TranslateTransform? TranslateTx;
    }

    public DockMagnifierController(ListBox listBox)
    {
        _listBox = listBox;
        _listBox.MouseMove += OnMouseMove;
        _listBox.MouseLeave += OnMouseLeave;
        _listBox.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Horizontal scrolling with mouse wheel over the dock feels super natural
        if (FindScrollViewer(_listBox) is ScrollViewer sv)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * 0.6);
            e.Handled = true;
            if (_isPointerInside)
            {
                _mouseXInListBox = e.GetPosition(_listBox).X;
                StartAnimLoop();
            }
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        _isPointerInside = true;
        _mouseXInListBox = e.GetPosition(_listBox).X;
        UpdateHoveredItemFromCursor();
        StartAnimLoop();
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerInside = false;
        SetHoveredItem(null);
        StartAnimLoop();
    }

    public void ResetVisuals()
    {
        _isPointerInside = false;
        SetHoveredItem(null);
        foreach (var kv in _states)
        {
            kv.Value.Scale = 1.0;
            kv.Value.TranslateX = 0;
            kv.Value.TranslateY = 0;
            if (kv.Value.ScaleTx != null)
            {
                kv.Value.ScaleTx.ScaleX = 1.0;
                kv.Value.ScaleTx.ScaleY = 1.0;
            }
            if (kv.Value.TranslateTx != null)
            {
                kv.Value.TranslateTx.X = 0;
                kv.Value.TranslateTx.Y = 0;
            }
            Panel.SetZIndex(kv.Key, 0);
        }
        _states.Clear();
    }

    /// <summary>
    /// Simulates hovering a specific card index (used for automated visual verification).
    /// </summary>
    public void SimulateHoverForTest(int visibleIndex)
    {
        if (visibleIndex < 0 || visibleIndex >= _listBox.Items.Count) return;
        if (_listBox.ItemContainerGenerator.ContainerFromIndex(visibleIndex) is not ListBoxItem container) return;

        Point center = container.TranslatePoint(new Point(container.ActualWidth / 2.0, container.ActualHeight / 2.0), _listBox);
        _isPointerInside = true;
        _mouseXInListBox = center.X;
        ApplyTransformsStep(dt: 1.0, snapImmediate: true);
        if (container.DataContext is FrameCardItem card)
            SetHoveredItem(card);
    }

    private void StartAnimLoop()
    {
        if (_animLoopActive) return;
        _animLoopActive = true;
        _lastTimestampSec = _clock.Elapsed.TotalSeconds;
        CompositionTarget.Rendering += OnRenderTick;
    }

    private void StopAnimLoop()
    {
        if (!_animLoopActive) return;
        _animLoopActive = false;
        CompositionTarget.Rendering -= OnRenderTick;
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastTimestampSec, 0.001, 0.05);
        _lastTimestampSec = now;

        bool anyMoving = ApplyTransformsStep(dt, snapImmediate: false);

        if (_isPointerInside)
            UpdateHoveredItemFromCursor();

        if (!anyMoving && !_isPointerInside)
            StopAnimLoop();
    }

    private bool ApplyTransformsStep(double dt, bool snapImmediate)
    {
        double alpha = snapImmediate ? 1.0 : (1.0 - Math.Exp(-dt * SmoothingSpeed));
        bool anyMoving = false;
        var activeContainers = new HashSet<ListBoxItem>();

        int count = _listBox.Items.Count;
        for (int i = 0; i < count; i++)
        {
            if (_listBox.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem container)
                continue;
            if (!container.IsVisible || container.ActualWidth <= 1)
                continue;

            activeContainers.Add(container);
            var state = GetOrInitState(container);

            // Measure card's resting center X (canceling current TranslateX so wave stays rock-steady!)
            Point originInList = container.TranslatePoint(new Point(container.ActualWidth / 2.0, 0), _listBox);
            double restingCenterX = originInList.X - state.TranslateX;

            double targetScale = 1.0;
            double targetLiftY = 0.0;
            double targetSpreadX = 0.0;

            if (_isPointerInside)
            {
                double dx = restingCenterX - _mouseXInListBox;
                double absDx = Math.Abs(dx);

                if (absDx < InfluenceRadiusPx)
                {
                    // Smooth raised-cosine dock magnification bell curve
                    double norm = absDx / InfluenceRadiusPx;
                    double bell = 0.5 * (1.0 + Math.Cos(Math.PI * norm));
                    double shaped = Math.Pow(bell, 1.35);

                    targetScale = 1.0 + (MaxScale - 1.0) * shaped;
                    targetLiftY = -MaxLiftY * shaped;

                    // Gently part neighboring cards outward so the magnified card breathes without heavy overlap
                    double spreadWave = Math.Sin(Math.PI * norm) * bell;
                    targetSpreadX = Math.Sign(dx) * MaxSpreadX * spreadWave;
                }
            }

            state.Scale += (targetScale - state.Scale) * alpha;
            state.TranslateY += (targetLiftY - state.TranslateY) * alpha;
            state.TranslateX += (targetSpreadX - state.TranslateX) * alpha;

            if (Math.Abs(targetScale - state.Scale) < 0.0015) state.Scale = targetScale;
            if (Math.Abs(targetLiftY - state.TranslateY) < 0.08) state.TranslateY = targetLiftY;
            if (Math.Abs(targetSpreadX - state.TranslateX) < 0.08) state.TranslateX = targetSpreadX;

            if (Math.Abs(targetScale - state.Scale) > 0.001 ||
                Math.Abs(targetLiftY - state.TranslateY) > 0.05 ||
                Math.Abs(targetSpreadX - state.TranslateX) > 0.05)
            {
                anyMoving = true;
            }

            state.ScaleTx!.ScaleX = state.Scale;
            state.ScaleTx!.ScaleY = state.Scale;
            state.TranslateTx!.X = state.TranslateX;
            state.TranslateTx!.Y = state.TranslateY;

            // Highest-scaled card always floats cleanly above its neighbors
            int z = (int)Math.Round((state.Scale - 1.0) * 100.0);
            Panel.SetZIndex(container, z);
        }

        // Prune recycled containers no longer realized
        if (_states.Count > activeContainers.Count + 8)
        {
            var stale = _states.Keys.Where(k => !activeContainers.Contains(k)).ToList();
            foreach (var s in stale) _states.Remove(s);
        }

        return anyMoving;
    }

    private void UpdateHoveredItemFromCursor()
    {
        FrameCardItem? closest = null;
        double bestDist = double.MaxValue;

        int count = _listBox.Items.Count;
        for (int i = 0; i < count; i++)
        {
            if (_listBox.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem container)
                continue;
            if (!container.IsVisible || container.ActualWidth <= 1)
                continue;

            var state = GetOrInitState(container);
            Point originInList = container.TranslatePoint(new Point(container.ActualWidth / 2.0, 0), _listBox);
            double restingCenterX = originInList.X - state.TranslateX;
            double dist = Math.Abs(restingCenterX - _mouseXInListBox);

            // Must be roughly within the card's horizontal footprint
            if (dist <= container.ActualWidth * 0.62 && dist < bestDist)
            {
                bestDist = dist;
                closest = container.DataContext as FrameCardItem;
            }
        }

        SetHoveredItem(closest);
    }

    private void SetHoveredItem(FrameCardItem? item)
    {
        if (ReferenceEquals(_lastHoveredItem, item)) return;
        _lastHoveredItem = item;
        HoveredItemChanged?.Invoke(item);
    }

    private ItemAnimState GetOrInitState(ListBoxItem container)
    {
        if (_states.TryGetValue(container, out var existing))
            return existing;

        var scaleTx = new ScaleTransform(1.0, 1.0);
        var translateTx = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();
        group.Children.Add(scaleTx);
        group.Children.Add(translateTx);

        container.RenderTransformOrigin = new Point(0.5, 1.0);
        container.RenderTransform = group;

        var state = new ItemAnimState
        {
            ScaleTx = scaleTx,
            TranslateTx = translateTx
        };
        _states[container] = state;
        return state;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found != null) return found;
        }
        return null;
    }

    public void Dispose()
    {
        StopAnimLoop();
        _listBox.MouseMove -= OnMouseMove;
        _listBox.MouseLeave -= OnMouseLeave;
        _listBox.PreviewMouseWheel -= OnPreviewMouseWheel;
        _states.Clear();
    }
}
