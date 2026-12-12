using System.IO;
using System.Windows.Media.Imaging;

namespace ReelPlayer;

/// <summary>
/// Thumbnails for the seek bar: a second, hidden mpv (no window, no sound) opens the same file,
/// jumps to the nearest keyframe and saves a small 320-pixel frame. Frames are cached per time slot.
/// Everything runs on the UI thread; mpv does the heavy lifting in its own process.
/// </summary>
sealed class SeekPreview : IDisposable
{
    readonly string _mpvPath;
    readonly string _folder = Path.Combine(Path.GetTempPath(), "MediaPlayer-previews", Environment.ProcessId.ToString());
    readonly Dictionary<int, BitmapSource> _cache = new();
    MpvClient? _mpv;
    Task<bool>? _starting;
    string? _file, _loadedFile;
    double _duration;
    double? _wanted;
    bool _busy, _failed;
    int _shot;
    TaskCompletionSource? _restarted, _loaded;

    /// <summary>(time slot start, frame): raised on the UI thread when a frame is ready.</summary>
    public event Action<double, BitmapSource>? Ready;

    public SeekPreview(string mpvPath) => _mpvPath = mpvPath;

    double Slot => Math.Max(2, _duration / 200);

    public double SlotStart(double time) => Math.Floor(time / Slot) * Slot;

    public void SetFile(string? path, double duration)
    {
        if (path == _file && Math.Abs(duration - _duration) < 0.5) return;
        if (path != _file) _cache.Clear();
        _file = path;
        _duration = duration;
        _wanted = null;
    }

    /// <summary>Ask for the frame near <paramref name="time"/>; the newest request wins.</summary>
    public void Request(double time)
    {
        if (_file == null || _duration <= 0 || _failed) return;
        int slot = (int)Math.Floor(time / Slot);
        if (_cache.TryGetValue(slot, out var cached))
        {
            _wanted = null;
            Ready?.Invoke(slot * Slot, cached);
            return;
        }
        _wanted = time;
        if (!_busy) _ = PumpAsync();
    }

    async Task PumpAsync()
    {
        _busy = true;
        try
        {
            while (_wanted is double time && _file != null)
            {
                _wanted = null;
                int slot = (int)Math.Floor(time / Slot);
                if (_cache.ContainsKey(slot)) continue;
                var frame = await GrabAsync(slot * Slot + Slot / 2);
                if (frame == null) continue;
                _cache[slot] = frame;
                Ready?.Invoke(slot * Slot, frame);
            }
        }
        finally
        {
            _busy = false;
        }
    }

    Task<bool> EnsureStartedAsync() => _starting ??= StartAsync();

    async Task<bool> StartAsync()
    {
        try
        {
            Directory.CreateDirectory(_folder);
            var mpv = new MpvClient();
            mpv.EventReceived += (name, _) =>
            {
                if (name == "playback-restart") _restarted?.TrySetResult();
                else if (name == "file-loaded") _loaded?.TrySetResult();
                else if (name == "end-file") _loaded?.TrySetResult();
            };
            await mpv.StartAsync(_mpvPath, IntPtr.Zero, new[]
            {
                "--no-config", "--load-scripts=no", "--terminal=no", "--idle=yes", "--vo=null", "--ao=null",
                "--aid=no", "--sid=no", "--pause=yes", "--keep-open=yes", "--media-controls=no",
                "--hwdec=auto-copy", "--vf=lavfi=[scale=320:-2]", "--hr-seek=no", "--vd-lavc-skiploopfilter=all",
                "--screenshot-format=jpg", "--screenshot-jpeg-quality=80", "--screenshot-high-bit-depth=no",
                "--resume-playback=no", "--save-position-on-quit=no", "--cache=no", "--ytdl=no",
            });
            _mpv = mpv;
            return true;
        }
        catch (Exception)
        {
            _failed = true; // previews are a nicety: never get in the way of playback
            return false;
        }
    }

    async Task<BitmapSource?> GrabAsync(double time)
    {
        if (!await EnsureStartedAsync() || _mpv == null || _file == null) return null;
        try
        {
            if (_loadedFile != _file)
            {
                _loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _mpv.Command("loadfile", _file, "replace");
                await Task.WhenAny(_loaded.Task, Task.Delay(5000));
                _loadedFile = _file;
            }
            _restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _mpv.Command("seek", time, "absolute+keyframes");
            if (await Task.WhenAny(_restarted.Task, Task.Delay(3000)) != _restarted.Task) return null;

            var path = Path.Combine(_folder, $"{_shot++}.jpg");
            await _mpv.CommandAsync("screenshot-to-file", path, "video");
            if (!File.Exists(path)) return null;
            var bitmap = new BitmapImage();
            using (var stream = File.OpenRead(path))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
            }
            bitmap.Freeze();
            File.Delete(path);
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        try
        {
            _mpv?.Command("quit");
            _mpv?.Dispose();
        }
        catch (Exception) { }
        try { Directory.Delete(_folder, recursive: true); }
        catch (Exception) { }
    }
}
