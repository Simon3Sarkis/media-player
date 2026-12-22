using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ReelPlayer;

/// <summary>
/// Transparent, non-activating window laid over the video. It draws all controls and takes all mouse input,
/// because WPF can't draw on top of the native window mpv renders into.
/// </summary>
public partial class OverlayWindow : Window
{
    static readonly double[] Speeds = { 0.5, 0.75, 1, 1.25, 1.5, 2 };

    /// <summary>Height of the transport controls from the bottom edge (DIPs); subtitles are lifted above this.</summary>
    public const double ControlsHeight = 116;

    static readonly (string Label, string Hex)[] SubColors =
    {
        ("White", "#FFFFFF"), ("Yellow", "#FFE14D"), ("Light grey", "#D2D2D2"), ("Cyan", "#7FE3FF"),
    };

    readonly Dictionary<string, TextBlock> _fontChecks = new(StringComparer.OrdinalIgnoreCase);

    readonly MainWindow _player;
    readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    readonly DispatcherTimer _toastTimer = new();
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(500) };
    bool _chromeShown;
    bool _idle = true;
    bool _paused = true;
    Point _lastMouse = new(double.NaN, double.NaN);
    DateTime _lastScrub;

    public OverlayWindow(MainWindow player)
    {
        _player = player;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            Handle = new WindowInteropHelper(this).Handle;
            Native.MakeNoActivate(Handle);
        };

        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            TryAutoHide();
        };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Fade(Toast, 0, 250);
        };
        _clock.Tick += (_, _) =>
        {
            if (_chromeShown) RefreshTime();
        };
        _clock.Start();

        SeekBar.UserChanged += OnSeekBarChanged;
        SeekBar.HoverChanged += OnSeekBarHover;
        VolumeBar.UserChanged += (v, _) => _player.SetVolume(v);
        ClickSurface.MouseLeftButtonDown += ClickSurface_MouseDown;
        MouseRightButtonUp += OnRightClick;

        PreviewMouseMove += (_, e) =>
        {
            var p = e.GetPosition(this);
            if (p == _lastMouse) return;
            _lastMouse = p;
            bool onWindowControls = _fullscreen && p.Y <= 40 && p.X >= ActualWidth - 150;
            WindowControls.Visibility = onWindowControls ? Visibility.Visible : Visibility.Collapsed;
            if (!onWindowControls) Poke();
        };
        PreviewMouseDown += (_, _) =>
        {
            _player.ActivateIfNeeded();
            Poke();
        };
        MouseLeave += (_, _) =>
        {
            _lastMouse = new Point(double.NaN, double.NaN);
            WindowControls.Visibility = Visibility.Collapsed;
        };
        MouseWheel += OnWheel;
        DragOver += OnDragOver;
        Drop += OnDrop;
        SizeChanged += (_, _) =>
        {
            var max = Math.Max(160, ActualHeight - 150);
            TracksPanel.MaxHeight = max;
            SettingsPanel.MaxHeight = max;
        };

        if (!GpuInfo.HasNvidiaRtx)
        {
            const string needsRtx = "Needs an NVIDIA GeForce RTX graphics card, which this PC doesn't have.";
            VsrToggle.IsEnabled = false;
            HdrToggle.IsEnabled = false;
            VsrToggle.Opacity = HdrToggle.Opacity = 0.4;
            VsrHint.Text = needsRtx;
            HdrHint.Text = needsRtx;
            EmptySubtitle.Text = "MKV, MP4 and more, with DTS and Dolby audio";
        }

        foreach (var (label, hex) in SubColors)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 10, Height = 10, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)),
                Stroke = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)), StrokeThickness = 1,
            });
            content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            var rb = new RadioButton { Style = (Style)FindResource("ChipRadio"), GroupName = "subColor", Content = content, Tag = hex };
            rb.Click += (_, _) =>
            {
                _player.Settings.SubColor = hex;
                _player.ApplySubtitleSettings();
            };
            SubColorPanel.Children.Add(rb);
        }
        SubRaiseBar.UserChanged += (v, final) =>
        {
            _player.Settings.SubRaise = Math.Round(v);
            UpdateSubLabels();
            _player.ApplySubtitleSettings(save: final);
        };

        foreach (var s in Speeds)
        {
            var rb = new RadioButton
            {
                Style = (Style)FindResource("ChipRadio"),
                GroupName = "speed",
                Content = s.ToString("0.##") + "×",
                Tag = s,
                IsChecked = s == 1,
            };
            rb.Click += (_, _) => _player.SetSpeed(s);
            SpeedPanel.Children.Add(rb);
        }
    }

    public IntPtr Handle { get; private set; }

    // ------------------------------------------------------------------ state from the player

    public void SetIdle(bool idle)
    {
        _idle = idle;
        EmptyState.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
        if (idle)
        {
            RebuildRecent();
            HideUpNext();
            _chromeShown = false;
            _player.SetControlsVisible(false);
            Chrome.BeginAnimation(OpacityProperty, null);
            Chrome.Opacity = 0;
            Chrome.Visibility = Visibility.Hidden;
            TracksPanel.Visibility = Visibility.Collapsed;
            VolumeFlyout.Visibility = Visibility.Collapsed;
            ClearValue(CursorProperty);
            TitleText.Text = "";
        }
        else
        {
            Poke();
        }
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        PlayButton.Content = paused ? "\uE768" : "\uE769";
        PlayButton.ToolTip = paused ? "Play (Space)" : "Pause (Space)";
        Poke();
    }

    public void SetTitle(string? title) => TitleText.Text = title ?? "";

    public void SetVolume(double volume, bool muted)
    {
        if (!VolumeBar.IsDragging) VolumeBar.Value = volume;
        MuteButton.Content = VolumeButton.Content = MainWindow.VolumeGlyph(volume, muted);
        MuteButton.ToolTip = muted ? "Unmute (M)" : "Mute (M)";
        VolumeButton.ToolTip = muted ? "Volume (muted)" : $"Volume {Math.Round(volume)}";
        VolumeText.Text = muted ? "0" : Math.Round(volume).ToString();
    }

    double _speed = 1;
    bool _fullscreen;

    public void SetSpeed(double speed)
    {
        _speed = speed;
        foreach (RadioButton rb in SpeedPanel.Children)
            rb.IsChecked = Math.Abs((double)rb.Tag - speed) < 0.001;
    }

    public void SetFullscreen(bool fullscreen)
    {
        _fullscreen = fullscreen;
        if (!fullscreen) WindowControls.Visibility = Visibility.Collapsed;
        FullscreenButton.Content = fullscreen ? "\uE73F" : "\uE740";
        FullscreenButton.ToolTip = fullscreen ? "Exit full screen (Esc)" : "Full screen (F)";
    }

    public void SetVideoStatus(string? text, bool active)
    {
        VideoChip.Visibility = text == null || _mini || !_player.Settings.ShowStatusBadges ? Visibility.Collapsed : Visibility.Visible;
        VideoChipText.Text = text ?? "";
        VideoChipIcon.Foreground = active ? (Brush)FindResource("AccentBrush") : Brushes.White;
        VideoStatusText.Text = text ?? "";
    }

    public void SetAudioStatus(string? text, bool bitstream)
    {
        AudioChip.Visibility = text == null || _mini || !_player.Settings.ShowStatusBadges ? Visibility.Collapsed : Visibility.Visible;
        AudioChipText.Text = text ?? "";
        AudioChipIcon.Foreground = bitstream ? (Brush)FindResource("AccentBrush") : Brushes.White;
        AudioStatusText.Text = text ?? "";
    }

    public void SetTracks()
    {
        if (TracksPanel.IsVisible && !_showingChapters) RebuildTracks();
        if (SettingsPanel.IsVisible) RefreshSoundControls();
    }

    public void SetAudioDevices()
    {
        if (TracksPanel.IsVisible) RebuildTracks();
        if (SettingsPanel.IsVisible) RebuildAudioDevices(AudioDeviceList);
    }

    void RebuildAudioDevices(Panel target)
    {
        if (target == AudioDeviceList) AudioDeviceList.Children.Clear();
        var devices = _player.AudioDevices;
        if (devices.Count == 0)
        {
            target.Children.Add(new TextBlock { Text = "No audio devices found", Style = (Style)FindResource("Hint"), Margin = new Thickness(36, 2, 8, 6) });
            return;
        }
        foreach (var dv in devices)
        {
            var name = dv.Name;
            target.Children.Add(MakeItem(dv.Description, name == "auto" ? "Follows the Windows sound setting" : null,
                name == _player.CurrentAudioDevice, () => _player.SelectAudioDevice(name)));
        }
    }

    public void ShowEngineProblem(string message)
    {
        SetIdle(true);
        EmptySubtitle.Text = message;
        EmptySubtitle.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x99, 0xA4));
        OpenButton.IsEnabled = false;
    }

    public void ShowToast(string text, string? glyph = null, int milliseconds = 1200)
    {
        ToastText.Text = text;
        ToastIcon.Text = glyph ?? "";
        ToastIcon.Visibility = glyph == null ? Visibility.Collapsed : Visibility.Visible;
        Toast.BeginAnimation(OpacityProperty, null);
        Toast.Opacity = 1;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _toastTimer.Start();
    }

    // ------------------------------------------------------------------ chrome visibility

    /// <summary>Shows the controls and restarts the auto-hide countdown.</summary>
    public void Poke()
    {
        if (!_idle) ShowChrome();
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    void ShowChrome()
    {
        ClearValue(CursorProperty);
        if (_chromeShown) return;
        _chromeShown = true;
        _player.SetControlsVisible(true);
        RefreshTime();
        Chrome.Visibility = Visibility.Visible;
        Fade(Chrome, 1, 150);
    }

    void TryAutoHide()
    {
        if (_idle || _paused || _menuOpen || TracksPanel.IsVisible || SettingsPanel.IsVisible || VolumeFlyout.IsVisible || SeekBar.IsDragging || VolumeBar.IsDragging)
            return;
        if (BottomBar.IsMouseOver)
        {
            _hideTimer.Start();
            return;
        }
        _chromeShown = false;
        _player.SetControlsVisible(false);
        HoverTip.Visibility = Visibility.Collapsed;
        Fade(Chrome, 0, 300, () =>
        {
            if (!_chromeShown) Chrome.Visibility = Visibility.Hidden;
        });
        Cursor = Cursors.None;
    }

    static void Fade(UIElement element, double to, int ms, Action? completed = null)
    {
        var animation = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new QuadraticEase() };
        if (completed != null) animation.Completed += (_, _) => completed();
        element.BeginAnimation(OpacityProperty, animation);
    }

    void RefreshTime()
    {
        double duration = _player.Duration;
        SeekBar.Maximum = duration > 0 ? duration : 0;
        if (!SeekBar.IsDragging)
        {
            SeekBar.Value = _player.Position;
            PositionText.Text = FormatTime(_player.Position, duration);
        }
        DurationText.Text = FormatTime(duration, duration);
    }

    static string FormatTime(double seconds, double duration)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(Math.Floor(seconds));
        return duration >= 3600 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    // ------------------------------------------------------------------ input

    void ClickSurface_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DismissingMenu || ClosePanels() || _idle) return;
        // Single click pauses; double click toggles pause back and goes full screen.
        _player.TogglePause();
        if (e.ClickCount == 2) _player.ToggleFullscreen();
    }

    void OnSeekBarChanged(double value, bool final)
    {
        PositionText.Text = FormatTime(value, _player.Duration);
        if (final)
        {
            _player.SeekAbsolute(value, exact: true);
        }
        else if ((DateTime.UtcNow - _lastScrub).TotalMilliseconds > 80)
        {
            _lastScrub = DateTime.UtcNow;
            _player.SeekAbsolute(value, exact: false);
        }
    }

    void OnSeekBarHover(double? value)
    {
        if (value == null || _player.Duration <= 0)
        {
            HoverTip.Visibility = Visibility.Collapsed;
            return;
        }
        var chapter = _player.Chapters.Count > 1 ? ChapterAt(_player.Chapters, value.Value) : null;
        HoverTipText.Text = FormatTime(value.Value, _player.Duration) + (chapter == null ? "" : "  ·  " + chapter.Title);
        _hoverSlot = _player.PreviewSlot(value.Value);
        if (_player.Settings.SeekPreviews && !_mini)
        {
            HoverPreview.Visibility = Visibility.Visible;
            _player.RequestSeekPreview(value.Value);
        }
        else
        {
            HoverPreview.Visibility = Visibility.Collapsed;
        }
        HoverTip.Visibility = Visibility.Visible;
        HoverTip.UpdateLayout();
        double x = Mouse.GetPosition(SeekBar).X;
        Canvas.SetLeft(HoverTip, Math.Clamp(x - HoverTip.ActualWidth / 2, 0, Math.Max(0, SeekBar.ActualWidth - HoverTip.ActualWidth)));
        Canvas.SetTop(HoverTip, -HoverTip.ActualHeight - 6);
    }

    double? _hoverSlot;

    /// <summary>A preview frame arrived: show it if the mouse is still over that part of the seek bar.</summary>
    public void ShowSeekPreview(double slot, ImageSource frame)
    {
        if (HoverTip.Visibility != Visibility.Visible || _hoverSlot is not double wanted || Math.Abs(wanted - slot) > 0.001) return;
        HoverPreviewImage.Source = frame;
    }

    // ------------------------------------------------------------------ mini player

    bool _mini;

    public void SetMini(bool mini)
    {
        _mini = mini;
        var hidden = mini ? Visibility.Collapsed : Visibility.Visible;
        TracksButton.Visibility = hidden;
        PrevButton.Visibility = NextButton.Visibility = !mini && _hasPlaylist ? Visibility.Visible : Visibility.Collapsed;
        ChaptersButton.Visibility = !mini && _player.Chapters.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        VideoChip.Visibility = AudioChip.Visibility = Visibility.Collapsed;
        if (!mini) _player.RefreshStatusChips();
        TitleText.FontSize = mini ? 15 : 20;
        PlaylistText.Visibility = mini || string.IsNullOrEmpty(PlaylistText.Text) ? Visibility.Collapsed : Visibility.Visible;
        MiniButton.ToolTip = mini ? "Back to the full window (I)" : "Mini player, always on top (I)";
        Poke();
    }

    void MiniButton_Click(object sender, RoutedEventArgs e) => _player.ToggleMini();
    void OnTopToggle_Click(object sender, RoutedEventArgs e) => _player.SetAlwaysOnTop(OnTopToggle.IsChecked == true);
    void PreviewToggle_Click(object sender, RoutedEventArgs e) => _player.SetSeekPreviews(PreviewToggle.IsChecked == true);

    void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || IsInside(e.OriginalSource, TracksPanel) || IsInside(e.OriginalSource, SettingsPanel)) return;
        _player.ChangeVolume(e.Delta > 0 ? 5 : -5);
        e.Handled = true;
    }

    static bool IsInside(object source, DependencyObject container)
    {
        for (var d = source as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
            if (d == container) return true;
        return false;
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        var file = files[0];
        if (files.Length == 1 && !_player.IsIdle && MainWindow.SubtitleExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
            _player.AddSubtitleFile(file);
        else
            _player.OpenFiles(files.Where(f => !MainWindow.SubtitleExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList());
    }

    // ------------------------------------------------------------------ buttons

    void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        ClosePanels();
        _player.ShowOpenDialog();
    }

    void Play_Click(object sender, RoutedEventArgs e) => _player.TogglePause();
    void Back_Click(object sender, RoutedEventArgs e) => _player.SeekRelative(-10);
    void Forward_Click(object sender, RoutedEventArgs e) => _player.SeekRelative(30);
    void Mute_Click(object sender, RoutedEventArgs e) => _player.ToggleMute();

    void VolumeButton_Click(object sender, RoutedEventArgs e)
    {
        bool show = !VolumeFlyout.IsVisible;
        ClosePanels();
        if (show) VolumeFlyout.Visibility = Visibility.Visible;
        Poke();
    }
    void Fullscreen_Click(object sender, RoutedEventArgs e) => _player.ToggleFullscreen();
    void WindowMinimize_Click(object sender, RoutedEventArgs e) => _player.WindowState = System.Windows.WindowState.Minimized;
    void WindowRestore_Click(object sender, RoutedEventArgs e) => _player.ToggleFullscreen();
    void WindowClose_Click(object sender, RoutedEventArgs e) => _player.Close();

    bool _showingChapters; // the left panel lists either audio/subtitles or chapters

    void TracksButton_Click(object sender, RoutedEventArgs e) => ToggleLeftPanel(chapters: false);
    void ChaptersButton_Click(object sender, RoutedEventArgs e) => ToggleLeftPanel(chapters: true);

    void ToggleLeftPanel(bool chapters)
    {
        bool show = !(TracksPanel.IsVisible && _showingChapters == chapters);
        ClosePanels();
        if (!show) return;
        _showingChapters = chapters;
        RebuildTracks();
        TracksPanel.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------------------------ start screen: recently played

    public void RebuildRecent()
    {
        RecentList.Children.Clear();
        var items = _player.RecentFiles;
        RecentSection.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in items)
            RecentList.Children.Add(MakeRecentCard(item));
    }

    FrameworkElement MakeRecentCard(RecentItem item)
    {
        const double w = 216, h = 122;
        var subtle = (Brush)FindResource("SubtleText");
        var picture = new Grid
        {
            Width = w, Height = h,
            Background = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
            Clip = new RectangleGeometry(new Rect(0, 0, w, h), 6, 6),
        };
        if (LoadThumbnail(RecentItem.ThumbnailFor(item.Path)) is { } image)
            picture.Children.Add(new Image { Source = image, Stretch = Stretch.UniformToFill });
        else
            picture.Children.Add(new TextBlock
            {
                Text = "\uE8B2", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 30, Foreground = subtle,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
        if (!item.Finished && item.Duration > 0 && item.Position > 1)
        {
            picture.Children.Add(new Border { Height = 4, VerticalAlignment = VerticalAlignment.Bottom, Background = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)) });
            picture.Children.Add(new Border
            {
                Height = 4, Width = w * Math.Clamp(item.Position / item.Duration, 0.02, 1),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
                Background = (Brush)FindResource("AccentBrush"),
            });
        }

        var remove = new Button
        {
            Style = (Style)FindResource("IconButton"), Content = "\uE711", FontSize = 11, Width = 28, Height = 28,
            ToolTip = "Remove from this list",
        };
        var removeHost = new Border
        {
            Child = remove, CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x10, 0x10, 0x10)),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 6, 0),
            Visibility = Visibility.Hidden,
        };
        remove.Click += (_, e) =>
        {
            e.Handled = true;
            _player.RemoveRecent(item.Path);
            RebuildRecent();
        };
        picture.Children.Add(removeHost);

        var details = new List<string>();
        if (item.Finished) details.Add("Watched");
        else if (item.Duration > 0 && item.Position > 1) details.Add(FormatLeft(item.Duration - item.Position) + " left");
        details.Add(TimeAgo(item.LastPlayed));

        var content = new StackPanel { Width = w };
        content.Children.Add(picture);
        content.Children.Add(new TextBlock
        {
            Text = Path.GetFileNameWithoutExtension(item.Path), FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 8, 2, 0),
        });
        content.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", details), FontSize = 12, Foreground = subtle,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 2, 2, 0),
        });

        var card = new Button { Style = (Style)FindResource("RecentCard"), Content = content, Margin = new Thickness(2), ToolTip = item.Path };
        card.Click += (_, _) => _player.Open(item.Path);
        card.MouseEnter += (_, _) => removeHost.Visibility = Visibility.Visible;
        card.MouseLeave += (_, _) => removeHost.Visibility = Visibility.Hidden;
        return card;
    }

    static ImageSource? LoadThumbnail(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path); // read fully now so the file isn't kept locked
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 432;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    static string FormatLeft(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (t.TotalMinutes < 1) return "Less than a minute";
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{(int)Math.Ceiling(t.TotalMinutes)} min";
    }

    static string TimeAgo(DateTime when)
    {
        var ago = DateTime.Now - when;
        if (ago.TotalMinutes < 1) return "Just now";
        if (ago.TotalMinutes < 60) return $"{(int)ago.TotalMinutes} min ago";
        if (when.Date == DateTime.Today) return "Today";
        if (when.Date == DateTime.Today.AddDays(-1)) return "Yesterday";
        if (ago.TotalDays < 7) return $"{(int)Math.Ceiling(ago.TotalDays)} days ago";
        return when.ToString(when.Year == DateTime.Now.Year ? "d MMM" : "d MMM yyyy");
    }

    void ClearRecent_Click(object sender, RoutedEventArgs e)
    {
        _player.ClearRecent();
        RebuildRecent();
    }

    // ------------------------------------------------------------------ right-click menu

    bool _menuOpen;
    DateTime _menuClosedAt;

    /// <summary>A click that only closes the menu (or lands just after it closed) shouldn't also pause the video.</summary>
    bool DismissingMenu => _menuOpen || DateTime.UtcNow - _menuClosedAt < TimeSpan.FromMilliseconds(400);

    void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        // Panels and the control bar keep their own right-click behaviour (none).
        foreach (var panel in new FrameworkElement[] { TracksPanel, SettingsPanel, VolumeFlyout, BottomBar, UpNextCard })
            if (panel.IsVisible && IsInside(e.OriginalSource, panel)) return;
        e.Handled = true;
        OpenMenu(this, PlacementMode.MousePoint);
    }

    /// <summary>The "…" button: the same menu, opening upwards and lined up with the button's right edge.</summary>
    void MoreButton_Click(object sender, RoutedEventArgs e) => OpenMenu(MoreButton, PlacementMode.Custom);

    void OpenMenu(UIElement target, PlacementMode placement)
    {
        ClosePanels();
        var menu = BuildContextMenu();
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            _menuClosedAt = DateTime.UtcNow;
            Poke();
        };
        menu.PlacementTarget = target;
        menu.Placement = placement;
        if (placement == PlacementMode.Custom)
            menu.CustomPopupPlacementCallback = (popup, button, _) => new[]
            {
                new CustomPopupPlacement(new Point(button.Width - popup.Width, -popup.Height - 6), PopupPrimaryAxis.Horizontal),
            };
        menu.IsOpen = true;
    }

    MenuItemEx Item(string header, Action? onClick, string? glyph = null, string? gesture = null, bool isChecked = false, bool enabled = true)
    {
        var item = new MenuItemEx { Header = header, InputGestureText = gesture ?? "", IsChecked = isChecked, IsEnabled = enabled };
        if (glyph != null)
            item.Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14 };
        if (onClick != null) item.Click += (_, _) => onClick();
        return item;
    }

    MenuItemEx Submenu(string header, string? glyph, IEnumerable<object> children)
    {
        var item = Item(header, null, glyph);
        foreach (var child in children) item.Items.Add(child);
        return item;
    }

    ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        var p = _player;
        if (_idle)
        {
            menu.Items.Add(Item("Open file…", p.ShowOpenDialog, "\uE8E5", "O"));
            var recent = p.RecentFiles;
            if (recent.Count > 0)
                menu.Items.Add(Submenu("Recently played", "\uE81C",
                    recent.Select(r => (object)Item(Path.GetFileNameWithoutExtension(r.Path), () => p.Open(r.Path)))));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Settings", () => SettingsButton_Click(this, new RoutedEventArgs()), "\uE713"));
            AddUpdateItem(menu);
            return menu;
        }

        menu.Items.Add(Item(_paused ? "Play" : "Pause", p.TogglePause, _paused ? "\uE768" : "\uE769", "Space"));
        menu.Items.Add(new Separator());

        var audio = p.Tracks.Where(t => t.Type == "audio").ToList();
        if (audio.Count > 0)
            menu.Items.Add(Submenu("Audio", "\uE8D6",
                audio.Select(t => (object)Item(t.DisplayName, () => p.SelectTrack("aid", t.Id), isChecked: t.Selected))));
        var subs = p.Tracks.Where(t => t.Type == "sub").ToList();
        var subItems = new List<object> { Item("Off", () => p.SelectTrack("sid", null), isChecked: !subs.Any(t => t.Selected)) };
        subItems.AddRange(subs.Select(t => (object)Item(t.DisplayName, () => p.SelectTrack("sid", t.Id), isChecked: t.Selected)));
        subItems.Add(new Separator());
        subItems.Add(Item("Add subtitle file…", () => p.AddSubtitleFile()));
        menu.Items.Add(Submenu("Subtitles", "\uE7F0", subItems));
        if (p.Chapters.Count > 1)
            menu.Items.Add(Submenu("Chapters", "\uE8FD", p.Chapters.Select((c, i) => (object)Item(
                $"{c.Title}", () => p.SeekToChapter(i), gesture: FormatTime(c.Time, p.Duration), isChecked: i == p.CurrentChapter))));
        menu.Items.Add(Submenu("Speed", "\uEC4A", Speeds.Select(s => (object)Item(
            s == 1 ? "Normal" : s.ToString("0.##") + "×", () => p.SetSpeed(s), isChecked: Math.Abs(s - _speed) < 0.001))));
        menu.Items.Add(new Separator());

        var aspects = new List<object> { Item("As the video says", () => p.SetAspect("no"), isChecked: p.AspectOverride == "no") };
        aspects.AddRange(MainWindow.AspectChoices.Select(a => (object)Item(a, () => p.SetAspect(a), isChecked: p.AspectOverride == a)));
        menu.Items.Add(Submenu("Aspect ratio", "\uE799", aspects));
        var fit = p.Settings.FitMode;
        menu.Items.Add(Submenu("Picture size", "\uE740", new object[]
        {
            Item("Fit the whole picture", () => p.SetFitMode("fit"), isChecked: fit == "fit"),
            Item("Fill the window (crop edges)", () => p.SetFitMode("fill"), isChecked: fit == "fill"),
            Item("Stretch to the window", () => p.SetFitMode("stretch"), isChecked: fit == "stretch"),
            new Separator(),
            Item("Zoom in", () => p.ChangeZoom(1), "\uE8A3", "Ctrl++"),
            Item("Zoom out", () => p.ChangeZoom(-1), "\uE71F", "Ctrl+−"),
            Item(p.ZoomPercent == 100 ? "Reset zoom" : $"Reset zoom ({p.ZoomPercent}%)", () => p.ChangeZoom(0), null, "Ctrl+0", enabled: p.ZoomPercent != 100),
        }));
        menu.Items.Add(Item(_fullscreen ? "Exit full screen" : "Full screen", p.ToggleFullscreen, _fullscreen ? "\uE73F" : "\uE740", "F"));
        menu.Items.Add(Item(p.IsMini ? "Back to the full window" : "Mini player", p.ToggleMini, p.IsMini ? "\uEE49" : "\uEE47", "I"));
        menu.Items.Add(Item("Always on top", () => p.SetAlwaysOnTop(!p.Settings.AlwaysOnTop), null, "T", isChecked: p.Settings.AlwaysOnTop || p.IsMini, enabled: !p.IsMini));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Take screenshot", p.TakeScreenshot, "\uE722", "Ctrl+S"));
        menu.Items.Add(Item("Open screenshots folder", p.OpenScreenshotFolder, "\uE8B7"));
        menu.Items.Add(new Separator());

        if (p.PreviousFile != null) menu.Items.Add(Item("Previous video", p.PlayPrevious, "\uE892", "P"));
        if (p.NextFile != null) menu.Items.Add(Item("Next video", p.PlayNext, "\uE893", "N"));
        menu.Items.Add(Item("Show in folder", p.ShowInFolder, "\uE838"));
        menu.Items.Add(Item("Close video", p.CloseVideo, "\uE711"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Open file…", p.ShowOpenDialog, "\uE8E5", "O"));
        menu.Items.Add(Item("Settings", () => SettingsButton_Click(this, new RoutedEventArgs()), "\uE713"));
        AddUpdateItem(menu);
        return menu;
    }

    void AddUpdateItem(ContextMenu menu)
    {
        if (_update == null) return;
        menu.Items.Add(Item($"Update to version {_update.VersionText}", ShowAbout, "\uE896"));
    }

    // ------------------------------------------------------------------ chapters

    public void SetChapters(IReadOnlyList<Chapter> chapters)
    {
        ChaptersButton.Visibility = chapters.Count > 1 && !_mini ? Visibility.Visible : Visibility.Collapsed;
        SeekBar.Markers = chapters.Select(c => c.Time).ToList();
        if (TracksPanel.IsVisible && _showingChapters)
        {
            if (chapters.Count > 1) RebuildTracks();
            else ClosePanels();
        }
    }

    static Chapter? ChapterAt(IReadOnlyList<Chapter> chapters, double time)
    {
        Chapter? found = null;
        foreach (var c in chapters)
        {
            if (c.Time > time + 0.01) break;
            found = c;
        }
        return found;
    }

    // ------------------------------------------------------------------ sound effects & audio sync

    void RefreshSoundControls()
    {
        var s = _player.Settings;
        NightToggle.IsChecked = s.NightMode;
        DialogueToggle.IsChecked = s.DialogueBoost;
        NightToggle.IsEnabled = DialogueToggle.IsEnabled = !s.Passthrough;
        string? note = null;
        if (s.Passthrough)
            note = "Night mode and dialogue boost are off while passthrough is on: your receiver does the decoding.";
        else if (s.DialogueBoost && !_player.IsIdle && !_player.DialogueBoostWorks)
            note = "This video's soundtrack has no separate speech channel to boost.";
        SoundEffectsNote.Text = note ?? "";
        SoundEffectsNote.Visibility = note == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void SoundEffect_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.NightMode = NightToggle.IsChecked == true;
        _player.Settings.DialogueBoost = DialogueToggle.IsChecked == true;
        _player.ApplySoundEffects();
        RefreshSoundControls();
    }

    public void SetAudioDelay(double seconds) =>
        AudioDelayText.Text = Math.Abs(seconds) < 0.001 ? "0 ms" : (seconds * 1000).ToString("+0;−0") + " ms";

    void AudioEarlier_Click(object sender, RoutedEventArgs e) => _player.AdjustAudioDelay(-0.05);
    void AudioLater_Click(object sender, RoutedEventArgs e) => _player.AdjustAudioDelay(0.05);
    void AudioDelayReset_Click(object sender, RoutedEventArgs e) => _player.AdjustAudioDelay(0);

    void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        bool show = !SettingsPanel.IsVisible;
        ClosePanels();
        if (!show) return;
        var s = _player.Settings;
        VlcColorsToggle.IsChecked = s.VlcStyleColors;
        VsrToggle.IsChecked = s.SuperResolution;
        HdrToggle.IsChecked = s.RtxHdr;
        PassthroughToggle.IsChecked = s.Passthrough;
        ResumeToggle.IsChecked = s.ResumePlayback;
        BadgesToggle.IsChecked = s.ShowStatusBadges;
        RebuildAudioDevices(AudioDeviceList);
        RefreshSubtitleControls();
        RefreshLanguageControls();
        RefreshSoundControls();
        AutoNextToggle.IsChecked = s.AutoPlayNext;
        OnTopToggle.IsChecked = s.AlwaysOnTop;
        PreviewToggle.IsChecked = s.SeekPreviews;
        RefreshAboutControls();
        SubFontListHost.Visibility = Visibility.Collapsed;
        VideoStatusText.Text = _player.VideoStatus ?? "";
        AudioStatusText.Text = _player.AudioStatus ?? "";
        SettingsPanel.Visibility = Visibility.Visible;
    }

    /// <summary>Closes any open panel; returns true if one was open.</summary>
    public bool ClosePanels()
    {
        bool any = TracksPanel.IsVisible || SettingsPanel.IsVisible || VolumeFlyout.IsVisible;
        TracksPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
        VolumeFlyout.Visibility = Visibility.Collapsed;
        if (any) Poke();
        return any;
    }

    void VlcColorsToggle_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.VlcStyleColors = VlcColorsToggle.IsChecked == true;
        _player.ApplyColorSettings();
    }

    void VsrToggle_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.SuperResolution = VsrToggle.IsChecked == true;
        _player.ApplyVideoSettings();
    }

    void HdrToggle_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.RtxHdr = HdrToggle.IsChecked == true;
        _player.ApplyVideoSettings();
    }

    void PassthroughToggle_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.Passthrough = PassthroughToggle.IsChecked == true;
        _player.ApplyAudioSettings();
        RefreshSoundControls();
    }

    void ResumeToggle_Click(object sender, RoutedEventArgs e) => _player.SetResume(ResumeToggle.IsChecked == true);

    void BadgesToggle_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.ShowStatusBadges = BadgesToggle.IsChecked == true;
        _player.Settings.Save();
        bool show = _player.Settings.ShowStatusBadges;
        VideoChip.Visibility = show && _player.VideoStatus != null ? Visibility.Visible : Visibility.Collapsed;
        AudioChip.Visibility = show && _player.AudioStatus != null ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ playlist & up next

    readonly DispatcherTimer _upNextTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    int _upNextSeconds;

    bool _hasPlaylist;

    public void SetPlaylist(string? previous, string? next, string? position)
    {
        _hasPlaylist = previous != null || next != null;
        PrevButton.Visibility = NextButton.Visibility = _hasPlaylist && !_mini ? Visibility.Visible : Visibility.Collapsed;
        PrevButton.IsEnabled = previous != null;
        PrevButton.ToolTip = previous != null ? $"Previous: {previous} (P)" : "No previous video in this folder";
        NextButton.IsEnabled = next != null;
        NextButton.ToolTip = next != null ? $"Next: {next} (N)" : "No next video in this folder";
        PlaylistText.Text = position ?? "";
        PlaylistText.Visibility = position == null ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ShowUpNext(string title)
    {
        UpNextTitle.Text = title;
        _upNextSeconds = 5;
        UpNextCountdown.Text = $"Starts in {_upNextSeconds} seconds";
        ClosePanels();
        UpNextCard.Visibility = Visibility.Visible;
        if (!_upNextTimerHooked)
        {
            _upNextTimer.Tick += (_, _) =>
            {
                _upNextSeconds--;
                if (_upNextSeconds <= 0)
                {
                    HideUpNext();
                    _player.PlayNext();
                    return;
                }
                UpNextCountdown.Text = _upNextSeconds == 1 ? "Starts in 1 second" : $"Starts in {_upNextSeconds} seconds";
            };
            _upNextTimerHooked = true;
        }
        _upNextTimer.Stop();
        _upNextTimer.Start();
        Poke();
    }

    bool _upNextTimerHooked;

    public void HideUpNext()
    {
        _upNextTimer.Stop();
        UpNextCard.Visibility = Visibility.Collapsed;
    }

    void UpNextPlay_Click(object sender, RoutedEventArgs e)
    {
        HideUpNext();
        _player.PlayNext();
    }

    void UpNextCancel_Click(object sender, RoutedEventArgs e) => HideUpNext();
    void Prev_Click(object sender, RoutedEventArgs e) => _player.PlayPrevious();
    void Next_Click(object sender, RoutedEventArgs e) => _player.PlayNext();
    void AutoNextToggle_Click(object sender, RoutedEventArgs e) => _player.SetAutoPlayNext(AutoNextToggle.IsChecked == true);

    // ------------------------------------------------------------------ preferred languages

    static readonly string[] LanguageChoices =
    {
        "en", "es", "fr", "de", "it", "pt", "nl", "sv", "no", "da", "fi", "pl", "cs", "hu", "ro", "el", "tr",
        "ru", "uk", "ar", "he", "hi", "ja", "ko", "zh", "th", "vi", "id", "ms",
    };

    static string LanguageLabel(string code, string none) =>
        string.IsNullOrEmpty(code) ? none : Track.LanguageName(code) ?? code;

    void RefreshLanguageControls()
    {
        var s = _player.Settings;
        AudioLangText.Text = LanguageLabel(s.AudioLanguage, "No preference (the video's default track)");
        SubLangText.Text = LanguageLabel(s.SubtitleLanguage, "No preference (your Windows language)");
        SubModeAuto.IsChecked = s.SubtitleMode == "auto";
        SubModeForeign.IsChecked = s.SubtitleMode == "foreign";
        SubModeAlways.IsChecked = s.SubtitleMode == "always";
        SubModeOff.IsChecked = s.SubtitleMode == "off";
        AudioLangHost.Visibility = Visibility.Collapsed;
        SubLangHost.Visibility = Visibility.Collapsed;
    }

    void AudioLangButton_Click(object sender, RoutedEventArgs e) =>
        ToggleLanguageList(AudioLangHost, AudioLangList, _player.Settings.AudioLanguage, "No preference", code =>
        {
            _player.Settings.AudioLanguage = code;
            _player.ApplyLanguageSettings();
        });

    void SubLangButton_Click(object sender, RoutedEventArgs e) =>
        ToggleLanguageList(SubLangHost, SubLangList, _player.Settings.SubtitleLanguage, "No preference", code =>
        {
            _player.Settings.SubtitleLanguage = code;
            _player.ApplyLanguageSettings();
        });

    void ToggleLanguageList(Border host, StackPanel list, string current, string none, Action<string> pick)
    {
        if (host.Visibility == Visibility.Visible)
        {
            host.Visibility = Visibility.Collapsed;
            return;
        }
        list.Children.Clear();
        var codes = new[] { "" }.Concat(LanguageChoices.OrderBy(c => LanguageLabel(c, none), StringComparer.CurrentCulture));
        foreach (var code in codes)
            list.Children.Add(MakeItem(LanguageLabel(code, none), null, code == current, () =>
            {
                pick(code);
                RefreshLanguageControls();
        RefreshSoundControls();
            }));
        host.Visibility = Visibility.Visible;
    }

    void SubMode_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.SubtitleMode = (string)((RadioButton)sender).Tag;
        _player.ApplyLanguageSettings();
    }

    // ------------------------------------------------------------------ settings tabs

    void SettingsTab_Click(object sender, RoutedEventArgs e)
    {
        VideoTab.Visibility = TabVideo.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AudioTab.Visibility = TabAudio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SubtitlesTab.Visibility = TabSubtitles.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PlaybackTab.Visibility = TabPlayback.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AboutTab.Visibility = TabAbout.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SubFontListHost.Visibility = Visibility.Collapsed;
        SettingsScroller.ScrollToTop();
    }

    // ------------------------------------------------------------------ about & updates

    UpdateInfo? _update;
    bool _updateBusy;

    void RefreshAboutControls()
    {
        VersionText.Text = "Version " + Updater.CurrentText;
        AutoUpdateToggle.IsChecked = _player.Settings.CheckForUpdates;
    }

    /// <summary>The background check at startup found a newer version.</summary>
    public void UpdateFound(UpdateInfo update)
    {
        if (_updateBusy) return;
        ShowUpdate(update);
        ShowToast($"Media Player {update.VersionText} is available. Install it from Settings › About.", "\uE896", 6000);
    }

    /// <summary>Opens Settings on the About tab.</summary>
    public void ShowAbout()
    {
        if (!SettingsPanel.IsVisible) SettingsButton_Click(this, new RoutedEventArgs());
        TabAbout.IsChecked = true;
        SettingsTab_Click(this, new RoutedEventArgs());
    }

    public UpdateInfo? PendingUpdate => _update;

    void ShowUpdate(UpdateInfo? update)
    {
        _update = update;
        UpdateInstallButton.Visibility = update != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateNotesHost.Visibility = update != null && update.Notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (update == null) return;
        UpdateStatusText.Text = $"Version {update.VersionText} is available ({update.Size / 1048576.0:0} MB).";
        UpdateNotesText.Text = update.Notes;
    }

    async void UpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        UpdateCheckButton.IsEnabled = false;
        UpdateStatusText.Text = "Checking for updates…";
        try
        {
            var update = await Updater.CheckAsync();
            ShowUpdate(update);
            if (update == null) UpdateStatusText.Text = $"You have the latest version (checked {DateTime.Now:t}).";
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "Couldn't check for updates. " + Updater.Describe(ex);
        }
        finally
        {
            _updateBusy = false;
            UpdateCheckButton.IsEnabled = true;
        }
    }

    async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_update is not { } update || _updateBusy) return;
        _updateBusy = true;
        UpdateInstallButton.IsEnabled = UpdateCheckButton.IsEnabled = false;
        UpdateProgress.Value = 0;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateStatusText.Text = "Downloading…";
        bool closing = false;
        try
        {
            var progress = new Progress<double>(p =>
            {
                UpdateProgress.Value = p * 100;
                UpdateStatusText.Text = $"Downloading… {p * 100:0}% of {update.Size / 1048576.0:0} MB";
            });
            var path = await Updater.DownloadAsync(update, progress);
            UpdateStatusText.Text = "Installing. Media Player will close and open again in a moment.";
            if (!Updater.StartInstaller(path))
            {
                UpdateStatusText.Text = "The update was cancelled. Click Download and install to try again.";
                return;
            }
            closing = true;
            ShowToast("Installing the update…", "\uE896", 4000);
            _player.Close(); // saves where you are, so the new version carries on from here
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "The download didn't finish. " + Updater.Describe(ex);
        }
        finally
        {
            if (!closing)
            {
                _updateBusy = false;
                UpdateInstallButton.IsEnabled = UpdateCheckButton.IsEnabled = true;
                UpdateProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    void AutoUpdateToggle_Click(object sender, RoutedEventArgs e) =>
        _player.Settings.CheckForUpdates = AutoUpdateToggle.IsChecked == true;

    void ReleasesPage_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Updater.ReleasesPage) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    // ------------------------------------------------------------------ subtitles

    void RefreshSubtitleControls()
    {
        var s = _player.Settings;
        SubInPicture.IsChecked = s.SubInPicture;
        SubInBars.IsChecked = !s.SubInPicture;
        SubSizeCombo.Text = s.SubFontSizePt.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture);
        SubRaiseBar.Value = s.SubRaise;
        SubFontText.Text = s.SubFont;
        SubFontText.FontFamily = new FontFamily(s.SubFont);
        SubBoldToggle.IsChecked = s.SubBold;
        SubOverrideToggle.IsChecked = s.SubOverrideStyled;
        foreach (RadioButton rb in SubColorPanel.Children)
            rb.IsChecked = string.Equals((string)rb.Tag, s.SubColor, StringComparison.OrdinalIgnoreCase);
        SubStyleOutline.IsChecked = s.SubStyle == "outline";
        SubStyleShadow.IsChecked = s.SubStyle == "shadow";
        SubStyleBox.IsChecked = s.SubStyle == "box";
        foreach (var (name, check) in _fontChecks)
            check.Text = string.Equals(name, s.SubFont, StringComparison.OrdinalIgnoreCase) ? "\uE73E" : "";
        UpdateSubLabels();
        SetSubDelay(_player.SubDelay);
    }

    void UpdateSubLabels()
    {
        var s = _player.Settings;
        SubRaiseText.Text = s.SubRaise <= 0 ? "Default" : $"+{s.SubRaise:0}%";
    }

    void SubSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!SubSizeCombo.IsDropDownOpen || SubSizeCombo.SelectedItem is not ComboBoxItem item) return;
        SubSizeCombo.Text = (string)item.Content;
        ApplySubFontSize();
    }

    void SubSizeCombo_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ApplySubFontSize();

    void SubSizeCombo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ApplySubFontSize();
        e.Handled = true;
    }

    void ApplySubFontSize()
    {
        if (!double.TryParse(SubSizeCombo.Text, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.CurrentCulture, out var points)
            || !double.IsFinite(points) || points < 1 || points > 200)
            return;

        _player.Settings.SubFontSizePt = points;
        _player.Settings.SubScale = points / 10;
        _player.ApplySubtitleSettings();
    }

    public void SetSubDelay(double seconds) =>
        SubDelayText.Text = Math.Abs(seconds) < 0.05 ? "0.0 s" : seconds.ToString("+0.0;−0.0") + " s";

    void SubPlacement_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.SubInPicture = SubInPicture.IsChecked == true;
        _player.ApplySubtitleSettings();
    }

    void SubBold_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.SubBold = SubBoldToggle.IsChecked == true;
        _player.ApplySubtitleSettings();
    }

    void SubStyle_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.SubStyle = (string)((RadioButton)sender).Tag;
        _player.ApplySubtitleSettings();
    }

    void SubOverride_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.SubOverrideStyled = SubOverrideToggle.IsChecked == true;
        _player.ApplySubtitleSettings();
    }

    void SubEarlier_Click(object sender, RoutedEventArgs e) => _player.AdjustSubDelay(-0.1);
    void SubLater_Click(object sender, RoutedEventArgs e) => _player.AdjustSubDelay(0.1);
    void SubDelayReset_Click(object sender, RoutedEventArgs e) => _player.AdjustSubDelay(0);

    void SubDefaults_Click(object sender, RoutedEventArgs e)
    {
        _player.Settings.ResetSubtitleLook();
        _player.ApplySubtitleSettings();
        RefreshSubtitleControls();
    }

    void SubFontButton_Click(object sender, RoutedEventArgs e)
    {
        bool show = SubFontListHost.Visibility != Visibility.Visible;
        if (show && SubFontList.Children.Count == 0) BuildFontList();
        SubFontListHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SubFontChevron.Text = show ? "\uE70E" : "\uE70D";
        if (show && _fontChecks.TryGetValue(_player.Settings.SubFont, out var check)
                 && VisualTreeHelper.GetParent(check) is FrameworkElement row)
            Dispatcher.InvokeAsync(row.BringIntoView, DispatcherPriority.Loaded);
    }

    void BuildFontList()
    {
        var names = Fonts.SystemFontFamilies
            .Where(f => !IsSymbolFont(f))
            .Select(f => f.Source)
            .Where(n => !n.StartsWith("Global ", StringComparison.OrdinalIgnoreCase) && !n.Contains('#'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        names.RemoveAll(n => string.Equals(n, AppSettings.DefaultSubFont, StringComparison.OrdinalIgnoreCase));
        names.Insert(0, AppSettings.DefaultSubFont);

        foreach (var name in names)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var check = new TextBlock
            {
                Text = string.Equals(name, _player.Settings.SubFont, StringComparison.OrdinalIgnoreCase) ? "\uE73E" : "",
                FontFamily = (FontFamily)FindResource("IconFont"),
                Foreground = (Brush)FindResource("AccentBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            grid.Children.Add(check);
            var label = new TextBlock
            {
                Text = name == AppSettings.DefaultSubFont ? $"{name} (default)" : name,
                FontFamily = new FontFamily(name),
                FontSize = 15,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(label, 1);
            grid.Children.Add(label);
            _fontChecks[name] = check;

            var button = new Button { Style = (Style)FindResource("ListItemButton"), Content = grid };
            button.Click += (_, _) =>
            {
                _player.Settings.SubFont = name;
                _player.ApplySubtitleSettings();
                RefreshSubtitleControls();
                SubFontListHost.Visibility = Visibility.Collapsed;
                SubFontChevron.Text = "\uE70D";
            };
            SubFontList.Children.Add(button);
        }
    }

    static bool IsSymbolFont(FontFamily family)
    {
        try
        {
            var typeface = family.GetTypefaces().FirstOrDefault();
            return typeface != null && typeface.TryGetGlyphTypeface(out var glyphs) && glyphs.Symbol;
        }
        catch (Exception)
        {
            return true; // unreadable font: leave it out
        }
    }

    // ------------------------------------------------------------------ tracks panel

    void RebuildTracks()
    {
        TracksList.Children.Clear();
        if (_showingChapters)
        {
            AddHeader("CHAPTERS");
            var chapters = _player.Chapters;
            for (int i = 0; i < chapters.Count; i++)
            {
                int index = i;
                AddItem(chapters[i].Title, FormatTime(chapters[i].Time, _player.Duration), i == _player.CurrentChapter, () =>
                {
                    ClosePanels();
                    _player.SeekToChapter(index);
                });
            }
            return;
        }
        var tracks = _player.Tracks;

        AddHeader("AUDIO");
        var audio = tracks.Where(t => t.Type == "audio").ToList();
        if (audio.Count == 0) AddNote("No audio tracks");
        foreach (var t in audio)
            AddItem(t.DisplayName, t.Details, t.Selected, () => _player.SelectTrack("aid", t.Id));

        AddHeader("SUBTITLES");
        var subs = tracks.Where(t => t.Type == "sub").ToList();
        AddItem("Off", null, !subs.Any(t => t.Selected), () => _player.SelectTrack("sid", null));
        foreach (var t in subs)
            AddItem(t.DisplayName, t.Details, t.Selected, () => _player.SelectTrack("sid", t.Id));
        AddItem("Add subtitle file…", null, false, () =>
        {
            ClosePanels();
            _player.AddSubtitleFile();
        }, "\uE710");

        AddHeader("SOUND OUTPUT");
        RebuildAudioDevices(TracksList);
    }

    void AddHeader(string text) =>
        TracksList.Children.Add(new TextBlock
        {
            Text = text,
            Style = (Style)FindResource("SectionHeader"),
            Margin = new Thickness(8, TracksList.Children.Count == 0 ? 6 : 14, 8, 4),
        });

    void AddNote(string text) =>
        TracksList.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("Hint"), Margin = new Thickness(36, 2, 8, 6) });

    void AddItem(string title, string? detail, bool selected, Action onClick, string? glyph = null) =>
        TracksList.Children.Add(MakeItem(title, detail, selected, onClick, glyph));

    Button MakeItem(string title, string? detail, bool selected, Action onClick, string? glyph = null)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        var mark = new TextBlock
        {
            Text = glyph ?? (selected ? "\uE73E" : ""),
            FontFamily = (FontFamily)FindResource("IconFont"),
            Foreground = (Brush)FindResource("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(mark);

        var text = new StackPanel();
        Grid.SetColumn(text, 1);
        text.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (detail != null)
            text.Children.Add(new TextBlock { Text = detail, Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 1, 0, 0) });
        grid.Children.Add(text);

        var button = new Button { Style = (Style)FindResource("ListItemButton"), Content = grid };
        button.Click += (_, _) => onClick();
        return button;
    }
}
