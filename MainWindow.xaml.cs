// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using UiGifExtractor.Core;
using UiGifExtractor.UI;

namespace UiGifExtractor;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly List<string> _queuedMediaPaths = new();
    private readonly ObservableCollection<FrameCardItem> _visibleCards = new();
    private readonly List<FrameCardItem> _allCards = new();
    private readonly Dictionary<int, bool> _manualOverrides = new();
    private readonly DispatcherTimer _toastTimer;
    private readonly DockMagnifierController _dockMagnifier;

    private IMediaDocument? _doc;
    private DetectionResult? _detection;
    private ExtractionOptions _options;
    private CancellationTokenSource? _loadCts;

    private int _selectedFrameIndex = -1;
    private int? _hoveredFrameIndex;
    private int _prevNeighborIndex = -1;
    private int _nextNeighborIndex = -1;
    private int _previewRenderGeneration;

    private bool _suppressControlEvents;
    private bool _suppressSelectionEvent;
    private string? _lastExportDir;

    private int ActiveDisplayIndex => _hoveredFrameIndex ?? _selectedFrameIndex;

    public MainWindow(string[]? startupPaths = null)
    {
        _suppressControlEvents = true;
        _settings = AppSettings.Load();
        _options = ExtractionOptions.FromPreset(_settings.Preset);

        InitializeComponent();
        NativeDarkTitleBar.Apply(this);

        FilmstripList.ItemsSource = _visibleCards;

        _dockMagnifier = new DockMagnifierController(FilmstripList);
        _dockMagnifier.HoveredItemChanged += OnDockHoveredItemChanged;

        DeltaTimeline.FrameScrubbed += idx => SelectFrame(idx, scrollStrip: true);
        DeltaTimeline.ThresholdChanged += val =>
        {
            _suppressControlEvents = true;
            ThresholdSlider.Value = val;
            ThresholdValueText.Text = $"{val:F1}%";
            PresetMajorRadio.IsChecked = false;
            PresetBalancedRadio.IsChecked = false;
            PresetDetailedRadio.IsChecked = false;
            _suppressControlEvents = false;

            _options.Threshold = val;
            _settings.RememberPreset(ExtractionPreset.Custom);
            RunDetection();
        };

        MaskOverlay.RegionsChanged += regions =>
        {
            _options.IgnoreRegions = new List<NormalizedRect>(regions);
            UpdateMaskControls();
            RunDetection();
            if (DiffOverlayToggle.IsChecked == true)
                RenderActivePreview(animatePop: false);
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _toastTimer.Tick += (_, _) =>
        {
            ToastBanner.Visibility = Visibility.Collapsed;
            _toastTimer.Stop();
        };

        ApplySettingsToUi();

        if (startupPaths is { Length: > 0 })
        {
            Loaded += async (_, _) => await LoadIncomingPathsAsync(startupPaths);
        }
    }

    internal async Task LoadPathsForSmokeTestAsync(string mediaPath, int? hoverDockVisibleIndex = null, IEnumerable<NormalizedRect>? testMasks = null)
    {
        await LoadIncomingPathsAsync(new[] { mediaPath });
        if (testMasks != null)
        {
            var list = testMasks.ToList();
            MaskOverlay.SetRegions(list);
            MaskOverlay.ShowMasks = true;
            _options.IgnoreRegions = list;
            UpdateMaskControls();
            RunDetection();
        }
        if (hoverDockVisibleIndex.HasValue)
        {
            UpdateLayout();
            _dockMagnifier.SimulateHoverForTest(hoverDockVisibleIndex.Value);
        }
        // Display a neutral generic path in public smoke-render captures
        _suppressControlEvents = true;
        DestFolderBox.Text = @"C:\Users\dev\.gemini\ui-refs";
        _suppressControlEvents = false;
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _dockMagnifier.Dispose();
        _loadCts?.Cancel();
        _doc?.Dispose();
        _doc = null;
    }

    private void ApplySettingsToUi()
    {
        _suppressControlEvents = true;

        PresetMajorRadio.IsChecked = _settings.Preset == ExtractionPreset.Major;
        PresetBalancedRadio.IsChecked = _settings.Preset == ExtractionPreset.Balanced || _settings.Preset == ExtractionPreset.Custom;
        PresetDetailedRadio.IsChecked = _settings.Preset == ExtractionPreset.Detailed;

        ThresholdSlider.Value = _options.Threshold;
        ThresholdValueText.Text = $"{_options.Threshold:F1}%";
        MinGapSlider.Value = _options.MinGapMs;
        MinGapValueText.Text = $"{_options.MinGapMs} ms";
        SettleCheck.IsChecked = _options.WaitForSettle;
        DedupCheck.IsChecked = _options.DeduplicateRevisited;
        CursorFilterCheck.IsChecked = _options.IgnoreCursorJitter;

        double fps = _settings.VideoSampleFps;
        Fps2Radio.IsChecked = Math.Abs(fps - 2.0) < 0.5;
        Fps4Radio.IsChecked = Math.Abs(fps - 4.0) < 0.5 || (fps != 2.0 && fps != 6.0 && fps != 10.0);
        Fps6Radio.IsChecked = Math.Abs(fps - 6.0) < 0.5;
        Fps10Radio.IsChecked = Math.Abs(fps - 10.0) < 0.5;

        MaskShowToggle.IsChecked = _settings.ShowIgnoreMasks;
        MaskOverlay.ShowMasks = _settings.ShowIgnoreMasks;

        DestUiRefsRadio.IsChecked = _settings.DestinationMode == DestinationMode.UiRefs;
        DestNextToGifRadio.IsChecked = _settings.DestinationMode == DestinationMode.NextToGif;
        DestCustomRadio.IsChecked = _settings.DestinationMode == DestinationMode.Custom;

        FormatPngRadio.IsChecked = _settings.OutputFormat == OutputImageFormat.Png;
        FormatJpgRadio.IsChecked = _settings.OutputFormat == OutputImageFormat.Jpg;
        SubfolderCheck.IsChecked = _settings.CreateSubfolder;
        TimestampNameCheck.IsChecked = _settings.IncludeTimestamp;
        ManifestCheck.IsChecked = _settings.WriteSummaryJson;

        UpdateDestinationBoxText();
        UpdateMaskControls();
        _suppressControlEvents = false;
    }

    private void UpdateDestinationBoxText()
    {
        string resolved = ResolveDestinationFolder();
        DestFolderBox.Text = resolved;
        DestFolderBox.IsReadOnly = _settings.DestinationMode != DestinationMode.Custom;
    }

    private string ResolveDestinationFolder()
    {
        return _settings.DestinationMode switch
        {
            DestinationMode.UiRefs => AppSettings.DefaultUiRefsFolder,
            DestinationMode.NextToGif when _doc != null => Path.Combine(
                Path.GetDirectoryName(_doc.FilePath) ?? AppSettings.DefaultUiRefsFolder,
                FrameExporter.SanitizePrefix(Path.GetFileNameWithoutExtension(_doc.FileName), "ui") + "_frames"),
            DestinationMode.NextToGif => "(Same folder as loaded file)",
            _ => string.IsNullOrWhiteSpace(_settings.CustomDestinationFolder)
                ? AppSettings.DefaultUiRefsFolder
                : _settings.CustomDestinationFolder
        };
    }

    private void UpdateMaskControls()
    {
        int count = MaskOverlay.Regions.Count;
        ClearMasksBtn.Content = $"Clear ({count})";
        ClearMasksBtn.IsEnabled = _doc != null && count > 0;
        MaskModeBanner.Visibility = MaskDrawToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== DOCK HOVER POP-UP & SIDE WINGS ====================

    private void OnDockHoveredItemChanged(FrameCardItem? hoveredCard)
    {
        if (_doc == null) return;

        int? nextHover = hoveredCard?.Index;
        if (_hoveredFrameIndex == nextHover) return;

        _hoveredFrameIndex = nextHover;
        int displayIdx = ActiveDisplayIndex;
        if (displayIdx < 0) return;

        bool isHoveringDifferent = _hoveredFrameIndex.HasValue && _hoveredFrameIndex.Value != _selectedFrameIndex;
        HoverPreviewPill.Visibility = isHoveringDifferent ? Visibility.Visible : Visibility.Collapsed;
        if (isHoveringDifferent)
            HoverPreviewText.Text = $"PREVIEW #{displayIdx + 1:D3}";

        MainStageFrame.BorderBrush = (Brush)FindResource(isHoveringDifferent ? "AccentBlueBrush" : "BorderSubtleBrush");

        DeltaTimeline.SetCurrentFrame(displayIdx);
        RenderActivePreview(animatePop: _hoveredFrameIndex.HasValue);
        UpdateNeighborWings(displayIdx);
        UpdateViewportHud(displayIdx);
    }

    private void UpdateNeighborWings(int centerIndex)
    {
        if (_doc == null || _doc.FrameCount == 0 || centerIndex < 0)
        {
            _prevNeighborIndex = -1;
            _nextNeighborIndex = -1;
            return;
        }

        // Follow the active filmstrip ordering ("Kept Only" shows Prev/Next kept UI states; "All Frames" shows Prev/Next frame)
        int prevIdx = -1;
        int nextIdx = -1;

        if (FilterKeptRadio.IsChecked == true && _visibleCards.Count > 0)
        {
            int pos = -1;
            for (int i = 0; i < _visibleCards.Count; i++)
            {
                if (_visibleCards[i].Index == centerIndex) { pos = i; break; }
            }

            if (pos >= 0)
            {
                if (pos > 0) prevIdx = _visibleCards[pos - 1].Index;
                if (pos < _visibleCards.Count - 1) nextIdx = _visibleCards[pos + 1].Index;
            }
            else
            {
                // Center frame is not in Kept list (e.g. scrubbed via timeline): find nearest kept before & after
                foreach (var c in _visibleCards)
                {
                    if (c.Index < centerIndex) prevIdx = c.Index;
                    else if (c.Index > centerIndex && nextIdx < 0) { nextIdx = c.Index; break; }
                }
            }
        }
        else
        {
            if (centerIndex > 0) prevIdx = centerIndex - 1;
            if (centerIndex < _doc.FrameCount - 1) nextIdx = centerIndex + 1;
        }

        _prevNeighborIndex = prevIdx;
        _nextNeighborIndex = nextIdx;

        ApplyWingCard(prevIdx, PrevWingBorder, PrevPreviewImage, PrevEmptyLabel, PrevWingIndexText, PrevWingTimeText, PrevWingScoreText);
        ApplyWingCard(nextIdx, NextWingBorder, NextPreviewImage, NextEmptyLabel, NextWingIndexText, NextWingTimeText, NextWingScoreText);
    }

    private void ApplyWingCard(
        int frameIdx,
        Border wingBorder,
        Image imgControl,
        TextBlock emptyLabel,
        TextBlock idxText,
        TextBlock timeText,
        TextBlock scoreText)
    {
        if (frameIdx >= 0 && frameIdx < _allCards.Count)
        {
            var card = _allCards[frameIdx];
            imgControl.Source = card.Thumbnail;
            emptyLabel.Visibility = Visibility.Collapsed;
            idxText.Text = card.FrameLabel;
            timeText.Text = card.TimeLabel;
            scoreText.Text = card.ScoreLabel;
            wingBorder.Opacity = 0.84;
            wingBorder.Cursor = Cursors.Hand;
        }
        else
        {
            imgControl.Source = null;
            emptyLabel.Visibility = Visibility.Visible;
            idxText.Text = "—";
            timeText.Text = "";
            scoreText.Text = "";
            wingBorder.Opacity = 0.35;
            wingBorder.Cursor = Cursors.Arrow;
        }
    }

    private void PrevWingBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_prevNeighborIndex >= 0)
            SelectFrame(_prevNeighborIndex, scrollStrip: true);
    }

    private void NextWingBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_nextNeighborIndex >= 0)
            SelectFrame(_nextNeighborIndex, scrollStrip: true);
    }

    private void SideWing_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Border b)
        {
            bool hasTarget = (b == PrevWingBorder && _prevNeighborIndex >= 0) ||
                             (b == NextWingBorder && _nextNeighborIndex >= 0);
            if (hasTarget)
            {
                b.Opacity = 1.0;
                b.BorderBrush = (Brush)FindResource("AccentBlueBrush");
            }
        }
    }

    private void SideWing_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border b)
        {
            bool hasTarget = (b == PrevWingBorder && _prevNeighborIndex >= 0) ||
                             (b == NextWingBorder && _nextNeighborIndex >= 0);
            b.Opacity = hasTarget ? 0.84 : 0.35;
            b.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
        }
    }

    private void TriggerPreviewPopAnimation()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var anim = new DoubleAnimation(0.978, 1.0, TimeSpan.FromMilliseconds(110)) { EasingFunction = ease };
        MainStageScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        MainStageScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    // ==================== SOURCE LOADING & DRAG/DROP ====================

    private async void OpenGifBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select UI Walkthrough GIF or Screen Recording",
            Filter = "Supported Media (*.gif;*.mp4;*.webm;*.mov;*.wmv;*.m4v;*.avi)|*.gif;*.mp4;*.webm;*.mov;*.wmv;*.m4v;*.avi|GIF Animations (*.gif)|*.gif|Screen Recordings (*.mp4;*.webm;*.mov;*.wmv;*.m4v;*.avi)|*.mp4;*.webm;*.mov;*.wmv;*.m4v;*.avi|All Files (*.*)|*.*",
            Multiselect = true,
            InitialDirectory = Directory.Exists(_settings.LastSourceFolder)
                ? _settings.LastSourceFolder
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            _settings.LastSourceFolder = Path.GetDirectoryName(dlg.FileNames[0]) ?? _settings.LastSourceFolder;
            _settings.Save();
            await LoadIncomingPathsAsync(dlg.FileNames);
        }
    }

    private async void ScanFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select Source Folder Containing GIF or Video Walkthroughs",
            InitialDirectory = Directory.Exists(_settings.LastSourceFolder)
                ? _settings.LastSourceFolder
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.LastSourceFolder = dlg.FolderName;
            _settings.Save();
            await LoadIncomingPathsAsync(new[] { dlg.FolderName });
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
        {
            await LoadIncomingPathsAsync(dropped);
        }
    }

    private async Task LoadIncomingPathsAsync(IEnumerable<string> paths)
    {
        var found = new List<string>();
        foreach (string p in paths)
        {
            if (File.Exists(p) && MediaLoader.IsSupportedFile(p))
            {
                found.Add(p);
            }
            else if (Directory.Exists(p))
            {
                var top = Directory.GetFiles(p, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(MediaLoader.IsSupportedFile)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (top.Count > 0)
                    found.AddRange(top);
                else
                    found.AddRange(Directory.GetFiles(p, "*.*", SearchOption.AllDirectories)
                        .Where(MediaLoader.IsSupportedFile)
                        .Take(100)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
            }
        }

        found = found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (found.Count == 0)
        {
            ShowToast("No supported GIF or video files found in selection.", isError: true);
            return;
        }

        _queuedMediaPaths.Clear();
        _queuedMediaPaths.AddRange(found);

        _suppressControlEvents = true;
        GifQueueCombo.Items.Clear();
        foreach (string f in _queuedMediaPaths)
            GifQueueCombo.Items.Add(Path.GetFileName(f));
        GifQueueCombo.SelectedIndex = 0;
        GifQueueCombo.Visibility = _queuedMediaPaths.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        BatchExportBtn.Visibility = _queuedMediaPaths.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        BatchExportBtn.Content = $"Export All ({_queuedMediaPaths.Count} Files)";
        _suppressControlEvents = false;

        await LoadMediaFileAsync(_queuedMediaPaths[0]);
    }

    private async void GifQueueCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressControlEvents) return;
        int idx = GifQueueCombo.SelectedIndex;
        if (idx >= 0 && idx < _queuedMediaPaths.Count)
        {
            await LoadMediaFileAsync(_queuedMediaPaths[idx]);
        }
    }

    private async Task LoadMediaFileAsync(string mediaPath)
    {
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        SetBusy(true, $"Loading {Path.GetFileName(mediaPath)}...", 0);

        try
        {
            var progress = new Progress<(int current, int total, string status)>(p =>
            {
                double pct = p.total > 0 ? (p.current * 100.0 / p.total) : 0;
                SetBusy(true, p.status, pct);
            });

            var doc = await MediaLoader.LoadAsync(mediaPath, _settings.VideoSampleFps, progress, ct);
            ct.ThrowIfCancellationRequested();

            _doc?.Dispose();
            _doc = doc;
            _manualOverrides.Clear();
            _selectedFrameIndex = -1;
            _hoveredFrameIndex = null;
            _dockMagnifier.ResetVisuals();

            _allCards.Clear();
            foreach (var f in doc.Frames)
            {
                _allCards.Add(new FrameCardItem
                {
                    Index = f.Index,
                    TimestampMs = f.TimestampMs,
                    Thumbnail = f.Thumbnail
                });
            }

            EmptyStatePanel.Visibility = Visibility.Collapsed;
            TripleStageGrid.Visibility = Visibility.Visible;
            TelemetryPanel.Visibility = Visibility.Visible;
            KindReadout.Text = doc.MediaKind == "VIDEO" ? $"VIDEO {_settings.VideoSampleFps:0.#}FPS" : "GIF";
            ResReadout.Text = $"{doc.LogicalWidth}×{doc.LogicalHeight}";
            FramesReadout.Text = doc.FrameCount.ToString();
            var dur = TimeSpan.FromMilliseconds(doc.TotalDurationMs);
            DurReadout.Text = $"{(int)dur.TotalMinutes:D2}:{dur.Seconds:D2}.{dur.Milliseconds / 100:D1}";

            MaskOverlay.SetImageDimensions(doc.LogicalWidth, doc.LogicalHeight);
            _options.IgnoreRegions = new List<NormalizedRect>(MaskOverlay.Regions);

            _suppressControlEvents = true;
            PrefixBox.Text = FrameExporter.SanitizePrefix(Path.GetFileNameWithoutExtension(doc.FileName), "ui");
            UpdateDestinationBoxText();
            _suppressControlEvents = false;

            PrevFrameBtn.IsEnabled = true;
            NextFrameBtn.IsEnabled = true;
            MaskDrawToggle.IsEnabled = true;
            MaskShowToggle.IsEnabled = true;
            DiffOverlayToggle.IsEnabled = true;
            KeepFrameToggle.IsEnabled = true;
            ResetAutoBtn.IsEnabled = true;
            SelectAllBtn.IsEnabled = true;
            ClearAllBtn.IsEnabled = true;
            UpdateMaskControls();

            SetBusy(false, "READY");
            RunDetection();

            int initialFrame = _detection?.SelectedIndices.FirstOrDefault() ?? 0;
            SelectFrame(initialFrame, scrollStrip: true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer drop/selection
        }
        catch (Exception ex)
        {
            SetBusy(false, "ERROR", isError: true);
            MessageBox.Show(this, $"Could not load file:\n{ex.Message}", "Load Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ==================== DETECTION & REAL-TIME CURATION ====================

    private void RunDetection()
    {
        if (_doc == null) return;

        _detection = ChangeDetector.Analyze(_doc.Frames, _options);
        var evals = _detection.Evaluations;

        for (int i = 0; i < _allCards.Count; i++)
        {
            var card = _allCards[i];
            var ev = evals[i];
            card.ScoreFromAnchor = ev.ScoreFromAnchor;
            card.IsRevisited = ev.IsRevisited;
            card.Reason = ev.Reason;

            if (_manualOverrides.TryGetValue(i, out bool manualKeep))
            {
                card.IsKept = manualKeep;
                card.IsManualOverride = true;
            }
            else
            {
                card.IsKept = ev.AutoSelected;
                card.IsManualOverride = false;
            }
        }

        int maskCount = _options.IgnoreRegions.Count;
        var parts = new List<string>();
        if (_detection.RevisitedSkippedCount > 0)
            parts.Add($"{_detection.RevisitedSkippedCount} dup");
        if (maskCount > 0)
            parts.Add($"{maskCount} mask{(maskCount == 1 ? "" : "s")}");
        DupSkippedText.Text = string.Join(" · ", parts);

        RefreshSelectionViews();
    }

    private HashSet<int> GetEffectiveKeptSet()
    {
        var set = new HashSet<int>();
        foreach (var c in _allCards)
        {
            if (c.IsKept) set.Add(c.Index);
        }
        return set;
    }

    private void RefreshSelectionViews()
    {
        if (_doc == null || _detection == null) return;

        var keptSet = GetEffectiveKeptSet();
        int keptCount = keptSet.Count;

        KeptReadout.Text = keptCount.ToString();
        ExportBtn.Content = $"Export {keptCount} Frame{(keptCount == 1 ? "" : "s")}";
        ExportBtn.IsEnabled = keptCount > 0;

        FilterKeptRadio.Content = $"Kept Only ({keptCount})";
        FilterAllRadio.Content = $"All Frames ({_doc.FrameCount})";

        int displayIdx = ActiveDisplayIndex;
        DeltaTimeline.UpdateData(_detection.Evaluations, keptSet, _options.Threshold, displayIdx, _doc.TotalDurationMs);

        RebuildVisibleCards();
        UpdateNeighborWings(displayIdx);
        UpdateViewportHud(displayIdx);
    }

    private void RebuildVisibleCards()
    {
        bool keptOnly = FilterKeptRadio.IsChecked == true;
        _suppressSelectionEvent = true;
        _visibleCards.Clear();
        foreach (var card in _allCards)
        {
            if (!keptOnly || card.IsKept)
                _visibleCards.Add(card);
        }

        var match = _visibleCards.FirstOrDefault(c => c.Index == _selectedFrameIndex);
        FilmstripList.SelectedItem = match;
        _suppressSelectionEvent = false;
    }

    private void SelectFrame(int frameIndex, bool scrollStrip)
    {
        if (_doc == null || _doc.FrameCount == 0) return;

        frameIndex = Math.Clamp(frameIndex, 0, _doc.FrameCount - 1);
        _selectedFrameIndex = frameIndex;
        _hoveredFrameIndex = null;
        HoverPreviewPill.Visibility = Visibility.Collapsed;
        MainStageFrame.BorderBrush = (Brush)FindResource("BorderSubtleBrush");

        DeltaTimeline.SetCurrentFrame(frameIndex);
        RenderActivePreview(animatePop: false);
        UpdateNeighborWings(frameIndex);
        UpdateViewportHud(frameIndex);

        _suppressSelectionEvent = true;
        var card = _visibleCards.FirstOrDefault(c => c.Index == frameIndex);
        FilmstripList.SelectedItem = card;
        if (scrollStrip && card != null)
            FilmstripList.ScrollIntoView(card);
        _suppressSelectionEvent = false;
    }

    private void RenderActivePreview(bool animatePop)
    {
        int frameIndex = ActiveDisplayIndex;
        if (_doc == null || frameIndex < 0 || frameIndex >= _doc.FrameCount) return;

        int gen = ++_previewRenderGeneration;
        var doc = _doc;
        bool wantDiff = DiffOverlayToggle.IsChecked == true && _detection != null;

        if (animatePop)
            TriggerPreviewPopAnimation();

        // Instant non-blocking preview during rapid dock hover: show cached thumbnail immediately if diff/decode takes time
        if (_hoveredFrameIndex.HasValue && !wantDiff)
        {
            PreviewImage.Source = doc.Frames[frameIndex].Thumbnail;
            Task.Run(() =>
            {
                try
                {
                    var full = doc.GetFullFrameImage(frameIndex);
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_previewRenderGeneration == gen && ReferenceEquals(_doc, doc))
                            PreviewImage.Source = full;
                    }, DispatcherPriority.Render);
                }
                catch
                {
                    // Thumbnail already displayed
                }
            });
            return;
        }

        try
        {
            if (wantDiff && _detection != null)
            {
                int anchorIdx = _detection.Evaluations[frameIndex].AnchorIndex;
                if (anchorIdx < 0 && frameIndex > 0)
                    anchorIdx = frameIndex - 1;

                if (anchorIdx >= 0 && anchorIdx != frameIndex)
                {
                    byte[] curBgra = doc.GetFullFrameBgra(frameIndex);
                    byte[] ancBgra = doc.GetFullFrameBgra(anchorIdx);
                    PreviewImage.Source = ChangeDetector.BuildDiffHeatmapOverlay(
                        curBgra,
                        ancBgra,
                        doc.LogicalWidth,
                        doc.LogicalHeight,
                        _options.PixelNoiseFloor,
                        _options.IgnoreRegions);
                    return;
                }
            }

            PreviewImage.Source = doc.GetFullFrameImage(frameIndex);
        }
        catch
        {
            PreviewImage.Source = doc.Frames[frameIndex].Thumbnail;
        }
    }

    private void UpdateViewportHud(int frameIndex)
    {
        if (_doc == null || _detection == null || frameIndex < 0 || frameIndex >= _doc.FrameCount) return;

        var ev = _detection.Evaluations[frameIndex];
        var card = _allCards[frameIndex];
        var ts = TimeSpan.FromMilliseconds(ev.TimestampMs);

        HudFrameText.Text = $"#{frameIndex + 1:D3} / {_doc.FrameCount}";
        HudTimeText.Text = $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100:D1}";
        HudScoreText.Text = frameIndex == 0
            ? "OPENING ANCHOR"
            : $"Δ {ev.ScoreFromAnchor:F1}%  (motion {ev.MotionFromPrev:F1}%)";

        HudStatusBadge.Visibility = Visibility.Visible;
        HudStatusBadge.Background = card.BadgeBrush;
        HudStatusText.Text = card.IsKept
            ? (card.IsManualOverride ? "MANUAL KEEP" : ev.Reason.ToUpperInvariant())
            : (card.IsManualOverride ? "MANUAL SKIP" : ev.Reason.ToUpperInvariant());
        HudStatusText.Foreground = (Brush)FindResource("AccentPillTextBrush");

        _suppressControlEvents = true;
        KeepFrameToggle.IsChecked = card.IsKept;
        KeepFrameToggle.Content = card.IsKept ? "Kept (Space)" : "Skip (Space)";
        _suppressControlEvents = false;
    }

    // ==================== MASK & CONTROL EVENTS ====================

    private void MaskDrawToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressControlEvents) return;
        bool draw = MaskDrawToggle.IsChecked == true;
        MaskOverlay.IsDrawMode = draw;
        if (draw && MaskShowToggle.IsChecked != true)
        {
            _suppressControlEvents = true;
            MaskShowToggle.IsChecked = true;
            MaskOverlay.ShowMasks = true;
            _settings.ShowIgnoreMasks = true;
            _settings.Save();
            _suppressControlEvents = false;
        }
        UpdateMaskControls();
    }

    private void MaskShowToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressControlEvents) return;
        bool show = MaskShowToggle.IsChecked == true;
        MaskOverlay.ShowMasks = show;
        _settings.ShowIgnoreMasks = show;
        _settings.Save();
    }

    private void ClearMasksBtn_Click(object sender, RoutedEventArgs e)
    {
        MaskOverlay.ClearRegions();
        UpdateMaskControls();
    }

    private void PresetRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressControlEvents) return;

        ExtractionPreset preset = PresetMajorRadio.IsChecked == true
            ? ExtractionPreset.Major
            : PresetDetailedRadio.IsChecked == true
                ? ExtractionPreset.Detailed
                : ExtractionPreset.Balanced;

        _settings.RememberPreset(preset);
        _settings.Save();

        var existingMasks = new List<NormalizedRect>(_options.IgnoreRegions);
        _options = ExtractionOptions.FromPreset(preset);
        _options.IgnoreRegions = existingMasks;

        _suppressControlEvents = true;
        ThresholdSlider.Value = _options.Threshold;
        ThresholdValueText.Text = $"{_options.Threshold:F1}%";
        MinGapSlider.Value = _options.MinGapMs;
        MinGapValueText.Text = $"{_options.MinGapMs} ms";
        SettleCheck.IsChecked = _options.WaitForSettle;
        DedupCheck.IsChecked = _options.DeduplicateRevisited;
        CursorFilterCheck.IsChecked = _options.IgnoreCursorJitter;
        _suppressControlEvents = false;

        RunDetection();
    }

    private void ThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressControlEvents || ThresholdValueText == null) return;
        _options.Threshold = Math.Round(e.NewValue, 1);
        ThresholdValueText.Text = $"{_options.Threshold:F1}%";
        RunDetection();
    }

    private void MinGapSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressControlEvents || MinGapValueText == null) return;
        _options.MinGapMs = (int)Math.Round(e.NewValue);
        MinGapValueText.Text = $"{_options.MinGapMs} ms";
        RunDetection();
    }

    private void DetectionOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressControlEvents) return;
        _options.WaitForSettle = SettleCheck.IsChecked == true;
        _options.DeduplicateRevisited = DedupCheck.IsChecked == true;
        _options.IgnoreCursorJitter = CursorFilterCheck.IsChecked == true;
        RunDetection();
    }

    private async void VideoFpsRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressControlEvents) return;
        if (sender is RadioButton { Tag: string tagStr } && double.TryParse(tagStr, out double fps))
        {
            _settings.VideoSampleFps = fps;
            _settings.Save();

            if (_doc != null && _doc.MediaKind == "VIDEO")
            {
                string currentPath = _doc.FilePath;
                await LoadMediaFileAsync(currentPath);
            }
        }
    }

    private void DestModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressControlEvents || DestFolderBox == null) return;

        if (DestUiRefsRadio.IsChecked == true)
        {
            _settings.DestinationMode = DestinationMode.UiRefs;
            _suppressControlEvents = true;
            SubfolderCheck.IsChecked = false;
            _settings.CreateSubfolder = false;
            _suppressControlEvents = false;
        }
        else if (DestNextToGifRadio.IsChecked == true)
        {
            _settings.DestinationMode = DestinationMode.NextToGif;
        }
        else
        {
            _settings.DestinationMode = DestinationMode.Custom;
        }

        UpdateDestinationBoxText();
        _settings.Save();
    }

    private void DestFolderBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressControlEvents) return;
        if (_settings.DestinationMode == DestinationMode.Custom && !string.IsNullOrWhiteSpace(DestFolderBox.Text))
        {
            _settings.CustomDestinationFolder = DestFolderBox.Text.Trim();
            _settings.Save();
        }
    }

    private void BrowseDestBtn_Click(object sender, RoutedEventArgs e)
    {
        string startDir = ResolveDestinationFolder();
        if (!Directory.Exists(startDir))
            startDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var dlg = new OpenFolderDialog
        {
            Title = "Select Destination Folder for Extracted UI Screenshots",
            InitialDirectory = startDir
        };

        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.DestinationMode = DestinationMode.Custom;
            _settings.CustomDestinationFolder = dlg.FolderName;
            _settings.RememberDestination(dlg.FolderName);
            _settings.Save();

            _suppressControlEvents = true;
            DestCustomRadio.IsChecked = true;
            UpdateDestinationBoxText();
            _suppressControlEvents = false;
        }
    }

    private void ExportSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressControlEvents || FormatPngRadio == null) return;
        _settings.OutputFormat = FormatJpgRadio.IsChecked == true ? OutputImageFormat.Jpg : OutputImageFormat.Png;
        _settings.CreateSubfolder = SubfolderCheck.IsChecked == true;
        _settings.IncludeTimestamp = TimestampNameCheck.IsChecked == true;
        _settings.WriteSummaryJson = ManifestCheck.IsChecked == true;
        _settings.Save();
    }

    private void StripFilterRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_doc == null) return;
        _dockMagnifier.ResetVisuals();
        RebuildVisibleCards();
        UpdateNeighborWings(ActiveDisplayIndex);
    }

    private void FilmstripList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvent) return;
        if (FilmstripList.SelectedItem is FrameCardItem card)
        {
            SelectFrame(card.Index, scrollStrip: false);
        }
    }

    private void CardToggleKeep_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int frameIdx })
        {
            ToggleKeepForFrame(frameIdx);
            e.Handled = true;
        }
    }

    private void KeepFrameToggle_Click(object sender, RoutedEventArgs e)
    {
        int target = ActiveDisplayIndex;
        if (target >= 0)
            ToggleKeepForFrame(target);
    }

    private void ToggleKeepForFrame(int frameIdx)
    {
        if (frameIdx < 0 || frameIdx >= _allCards.Count) return;

        bool nextState = !_allCards[frameIdx].IsKept;
        _manualOverrides[frameIdx] = nextState;
        _allCards[frameIdx].IsKept = nextState;
        _allCards[frameIdx].IsManualOverride = true;

        RefreshSelectionViews();
    }

    private void ResetAutoBtn_Click(object sender, RoutedEventArgs e)
    {
        _manualOverrides.Clear();
        RunDetection();
    }

    private void SelectAllBtn_Click(object sender, RoutedEventArgs e)
    {
        for (int i = 0; i < _allCards.Count; i++)
        {
            _manualOverrides[i] = true;
            _allCards[i].IsKept = true;
            _allCards[i].IsManualOverride = true;
        }
        RefreshSelectionViews();
    }

    private void ClearAllBtn_Click(object sender, RoutedEventArgs e)
    {
        for (int i = 0; i < _allCards.Count; i++)
        {
            _manualOverrides[i] = false;
            _allCards[i].IsKept = false;
            _allCards[i].IsManualOverride = true;
        }
        RefreshSelectionViews();
    }

    private void PrevFrameBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_prevNeighborIndex >= 0) SelectFrame(_prevNeighborIndex, scrollStrip: true);
        else StepFrame(-1, keptOnly: false);
    }

    private void NextFrameBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_nextNeighborIndex >= 0) SelectFrame(_nextNeighborIndex, scrollStrip: true);
        else StepFrame(+1, keptOnly: false);
    }

    private void DiffOverlayToggle_Changed(object sender, RoutedEventArgs e) => RenderActivePreview(animatePop: false);

    private void StepFrame(int delta, bool keptOnly)
    {
        if (_doc == null || _doc.FrameCount == 0) return;

        int current = ActiveDisplayIndex;
        if (!keptOnly)
        {
            SelectFrame(current + delta, scrollStrip: true);
            return;
        }

        var kept = _allCards.Where(c => c.IsKept).Select(c => c.Index).OrderBy(i => i).ToList();
        if (kept.Count == 0) return;

        if (delta > 0)
        {
            int next = kept.FirstOrDefault(i => i > current, kept[0]);
            SelectFrame(next, scrollStrip: true);
        }
        else
        {
            int prev = kept.LastOrDefault(i => i < current, kept[^1]);
            SelectFrame(prev, scrollStrip: true);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;

        if (e.Key == Key.Escape && MaskDrawToggle.IsChecked == true)
        {
            MaskDrawToggle.IsChecked = false;
            e.Handled = true;
            return;
        }

        if (_doc == null) return;

        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        switch (e.Key)
        {
            case Key.Left:
                StepFrame(-1, keptOnly: shift);
                e.Handled = true;
                break;
            case Key.Right:
                StepFrame(+1, keptOnly: shift);
                e.Handled = true;
                break;
            case Key.Space:
                if (ActiveDisplayIndex >= 0)
                    ToggleKeepForFrame(ActiveDisplayIndex);
                e.Handled = true;
                break;
            case Key.D:
                DiffOverlayToggle.IsChecked = DiffOverlayToggle.IsChecked != true;
                e.Handled = true;
                break;
            case Key.M:
                MaskDrawToggle.IsChecked = MaskDrawToggle.IsChecked != true;
                e.Handled = true;
                break;
        }
    }

    // ==================== EXPORTING ====================

    private async void ExportBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _detection == null) return;

        var keptIndices = _allCards.Where(c => c.IsKept).Select(c => c.Index).ToList();
        if (keptIndices.Count == 0) return;

        string dest = ResolveDestinationFolder();
        if (string.IsNullOrWhiteSpace(dest) || dest.StartsWith("("))
        {
            ShowToast("Please choose a valid destination folder.", isError: true);
            return;
        }

        var exportOpts = new ExportOptions
        {
            DestinationFolder = dest,
            Prefix = PrefixBox.Text,
            CreateSubfolder = SubfolderCheck.IsChecked == true,
            IncludeTimestampInFilename = TimestampNameCheck.IsChecked == true,
            WriteSummaryJson = ManifestCheck.IsChecked == true,
            Format = FormatJpgRadio.IsChecked == true ? OutputImageFormat.Jpg : OutputImageFormat.Png
        };

        SetBusy(true, $"Exporting {keptIndices.Count} frames...", 0);
        ExportBtn.IsEnabled = false;

        try
        {
            var progress = new Progress<(int current, int total, string status)>(p =>
            {
                double pct = p.total > 0 ? p.current * 100.0 / p.total : 0;
                SetBusy(true, p.status, pct);
            });

            var report = await FrameExporter.ExportAsync(_doc, keptIndices, _detection.Evaluations, exportOpts, progress);
            _lastExportDir = report.OutputDirectory;

            SetBusy(false, "EXPORTED");
            ShowToast($"Saved {report.SavedFiles.Count} screenshots → {report.OutputDirectory}");
        }
        catch (Exception ex)
        {
            SetBusy(false, "ERROR", isError: true);
            MessageBox.Show(this, $"Export failed:\n{ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ExportBtn.IsEnabled = GetEffectiveKeptSet().Count > 0;
        }
    }

    private async void BatchExportBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_queuedMediaPaths.Count <= 1) return;

        string baseDest = _settings.DestinationMode == DestinationMode.UiRefs
            ? AppSettings.DefaultUiRefsFolder
            : _settings.CustomDestinationFolder;

        if (_settings.DestinationMode != DestinationMode.NextToGif && string.IsNullOrWhiteSpace(baseDest))
        {
            ShowToast("Choose a valid destination folder first.", isError: true);
            return;
        }

        SetBusy(true, $"Batch processing {_queuedMediaPaths.Count} files...", 0);
        BatchExportBtn.IsEnabled = false;
        ExportBtn.IsEnabled = false;

        int totalSaved = 0;
        int failedCount = 0;
        string lastOut = baseDest;

        try
        {
            for (int g = 0; g < _queuedMediaPaths.Count; g++)
            {
                string path = _queuedMediaPaths[g];
                string name = Path.GetFileName(path);
                SetBusy(true, $"[{g + 1}/{_queuedMediaPaths.Count}] Decoding {name}...", (g * 100.0) / _queuedMediaPaths.Count);

                try
                {
                    using var doc = await MediaLoader.LoadAsync(path, _settings.VideoSampleFps);
                    var det = ChangeDetector.Analyze(doc.Frames, _options);

                    string targetDir = _settings.DestinationMode == DestinationMode.NextToGif
                        ? Path.Combine(Path.GetDirectoryName(path) ?? AppSettings.DefaultUiRefsFolder,
                            FrameExporter.SanitizePrefix(Path.GetFileNameWithoutExtension(path), "ui") + "_frames")
                        : baseDest;

                    var expOpts = new ExportOptions
                    {
                        DestinationFolder = targetDir,
                        Prefix = FrameExporter.SanitizePrefix(Path.GetFileNameWithoutExtension(path), "ui"),
                        CreateSubfolder = SubfolderCheck.IsChecked == true,
                        IncludeTimestampInFilename = TimestampNameCheck.IsChecked == true,
                        WriteSummaryJson = ManifestCheck.IsChecked == true,
                        Format = FormatJpgRadio.IsChecked == true ? OutputImageFormat.Jpg : OutputImageFormat.Png
                    };

                    SetBusy(true, $"[{g + 1}/{_queuedMediaPaths.Count}] Saving {det.SelectedIndices.Count} frames from {name}...",
                        ((g + 0.5) * 100.0) / _queuedMediaPaths.Count);

                    var report = await FrameExporter.ExportAsync(doc, det.SelectedIndices, det.Evaluations, expOpts);
                    totalSaved += report.SavedFiles.Count;
                    lastOut = report.OutputDirectory;
                }
                catch
                {
                    failedCount++;
                }
            }

            _lastExportDir = lastOut;
            SetBusy(false, failedCount > 0 ? "PARTIAL" : "EXPORTED", isError: failedCount > 0);
            ShowToast(failedCount == 0
                ? $"Batch complete: saved {totalSaved} screenshots from {_queuedMediaPaths.Count} files."
                : $"Batch saved {totalSaved} screenshots ({failedCount} file(s) skipped due to decode error).",
                isError: failedCount > 0);
        }
        finally
        {
            BatchExportBtn.IsEnabled = true;
            ExportBtn.IsEnabled = GetEffectiveKeptSet().Count > 0;
        }
    }

    private void OpenDestFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        string target = !string.IsNullOrWhiteSpace(_lastExportDir) && Directory.Exists(_lastExportDir)
            ? _lastExportDir
            : ResolveDestinationFolder();

        if (string.IsNullOrWhiteSpace(target) || target.StartsWith("("))
            target = AppSettings.DefaultUiRefsFolder;

        try
        {
            Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"Could not open folder: {ex.Message}", isError: true);
        }
    }

    // ==================== STATUS & TOAST HELPERS ====================

    private void SetBusy(bool busy, string label, double progressPct = 0, bool isError = false)
    {
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        TelemetryPanel.Visibility = !busy && _doc != null ? Visibility.Visible : Visibility.Collapsed;
        BusyProgress.Value = Math.Clamp(progressPct, 0, 100);
        BusyText.Text = label;

        StatusLabel.Text = busy ? "WORKING" : label.ToUpperInvariant();
        StatusLed.Fill = (Brush)FindResource(
            isError ? "AccentRedBrush" :
            busy ? "AccentAmberBrush" : "AccentGreenBrush");
    }

    private void ShowToast(string message, bool isError = false)
    {
        ToastText.Text = message;
        ToastBanner.BorderBrush = (Brush)FindResource(isError ? "AccentRedBrush" : "AccentGreenBrush");
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }
}
