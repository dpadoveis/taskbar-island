using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using TaskbarIsland.Core;

namespace TaskbarIsland;

/// <summary>Expanded "now playing" card that pops above the taskbar while the island is hovered.</summary>
public partial class CardWindow : Window
{
    public event Action<string>? Command;
    public event Action? OpenSpotify;
    public event Action<bool>? GameModeChanged;
    public event Action<string>? ColorChosen;
    /// <summary>Raised once the card has finished hiding.</summary>
    public event Action? Collapsed;
    public event Action<bool>? SpotifyVolumeChanged;   // switch flipped
    public event Action<double>? VolumeSet;            // 0..1 chosen in the card
    public event Action? RestartSpotify;
    public event Action<QueueTrack>? QueueSkip;        // a queue row was clicked
    public event Action? UpdateRequested;              // "Update" clicked in the settings

    readonly SolidColorBrush accent = new(Accent.NeutralAccent);
    readonly SolidColorBrush accentSoft = new(Soft(Accent.NeutralAccent)); // idle controls (shuffle / repeat off, gear, queue)
    static Color Soft(Color c) => Color.FromArgb(0x8C, c.R, c.G, c.B);
    readonly Dictionary<string, Ellipse> rings = new();
    bool open, playing, gameMode = true, settingsOpen;
    double settingsHeight;

    /// <summary>Short UI transitions run at 60 fps (the widget's steady animations run at 20).</summary>
    static T Smooth<T>(T a) where T : Timeline { Timeline.SetDesiredFrameRate(a, 60); return a; }

    void OnGear(object sender, RoutedEventArgs e)
    {
        settingsOpen = !settingsOpen;
        if (!settingsOpen) HoldOpenUntil = DateTime.Now.AddSeconds(1.5);
        var d = TimeSpan.FromMilliseconds(300);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        // the window is already tall enough: only the panel inside grows, the window never resizes
        SettingsPanel.BeginAnimation(HeightProperty, Smooth(new DoubleAnimation(settingsOpen ? settingsHeight : 0, d) { EasingFunction = ease }));
        SettingsPanel.BeginAnimation(OpacityProperty, Smooth(new DoubleAnimation(settingsOpen ? 1 : 0, TimeSpan.FromMilliseconds(settingsOpen ? 300 : 160))
            { BeginTime = TimeSpan.FromMilliseconds(settingsOpen ? 60 : 0) }));
        GearSpin.BeginAnimation(RotateTransform.AngleProperty, Smooth(new DoubleAnimation(settingsOpen ? 90 : 0, d) { EasingFunction = ease }));
    }

    /// <summary>Is this screen point (physical px) on the visible card itself (not the transparent space above)?</summary>
    public bool CardContains(int x, int y)
    {
        try
        {
            var p = Card.PointFromScreen(new Point(x, y));
            return p.X >= 0 && p.Y >= 0 && p.X <= Card.ActualWidth && p.Y <= Card.ActualHeight;
        }
        catch { return false; }
    }

