using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReelPlayer;

/// <summary>A newer version published on the GitHub releases page.</summary>
public sealed record UpdateInfo(Version Version, string Notes, string DownloadUrl, string FileName, long Size, string? Sha256)
{
    public string VersionText => Updater.Format(Version);
}

/// <summary>
/// Looks for a newer release on GitHub, downloads its installer, checks it, and runs it.
/// The installer replaces the app in place and opens it again (see installer\MediaPlayer.iss).
/// </summary>
public static partial class Updater
{
    public const string Repository = "Simon3Sarkis/media-player";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases";

    public static Version Current { get; } = Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0));
    public static string CurrentText => Format(Current);

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        // No overall timeout: the download is ~100 MB. Each step below has its own limit.
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MediaPlayer-Updater/" + CurrentText);
        return client;
    }

    /// <summary>Returns the newer release, or null when this is the latest version.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request, cts.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // nothing published yet
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
        version = Normalize(version);
        if (version <= Current) return null;

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.StartsWith("MediaPlayer-Setup", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            string? sha = null;
            if (asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String &&
                d.GetString() is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                sha = digest[7..];
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            return new UpdateInfo(version, CleanNotes(notes), asset.GetProperty("browser_download_url").GetString()!,
                Path.GetFileName(name), asset.GetProperty("size").GetInt64(), sha);
        }
        return null; // a release without an installer: nothing to offer
    }

    /// <summary>Downloads the installer to the temp folder and checks it against GitHub's checksum.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct = default)
    {
        var folder = Path.Combine(Path.GetTempPath(), "Media Player update");
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateFiles(folder))
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        var path = Path.Combine(folder, update.FileName);

        using var response = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = response.Content.Headers.ContentLength ?? update.Size, done = 0;
        int lastPercent = -1;
        var buffer = new byte[128 * 1024];
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
            {
                while (true)
                {
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stall.CancelAfter(TimeSpan.FromSeconds(30)); // no data for 30 s: give up
                    int n = await source.ReadAsync(buffer, stall.Token);
                    if (n == 0) break;
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    done += n;
                    int percent = total > 0 ? (int)(done * 100 / total) : 0;
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report(Math.Min(1.0, (double)done / Math.Max(1, total)));
                    }
                }
            }
            if (done != update.Size)
                throw new InvalidDataException("The download was incomplete. Try again.");
            if (update.Sha256 != null &&
                !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), update.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The download was damaged. Try again.");
            return path;
        }
        catch
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Starts the installer: it shows only a progress window, closes anything still using the files,
    /// and opens the new version when it's done. Returns false if Windows' admin prompt was declined.
    /// </summary>
    public static bool StartInstaller(string path)
    {
        // Answer the installer's "for me only / for all users" question up front (it would otherwise
        // pop up even in silent mode): keep whichever way this copy was installed.
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        bool allUsers = !string.IsNullOrEmpty(programFiles) &&
                        AppContext.BaseDirectory.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase);
        var mode = allUsers ? "/ALLUSERS" : "/CURRENTUSER";
        try
        {
            Process.Start(new ProcessStartInfo(path, $"/SILENT /SP- /NOCANCEL /NORESTART /CLOSEAPPLICATIONS {mode} /RELAUNCH=1")
            {
                UseShellExecute = true,
            });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            return false;
        }
    }

    /// <summary>A short, plain explanation of why checking or downloading failed.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        OperationCanceledException => "GitHub took too long to answer. Try again later.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden } =>
            "GitHub is limiting requests right now. Try again in an hour.",
        HttpRequestException => "Check your internet connection and try again.",
        InvalidDataException or IOException or UnauthorizedAccessException => ex.Message,
        _ => "Something went wrong: " + ex.Message,
    };

    public static string Format(Version v) => v.Revision > 0 ? v.ToString(4) : v.ToString(3);

    static Version Normalize(Version v) =>
        new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    /// <summary>Release notes are Markdown; show them as plain text.</summary>
    static string CleanNotes(string notes)
    {
        notes = notes.Replace("\r\n", "\n");
        notes = HeadingRegex().Replace(notes, "");
        notes = notes.Replace("**", "").Replace("`", "");
        notes = ItalicRegex().Replace(notes, "$1");
        notes = LinkRegex().Replace(notes, "$1");
        notes = BulletRegex().Replace(notes, "• ");
        return notes.Trim();
    }

    [GeneratedRegex(@"^#+\s*", RegexOptions.Multiline)] private static partial Regex HeadingRegex();
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")] private static partial Regex LinkRegex();
    [GeneratedRegex(@"^\s*[-*]\s+", RegexOptions.Multiline)] private static partial Regex BulletRegex();
    [GeneratedRegex(@"(?<![\w*])[*_]([^*_\n]+)[*_](?![\w*])")] private static partial Regex ItalicRegex();
}
