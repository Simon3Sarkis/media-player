using System.Globalization;
using System.Text.Json;

namespace ReelPlayer;

/// <summary>An audio output as mpv names it ("auto" or "wasapi/{id}") and as Windows describes it.</summary>
public sealed record AudioDevice(string Name, string Description);

/// <summary>A chapter from mpv's chapter-list.</summary>
public sealed record Chapter(double Time, string Title)
{
    public static List<Chapter> ParseList(JsonElement list)
    {
        var chapters = new List<Chapter>();
        if (list.ValueKind != JsonValueKind.Array) return chapters;
        foreach (var c in list.EnumerateArray())
        {
            double time = c.TryGetProperty("time", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetDouble() : 0;
            var title = c.TryGetProperty("title", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            chapters.Add(new Chapter(time, string.IsNullOrWhiteSpace(title) ? $"Chapter {chapters.Count + 1}" : title.Trim()));
        }
        return chapters;
    }
}

public sealed record Track(
    long Id, string Type, string? Title, string? Lang, string? Codec, string? Profile,
    string? Channels, bool Selected, bool External, bool Forced, bool Default)
{
    public static List<Track> ParseList(JsonElement list)
    {
        var result = new List<Track>();
        if (list.ValueKind != JsonValueKind.Array) return result;
        foreach (var t in list.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Object) continue;
            result.Add(new Track(
                Id: t.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt64() : 0,
                Type: Str(t, "type") ?? "",
                Title: Str(t, "title"),
                Lang: Str(t, "lang"),
                Codec: Str(t, "codec"),
                Profile: Str(t, "codec-profile"),
                Channels: Str(t, "demux-channels") ?? ChannelCount(t),
                Selected: Flag(t, "selected"),
                External: Flag(t, "external"),
                Forced: Flag(t, "forced"),
                Default: Flag(t, "default")));
        }
        return result;
    }

    static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    static bool Flag(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    static string? ChannelCount(JsonElement o) =>
        o.TryGetProperty("demux-channel-count", out var v) && v.ValueKind == JsonValueKind.Number ? $"{v.GetInt32()}ch" : null;

    /// <summary>"DTS-HD MA 7.1", "Dolby TrueHD + Dolby Atmos 7.1", "AAC 2.0"...</summary>
    public string AudioFormat
    {
        get
        {
            var codec = (Codec ?? "").ToLowerInvariant();
            string name = codec switch
            {
                "dts" => "DTS",
                "ac3" => "Dolby Digital",
                "eac3" => "Dolby Digital Plus",
                "truehd" => "Dolby TrueHD",
                "mlp" => "MLP",
                "aac" => "AAC",
                "flac" => "FLAC",
                "opus" => "Opus",
                "vorbis" => "Vorbis",
                "mp3" => "MP3",
                "mp2" => "MP2",
                "alac" => "ALAC",
                "" => "Audio",
                _ when codec.StartsWith("pcm", StringComparison.Ordinal) => "PCM",
                _ => codec.ToUpperInvariant(),
            };
            // Profiles carry the interesting part for these: "DTS-HD MA", "Dolby TrueHD + Dolby Atmos", ...
            if (Profile != null && codec is "dts" or "truehd" or "eac3")
                name = Profile;
            return Channels != null ? $"{name} {FormatChannels(Channels)}" : name;
        }
    }

    static string FormatChannels(string ch) => ch switch
    {
        "stereo" => "2.0",
        "mono" => "1.0",
        "7.1(wide)" or "7.1(wide-side)" => "7.1",
        _ => ch,
    };

    public string SubtitleFormat => (Codec ?? "").ToLowerInvariant() switch
    {
        "subrip" or "srt" => "SRT",
        "ass" or "ssa" => "ASS",
        "hdmv_pgs_subtitle" => "PGS",
        "dvd_subtitle" => "VobSub",
        "dvb_subtitle" => "DVB",
        "webvtt" => "WebVTT",
        "mov_text" => "Timed text",
        var c when c.Length > 0 => c.ToUpperInvariant(),
        _ => "Subtitles",
    };

    public string DisplayName => LanguageName(Lang) ?? Title ?? $"Track {Id}";

    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (LanguageName(Lang) != null && Title != null) parts.Add(Title);
            parts.Add(Type == "audio" ? AudioFormat : SubtitleFormat);
            if (Forced) parts.Add("Forced");
            if (External) parts.Add("External");
            return string.Join(" · ", parts);
        }
    }

    // --- language codes ---

    static Dictionary<string, string>? s_languages;

    static readonly Dictionary<string, string> Bibliographic = new()
    {
        ["ger"] = "deu", ["fre"] = "fra", ["chi"] = "zho", ["dut"] = "nld", ["cze"] = "ces", ["gre"] = "ell",
        ["per"] = "fas", ["rum"] = "ron", ["slo"] = "slk", ["alb"] = "sqi", ["arm"] = "hye", ["baq"] = "eus",
        ["bur"] = "mya", ["geo"] = "kat", ["ice"] = "isl", ["mac"] = "mkd", ["mao"] = "mri", ["may"] = "msa",
        ["tib"] = "bod", ["wel"] = "cym",
    };

    /// <summary>"deu" -> ["ger"]: the older bibliographic ISO 639-2 codes some files still use.</summary>
    public static IEnumerable<string> BibliographicCodesFor(string terminologyCode) =>
        Bibliographic.Where(kv => kv.Value == terminologyCode).Select(kv => kv.Key);

    public static string? LanguageName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code is "und" or "unk" or "mis" or "zxx") return null;
        if (s_languages == null)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
            {
                if (string.IsNullOrEmpty(c.Name)) continue;
                map.TryAdd(c.ThreeLetterISOLanguageName, c.EnglishName);
                map.TryAdd(c.TwoLetterISOLanguageName, c.EnglishName);
                map.TryAdd(c.Name, c.EnglishName);
            }
            s_languages = map;
        }
        var key = code.Trim();
        if (Bibliographic.TryGetValue(key.ToLowerInvariant(), out var t)) key = t;
        return s_languages.TryGetValue(key, out var name) ? name : code;
    }
}
