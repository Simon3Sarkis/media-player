using System.IO;
using System.Text.Json;

namespace ReelPlayer;

public sealed class AppSettings
{
    public bool SuperResolution { get; set; } = GpuInfo.HasNvidiaRtx;
    public bool RtxHdr { get; set; }
    public bool VlcStyleColors { get; set; }
    public bool Passthrough { get; set; }
    public bool ResumePlayback { get; set; } = true;
    public double Volume { get; set; } = 100;
    public bool Muted { get; set; }
    public bool ShowStatusBadges { get; set; } = true;

    /// <summary>mpv audio device name ("auto" = follow the Windows default).</summary>
    public string AudioDevice { get; set; } = "auto";

    // Playlist
    public bool AutoPlayNext { get; set; } = true;

    /// <summary>Recently played files, newest first.</summary>
    public List<RecentItem> Recent { get; set; } = new();

    /// <summary>How the picture fills the window: "fit" (whole picture), "fill" (crop the bars) or "stretch".</summary>
    public string FitMode { get; set; } = "fit";

    public bool AlwaysOnTop { get; set; }
    public bool SeekPreviews { get; set; } = true;

    /// <summary>Look for a newer version on GitHub when the app starts.</summary>
    public bool CheckForUpdates { get; set; } = true;

    // Sound effects (not available while passthrough is on)
    public bool NightMode { get; set; }
    public bool DialogueBoost { get; set; }

    // Preferred languages: two-letter codes, "" = no preference
    public string AudioLanguage { get; set; } = "";
    public string SubtitleLanguage { get; set; } = "";
    /// <summary>"auto" (let the video decide), "foreign" (only for foreign dialogue), "always" or "off".</summary>
    public string SubtitleMode { get; set; } = "auto";

    // Window placement (DIPs); Width 0 = never saved
    public double WindowLeft { get; set; }
    public double WindowTop { get; set; }
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    // Subtitles
    public bool SubInPicture { get; set; } = true;
    /// <summary>Subtitle size shown in the settings UI; 10 pt preserves the former 100% default.</summary>
    public double SubFontSizePt { get; set; } = 10;
    /// <summary>mpv scale retained for compatibility with existing settings files.</summary>
    public double SubScale { get; set; } = 1.0;
    public double SubRaise { get; set; }
    public string SubFont { get; set; } = DefaultSubFont;
    public bool SubBold { get; set; }
    public string SubColor { get; set; } = "#FFFFFF";
    public string SubStyle { get; set; } = "outline";
    public bool SubOverrideStyled { get; set; }

    public const string DefaultSubFont = "Segoe UI Semibold";

    public void ResetSubtitleLook()
    {
        var d = new AppSettings();
        SubInPicture = d.SubInPicture;
        SubFontSizePt = d.SubFontSizePt;
        SubScale = d.SubScale;
        SubRaise = d.SubRaise;
        SubFont = d.SubFont;
        SubBold = d.SubBold;
        SubColor = d.SubColor;
        SubStyle = d.SubStyle;
        SubOverrideStyled = d.SubOverrideStyled;
    }

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Media Player");

    public static string WatchLaterFolder => Path.Combine(Folder, "watch_later");
    public static string ThumbnailFolder => Path.Combine(Folder, "thumbnails");

    static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                using var document = JsonDocument.Parse(json);
                bool hasPointSize = document.RootElement.TryGetProperty(nameof(SubFontSizePt), out _)
                    || document.RootElement.TryGetProperty("subFontSizePt", out _);
                if (!hasPointSize)
                    settings.SubFontSizePt = settings.SubScale * 10;
                if (!double.IsFinite(settings.SubFontSizePt)) settings.SubFontSizePt = 10;
                settings.SubFontSizePt = Math.Clamp(settings.SubFontSizePt, 1, 200);
                settings.SubScale = settings.SubFontSizePt / 10;
                return settings;
            }
        }
        catch (Exception)
        {
            // A damaged settings file just means defaults.
        }
        return new AppSettings();
    }

    public void Save()
    {
        SubScale = SubFontSizePt / 10;
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>A file on the start screen's "Recently played" list.</summary>
public sealed class RecentItem
{
    public string Path { get; set; } = "";
    public double Position { get; set; }
    public double Duration { get; set; }
    public bool Finished { get; set; }
    public DateTime LastPlayed { get; set; }

    /// <summary>Where the snapshot of the last frame watched is kept.</summary>
    public static string ThumbnailFor(string path)
    {
        var hash = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
        return System.IO.Path.Combine(AppSettings.ThumbnailFolder, Convert.ToHexString(hash)[..16] + ".jpg");
    }
}
