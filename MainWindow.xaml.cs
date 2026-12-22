using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ReelPlayer;

public partial class MainWindow : Window
{
    const string SpdifCodecs = "ac3,eac3,dts,dts-hd,truehd";

    public static readonly string[] VideoExtensions =
    {
        ".mkv", ".mp4", ".m4v", ".mov", ".avi", ".wmv", ".webm", ".ts", ".m2ts", ".mts", ".mpg", ".mpeg",
        ".vob", ".flv", ".3gp", ".ogv", ".mxf", ".divx", ".mka", ".dts", ".ac3", ".eac3", ".thd", ".flac",
    };

    public static readonly string[] SubtitleExtensions = { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".sup", ".idx" };

    readonly VideoHost _host = new();
    OverlayWindow? _overlay;
    MpvClient? _mpv;
    List<string>? _pendingOpen;
    IntPtr _hwnd;
    bool _closing;
    bool _fullscreen;
    WindowState _stateBeforeFullscreen;

    // Playback state, mirrored from mpv
    bool _eof;
    double _volume;
    bool _muted;
    int _videoW, _videoH, _outW, _outH, _displayW, _displayH;
    string? _hwdec;
    string? _audioOutFormat;
    string _appliedVf = "";
    double _appliedScale = 1;
    List<Track> _tracks = new();

    public MainWindow(string[] filesToOpen)
    {
        InitializeComponent();
        _pendingOpen = filesToOpen.Length > 0 ? filesToOpen.ToList() : null;
        if (!GpuInfo.HasNvidiaRtx)
        {
            // No RTX card: keep the NVIDIA video processor out of the pipeline entirely.
            Settings.SuperResolution = false;
            Settings.RtxHdr = false;
        }
        _volume = Settings.Volume;
        _muted = Settings.Muted;
        _appliedSubPos = Math.Round(100 - Math.Clamp(Settings.SubRaise, 0, 90));
        RestoreWindowPlacement();

        Root.Children.Add(_host);
        _host.PositionChanged += SyncOverlay;
        LocationChanged += (_, _) => SyncOverlay();
        SizeChanged += (_, _) => Dispatcher.InvokeAsync(() =>
        {
            SyncOverlay();
            UpdateSubtitlePosition();
        }, DispatcherPriority.Loaded);
        StateChanged += (_, _) => Dispatcher.InvokeAsync(SyncOverlay, DispatcherPriority.Loaded);
        Activated += (_, _) => Keyboard.Focus(this);
        Loaded += OnLoaded;
    }

    public AppSettings Settings { get; } = AppSettings.Load();
    public double Position { get; private set; }
    public double Duration { get; private set; }
    public bool IsIdle { get; private set; } = true;
    public bool IsPaused { get; private set; } = true;
    public bool IsBitstreaming { get; private set; }
    public IReadOnlyList<Track> Tracks => _tracks;
    public string? VideoStatus { get; private set; }
    public string? AudioStatus { get; private set; }

    // ------------------------------------------------------------------ startup

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Native.UseDarkTitleBar(_hwnd);

        _overlay = new OverlayWindow(this) { Owner = this };
        _overlay.Show();
        SyncOverlay();
        _overlay.SetVolume(_volume, _muted);
        Keyboard.Focus(this);

        _media = MediaSession.TryCreate(_hwnd);
        if (_media != null)
        {
            _media.ButtonPressed += b => Dispatcher.InvokeAsync(() => OnMediaButton(b));
            _media.SeekRequested += s => Dispatcher.InvokeAsync(() => SeekAbsolute(s, exact: false));
        }

        ApplyTopmost();
        _ = CheckForUpdatesAtStartupAsync();
        if (!await StartEngineAsync()) return;

