// SPDX-License-Identifier: GPL-3.0-or-later
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UiGifExtractor.UI;

public sealed class FrameCardItem : INotifyPropertyChanged
{
    private bool _isKept;
    private bool _isManualOverride;
    private bool _isRevisited;
    private double _scoreFromAnchor;
    private string _reason = "";

    public int Index { get; init; }
    public int TimestampMs { get; init; }
    public required BitmapSource Thumbnail { get; init; }

    public string FrameLabel => $"#{Index + 1:D3}";

    public string TimeLabel
    {
        get
        {
            var ts = TimeSpan.FromMilliseconds(TimestampMs);
            return $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100:D1}";
        }
    }

    public double ScoreFromAnchor
    {
        get => _scoreFromAnchor;
        set
        {
            if (Math.Abs(_scoreFromAnchor - value) > 0.01)
            {
                _scoreFromAnchor = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ScoreLabel));
            }
        }
    }

    public string ScoreLabel => Index == 0 ? "BASE" : $"{ScoreFromAnchor:F1}%";

    public bool IsKept
    {
        get => _isKept;
        set
        {
            if (_isKept != value)
            {
                _isKept = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BadgeText));
                OnPropertyChanged(nameof(BadgeBrush));
                OnPropertyChanged(nameof(CardBorderBrush));
                OnPropertyChanged(nameof(CardOpacity));
            }
        }
    }

    public bool IsManualOverride
    {
        get => _isManualOverride;
        set
        {
            if (_isManualOverride != value)
            {
                _isManualOverride = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BadgeText));
            }
        }
    }

    public bool IsRevisited
    {
        get => _isRevisited;
        set
        {
            if (_isRevisited != value)
            {
                _isRevisited = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BadgeText));
                OnPropertyChanged(nameof(BadgeBrush));
            }
        }
    }

    public string Reason
    {
        get => _reason;
        set
        {
            if (_reason != value)
            {
                _reason = value;
                OnPropertyChanged();
            }
        }
    }

    public string BadgeText => IsKept
        ? (IsManualOverride ? "MANUAL" : "KEEP")
        : (IsRevisited ? "DUP" : "SKIP");

    private static readonly Brush KeepBrush = Freeze(new SolidColorBrush(Color.FromRgb(124, 217, 68)));
    private static readonly Brush DupBrush = Freeze(new SolidColorBrush(Color.FromRgb(240, 164, 59)));
    private static readonly Brush SkipBrush = Freeze(new SolidColorBrush(Color.FromRgb(84, 94, 110)));
    private static readonly Brush KeepBorder = Freeze(new SolidColorBrush(Color.FromRgb(92, 166, 56)));
    private static readonly Brush NormalBorder = Freeze(new SolidColorBrush(Color.FromRgb(43, 50, 61)));

    public Brush BadgeBrush => IsKept ? KeepBrush : (IsRevisited ? DupBrush : SkipBrush);
    public Brush CardBorderBrush => IsKept ? KeepBorder : NormalBorder;
    public double CardOpacity => IsKept ? 1.0 : 0.62;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
}
