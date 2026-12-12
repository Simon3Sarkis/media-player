using System.IO;
using System.Windows;
using Windows.Media;
using Windows.Storage.Streams;

namespace ReelPlayer;

/// <summary>
/// Connects the player to Windows' media controls: the keyboard's play/pause/next/previous keys
/// (even when the window isn't focused), the volume flyout, the lock screen and the media panel
/// in Quick Settings, with the title, a seek bar and the previous/next buttons.
/// </summary>
sealed class MediaSession
{
    readonly SystemMediaTransportControls _smtc;
    double _sentPosition = -10, _sentDuration = -1;

    public event Action<SystemMediaTransportControlsButton>? ButtonPressed;
    public event Action<double>? SeekRequested;

    MediaSession(SystemMediaTransportControls smtc)
    {
        _smtc = smtc;
        _smtc.IsEnabled = false;
        _smtc.IsPlayEnabled = true;
        _smtc.IsPauseEnabled = true;
        _smtc.IsStopEnabled = false;
        // Raised on a background thread: callers marshal to the UI thread.
        _smtc.ButtonPressed += (_, e) => ButtonPressed?.Invoke(e.Button);
        _smtc.PlaybackPositionChangeRequested += (_, e) => SeekRequested?.Invoke(e.RequestedPlaybackPosition.TotalSeconds);
    }

    /// <summary>Null when Windows doesn't offer media controls (e.g. some Server or N editions).</summary>
    public static MediaSession? TryCreate(IntPtr hwnd)
    {
        try
        {
            return new MediaSession(SystemMediaTransportControlsInterop.GetForWindow(hwnd));
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void SetState(bool idle, bool paused)
    {
        try
        {
            _smtc.IsEnabled = !idle;
            _smtc.PlaybackStatus = idle ? MediaPlaybackStatus.Closed
                : paused ? MediaPlaybackStatus.Paused
                : MediaPlaybackStatus.Playing;
        }
        catch (Exception) { }
    }

    public async void SetItem(string? title, string? subtitle, bool hasPrevious, bool hasNext)
    {
        _thumbnailLoad ??= LoadThumbnailAsync();
        await _thumbnailLoad;
        try
        {
            _smtc.IsPreviousEnabled = hasPrevious;
            _smtc.IsNextEnabled = hasNext;
            var u = _smtc.DisplayUpdater;
            u.ClearAll();
            u.Type = MediaPlaybackType.Video;
            u.AppMediaId = "MediaPlayer";
            u.VideoProperties.Title = string.IsNullOrEmpty(title) ? "Media Player" : title;
            u.VideoProperties.Subtitle = subtitle ?? "";
            if (_thumbnail != null) u.Thumbnail = _thumbnail;
            u.Update();
            _sentPosition = -10;
            _sentDuration = -1;
        }
        catch (Exception) { }
    }

    /// <summary>Keeps the media panel's seek bar in step. Cheap to call often: only sends real changes.</summary>
    public void SetTimeline(double position, double duration, bool force = false)
    {
        if (duration <= 0) return;
        if (!force && Math.Abs(position - _sentPosition) < 1 && duration == _sentDuration) return;
        _sentPosition = position;
        _sentDuration = duration;
        try
        {
            _smtc.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = TimeSpan.FromSeconds(Math.Clamp(position, 0, duration)),
                MaxSeekTime = TimeSpan.FromSeconds(duration),
                EndTime = TimeSpan.FromSeconds(duration),
            });
        }
        catch (Exception) { }
    }

    // The app icon, for the media panel. Loaded once into a native WinRT stream that the shell can read.
    static RandomAccessStreamReference? _thumbnail;
    static Task? _thumbnailLoad;

    static async Task LoadThumbnailAsync()
    {
        try
        {
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/MediaPlayer-256.png"));
            if (res == null) return;
            var bytes = new byte[res.Stream.Length];
            res.Stream.ReadExactly(bytes);
            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            _thumbnail = RandomAccessStreamReference.CreateFromStream(stream);
        }
        catch (Exception) { }
    }
}