        if (_pendingOpen != null)
        {
            var files = _pendingOpen;
            _pendingOpen = null;
            OpenFiles(files);
        }
    }

    /// <summary>Quietly looks for a newer version a few seconds after launch; any error is ignored.</summary>
    async Task CheckForUpdatesAtStartupAsync()
    {
        if (!Settings.CheckForUpdates) return;
        await Task.Delay(TimeSpan.FromSeconds(8));
        try
        {
            var update = await Updater.CheckAsync();
            if (update != null && !_closing && _overlay != null) _overlay.UpdateFound(update);
        }
        catch (Exception)
        {
            // offline, GitHub busy, ...: try again next time
        }
    }

    SeekPreview? _preview;

    /// <summary>Starts mpv in the video area (at launch, and again after a crash).</summary>
    async Task<bool> StartEngineAsync()
    {
        var mpvPath = MpvClient.FindMpv();
        if (mpvPath == null)
        {
            _overlay?.ShowEngineProblem(
                "The playback engine (mpv) isn't installed. Install it with \"winget install shinchiro.mpv\", " +
                "or put mpv.exe in a folder named \"mpv\" next to MediaPlayer.exe, then restart Media Player.");
            return false;
        }

        var mpv = new MpvClient();
        mpv.PropertyChanged += (name, data) => Dispatcher.InvokeAsync(() => { if (mpv == _mpv) OnProperty(name, data); });
        mpv.EventReceived += (name, ev) => Dispatcher.InvokeAsync(() => { if (mpv == _mpv) OnMpvEvent(name, ev); });
        mpv.Exited += () => Dispatcher.InvokeAsync(() => OnMpvExited(mpv));
        try
        {
            await mpv.StartAsync(mpvPath, _host.Hwnd, BuildMpvArgs());
        }
        catch (Exception ex)
        {
            mpv.Dispose();
            _overlay?.ShowEngineProblem("Couldn't start the playback engine: " + ex.Message);
            return false;
        }
        _mpv = mpv;

        foreach (var p in new[]
                 {
                     "pause", "time-pos", "duration", "volume", "mute", "media-title", "track-list", "idle-active",
                     "eof-reached", "video-params", "video-out-params", "hwdec-current", "audio-out-params", "speed",
                     "audio-device-list", "audio-device", "sub-delay", "audio-delay", "audio-params", "chapter-list", "chapter",
                     "video-aspect-override", "video-zoom",
                 })
            _mpv.Observe(p);

        // Switch to the saved output device before anything plays, so audio doesn't start on the wrong one.
        if (await _mpv.CommandAsync("get_property", "audio-device-list") is { } devices)
            OnAudioDeviceList(devices);
        ApplyLanguageSettings();

        if (_preview == null)
        {
            _preview = new SeekPreview(mpvPath);
            _preview.Ready += (slot, frame) => _overlay?.ShowSeekPreview(slot, frame);
        }
        return true;
    }
    List<string> BuildMpvArgs()
    {
        Directory.CreateDirectory(AppSettings.WatchLaterFolder);
        return new List<string>
        {
            "--no-config", "--load-scripts=no", "--terminal=no",
            "--idle=yes", "--force-window=yes", "--keep-open=yes",
            // The overlay draws all UI itself
            "--osc=no", "--osd-level=0", "--osd-bar=no",
            // Media keys and the Windows media panel go to Media Player's own session (MediaSession), not mpv's
            "--media-controls=no",
            "--input-default-bindings=no", "--input-vo-keyboard=no", "--input-cursor=no", "--cursor-autohide=no",
            // Direct3D 11 output: required for the NVIDIA video processor (RTX VSR / RTX HDR)
            "--vo=gpu-next", "--gpu-api=d3d11", "--gpu-context=d3d11",
            "--hwdec=" + HwdecMode(),
            "--target-colorspace-hint=" + (Settings.RtxHdr ? "yes" : "auto"),
            "--gamma=" + (Settings.VlcStyleColors ? "-10" : "0"),
            "--brightness=" + (Settings.VlcStyleColors ? "-3" : "0"),
            "--saturation=" + (Settings.VlcStyleColors ? "-3" : "0"),
            "--sub-auto=fuzzy",
            "--volume-max=100",
            "--volume=" + _volume.ToString(CultureInfo.InvariantCulture),
            "--mute=" + YesNo(_muted),
            // Audio: decode DTS/Dolby on the PC, or bitstream them untouched to a receiver
            "--audio-spdif=" + (Settings.Passthrough ? SpdifCodecs : ""),
            "--audio-exclusive=" + YesNo(Settings.Passthrough),
            // Resume where you left off
            "--watch-later-dir=" + AppSettings.WatchLaterFolder,
            "--watch-later-options=start,aid,sid,sub-delay,audio-delay,video-aspect-override,video-zoom",
            // Snapshots of where you stopped, for the start screen
            "--screenshot-format=jpg", "--screenshot-jpeg-quality=85", "--screenshot-high-bit-depth=no", "--screenshot-png-compression=4",
            // Fit / fill / stretch
            "--keepaspect=" + YesNo(Settings.FitMode != "stretch"),
            "--panscan=" + (Settings.FitMode == "fill" ? "1" : "0"),
            "--resume-playback=" + YesNo(Settings.ResumePlayback),
            "--save-position-on-quit=no",
            "--sub-pos=" + _appliedSubPos.ToString(CultureInfo.InvariantCulture), // sub-pos is managed by UpdateSubtitlePosition
            "--af=" + (_appliedAf = AudioFilterChain()),
        }.Concat(SubtitleOptions().Select(o => $"--{o.Name}={o.Value}")).ToList();
    }

    /// <summary>mpv options for the subtitle look chosen in Settings → Subtitles.</summary>
    IEnumerable<(string Name, string Value)> SubtitleOptions()
    {
        var s = Settings;
        // "Inside the picture" (Movies & TV): place and size subtitles relative to the video frame,
        // never in the black bars. Otherwise mpv's default: use the bars and size to the window.
        bool inPicture = SubsInPicture;
        yield return ("sub-use-margins", YesNo(!inPicture));
        yield return ("sub-ass-force-margins", YesNo(!inPicture));
        yield return ("sub-scale-with-window", YesNo(!inPicture));
        yield return ("sub-scale", s.SubScale.ToString("0.##", CultureInfo.InvariantCulture));
        yield return ("sub-font", s.SubFont);
        yield return ("sub-bold", YesNo(s.SubBold));
        yield return ("sub-color", s.SubColor);
        yield return ("sub-ass-override", s.SubOverrideStyled ? "force" : "scale");
        switch (s.SubStyle)
        {
            case "shadow":
                yield return ("sub-border-style", "outline-and-shadow");
                yield return ("sub-outline-size", "0.6");
                yield return ("sub-shadow-offset", "2.5");
                yield return ("sub-back-color", "#C0000000");
                break;
            case "box":
                yield return ("sub-border-style", "background-box");
                yield return ("sub-outline-size", "2");
                yield return ("sub-shadow-offset", "0");
                yield return ("sub-back-color", "#B4000000");
                break;
            default:
                yield return ("sub-border-style", "outline-and-shadow");
                yield return ("sub-outline-size", "1.8");
                yield return ("sub-shadow-offset", "0");
                yield return ("sub-back-color", "#AF000000");
                break;
        }
    }

    public void ApplySubtitleSettings(bool save = true)
    {
        if (save) Settings.Save();
        if (_mpv == null) return;
        foreach (var (name, value) in SubtitleOptions())
            _mpv.Set(name, value);
        UpdateSubtitlePosition();
    }

    bool _controlsVisible;
    double _appliedSubPos = 100;

    /// <summary>The overlay calls this as the controls fade in and out.</summary>
    public void SetControlsVisible(bool visible)
    {
        if (_controlsVisible == visible) return;
        _controlsVisible = visible;
        UpdateSubtitlePosition();
    }

    /// <summary>
    /// Like Movies &amp; TV: while the controls are showing, lift the subtitles just above them;
    /// when the controls hide, put them back where the user wants them.
    /// </summary>
    void UpdateSubtitlePosition()
    {
        if (_mpv == null || _overlay == null) return;
        double raise = Settings.SubRaise;
        if (_controlsVisible && !IsIdle && _videoW > 0 && _videoH > 0 && _overlay.ActualHeight > 0)
        {
            double windowW = _overlay.ActualWidth, windowH = _overlay.ActualHeight;
            double aspect = ParseAspect(AspectOverride)
                ?? (_displayW > 0 && _displayH > 0 ? (double)_displayW / _displayH : (double)_videoW / _videoH);
            // The area mpv positions subtitles in: the picture itself, or the whole window when using the bars.
            double frameH = SubsInPicture && Settings.FitMode == "fit" ? Math.Min(windowH, windowW / aspect) : windowH;
            double frameBottom = (windowH + frameH) / 2;
            double overlap = frameBottom - (windowH - OverlayWindow.ControlsHeight);
            if (overlap > 0)
                raise = Math.Max(raise, overlap / frameH * 100 - 3); // mpv already keeps a small bottom margin
        }
        double pos = Math.Round(100 - Math.Clamp(raise, 0, 90));
        if (pos == _appliedSubPos) return;
        _appliedSubPos = pos;
        _mpv.Set("sub-pos", pos.ToString(CultureInfo.InvariantCulture));
    }

    public double SubDelay { get; private set; }

    public void AdjustSubDelay(double delta)
    {
        if (_mpv == null || IsIdle) return;
        if (delta == 0) _mpv.Set("sub-delay", 0);
        else _mpv.Command("add", "sub-delay", delta);
        double shown = delta == 0 ? 0 : Math.Round(SubDelay + delta, 1);
        _overlay?.ShowToast($"Subtitle delay {shown:+0.0;−0.0;0.0} s", "\uE7F0");
    }

    static string YesNo(bool b) => b ? "yes" : "no";

    string HwdecMode() => Settings.SuperResolution || Settings.RtxHdr ? "d3d11va" : "auto-safe";

    readonly List<DateTime> _engineCrashes = new();

    /// <summary>mpv went away on its own: start it again and carry on where the video was.</summary>
    async void OnMpvExited(MpvClient exited)
    {
        if (_closing || exited != _mpv) return;
        var path = CurrentPath;
        double position = Position;
        bool paused = IsPaused;
        var aid = _tracks.FirstOrDefault(t => t.Type == "audio" && t.Selected)?.Id;
        var sid = _tracks.FirstOrDefault(t => t.Type == "sub" && t.Selected)?.Id;
        _mpv = null;
        exited.Dispose();

        _engineCrashes.RemoveAll(t => DateTime.Now - t > TimeSpan.FromMinutes(2));
        _engineCrashes.Add(DateTime.Now);
        if (_engineCrashes.Count > 3)
        {
            _overlay?.ShowEngineProblem("The playback engine keeps stopping. Close and reopen Media Player, or try another file.");
            return;
        }

        // Fresh engine, fresh state.
        IsIdle = true;
        _videoW = _videoH = 0;
        _appliedVf = "";
        _audioLayout = null;
        _overlay?.ShowToast("The playback engine stopped. Restarting…", "\uE72C", 3000);
        if (!await StartEngineAsync() || _mpv == null) return;
        if (path == null || !File.Exists(path)) return;

        if (AspectOverride != "no") _mpv.Set("video-aspect-override", AspectOverride);
        if (_zoomSteps != 0) _mpv.Set("video-zoom", _zoomSteps * ZoomStep);
        _mpv.Set("pause", paused);
        var options = new List<string> { "start=" + position.ToString("0.###", CultureInfo.InvariantCulture) };
        if (aid != null) options.Add($"aid={aid}");
        options.Add(sid != null ? $"sid={sid}" : "sid=no");
        _mpv.Command("loadfile", path, "replace", -1, string.Join(",", options));
        _overlay?.ShowToast("Playback engine restarted", "\uE72C", 2500);
    }

    // ------------------------------------------------------------------ mpv -> UI

    void OnProperty(string name, JsonElement d)
    {
        if (_overlay == null) return;
        switch (name)
        {
            case "pause":
                IsPaused = d.ValueKind == JsonValueKind.True;
                _overlay.SetPaused(IsPaused);
                _media?.SetState(IsIdle, IsPaused);
                _media?.SetTimeline(Position, Duration, force: true);
                break;
            case "time-pos":
                Position = Num(d);
                _media?.SetTimeline(Position, Duration);
                break;
            case "duration":
                Duration = Num(d);
                _preview?.SetFile(Settings.SeekPreviews ? CurrentPath : null, Duration);
                _overlay.SetChapters(Chapters);
                break;
            case "video-aspect-override": // also restored from a resume point
                AspectOverride = AspectLabel(Num(d));
                UpdateSubtitlePosition();
                break;
            case "video-zoom":
                int steps = (int)Math.Round(Num(d) / ZoomStep);
                if (steps != _zoomSteps)
                {
                    _zoomSteps = steps;
                    ApplySubtitleSettings(save: false);
                }
                break;
            case "chapter-list":
                Chapters = Chapter.ParseList(d);
                _overlay.SetChapters(Chapters);
                break;
            case "chapter":
                CurrentChapter = d.ValueKind == JsonValueKind.Number ? d.GetInt32() : -1;
                break;
            case "audio-params":
                var layout = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("channels", out var ch) ? ch.GetString() : null;
                if (layout != null && layout != _audioLayout)
                {
                    _audioLayout = layout;
                    UpdateAudioFilter();
                }
                break;
            case "audio-delay":
                AudioDelay = Num(d);
                _overlay.SetAudioDelay(AudioDelay);
                break;
            case "volume":
                _volume = Num(d);
                _overlay.SetVolume(_volume, _muted);
                break;
            case "mute":
                _muted = d.ValueKind == JsonValueKind.True;
                _overlay.SetVolume(_volume, _muted);
                break;
            case "media-title":
                _mediaTitle = d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                ShowTitle();
                break;
            case "idle-active":
                IsIdle = d.ValueKind == JsonValueKind.True;
                ShowTitle();
                _media?.SetState(IsIdle, IsPaused);
                _overlay.SetIdle(IsIdle);
                UpdateVideoStatus();
                UpdateAudioStatus();
                break;
            case "eof-reached":
                _eof = d.ValueKind == JsonValueKind.True;
                if (_eof)
                {
                    _mpv?.Command("delete-watch-later-config"); // finished: next time start from the beginning
                    if (Settings.AutoPlayNext && NextFile != null)
                        _overlay.ShowUpNext(Path.GetFileNameWithoutExtension(NextFile));
                }
                else
                {
                    _overlay.HideUpNext();
                }
                break;
            case "track-list":
                _tracks = Track.ParseList(d);
                _overlay.SetTracks();
                UpdateAudioStatus();
                break;
            case "video-params":
                _displayW = Int(d, "dw");
                _displayH = Int(d, "dh");
                int w = Int(d, "w"), h = Int(d, "h");
                if (w != _videoW || h != _videoH)
                {
                    _videoW = w;
                    _videoH = h;
                    UpdateVideoFilter();
                    UpdateSubtitlePosition();
                }
                break;
            case "video-out-params":
                _outW = Int(d, "w");
                _outH = Int(d, "h");
                UpdateVideoStatus();
                break;
            case "hwdec-current":
                _hwdec = d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                UpdateVideoStatus();
                break;
            case "audio-out-params":
                _audioOutFormat = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("format", out var f) ? f.GetString() : null;
                UpdateAudioStatus();
                break;
            case "speed":
                _overlay.SetSpeed(Num(d));
                break;
            case "audio-device-list":
                OnAudioDeviceList(d);
                break;
            case "sub-delay":
                SubDelay = Num(d);
                _overlay.SetSubDelay(SubDelay);
                break;
            case "audio-device":
                CurrentAudioDevice = d.ValueKind == JsonValueKind.String ? d.GetString() ?? "auto" : "auto";
                _overlay.SetAudioDevices();
                break;
        }
    }

    void OnMpvEvent(string name, JsonElement ev)
    {
        if (name == "end-file" && ev.TryGetProperty("reason", out var reason) && reason.GetString() == "error")
        {
            var detail = ev.TryGetProperty("file_error", out var fe) ? fe.GetString() : null;
            _overlay?.ShowToast("Couldn't play this file" + (string.IsNullOrEmpty(detail) ? "" : $" ({detail})"), "\uE783", 4000);
        }
        else if (name == "file-loaded")
        {
            _overlay?.Poke();
        }
    }

    static double Num(JsonElement d) => d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;

    static int Int(JsonElement o, string prop) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number
            ? (int)v.GetDouble()
            : 0;

    // ------------------------------------------------------------------ RTX Video Super Resolution / HDR

    /// <summary>
    /// mpv's d3d11vpp filter runs the GPU video processor. With scaling-mode=nvidia the NVIDIA driver applies
    /// RTX Video Super Resolution while scaling; nvidia-true-hdr turns on RTX Video HDR.
    /// We upscale to the monitor's resolution so VSR does the heavy lifting instead of mpv's own scaler.
    /// </summary>
    void UpdateVideoFilter()
    {
        if (_mpv == null) return;
        string vf = "";
        double scale = 1;
        if (_videoW > 0 && _videoH > 0)
        {
            if (Settings.SuperResolution)
            {
                var (mw, mh) = Native.GetMonitorPixelSize(_hwnd);
                scale = Math.Round(Math.Clamp(Math.Min((double)mw / _videoW, (double)mh / _videoH), 1, 4), 2);
                if (scale < 1.05) scale = 1;
            }

            var options = new List<string>();
            if (scale > 1) options.Add(string.Create(CultureInfo.InvariantCulture, $"scale={scale}:scaling-mode=nvidia"));
            if (Settings.RtxHdr) options.Add("nvidia-true-hdr");
            if (options.Count > 0) vf = "d3d11vpp=" + string.Join(":", options);
        }

        _appliedScale = scale;
        if (vf != _appliedVf)
        {
            _appliedVf = vf;
            _mpv.Set("vf", vf);
        }
        UpdateVideoStatus();
    }

    public void ApplyVideoSettings()
    {
        Settings.Save();
        if (_mpv == null) return;
        _mpv.Set("hwdec", HwdecMode());
        _mpv.Set("target-colorspace-hint", Settings.RtxHdr ? "yes" : "auto");
        UpdateVideoFilter();
    }

    public void ApplyColorSettings()
    {
        Settings.Save();
        if (_mpv == null) return;
        _mpv.Set("gamma", Settings.VlcStyleColors ? -10 : 0);
        _mpv.Set("brightness", Settings.VlcStyleColors ? -3 : 0);
        _mpv.Set("saturation", Settings.VlcStyleColors ? -3 : 0);
    }

    public void RefreshStatusChips()
    {
        UpdateVideoStatus();
        UpdateAudioStatus();
    }

    void UpdateVideoStatus()
    {
        string? text = null;
        bool active = false;
        if (!IsIdle && _videoH > 0)
        {
            bool filterOn = _appliedVf.Length > 0;
            bool hw = _hwdec == "d3d11va";
            var source = Resolution(_videoW, _videoH);

            if (Settings.SuperResolution)
            {
                if (_appliedScale <= 1)
                    text = $"{source} · already matches your display";
                else if (_hwdec != null && !hw)
                    text = $"{source} · Super Resolution needs hardware decoding (unsupported codec)";
                else if (filterOn && hw && _outH > _videoH)
                {
                    text = $"RTX Super Resolution · {source} → {Resolution(_outW, _outH)}";
                    active = true;
                }
                else
                    text = "RTX Super Resolution · starting…";
            }
            else
            {
                text = source;
            }

            if (Settings.RtxHdr)
            {
                text += filterOn && hw ? " · RTX HDR" : " · RTX HDR unavailable";
                active |= filterOn && hw;
            }
        }
        VideoStatus = text;
        _overlay?.SetVideoStatus(text, active);
    }

    static string Resolution(int w, int h) =>
        w >= 7600 || h >= 4300 ? "8K" :
        w >= 3800 || h >= 2100 ? "4K" :
        w >= 2500 || h >= 1400 ? "1440p" :
        w >= 1900 || h >= 1000 ? "1080p" :
        w >= 1260 || h >= 700 ? "720p" :
        $"{h}p";

    // ------------------------------------------------------------------ audio (DTS etc.)

    public void ApplyAudioSettings()
    {
        Settings.Save();
        if (_mpv == null) return;
        _mpv.Set("audio-spdif", Settings.Passthrough ? SpdifCodecs : "");
        _mpv.Set("audio-exclusive", Settings.Passthrough);
        UpdateAudioFilter();
        if (!IsIdle) _mpv.Command("ao-reload");
    }

    // ------------------------------------------------------------------ night mode, dialogue boost, audio sync

    // mpv channel layout names -> their channels (ffmpeg order)
    static readonly Dictionary<string, string> ChannelLayouts = new()
    {
        ["mono"] = "fc", ["stereo"] = "fl-fr", ["2.1"] = "fl-fr-lfe", ["3.0"] = "fl-fr-fc", ["3.0(back)"] = "fl-fr-bc",
        ["4.0"] = "fl-fr-fc-bc", ["quad"] = "fl-fr-bl-br", ["quad(side)"] = "fl-fr-sl-sr", ["3.1"] = "fl-fr-fc-lfe",
        ["5.0"] = "fl-fr-fc-bl-br", ["5.0(side)"] = "fl-fr-fc-sl-sr", ["4.1"] = "fl-fr-fc-lfe-bc",
        ["5.1"] = "fl-fr-fc-lfe-bl-br", ["5.1(side)"] = "fl-fr-fc-lfe-sl-sr", ["6.0"] = "fl-fr-fc-bc-sl-sr",
        ["6.1"] = "fl-fr-fc-lfe-bc-sl-sr", ["7.0"] = "fl-fr-fc-bl-br-sl-sr", ["7.1"] = "fl-fr-fc-lfe-bl-br-sl-sr",
        ["7.1(wide)"] = "fl-fr-fc-lfe-bl-br-flc-frc", ["7.1(wide-side)"] = "fl-fr-fc-lfe-flc-frc-sl-sr",
    };

    static readonly HashSet<string> KnownChannels = new()
        { "fl", "fr", "fc", "lfe", "bl", "br", "flc", "frc", "bc", "sl", "sr", "tc", "tfl", "tfc", "tfr", "tbl", "tbc", "tbr", "wl", "wr" };

    string? _audioLayout;
    string _appliedAf = "";

    /// <summary>
    /// Dialogue boost: raise the centre channel (where films put the speech) by about 5 dB; on stereo,
    /// raise what both speakers share. Null when the layout has no way to single out speech.
    /// </summary>
    static string? DialogueFilter(string? layout)
    {
        if (layout == null) return null;
        var channels = (ChannelLayouts.TryGetValue(layout, out var named) ? named : layout).Split('-');
        if (channels.Any(c => !KnownChannels.Contains(c))) return null;
        if (channels is ["fl", "fr"])
            return "lavfi=[pan=stereo|c0=c0+0.35*c1|c1=0.35*c0+c1]";
        int fc = Array.IndexOf(channels, "fc");
        if (fc < 0 || channels.Length < 3) return null;
        var outLayout = string.Join("+", channels.Select(c => c.ToUpperInvariant()));
        var map = string.Join("|", channels.Select((_, i) => i == fc ? $"c{i}=1.8*c{i}" : $"c{i}=c{i}"));
        return $"lavfi=[pan={outLayout}|{map}]";
    }

    string AudioFilterChain()
    {
        if (Settings.Passthrough) return ""; // the receiver decodes: nothing to filter
        var parts = new List<string>();
        if (Settings.DialogueBoost && DialogueFilter(_audioLayout) is { } dialogue) parts.Add(dialogue);
        // Night mode: squash the gap between whispers and explosions, then lift the result.
        if (Settings.NightMode) parts.Add("lavfi=[acompressor=threshold=0.04:ratio=6:attack=8:release=300:makeup=2.5:knee=4]");
        if (parts.Count > 0) parts.Add("lavfi=[alimiter=limit=0.95:level=disabled]"); // never clip
        return string.Join(",", parts);
    }

    public bool DialogueBoostWorks => DialogueFilter(_audioLayout) != null;

    public void UpdateAudioFilter()
    {
        var chain = AudioFilterChain();
        if (_mpv == null || chain == _appliedAf) return;
        _appliedAf = chain;
        _mpv.Set("af", chain);
    }

    public void ApplySoundEffects()
    {
        Settings.Save();
        UpdateAudioFilter();
    }

    public double AudioDelay { get; private set; }

    public void AdjustAudioDelay(double delta)
    {
        if (_mpv == null || IsIdle) return;
        if (delta == 0) _mpv.Set("audio-delay", 0);
        else _mpv.Command("add", "audio-delay", delta);
        double shown = delta == 0 ? 0 : Math.Round(AudioDelay + delta, 2);
        _overlay?.ShowToast($"Audio delay {shown * 1000:+0;−0;0} ms", "\uE767");
    }

    // ------------------------------------------------------------------ recently played

    const int MaxRecent = 12;
    string? _currentPath;

    public string? CurrentPath => IsIdle ? null : _currentPath;

    /// <summary>Recent files that are still there (an unplugged drive's files stay on the list, just hidden).</summary>
    public List<RecentItem> RecentFiles => Settings.Recent.Where(r => File.Exists(r.Path)).Take(8).ToList();

    void AddRecent(string path)
    {
        var list = Settings.Recent;
        var item = list.FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)) ?? new RecentItem { Path = path };
        list.Remove(item);
        list.Insert(0, item);
        item.LastPlayed = DateTime.Now;
        while (list.Count > MaxRecent)
        {
            DeleteThumbnail(list[^1].Path);
            list.RemoveAt(list.Count - 1);
        }
        Settings.Save();
    }

    /// <summary>Note how far the current video got, and snapshot the frame for the start screen.</summary>
    void RememberCurrent()
    {
        if (_mpv == null || IsIdle || _currentPath == null) return;
        var item = Settings.Recent.FirstOrDefault(r => string.Equals(r.Path, _currentPath, StringComparison.OrdinalIgnoreCase));
        if (item == null) return;
        item.Duration = Duration;
        item.Finished = _eof || (Duration > 0 && Duration - Position < Math.Min(60, Duration * 0.03));
        item.Position = item.Finished ? 0 : Position;
        item.LastPlayed = DateTime.Now;
        var thumb = RecentItem.ThumbnailFor(_currentPath);
        // A finished video usually ends on black credits: keep the earlier snapshot if there is one.
        if (!item.Finished || !File.Exists(thumb))
        {
            try
            {
                Directory.CreateDirectory(AppSettings.ThumbnailFolder);
                _mpv.Command("screenshot-to-file", thumb, "video"); // runs before any later command, e.g. loadfile or quit
            }
            catch (IOException) { }
        }
        Settings.Save();
    }

    static void DeleteThumbnail(string path)
    {
        try { File.Delete(RecentItem.ThumbnailFor(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void RemoveRecent(string path)
    {
        Settings.Recent.RemoveAll(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
        DeleteThumbnail(path);
        Settings.Save();
    }

    public void ClearRecent()
    {
        foreach (var r in Settings.Recent) DeleteThumbnail(r.Path);
        Settings.Recent.Clear();
        Settings.Save();
    }

    /// <summary>Back to the start screen (and its recently played list).</summary>
    public void CloseVideo()
    {
        if (_mpv == null || IsIdle) return;
        RememberCurrent();
        if (!_eof && Settings.ResumePlayback) _mpv.Command("write-watch-later-config");
        _mpv.Command("stop");
        _playlist = new List<string>();
        _playlistIndex = -1;
        _currentPath = null;
        UpdatePlaylistUi();
    }

    public void ShowInFolder()
    {
        var path = CurrentPath;
        if (path == null || !File.Exists(path)) return;
        try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Exception) { }
    }

    // ------------------------------------------------------------------ aspect ratio, fit / fill / stretch, zoom

    /// <summary>mpv's video-aspect-override: "no" (as the video says) or a ratio such as "16:9".</summary>
    public string AspectOverride { get; private set; } = "no";
    int _zoomSteps; // each step is about 10%
    public int ZoomPercent => (int)Math.Round(Math.Pow(2, _zoomSteps * ZoomStep) * 100);
    const double ZoomStep = 0.1375; // log2(1.1)

    /// <summary>Subtitles can follow the picture only while the whole picture is on screen.</summary>
    bool SubsInPicture => Settings.SubInPicture && Settings.FitMode != "fill" && _zoomSteps <= 0;

    static double? ParseAspect(string value)
    {
        var parts = value.Split(':');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var h) && h > 0)
            return w / h;
        return null;
    }

    public static readonly string[] AspectChoices = { "4:3", "16:9", "1.85:1", "2.39:1" };

    static string AspectLabel(double ratio)
    {
        if (ratio <= 0) return "no";
        foreach (var choice in AspectChoices)
            if (Math.Abs(ParseAspect(choice)!.Value - ratio) < 0.01) return choice;
        return ratio.ToString("0.##", CultureInfo.InvariantCulture) + ":1";
    }

    public void SetAspect(string value)
    {
        if (_mpv == null || IsIdle) return;
        AspectOverride = value;
        _mpv.Set("video-aspect-override", value);
        UpdateSubtitlePosition();
        _overlay?.ShowToast(value == "no" ? "Aspect ratio: as the video says" : $"Aspect ratio {value}", "\uE799");
    }

    public void SetFitMode(string mode)
    {
        Settings.FitMode = mode;
        Settings.Save();
        if (_mpv == null) return;
        _mpv.Set("keepaspect", mode != "stretch");
        _mpv.Set("panscan", mode == "fill" ? 1.0 : 0.0);
        ApplySubtitleSettings(save: false);
        _overlay?.ShowToast(mode switch
        {
            "fill" => "Fill the window (crops the edges)",
            "stretch" => "Stretch to the window",
            _ => "Fit the whole picture",
        }, "\uE740");
    }

    public void ChangeZoom(int steps)
    {
        if (_mpv == null || IsIdle) return;
        _zoomSteps = steps == 0 ? 0 : Math.Clamp(_zoomSteps + steps, -7, 10);
        _mpv.Set("video-zoom", _zoomSteps * ZoomStep);
        ApplySubtitleSettings(save: false);
        _overlay?.ShowToast($"Zoom {ZoomPercent}%", steps < 0 ? "\uE71F" : "\uE8A3");
    }

    // ------------------------------------------------------------------ seek bar previews

    public void RequestSeekPreview(double time)
    {
        if (!Settings.SeekPreviews || IsIdle || CurrentPath == null) return;
        _preview?.SetFile(CurrentPath, Duration);
        _preview?.Request(time);
    }

    public double? PreviewSlot(double time) => _preview?.SlotStart(time);

    public void SetSeekPreviews(bool on)
    {
        Settings.SeekPreviews = on;
        Settings.Save();
        if (!on) _preview?.SetFile(null, 0);
    }

    // ------------------------------------------------------------------ screenshots

    public static string ScreenshotFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Media Player");

    string? _lastScreenshot;

    /// <summary>Saves the current frame, with subtitles, as a PNG in Pictures\Media Player.</summary>
    public async void TakeScreenshot()
    {
        if (_mpv == null || IsIdle) return;
        var mpv = _mpv;
        string path;
        try
        {
            Directory.CreateDirectory(ScreenshotFolder);
            var name = Path.GetFileNameWithoutExtension(CurrentPath ?? _mediaTitle ?? "Screenshot");
            foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
            var stamp = TimeSpan.FromSeconds(Math.Max(0, Position)).ToString(@"h\.mm\.ss");
            path = Path.Combine(ScreenshotFolder, $"{name} {stamp}.png");
            for (int n = 2; File.Exists(path); n++)
                path = Path.Combine(ScreenshotFolder, $"{name} {stamp} ({n}).png");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _overlay?.ShowToast("Couldn't save the screenshot", "\uE783", 3000);
            return;
        }
        mpv.Set("screenshot-format", "png");
        await mpv.CommandAsync("screenshot-to-file", path, "subtitles");
        mpv.Set("screenshot-format", "jpg"); // back to JPEG for the start screen's snapshots
        if (File.Exists(path))
        {
            _lastScreenshot = path;
            _overlay?.ShowToast("Screenshot saved to Pictures › Media Player", "\uE722", 2500);
        }
        else
        {
            _overlay?.ShowToast("Couldn't save the screenshot", "\uE783", 3000);
        }
    }

    public void OpenScreenshotFolder()
    {
        try
        {
            Directory.CreateDirectory(ScreenshotFolder);
            if (_lastScreenshot != null && File.Exists(_lastScreenshot))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_lastScreenshot}\"");
            else
                System.Diagnostics.Process.Start("explorer.exe", $"\"{ScreenshotFolder}\"");
        }
        catch (Exception) { }
    }

    // ------------------------------------------------------------------ always on top & mini player

    bool _mini;
    Rect _preMiniBounds;
    WindowState _preMiniState;
    public bool IsMini => _mini;

    void ApplyTopmost()
    {
        bool top = _mini || Settings.AlwaysOnTop;
        Topmost = top;
        if (_overlay != null) _overlay.Topmost = top;
    }

    public void SetAlwaysOnTop(bool on)
    {
        Settings.AlwaysOnTop = on;
        Settings.Save();
        ApplyTopmost();
        _overlay?.ShowToast(on ? "Always on top" : "Not on top", "\uE718");
    }

    /// <summary>A small window in the corner of the screen that stays on top, like Movies &amp; TV's mini view.</summary>
    public void ToggleMini()
    {
        if (_fullscreen) ToggleFullscreen();
        if (!_mini)
        {
            _preMiniBounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            _preMiniState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
            _mini = true;
            _overlay?.ClosePanels();
            WindowState = WindowState.Normal;
            MinWidth = 320;
            MinHeight = 200;

            // Size the picture area to the video's shape, 480 wide, plus the window frame.
            double aspect = ParseAspect(AspectOverride)
                ?? (_displayW > 0 && _displayH > 0 ? (double)_displayW / _displayH : 16.0 / 9);
            var content = (FrameworkElement)Content;
            double frameW = Math.Max(0, ActualWidth - content.ActualWidth);
            double frameH = Math.Max(0, ActualHeight - content.ActualHeight);
            Width = 480 + frameW;
            Height = Math.Round(480 / Math.Clamp(aspect, 1.0, 2.8)) + frameH;

            var (l, t, r, b) = Native.GetWorkArea(_hwnd);
            var toDip = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? System.Windows.Media.Matrix.Identity;
            var bottomRight = toDip.Transform(new Point(r, b));
            Left = bottomRight.X - Width - 16;
            Top = bottomRight.Y - Height - 16;
        }
        else
        {
            _mini = false;
            MinWidth = 560;
            MinHeight = 340;
            Left = _preMiniBounds.Left;
            Top = _preMiniBounds.Top;
            Width = _preMiniBounds.Width;
            Height = _preMiniBounds.Height;
            WindowState = _preMiniState;
        }
        ApplyTopmost();
        _overlay?.SetMini(_mini);
        SyncOverlay();
        UpdateSubtitlePosition();
    }

    // ------------------------------------------------------------------ chapters

    public IReadOnlyList<Chapter> Chapters { get; private set; } = Array.Empty<Chapter>();
    public int CurrentChapter { get; private set; } = -1;

    public void JumpChapter(int delta)
    {
        if (_mpv == null || IsIdle) return;
        if (Chapters.Count == 0)
        {
            _overlay?.ShowToast("This video has no chapters");
            return;
        }
        int current = Math.Max(CurrentChapter, 0);
        // Like mpv: going back more than a few seconds into a chapter restarts it.
        int target = delta > 0 ? current + 1
            : CurrentChapter >= 0 && Position - Chapters[current].Time > 5 ? current : current - 1;
        if (target >= Chapters.Count)
        {
            _overlay?.ShowToast("This is the last chapter");
            return;
        }
        target = Math.Max(target, 0);
        SeekToChapter(target);
    }

    public void SeekToChapter(int index)
    {
        if (_mpv == null || index < 0 || index >= Chapters.Count) return;
        _mpv.Set("chapter", index);
        _overlay?.ShowToast($"{index + 1}. {Chapters[index].Title}", "\uE8FD");
    }

    public IReadOnlyList<AudioDevice> AudioDevices => _audioDevices;
    public string CurrentAudioDevice { get; private set; } = "auto";
    List<AudioDevice> _audioDevices = new();

    void OnAudioDeviceList(JsonElement list)
    {
        var devices = new List<AudioDevice>();
        if (list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                var description = item.TryGetProperty("description", out var ds) ? ds.GetString() : null;
                // "auto" plus the Windows (WASAPI) endpoints; skip other backends such as OpenAL.
                if (name == null || !(name == "auto" || name.StartsWith("wasapi/", StringComparison.Ordinal))) continue;
                devices.Add(new AudioDevice(name, name == "auto" ? "Default device" : description ?? name));
            }
        }
        _audioDevices = devices;

        // Use the saved device when it's plugged in; otherwise fall back to the Windows default
        // (without forgetting the choice, so it comes back when the device does).
        var wanted = devices.Any(dv => dv.Name == Settings.AudioDevice) ? Settings.AudioDevice : "auto";
        if (_mpv != null && wanted != CurrentAudioDevice)
        {
            CurrentAudioDevice = wanted;
            _mpv.Set("audio-device", wanted);
        }
        _overlay?.SetAudioDevices();
    }

    public void SelectAudioDevice(string name)
    {
        Settings.AudioDevice = name;
        Settings.Save();
        CurrentAudioDevice = name;
        _mpv?.Set("audio-device", name);
        var label = _audioDevices.FirstOrDefault(dv => dv.Name == name)?.Description ?? name;
        _overlay?.ShowToast(name == "auto" ? "Sound: Windows default device" : $"Sound: {label}", "\uE7F5", 1800);
        _overlay?.SetAudioDevices();
    }

    void UpdateAudioStatus()
    {
        var track = _tracks.FirstOrDefault(t => t.Type == "audio" && t.Selected);
        string? text = null;
        IsBitstreaming = false;
        if (!IsIdle && track != null)
        {
            IsBitstreaming = _audioOutFormat?.StartsWith("spdif", StringComparison.OrdinalIgnoreCase) == true;
            text = $"{track.AudioFormat} · " + (IsBitstreaming ? "Bitstream to receiver" : "Decoded on PC");
        }
        AudioStatus = text;
        _overlay?.SetAudioStatus(text, IsBitstreaming);
    }

    // ------------------------------------------------------------------ commands (UI -> mpv)

    // ------------------------------------------------------------------ playlist (folder / dropped files)

    static readonly HashSet<string> AudioOnlyExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mka", ".dts", ".ac3", ".eac3", ".thd", ".flac" };

    List<string> _playlist = new();
    int _playlistIndex = -1;

    public string? NextFile => _playlistIndex >= 0 && _playlistIndex + 1 < _playlist.Count ? _playlist[_playlistIndex + 1] : null;
    public string? PreviousFile => _playlistIndex > 0 ? _playlist[_playlistIndex - 1] : null;

    string? _mediaTitle;
    MediaSession? _media;

    void ShowTitle()
    {
        var title = IsIdle ? null : _mediaTitle;
        Title = string.IsNullOrEmpty(title) ? "Media Player" : $"{title} – Media Player";
        _overlay?.SetTitle(title);
        UpdateMediaItem();
    }

    void UpdateMediaItem()
    {
        if (_media == null || IsIdle) return;
        var folder = _playlistIndex >= 0 && _playlistIndex < _playlist.Count
            ? Path.GetFileName(Path.GetDirectoryName(_playlist[_playlistIndex]))
            : null;
        _media.SetItem(_mediaTitle, _playlist.Count > 1 ? $"{folder} · {_playlistIndex + 1} of {_playlist.Count}" : folder,
            PreviousFile != null, NextFile != null);
        _media.SetState(IsIdle, IsPaused);
    }

    void OnMediaButton(Windows.Media.SystemMediaTransportControlsButton button)
    {
        switch (button)
        {
            // Set the state rather than toggling, so a repeated or doubled request can't flip it back.
            case Windows.Media.SystemMediaTransportControlsButton.Play:
                if (_eof) TogglePause(); // at the end: start over
                else _mpv?.Set("pause", false);
                break;
            case Windows.Media.SystemMediaTransportControlsButton.Pause:
                _mpv?.Set("pause", true);
                break;
            case Windows.Media.SystemMediaTransportControlsButton.Next:
                PlayNext();
                break;
            case Windows.Media.SystemMediaTransportControlsButton.Previous:
                PlayPrevious();
                break;
        }
    }

    public void Open(string path) => OpenFiles(new[] { path });

    /// <summary>
    /// One file: play it, with the other videos in its folder (in Explorer's order) as previous/next.
    /// Several files: play them in name order.
    /// </summary>
    public void OpenFiles(IReadOnlyList<string> paths)
    {
        var files = paths.Where(File.Exists).Select(Path.GetFullPath).ToList();
        if (files.Count == 0)
        {
            if (paths.Count > 0) _overlay?.ShowToast("Couldn't find that file", "\uE783", 3000);
            return;
        }
        if (_mpv == null)
        {
            _pendingOpen = files;
            return;
        }

        if (files.Count == 1)
        {
            _playlist = FolderPlaylist(files[0]);
            _playlistIndex = _playlist.FindIndex(f => string.Equals(f, files[0], StringComparison.OrdinalIgnoreCase));
            if (_playlistIndex < 0)
            {
                _playlist = files;
                _playlistIndex = 0;
            }
        }
        else
        {
            files.Sort(Native.NaturalComparer.Instance);
            _playlist = files;
            _playlistIndex = 0;
        }
        PlayCurrent();
    }

    static List<string> FolderPlaylist(string file)
    {
        try
        {
            var dir = Path.GetDirectoryName(file)!;
            bool audioOnly = AudioOnlyExtensions.Contains(Path.GetExtension(file));
            var list = Directory.EnumerateFiles(dir)
                .Where(f =>
                {
                    var ext = Path.GetExtension(f);
                    return VideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
                           && (audioOnly || !AudioOnlyExtensions.Contains(ext));
                })
                .ToList();
            list.Sort(Native.NaturalComparer.Instance);
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<string> { file };
        }
    }

    public void PlayNext()
    {
        if (NextFile == null) return;
        _playlistIndex++;
        PlayCurrent();
    }

    public void PlayPrevious()
    {
        if (PreviousFile == null) return;
        _playlistIndex--;
        PlayCurrent();
    }

    void PlayCurrent()
    {
        if (_mpv == null || _playlistIndex < 0 || _playlistIndex >= _playlist.Count) return;
        var path = _playlist[_playlistIndex];
        _overlay?.HideUpNext();
        RememberCurrent();
        if (!IsIdle && !_eof && Settings.ResumePlayback)
            _mpv.Command("write-watch-later-config");
        // Aspect ratio and zoom are per video (a saved resume point brings them back).
        AspectOverride = "no";
        _zoomSteps = 0;
        _mpv.Set("video-aspect-override", "no");
        _mpv.Set("video-zoom", 0);

        // Drop the previous video's filter; the new one is sized once the new video's resolution is known.
        _videoW = _videoH = 0;
        _appliedVf = "";
        _mpv.Set("vf", "");
        // Fresh automatic track choice for every file (a saved resume point can still override it).
        ApplyLanguageSettings();
        _mpv.Set("pause", false);
        _mpv.Command("loadfile", path, "replace");
        _currentPath = path;
        AddRecent(path);
        ApplySubtitleSettings(save: false);
        UpdatePlaylistUi();
        if (!IsActive) Activate();
    }

    void UpdatePlaylistUi()
    {
        UpdateMediaItem();
        _overlay?.SetPlaylist(
            PreviousFile == null ? null : Path.GetFileNameWithoutExtension(PreviousFile),
            NextFile == null ? null : Path.GetFileNameWithoutExtension(NextFile),
            _playlist.Count > 1 ? $"{_playlistIndex + 1} of {_playlist.Count}" : null);
    }

    public void SetAutoPlayNext(bool on)
    {
        Settings.AutoPlayNext = on;
        Settings.Save();
    }

    // ------------------------------------------------------------------ preferred languages

    /// <summary>"en" -> "en,eng" (plus the bibliographic code where it differs, e.g. "de,deu,ger").</summary>
    static string LanguageCodes(string twoLetter)
    {
        if (string.IsNullOrEmpty(twoLetter)) return "";
        var codes = new List<string> { twoLetter };
        try
        {
            var three = new CultureInfo(twoLetter).ThreeLetterISOLanguageName;
            if (!string.IsNullOrEmpty(three) && three != twoLetter) codes.Add(three);
            codes.AddRange(Track.BibliographicCodesFor(three));
        }
        catch (CultureNotFoundException) { }
        return string.Join(",", codes.Distinct());
    }

    void SetLanguageList(string option, string codes)
    {
        if (codes.Length == 0)
            _mpv?.Command("change-list", option, "clr", ""); // empty list, not a list holding ""
        else
            _mpv?.Set(option, codes);
    }

    public void ApplyLanguageSettings()
    {
        Settings.Save();
        if (_mpv == null) return;
        SetLanguageList("alang", LanguageCodes(Settings.AudioLanguage));
        SetLanguageList("slang", LanguageCodes(Settings.SubtitleLanguage));
        _mpv.Set("aid", "auto");
        switch (Settings.SubtitleMode)
        {
            case "off":
                _mpv.Set("sid", "no");
                break;
            case "foreign": // only forced subs when the audio is already in my language; full subs otherwise
                _mpv.Set("sid", "auto");
                _mpv.Set("subs-with-matching-audio", "forced");
                _mpv.Set("subs-fallback", "no");
                _mpv.Set("subs-fallback-forced", "always");
                break;
            case "always":
                _mpv.Set("sid", "auto");
                _mpv.Set("subs-with-matching-audio", "yes");
                _mpv.Set("subs-fallback", "yes");
                _mpv.Set("subs-fallback-forced", "yes");
                break;
            default: // let the video decide (mpv's defaults)
                _mpv.Set("sid", "auto");
                _mpv.Set("subs-with-matching-audio", "yes");
                _mpv.Set("subs-fallback", "default");
                _mpv.Set("subs-fallback-forced", "yes");
                break;
        }
    }

    /// <summary>Files handed over by a second launch (e.g. double-clicking a video while we're open).</summary>
    readonly List<string> _forwarded = new();
    DispatcherTimer? _forwardTimer;

    public void OpenFromOtherInstance(string[] files)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = _fullscreen ? WindowState.Maximized : WindowState.Normal;
        Activate();
        Topmost = true; // nudge to the front, then back to normal
        Topmost = false;
        if (files.Length == 0) return;

        // Explorer launches one process per file when several are opened at once: gather them into one playlist.
        _forwarded.AddRange(files);
        if (_forwardTimer == null)
        {
            _forwardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _forwardTimer.Tick += (_, _) =>
            {
                _forwardTimer.Stop();
                var batch = _forwarded.ToList();
                _forwarded.Clear();
                OpenFiles(batch);
            };
        }
        _forwardTimer.Stop();
        _forwardTimer.Start();
    }

    public void ShowOpenDialog()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open video",
            Filter = "Videos|" + string.Join(";", VideoExtensions.Select(x => "*" + x)) + "|All files|*.*",
        };
        if (dlg.ShowDialog(this) == true)
            Open(dlg.FileName);
    }

    public void AddSubtitleFile(string? path = null)
    {
        if (_mpv == null || IsIdle) return;
        if (path == null)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Add subtitle file",
                Filter = "Subtitles|" + string.Join(";", SubtitleExtensions.Select(x => "*" + x)) + "|All files|*.*",
            };
            if (dlg.ShowDialog(this) != true) return;
            path = dlg.FileName;
        }
        _mpv.Command("sub-add", path, "select");
    }

    public void TogglePause()
    {
        if (_mpv == null || IsIdle) return;
        if (_eof && IsPaused)
        {
            _mpv.Command("seek", 0, "absolute");
            _mpv.Set("pause", false);
            return;
        }
        _mpv.Command("cycle", "pause");
    }

    public void SeekRelative(double seconds)
    {
        if (_mpv == null || IsIdle) return;
        _mpv.Command("seek", seconds, "relative");
        _overlay?.ShowToast(seconds < 0 ? $"−{-seconds:0} s" : $"+{seconds:0} s", seconds < 0 ? "\uED3C" : "\uED3D");
    }

    public void SeekAbsolute(double seconds, bool exact)
    {
        if (_mpv == null || IsIdle) return;
        Position = seconds;
        _mpv.Command("seek", seconds, exact ? "absolute+exact" : "absolute+keyframes");
    }

    public void SetVolume(double volume, bool toast = false)
    {
        volume = Math.Clamp(Math.Round(volume), 0, 100);
        _volume = volume;
        Settings.Volume = volume;
        if (_muted && volume > 0) SetMuted(false);
        _mpv?.Set("volume", volume);
        _overlay?.SetVolume(_volume, _muted);
        if (toast) _overlay?.ShowToast($"Volume {volume:0}", VolumeGlyph(volume, _muted));
        if (IsBitstreaming && toast) _overlay?.ShowToast("Bitstreaming — use your receiver's volume", "\uE7F5", 2500);
    }

    public void ChangeVolume(double delta) => SetVolume(_volume + delta, toast: true);

    public void ToggleMute()
    {
        SetMuted(!_muted);
        _overlay?.ShowToast(_muted ? "Muted" : $"Volume {_volume:0}", VolumeGlyph(_volume, _muted));
    }

    void SetMuted(bool muted)
    {
        _muted = muted;
        Settings.Muted = muted;
        _mpv?.Set("mute", muted);
        _overlay?.SetVolume(_volume, _muted);
    }

    public static string VolumeGlyph(double volume, bool muted) =>
        muted ? "\uE74F" : volume <= 0 ? "\uE992" : volume < 34 ? "\uE993" : volume < 67 ? "\uE994" : "\uE995";

    public void SelectTrack(string property, long? id) => _mpv?.Set(property, id.HasValue ? id.Value : (object)"no");

    void CycleTrack(string type)
    {
        if (_mpv == null || IsIdle) return;
        var list = _tracks.Where(t => t.Type == type).ToList();
        if (list.Count == 0)
        {
            _overlay?.ShowToast(type == "audio" ? "No audio tracks" : "No subtitles");
            return;
        }
        int current = list.FindIndex(t => t.Selected);
        if (type == "sub")
        {
            // Off -> 1 -> 2 -> ... -> Off
            int next = current + 1;
            if (next >= list.Count)
            {
                SelectTrack("sid", null);
                _overlay?.ShowToast("Subtitles off", "\uE7F0");
                return;
            }
            SelectTrack("sid", list[next].Id);
            _overlay?.ShowToast($"Subtitles: {list[next].DisplayName}", "\uE7F0");
        }
        else
        {
            var next = list[(current + 1) % list.Count];
            SelectTrack("aid", next.Id);
            _overlay?.ShowToast($"{next.DisplayName} · {next.AudioFormat}", "\uE7F5");
        }
    }

    public void SetSpeed(double speed) => _mpv?.Set("speed", speed);

    public void SetResume(bool on)
    {
        Settings.ResumePlayback = on;
        Settings.Save();
        _mpv?.Set("resume-playback", on);
    }

    public void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _stateBeforeFullscreen = WindowState;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            _fullscreen = true;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _stateBeforeFullscreen == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            _fullscreen = false;
        }
        _overlay?.SetFullscreen(_fullscreen);
    }

    public void ActivateIfNeeded()
    {
        if (!IsActive) Activate();
    }

    // ------------------------------------------------------------------ window plumbing

    void SyncOverlay()
    {
        if (_overlay == null || _overlay.Handle == IntPtr.Zero || _host.Hwnd == IntPtr.Zero) return;
        if (WindowState == WindowState.Minimized) return;
        if (!Native.GetWindowRect(_host.Hwnd, out var r)) return;
        Native.SetWindowPos(_overlay.Handle, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control);

        // With Windows media controls active, Windows delivers the media keys to us through them
        // (even while focused); handling them here as well would act on each press twice.
        if (_media != null && key is Key.MediaPlayPause or Key.MediaNextTrack or Key.MediaPreviousTrack or Key.MediaStop)
            return;

        switch (key)
        {
            case Key.Space or Key.K or Key.MediaPlayPause:
                TogglePause();
                break;
            case Key.Left:
                SeekRelative(ctrl ? -30 : -5);
                break;
            case Key.Right:
                SeekRelative(ctrl ? 30 : 5);
                break;
            case Key.J:
                SeekRelative(-10);
                break;
            case Key.L:
                SeekRelative(30);
                break;
            case Key.Up:
                ChangeVolume(5);
                break;
            case Key.Down:
                ChangeVolume(-5);
                break;
            case Key.M or Key.VolumeMute:
                ToggleMute();
                break;
            case Key.F or Key.F11:
                ToggleFullscreen();
                break;
            case Key.Return when mods.HasFlag(ModifierKeys.Alt):
                ToggleFullscreen();
                break;
            case Key.Escape:
                if (_overlay?.ClosePanels() == true) break;
                if (_fullscreen) ToggleFullscreen();
                else if (_mini) ToggleMini();
                break;
            case Key.S when ctrl:
                TakeScreenshot();
                break;
            case Key.T:
                SetAlwaysOnTop(!Settings.AlwaysOnTop);
                break;
            case Key.I:
                ToggleMini();
                break;
            case Key.O:
                ShowOpenDialog();
                break;
            case Key.A:
                CycleTrack("audio");
                break;
            case Key.S or Key.C:
                CycleTrack("sub");
                break;
            case Key.N or Key.MediaNextTrack:
                if (NextFile != null) PlayNext();
                else _overlay?.ShowToast("This is the last video in the folder");
                break;
            case Key.P or Key.MediaPreviousTrack:
                if (PreviousFile != null) PlayPrevious();
                else _overlay?.ShowToast("This is the first video in the folder");
                break;
            case Key.Z:
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) AdjustAudioDelay(-0.05);
                else AdjustSubDelay(-0.1);
                break;
            case Key.X:
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) AdjustAudioDelay(0.05);
                else AdjustSubDelay(0.1);
                break;
            case Key.OemPlus or Key.Add when ctrl:
                ChangeZoom(1);
                break;
            case Key.OemMinus or Key.Subtract when ctrl:
                ChangeZoom(-1);
                break;
            case Key.D0 or Key.NumPad0 when ctrl:
                ChangeZoom(0);
                break;
            case Key.PageDown:
                JumpChapter(1);
                break;
            case Key.PageUp:
                JumpChapter(-1);
                break;
            case Key.OemPeriod:
                if (!IsIdle) _mpv?.Command("frame-step");
                break;
            case Key.OemComma:
                if (!IsIdle) _mpv?.Command("frame-back-step");
                break;
            default:
                return;
        }
        e.Handled = true;
        _overlay?.Poke();
    }

    void RestoreWindowPlacement()
    {
        var s = Settings;
        if (s.WindowWidth < MinWidth || s.WindowHeight < MinHeight) return;
        // Only reuse the saved spot if a good part of it is still on a connected screen.
        var saved = new Rect(s.WindowLeft, s.WindowTop, s.WindowWidth, s.WindowHeight);
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var visible = Rect.Intersect(saved, screen);
        if (visible.IsEmpty || visible.Width < 200 || visible.Height < 120) return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = s.WindowLeft;
        Top = s.WindowTop;
        Width = s.WindowWidth;
        Height = s.WindowHeight;
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    void SaveWindowPlacement()
    {
        // RestoreBounds is the normal (not maximized / full screen) size and position.
        var r = _mini ? _preMiniBounds
            : WindowState == WindowState.Normal && !_fullscreen ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (r.IsEmpty || r.Width < MinWidth || r.Height < MinHeight) return;
        Settings.WindowLeft = r.Left;
        Settings.WindowTop = r.Top;
        Settings.WindowWidth = r.Width;
        Settings.WindowHeight = r.Height;
        Settings.WindowMaximized = _mini ? _preMiniState == WindowState.Maximized
            : _fullscreen ? _stateBeforeFullscreen == WindowState.Maximized : WindowState == WindowState.Maximized;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_closing) SaveWindowPlacement();
        if (_closing || _mpv == null)
        {
            Settings.Save();
            return;
        }

        e.Cancel = true;
        _preview?.Dispose();
        RememberCurrent(); // snapshot for the start screen, before mpv quits
        _closing = true;
        var mpv = _mpv;
        _mpv = null;
        await mpv.QuitAsync(saveWatchLater: Settings.ResumePlayback && !IsIdle && !_eof);
        mpv.Dispose();
        Settings.Save();
        Close();
    }
}