    public CardWindow()
    {
        InitializeComponent();
        TextLook.Apply(Title); TextLook.Apply(Sub); TextLook.Apply(Elapsed); TextLook.Apply(Remaining);
        Eq1.Fill = Eq2.Fill = Eq3.Fill = Eq4.Fill = accent;
        ProgressFill.Background = accent;
        VolFill.Background = accent; // volume bar follows the album colour too
        PlayPause.Data = MainWindow.PauseGeo;
        PrevButton.ToolTip = S.Prev; ToggleButton.ToolTip = S.PlayPause; NextButton.ToolTip = S.Next;
        Cover.ToolTip = S.OpenSpotify;
        Cover.MouseLeftButtonUp += (_, _) => OpenSpotify?.Invoke();

        ShuffleButton.ToolTip = S.Shuffle; RepeatButton.ToolTip = S.Repeat;
        ShuffleDot.Fill = RepeatDot.Fill = accent;
        WireSeek();
        WireVolume();

        GameLabel.Text = S.GameMode;
        ColorLabel.Text = S.Color;
        GearButton.ToolTip = S.SettingsTip;
        // every control takes the chosen colour (or the album's)
        GearButton.Foreground = accentSoft;
        PrevButton.Foreground = NextButton.Foreground = accent;
        ToggleButton.Background = accent;
        GameRow.ToolTip = S.GameModeTip;
        GameRow.MouseLeftButtonUp += (_, _) => { SetGameMode(!gameMode, animate: true); GameModeChanged?.Invoke(gameMode); };

        UpdateDot.Fill = accent; UpdateIcon.Foreground = accent; UpdateButton.Background = accent;
        UpdateButton.MouseLeftButtonUp += (_, _) => { if (!updateBusy) UpdateRequested?.Invoke(); };

        VolLabel.Text = S.SpotifyVolume;
        VolSub.Text = S.SpotifyExtrasSub;
        WireQueue();
        VolRow.ToolTip = S.SpotifyVolumeTip;
        VolRow.MouseLeftButtonUp += (_, _) =>
        {
            if (volInstall == SpotifyInstall.Store) return; // suspended
            volEnabled = !volEnabled;
            SpotifyVolumeChanged?.Invoke(volEnabled);
            ApplyVolumeLook(animate: true);
        };
        VolNoteLink.Foreground = VolHintLink.Foreground = accent;
        VolNoteLink.MouseLeftButtonUp += (_, _) => OnVolLink();
        VolHintLink.MouseLeftButtonUp += (_, _) => OnVolLink();
        VolHintLink.Text = S.VolRestart;
        MuteButton.ToolTip = S.Mute;
        MuteButton.Foreground = accent; // speaker icon in the album colour, like the bar

        // "auto" swatch: a little rainbow = colour follows the cover
        var rainbow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        foreach (var (c, o) in new[] { ("#FF7A59", 0.0), ("#C2349B", 0.5), ("#2B59C3", 1.0) })
            rainbow.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(c), o));
        AddSwatch("auto", rainbow, S.ColorAuto);
        for (int i = 0; i < Settings.Presets.Length; i++)
            AddSwatch(Settings.Presets[i], new SolidColorBrush((Color)ColorConverter.ConvertFromString(Settings.Presets[i])), S.ColorNames[i]);
    }

    void AddSwatch(string key, Brush fill, string tip)
    {
        var ring = new Ellipse { Width = 18, Height = 18, Stroke = Brushes.White, StrokeThickness = 1.5, Opacity = 0 };
        var dot = new Ellipse { Width = 12, Height = 12, Fill = fill };
        var g = new Grid { Width = 20, Height = 20, Margin = new Thickness(1, 0, 1, 0), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = tip };
        g.Children.Add(ring); g.Children.Add(dot);
        g.MouseLeftButtonUp += (_, _) => { SetColor(key); ColorChosen?.Invoke(key); };
        rings[key] = ring;
        Swatches.Children.Add(g);
    }

    bool updateBusy;

    /// <summary>A newer version exists (null = none): dot on the gear + a line with "Update" in the settings.</summary>
    public void SetUpdate(string? version, bool busy)
    {
        updateBusy = busy;
        UpdateDot.Visibility = version != null ? Visibility.Visible : Visibility.Collapsed;
        GearButton.ToolTip = version != null ? S.UpdateDotTip : S.SettingsTip;
        UpdateLabel.Text = version != null ? S.UpdateAvailable(version) : "";
        UpdateButtonText.Text = busy ? S.UpdateBusy : S.UpdateNow;
        UpdateButton.Opacity = busy ? 0.6 : 1;
        var vis = version != null ? Visibility.Visible : Visibility.Collapsed;
        if (UpdateRow.Visibility == vis) return;
        UpdateRow.Visibility = vis;
        if (settingsHeight > 0) Remeasure();
    }

    public void SetGameMode(bool on, bool animate = false)
    {
        gameMode = on;
        var d = TimeSpan.FromMilliseconds(animate ? 220 : 0);
        KnobShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(on ? 14 : 0, d) { EasingFunction = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut } });
        Switch.Background = on ? accent : new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255));
    }

    public void SetColor(string key)
    {
        foreach (var (k, r) in rings) r.Opacity = string.Equals(k, key, StringComparison.OrdinalIgnoreCase) ? 0.9 : 0;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.MakeToolNoActivate(hwnd);
        // transparent (layered) window: software rendering, no GPU drivers loaded into the process (memory)
        if (HwndSource.FromHwnd(hwnd) is HwndSource src) src.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
    }

    public bool IsOpen => open;

    // ---------- Spotify volume ----------
    bool volEnabled, volDragging;
    VolumeState volState = VolumeState.Off;
    SpotifyInstall volInstall = SpotifyInstall.Desktop;
    double volume = -1, beforeMute = 0.5;

    /// <summary>Switch position, bridge state and which Spotify is installed (Store = suspended row + notice).</summary>
    public void SetVolumeFeature(bool enabled, VolumeState state, SpotifyInstall install, double vol)
    {
        volEnabled = enabled; volState = state; volInstall = install;
        if (!volDragging) volume = vol;
        ApplyVolumeLook(animate: false);
    }

    void ApplyVolumeLook(bool animate)
    {
        bool store = volInstall == SpotifyInstall.Store;
        bool on = volEnabled && !store;
        VolRow.Opacity = store ? 0.4 : 1;
        VolRow.Cursor = store ? Cursors.Arrow : Cursors.Hand;
        VolKnobShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(on ? 14 : 0, TimeSpan.FromMilliseconds(animate ? 220 : 0))
            { EasingFunction = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut } });
        VolSwitch.Background = on ? accent : new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255));

        // notice under the switch (settings): Store install, or Spotify missing
        string? note = store ? S.VolStore : on && volState == VolumeState.NotInstalled ? S.VolNotInstalled : null;
        VolNoteText.Text = note ?? "";
        VolNoteLink.Text = store ? S.VolStoreLink : "";
        VolNoteLink.Visibility = store ? Visibility.Visible : Visibility.Collapsed;
        var noteVis = note != null ? Visibility.Visible : Visibility.Collapsed;

        // main area: the slider when live, a "reopen Spotify" hint while waiting
        bool live = on && volState is VolumeState.Connected or VolumeState.Outdated && volume >= 0;
        bool waiting = on && volState is VolumeState.Waiting or VolumeState.Failed or VolumeState.Outdated;
        VolHintText.Text = volState switch { VolumeState.Failed => S.VolFailed, VolumeState.Outdated => S.VolOutdated, _ => S.VolWaiting };
        var areaVis = live ? Visibility.Visible : Visibility.Collapsed;
        var hintVis = waiting ? Visibility.Visible : Visibility.Collapsed;

        bool resized = VolNote.Visibility != noteVis || VolumeArea.Visibility != areaVis || VolHint.Visibility != hintVis;
        VolNote.Visibility = noteVis; VolumeArea.Visibility = areaVis; VolHint.Visibility = hintVis;
        if (live) ShowVolume(volume);
        bool wasLive = extrasLive;
        extrasLive = on && volState == VolumeState.Connected;
        // the queue button takes the equalizer's place while the extras are live
        QueueButton.Visibility = extrasLive ? Visibility.Visible : Visibility.Collapsed;
        Eq.Visibility = extrasLive ? Visibility.Collapsed : Visibility.Visible;
        if (!extrasLive && queueOpen) { queueOpen = false; QueueHost.BeginAnimation(HeightProperty, null); QueueHost.Height = 0; QueueHost.Opacity = 0; }
        resized |= ApplyQueueLook() | wasLive != extrasLive;
        if (resized && settingsHeight > 0) Remeasure();
    }

    void OnVolLink()
    {
        if (volInstall == SpotifyInstall.Store)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://www.spotify.com/download/windows/") { UseShellExecute = true }); } catch { }
        }
        else RestartSpotify?.Invoke();
    }

    void ShowVolume(double v)
    {
        double w = VolTrack.ActualWidth > 0 ? VolTrack.ActualWidth : Card.Width - 38 - 31 - 8;
        VolFill.Width = w * v;
        VolKnob.Margin = new Thickness(Math.Clamp(w * v - 6, -6, w - 6), 0, 0, 0);
        VolIcon.Text = v <= 0.001 ? "" : v < 0.34 ? "" : v < 0.67 ? "" : "";
    }

    void ChooseVolume(double v)
    {
        volume = Math.Clamp(v, 0, 1);
        ShowVolume(volume);
        VolumeSet?.Invoke(volume);
    }

    void OnMute(object sender, RoutedEventArgs e)
    {
        if (volume > 0.001) { beforeMute = volume; ChooseVolume(0); }
        else ChooseVolume(beforeMute > 0.001 ? beforeMute : 0.5);
    }

    void WireVolume()
    {
        double FracAt(MouseEventArgs e) => VolTrack.ActualWidth > 0 ? Math.Clamp(e.GetPosition(VolTrack).X / VolTrack.ActualWidth, 0, 1) : 0;
        VolArea.MouseEnter += (_, _) => VolKnob.Opacity = 1;
        VolArea.MouseLeave += (_, _) => { if (!volDragging) VolKnob.Opacity = 0; };
        VolArea.MouseLeftButtonDown += (_, e) =>
        {
            volDragging = true; VolArea.CaptureMouse(); VolKnob.Opacity = 1;
            ChooseVolume(FracAt(e)); e.Handled = true;
        };
        VolArea.MouseMove += (_, e) => { if (volDragging) ChooseVolume(FracAt(e)); };
        VolArea.MouseLeftButtonUp += (_, e) =>
        {
            if (!volDragging) return;
            volDragging = false; VolArea.ReleaseMouseCapture();
            if (!VolArea.IsMouseOver) VolKnob.Opacity = 0;
            ChooseVolume(FracAt(e));
        };
        VolArea.LostMouseCapture += (_, _) => volDragging = false;
        VolumeArea.MouseWheel += (_, e) => { if (volume >= 0) ChooseVolume(Math.Round((volume + Math.Sign(e.Delta) * 0.05) * 20) / 20); e.Handled = true; };
        VolTrack.SizeChanged += (_, _) => { if (volume >= 0) ShowVolume(volume); };
    }

    /// <summary>Measures the settings and queue panels and sizes the window so both fit open (transparent space
    /// above the card clicks through), so opening either never resizes the window mid-animation.</summary>
    void MeasurePanels()
    {
        SettingsContent.Measure(new Size(Card.Width - 38, double.PositiveInfinity));
        settingsHeight = Math.Ceiling(SettingsContent.DesiredSize.Height);
        QueueContent.Measure(new Size(Card.Width - 18, double.PositiveInfinity));
        queueHeight = extrasLive ? Math.Ceiling(QueueContent.DesiredSize.Height) : 0;
        Card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double closed = Card.DesiredSize.Height - SettingsPanel.Height - QueueHost.Height;
        Height = Math.Ceiling(closed) + settingsHeight + queueHeight + 2;
    }

    /// <summary>Content height changed (volume row / notice / queue length): resize the window, keeping its bottom edge.</summary>
    void Remeasure()
    {
        double bottom = Top + Height;
        MeasurePanels();
        if (settingsOpen) SettingsPanel.BeginAnimation(HeightProperty, Smooth(new DoubleAnimation(settingsHeight, TimeSpan.FromMilliseconds(200))));
        if (queueOpen) QueueHost.BeginAnimation(HeightProperty, Smooth(new DoubleAnimation(queueHeight, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase() }));
        if (IsVisible && !double.IsNaN(bottom)) Top = Math.Round(bottom - Height);
    }

    void OnControl(object sender, RoutedEventArgs e)
    {
        HidePreview();
        Command?.Invoke((string)((Button)sender).Tag);
    }

    // ---------- Spotify queue: hover preview on ⏮ / ⏭, and the "up next" list ----------
    const double RowH = 50;              // queue row: 34px cover + 14px padding + 2px gap
    bool extrasLive, queueOpen;
    double queueHeight;
    QueueTrack? prevTrack;
    List<QueueTrack> nextTracks = [];
    string curTitle = "", curArtist = "";
    Brush? curCover;
    double position;
    string queueKey = "";
    static readonly Dictionary<string, ImageBrush> covers = new();
    static readonly SolidColorBrush Clear = new(Color.FromArgb(1, 0, 0, 0));
    static readonly SolidColorBrush RowHover = new(Color.FromArgb(0x14, 255, 255, 255));
    static readonly SolidColorBrush RowLifted = new(Color.FromArgb(0xFF, 0x26, 0x26, 0x26));

    /// <summary>Spotify's previous track and what plays next (from the extras bridge).</summary>
    public void SetQueue(QueueTrack? prev, IReadOnlyList<QueueTrack> next, string? error = null)
    {
        prevTrack = prev;
        QueueEmpty.Text = error != null ? S.QueueUnavailable : S.QueueEmpty;
        if (queueDragging) { pendingQueue = next.ToList(); return; } // never shuffle rows under the user's cursor
        nextTracks = next.ToList();
        if (ApplyQueueLook() && settingsHeight > 0) Remeasure();
    }

    void WireQueue()
    {
        QueueButton.ToolTip = S.QueueTip;
        QueueButton.Background = Brushes.Transparent;
        QueueButton.MouseEnter += (_, _) => { if (!queueOpen) QueueButton.Background = RowHover; };
        QueueButton.MouseLeave += (_, _) => { if (!queueOpen) QueueButton.Background = Brushes.Transparent; };
        QueueHeader.Text = S.UpNext;
        QueueEmpty.Text = S.QueueEmpty;
        PreviewLabel.Foreground = accent;
        TextLook.Apply(PreviewTitle); TextLook.Apply(PreviewArtist);
        NextButton.MouseEnter += (_, _) => ShowPreview(next: true);
        PrevButton.MouseEnter += (_, _) => ShowPreview(next: false);
        NextButton.MouseLeave += (_, _) => HidePreview();
        PrevButton.MouseLeave += (_, _) => HidePreview();
    }

    /// <summary>The card stays open until then even without the cursor: closing the queue / settings shrinks the
    /// card from under the mouse, so the user gets a moment to move back onto it.</summary>
    public DateTime HoldOpenUntil { get; private set; }

    void OnQueueButton(object sender, RoutedEventArgs e)
    {
        queueOpen = !queueOpen;
        if (!queueOpen) HoldOpenUntil = DateTime.Now.AddSeconds(1.5);
        ApplyQueueLook();
        double bottom = Top + Height;
        MeasurePanels();
        if (IsVisible && !double.IsNaN(bottom)) Top = Math.Round(bottom - Height);
        // same spring as the settings panel: the card grows upwards, the list fades in slightly after
        var d = TimeSpan.FromMilliseconds(320);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        QueueHost.BeginAnimation(HeightProperty, Smooth(new DoubleAnimation(queueOpen ? queueHeight : 0, d) { EasingFunction = ease }));
        QueueHost.BeginAnimation(OpacityProperty, Smooth(new DoubleAnimation(queueOpen ? 1 : 0, TimeSpan.FromMilliseconds(queueOpen ? 280 : 150))
            { BeginTime = TimeSpan.FromMilliseconds(queueOpen ? 80 : 0) }));
        if (queueOpen)
        {
            // rows slide in one after another
            int k = 0;
            foreach (FrameworkElement r in QueueList.Children)
            {
                r.BeginAnimation(OpacityProperty, Smooth(new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { BeginTime = TimeSpan.FromMilliseconds(110 + 35 * k++) }));
            }
        }
    }

    /// <summary>Refills the queue list when it changed; true when the card's height may have changed.</summary>
    bool ApplyQueueLook()
    {
        QueueButton.Foreground = queueOpen ? accent : accentSoft;
        QueueButton.Background = queueOpen ? new SolidColorBrush(Color.FromArgb(0x1F, 255, 255, 255)) : Brushes.Transparent;
        // the normal ⏮ / ⏭ tooltips give way to the preview bubble while the extras are live
        PrevButton.ToolTip = extrasLive ? null : S.Prev;
        NextButton.ToolTip = extrasLive ? null : S.Next;

        QueueEmpty.Visibility = nextTracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        string key = string.Join("|", nextTracks.Select(t => t.Uid + t.Uri));
        if (key == queueKey && QueueList.Children.Count == nextTracks.Count) return false;
        int before = QueueList.Children.Count;
        queueKey = key;
        QueueList.Children.Clear();
        for (int i = 0; i < nextTracks.Count; i++) QueueList.Children.Add(QueueRow(nextTracks[i], i));
        QueueList.Height = Math.Max(0, nextTracks.Count * RowH - 2);
        QueueEmpty.Visibility = nextTracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        return before != QueueList.Children.Count;
    }

    FrameworkElement QueueRow(QueueTrack t, int index)
    {
        var thumb = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(6), Background = (Brush?)CoverOf(t) ?? new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A)) };
        var play = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Color.FromArgb(0x8C, 0, 0, 0)), Opacity = 0,
            Child = new Path { Data = MainWindow.PlayGeo, Fill = Brushes.White, Width = 11, Height = 11, Stretch = Stretch.Uniform, Margin = new Thickness(2, 0, 0, 0) },
        };
        var cover = new Grid(); cover.Children.Add(thumb); cover.Children.Add(play);

        var font = (FontFamily)FindResource("SpotifyFont");
        var name = new TextBlock { Text = t.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = font };
        var artist = new TextBlock { Text = t.Artist, FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromArgb(0x99, 255, 255, 255)), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0), FontFamily = font };
        TextLook.Apply(name); TextLook.Apply(artist);
        var text = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(name); text.Children.Add(artist);
        var dur = new TextBlock { Text = t.Seconds > 0 ? Fmt(t.Seconds) : "", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(0x80, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, FontFamily = font };
        var xIcon = new Path
        {
            Data = Geometry.Parse("M1,1 L9,9 M9,1 L1,9"), Width = 10, Height = 10, StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Stroke = new SolidColorBrush(Color.FromArgb(0xCC, 255, 255, 255)),
        };
        var remove = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = Clear, Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
            Child = xIcon, Visibility = Visibility.Hidden, ToolTip = S.RemoveFromQueue,
        };
        remove.MouseEnter += (_, _) => { remove.Background = new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)); xIcon.Stroke = accent; };
        remove.MouseLeave += (_, _) => { remove.Background = Clear; xIcon.Stroke = new SolidColorBrush(Color.FromArgb(0xCC, 255, 255, 255)); };
        remove.MouseLeftButtonDown += (_, e) => e.Handled = true; // not a drag / skip
        remove.MouseLeftButtonUp += (_, e) => { e.Handled = true; RemoveRow(t); };
        // the x sits just left of the duration (which stays visible), shown while the row is hovered
        var end = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        // drag grip (six dots) after the duration: says "you can move me" without words
        var grip = new Grid { Width = 8, Height = 13, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Hidden, IsHitTestVisible = false };
        var dotBrush = new SolidColorBrush(Color.FromArgb(0x8C, 255, 255, 255));
        foreach (var (gx, gy) in new[] { (0, 0), (5, 0), (0, 5), (5, 5), (0, 10), (5, 10) })
            grip.Children.Add(new Ellipse { Width = 3, Height = 3, Fill = dotBrush, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(gx, gy, 0, 0) });
        end.Children.Add(remove); end.Children.Add(dur); end.Children.Add(grip);

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 1); Grid.SetColumn(end, 2);
        g.Children.Add(cover); g.Children.Add(text); g.Children.Add(end);

        // rows sit at fixed slots (TranslateY = slot * RowH) so dragging can slide them around freely
        var row = new Border
        {
            Height = RowH - 2, Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(-8, 0, -8, 0), VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(12), Background = Clear, Cursor = Cursors.Hand, Child = g, Tag = t,
            RenderTransform = new TranslateTransform(0, index * RowH),
        };
        void Hover(bool on)
        {
            row.Background = on ? RowHover : Clear; play.Opacity = on ? 1 : 0;
            remove.Visibility = grip.Visibility = on ? Visibility.Visible : Visibility.Hidden;
        }
        row.MouseEnter += (_, _) => { if (!queueDragging) Hover(true); };
        row.MouseLeave += (_, _) => { if (!queueDragging) Hover(false); };
        row.MouseLeftButtonDown += (_, e) =>
        {
            queuePressed = row; queueDragging = false;
            pressY = e.GetPosition(QueueList).Y;
            row.CaptureMouse(); e.Handled = true;
        };
        row.MouseMove += (_, e) =>
        {
            if (queuePressed != row) return;
            double dy = e.GetPosition(QueueList).Y - pressY;
            if (!queueDragging)
            {
                if (Math.Abs(dy) < 4) return;
                queueDragging = true; dragFrom = dragTo = QueueList.Children.IndexOf(row);
                Panel.SetZIndex(row, 10);
                row.Background = RowLifted; play.Opacity = 0; row.Cursor = Cursors.SizeNS;
                remove.Visibility = Visibility.Hidden;
                row.RenderTransform.BeginAnimation(TranslateTransform.YProperty, null);
            }
            DragRow(row, dy);
        };
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (queuePressed != row) return;
            bool wasDrag = queueDragging;
            queuePressed = null;
            row.ReleaseMouseCapture();
            if (wasDrag) DropRow(row);
            else QueueSkip?.Invoke(t);
        };
        row.LostMouseCapture += (_, _) =>
        {
            if (queuePressed != row) return; // normal release, handled above
            queuePressed = null;
            if (queueDragging) { dragTo = dragFrom; DropRow(row); } // capture stolen: put everything back
        };
        return row;
    }

    // ---------- remove a track ----------
    public event Action<QueueTrack>? QueueRemove;

    void RemoveRow(QueueTrack t)
    {
        int i = nextTracks.IndexOf(t);
        if (i < 0 || queueDragging) return;
        QueueRemove?.Invoke(t);
        // the row fades out, the ones below slide up into its place, then the list is rebuilt
        var row = (FrameworkElement)QueueList.Children[i];
        row.IsHitTestVisible = false;
        row.BeginAnimation(OpacityProperty, Smooth(new DoubleAnimation(0, TimeSpan.FromMilliseconds(140))));
        for (int k = i + 1; k < QueueList.Children.Count; k++) SlideTo(QueueList.Children[k], (k - 1) * RowH, 200);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            nextTracks.Remove(t);
            queueKey = "";
            ApplyQueueLook();
            Remeasure();
        };
        timer.Start();
    }

    // ---------- drag to reorder ----------
    public event Action<QueueTrack, QueueTrack, bool>? QueueMove; // track, anchor, true = before the anchor
    Border? queuePressed;
    bool queueDragging;
    double pressY;
    int dragFrom, dragTo;
    List<QueueTrack>? pendingQueue;

    static void SlideTo(UIElement e, double y, int ms = 140) =>
        e.RenderTransform.BeginAnimation(TranslateTransform.YProperty, Smooth(new DoubleAnimation(y, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }));

    void DragRow(Border row, double dy)
    {
        int n = QueueList.Children.Count;
        double y = Math.Clamp(dragFrom * RowH + dy, 0, (n - 1) * RowH);
        ((TranslateTransform)row.RenderTransform).Y = y;
        int to = (int)Math.Clamp(Math.Round(y / RowH), 0, n - 1);
        if (to == dragTo) return;
        dragTo = to;
        for (int k = 0; k < n; k++)
        {
            if (k == dragFrom) continue;
            int slot = k;
            if (dragFrom < k && k <= dragTo) slot = k - 1;
            else if (dragTo <= k && k < dragFrom) slot = k + 1;
            SlideTo(QueueList.Children[k], slot * RowH);
        }
    }

    void DropRow(Border row)
    {
        int from = dragFrom, to = dragTo;
        var anim = new DoubleAnimation(to * RowH, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        anim.Completed += (_, _) =>
        {
            queueDragging = false;
            Panel.SetZIndex(row, 0);
            row.Cursor = Cursors.Hand;
            if (to != from && from < nextTracks.Count && to < nextTracks.Count)
            {
                // tell Spotify, and show the new order right away (Spotify's own update follows)
                var t = nextTracks[from];
                var anchor = nextTracks[to];
                QueueMove?.Invoke(t, anchor, to < from);
                nextTracks.RemoveAt(from);
                nextTracks.Insert(to, t);
            }
            if (pendingQueue != null && to == from) nextTracks = pendingQueue;
            pendingQueue = null;
            queueKey = "";        // rebuild: rows land on exactly the slots they slid to
            ApplyQueueLook();
        };
        row.RenderTransform.BeginAnimation(TranslateTransform.YProperty, Smooth(anim));
    }

    static ImageBrush? CoverOf(QueueTrack t)
    {
        if (t.Image.Length == 0) return null;
        if (covers.TryGetValue(t.Image, out var b)) return b;
        try
        {
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(t.Image);
            bmp.DecodePixelWidth = 80;
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.EndInit();
            b = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
            if (covers.Count > 60) covers.Clear();
            covers[t.Image] = b;
            return b;
        }
        catch { return null; }
    }

    void ShowPreview(bool next)
    {
        if (!extrasLive) return;
        string label, title, artist; Brush? cover;
        if (next)
        {
            if (nextTracks.Count == 0) return;
            var t = nextTracks[0];
            (label, title, artist, cover) = (S.PreviewNext, t.Name, t.Artist, CoverOf(t));
        }
        else if (position > 3 || prevTrack == null)
            // Spotify's ⏮ restarts the current song once it has played a few seconds
            (label, title, artist, cover) = (S.PreviewRestart, curTitle, curArtist, curCover);
        else
            (label, title, artist, cover) = (S.PreviewPrev, prevTrack.Name, prevTrack.Artist, CoverOf(prevTrack));

        PreviewLabel.Text = label; PreviewTitle.Text = title; PreviewArtist.Text = artist;
        PreviewCover.Background = cover ?? new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A));
        Preview.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var b = next ? NextButton : PrevButton;
        var host = (FrameworkElement)VisualTreeHelper.GetParent(Preview);
        var at = b.TransformToVisual(host).Transform(new Point(b.ActualWidth / 2, 0));
        double w = Preview.DesiredSize.Width, h = Preview.DesiredSize.Height;
        Canvas.SetLeft(Preview, Math.Round(Math.Clamp(at.X - w / 2, -8, host.ActualWidth - w + 8)));
        Canvas.SetTop(Preview, Math.Round(at.Y - h - 4));
        Preview.BeginAnimation(OpacityProperty, Smooth(new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)) { BeginTime = TimeSpan.FromMilliseconds(120) }));
    }

    void HidePreview() => Preview.BeginAnimation(OpacityProperty, Smooth(new DoubleAnimation(0, TimeSpan.FromMilliseconds(100))));

    public void SetMedia(MediaInfo m, Brush? cover, Color accentColor, Color tint)
    {
        curTitle = m.Title; curArtist = m.Artist; curCover = cover;
        Title.Text = m.Title;
        Sub.Text = m.Album.Length > 0 && m.Album != m.Title ? $"{m.Artist} · {m.Album}" : m.Artist;
        PlayPause.Data = m.Playing ? MainWindow.PauseGeo : MainWindow.PlayGeo;
        Cover.Background = cover ?? new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22));
        accent.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(accentColor, TimeSpan.FromMilliseconds(500)));
        accentSoft.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Soft(accentColor), TimeSpan.FromMilliseconds(500)));
        TintStop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(tint, TimeSpan.FromMilliseconds(500)));
        if (m.Playing != playing) { playing = m.Playing; if (open) Animate(); }

        // shuffle / repeat: hidden if Spotify doesn't expose them; accent + dot when on
        ShuffleButton.Visibility = m.Shuffle == null ? Visibility.Collapsed : Visibility.Visible;
        SetToggleLook(ShuffleButton, ShuffleDot, m.Shuffle == true);
        RepeatButton.Visibility = m.Repeat == null ? Visibility.Collapsed : Visibility.Visible;
        RepeatOne.Visibility = m.Repeat == RepeatMode.Track ? Visibility.Visible : Visibility.Collapsed; // "repeat one"
        SetToggleLook(RepeatButton, RepeatDot, m.Repeat is RepeatMode.List or RepeatMode.Track);

        canSeek = m.CanSeek;
        SeekArea.Cursor = canSeek ? Cursors.Hand : Cursors.Arrow;
        duration = m.Duration;
        SetProgress(m.Position, m.Duration);
    }

    void SetToggleLook(Button b, Ellipse dot, bool on)
    {
        b.Foreground = on ? accent : accentSoft;
        dot.Visibility = on ? Visibility.Visible : Visibility.Hidden;
    }

    public void SetProgress(double pos, double dur)
    {
        position = pos;
        if (seeking) return; // the user is dragging: don't fight them
        ShowProgress(dur > 0 ? Math.Clamp(pos / dur, 0, 1) : 0, pos, dur);
    }

    void ShowProgress(double frac, double pos, double dur)
    {
        double w = ProgressTrack.ActualWidth > 0 ? ProgressTrack.ActualWidth : Card.Width - 38;
        ProgressFill.Width = w * frac;
        SeekKnob.Margin = new Thickness(Math.Clamp(w * frac - 6, -6, w - 6), 0, 0, 0);
        Elapsed.Text = Fmt(pos);
        Remaining.Text = dur > 0 ? "-" + Fmt(Math.Max(0, dur - pos)) : "";
    }

    // ---------- click / drag to seek ----------
    public event Action<double>? Seek;
    bool canSeek, seeking;
    double duration;

    void WireSeek()
    {
        double FracAt(MouseEventArgs e) => ProgressTrack.ActualWidth > 0
            ? Math.Clamp(e.GetPosition(ProgressTrack).X / ProgressTrack.ActualWidth, 0, 1) : 0;

        SeekArea.MouseEnter += (_, _) => { if (canSeek) SeekKnob.Opacity = 1; };
        SeekArea.MouseLeave += (_, _) => { if (!seeking) SeekKnob.Opacity = 0; };
        SeekArea.MouseLeftButtonDown += (_, e) =>
        {
            if (!canSeek || duration <= 0) return;
            seeking = true;
            SeekArea.CaptureMouse();
            SeekKnob.Opacity = 1;
            var f = FracAt(e); ShowProgress(f, f * duration, duration);
            e.Handled = true;
        };
        SeekArea.MouseMove += (_, e) =>
        {
            if (!seeking) return;
            var f = FracAt(e); ShowProgress(f, f * duration, duration);
        };
        SeekArea.MouseLeftButtonUp += (_, e) =>
        {
            if (!seeking) return;
            seeking = false;
            SeekArea.ReleaseMouseCapture();
            if (!SeekArea.IsMouseOver) SeekKnob.Opacity = 0;
            Seek?.Invoke(FracAt(e) * duration);
        };
        SeekArea.LostMouseCapture += (_, _) => seeking = false;
    }

    /// <summary>True while the user drags the seek bar (keeps the card open even if the cursor leaves it).</summary>
    public bool IsSeeking => seeking || volDragging || queuePressed != null;

    static string Fmt(double s) { var t = TimeSpan.FromSeconds(Math.Max(0, s)); return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}"; }

    /// <summary>Pop the card up, horizontally centred on centerX (DIP), its bottom edge at bottomY (DIP).</summary>
    public void ShowAt(double centerX, double bottomY, Rect workArea)
    {
        if (Height is double.NaN || settingsHeight == 0)
        {
            // size the window once for "settings and queue open": card (closed) + both panels + 10px margins
            MeasurePanels();
        }
        if (!IsVisible) Show();
        UpdateLayout();
        double left = Math.Clamp(centerX - ActualWidth / 2, workArea.Left + 4, workArea.Right - ActualWidth - 4);
        Left = Math.Round(left);
        Top = Math.Round(bottomY - Height);
        if (open) return;
        open = true;
        var spring = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut };
        var d = TimeSpan.FromMilliseconds(340);
        BeginAnimation(OpacityProperty, Smooth(new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))));
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, Smooth(new DoubleAnimation(0.9, 1, d) { EasingFunction = spring }));
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, Smooth(new DoubleAnimation(0.9, 1, d) { EasingFunction = spring }));
        CardShift.BeginAnimation(TranslateTransform.YProperty, Smooth(new DoubleAnimation(12, 0, d) { EasingFunction = spring }));
        Animate();
    }

    public void Collapse(bool instant = false)
    {
        if (!open) return;
        open = false;
        StopEq();
        if (instant) { Hide(); Collapsed?.Invoke(); return; }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(130));
        fade.Completed += (_, _) => { if (!open) { Hide(); Collapsed?.Invoke(); } };
        BeginAnimation(OpacityProperty, fade);
        CardShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, TimeSpan.FromMilliseconds(130)));
    }

    void Animate()
    {
        StopEq();
        if (!playing) return;
        var bars = new[] { (Eq1, 0.50, 0.0), (Eq2, 0.40, 0.45), (Eq3, 0.575, 0.55), (Eq4, 0.45, 0.75) };
        foreach (var (r, secs, delay) in bars)
            ((ScaleTransform)r.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, Smooth(new DoubleAnimation(MainWindow.EqLo, 1, TimeSpan.FromSeconds(secs))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromSeconds(delay),
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            })); // smooth while the card is open (only then)
    }

    void StopEq()
    {
        foreach (var r in new[] { Eq1, Eq2, Eq3, Eq4 })
        {
            var st = (ScaleTransform)r.RenderTransform;
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleY = MainWindow.EqLo;
        }
    }
}
