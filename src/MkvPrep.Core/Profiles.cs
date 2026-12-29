using System.IO;
using System.Text.Json;

namespace MkvPrep.Core;

public sealed class DeviceProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public List<string> VideoCodecs { get; set; } = [];
    public List<string> AudioCodecs { get; set; } = [];
    public List<string> SubtitleFormats { get; set; } = [];
    public List<string> AudioLanguages { get; set; } = [];
    public List<string> SubtitleLanguages { get; set; } = [];
    public bool? Hdr10 { get; set; }
    public bool? Hdr10Plus { get; set; }
    public bool? DolbyVision { get; set; }
    public string? PreferredAudioCodec { get; set; }
    public int? PreferredAudioBitrateKbps { get; set; }
    public int? PreferredAudioChannels { get; set; }

    public DeviceProfile Copy() => new()
    {
        Id = Id,
        Name = Name,
        VideoCodecs = [.. VideoCodecs],
        AudioCodecs = [.. AudioCodecs],
        SubtitleFormats = [.. SubtitleFormats],
        AudioLanguages = [.. AudioLanguages],
        SubtitleLanguages = [.. SubtitleLanguages],
        Hdr10 = Hdr10,
        Hdr10Plus = Hdr10Plus,
        DolbyVision = DolbyVision,
        PreferredAudioCodec = PreferredAudioCodec,
        PreferredAudioBitrateKbps = PreferredAudioBitrateKbps,
        PreferredAudioChannels = PreferredAudioChannels
    };
}

public sealed class ProfileStore
{
    private sealed record ProfileDocument(int Version, List<DeviceProfile> Profiles);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string path;

    public ProfileStore(string? path = null)
    {
        this.path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MkvPrep", "profiles.json");
    }

    public List<DeviceProfile> Load()
    {
        if (!File.Exists(path))
            return [];

        using var input = File.OpenRead(path);
        var document = JsonSerializer.Deserialize<ProfileDocument>(input, JsonOptions)
            ?? throw new InvalidDataException("Could not read the profile file.");
        if (document.Version != 1)
            throw new InvalidDataException($"Unsupported profile file version: {document.Version}.");
        if (document.Profiles is null || document.Profiles.Any(profile => profile is null ||
            profile.VideoCodecs is null || profile.AudioCodecs is null || profile.SubtitleFormats is null ||
            profile.AudioLanguages is null || profile.SubtitleLanguages is null))
            throw new InvalidDataException("The profile file contains incomplete data.");
        return document.Profiles;
    }

    public void Save(IEnumerable<DeviceProfile> profiles)
    {
        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $"profiles-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(output, new ProfileDocument(1, profiles.ToList()), JsonOptions);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}

public enum CompatibilityStatus { Unknown, Compatible, Incompatible }

public sealed record CompatibilitySummary(CompatibilityStatus Audio, CompatibilityStatus Subtitles,
    CompatibilityStatus Video, string Scenario, string Description);

public static class CompatibilityEvaluator
{
    public static CompatibilitySummary Evaluate(DeviceProfile? profile, IEnumerable<PlannedTrack> tracks)
    {
        if (profile is null)
            return new(CompatibilityStatus.Unknown, CompatibilityStatus.Unknown, CompatibilityStatus.Unknown,
                "—", "No profile selected");

        var included = tracks.Where(track => track.Include).ToList();
        var audio = EvaluateRequired(profile, included, TrackKind.Audio, profile.AudioCodecs, profile.AudioLanguages);
        var subtitles = EvaluateRequired(profile, included, TrackKind.Subtitles, profile.SubtitleFormats, profile.SubtitleLanguages);
        var videos = included.Where(track => track.Kind == TrackKind.Video).Select(track => ForTrack(profile, track)).ToList();
        var video = videos.Count == 0 || videos.Contains(CompatibilityStatus.Incompatible)
            ? CompatibilityStatus.Incompatible
            : videos.Contains(CompatibilityStatus.Unknown) ? CompatibilityStatus.Unknown : CompatibilityStatus.Compatible;
        var (scenario, description) = (audio, subtitles) switch
        {
            (CompatibilityStatus.Compatible, CompatibilityStatus.Compatible) => ("A", "Audio and subtitles supported by the profile"),
            (CompatibilityStatus.Compatible, CompatibilityStatus.Incompatible) => ("B", "Compatible subtitles missing"),
            (CompatibilityStatus.Incompatible, CompatibilityStatus.Compatible) => ("C", "Compatible audio missing"),
            (CompatibilityStatus.Incompatible, CompatibilityStatus.Incompatible) => ("D", "Compatible audio and subtitles missing"),
            _ => ("—", "Some compatibility requirements are unknown")
        };
        return new(audio, subtitles, video, scenario, description);
    }

    public static CompatibilityStatus ForTrack(DeviceProfile? profile, PlannedTrack track)
    {
        if (profile is null)
            return CompatibilityStatus.Unknown;

        var supported = track.Kind switch
        {
            TrackKind.Audio => profile.AudioCodecs,
            TrackKind.Subtitles => profile.SubtitleFormats,
            TrackKind.Video => profile.VideoCodecs,
            _ => []
        };
        if (supported.Count == 0 || string.IsNullOrWhiteSpace(track.Codec) ||
            NormalizeCodec(track.Codec) is "unknown" or "und")
            return CompatibilityStatus.Unknown;
        if (!supported.Any(codec => NormalizeCodec(codec) == NormalizeCodec(track.Codec)))
            return CompatibilityStatus.Incompatible;

        if (track.UsesJocEncoder) return CompatibilityStatus.Unknown;
        if (track.Kind != TrackKind.Video)
            return CompatibilityStatus.Compatible;
        string hdr = track.Source.Hdr?.Trim().ToLowerInvariant() ?? "";
        if (hdr.Length == 0 && track.Source.ProbeProperties.TryGetValue("color_transfer", out var transfer) &&
            transfer.ValueKind == JsonValueKind.String && transfer.GetString() is "bt709" or "smpte170m" or "iec61966-2-1")
            hdr = "sdr";
        bool? hdrCompatible = hdr switch
        {
            var value when value.Contains("dolby vision") => profile.DolbyVision,
            var value when value.Contains("hdr10+") || value.Contains("hdr10 plus") => profile.Hdr10Plus,
            var value when value.Contains("hdr10") => profile.Hdr10,
            "sdr" => true,
            _ => null
        };
        return hdrCompatible switch
        {
            true => CompatibilityStatus.Compatible,
            false => CompatibilityStatus.Incompatible,
            null => CompatibilityStatus.Unknown
        };
    }

    private static CompatibilityStatus EvaluateRequired(DeviceProfile profile, IReadOnlyList<PlannedTrack> tracks,
        TrackKind kind, IReadOnlyList<string> codecs, IReadOnlyList<string> languages)
    {
        if (codecs.Count == 0)
            return CompatibilityStatus.Unknown;

        var results = new List<CompatibilityStatus>();
        foreach (var track in tracks.Where(track => track.Kind == kind))
        {
            var compatible = ForTrack(profile, track);
            if (compatible == CompatibilityStatus.Incompatible)
                continue;
            if (languages.Count > 0)
            {
                string language = Languages.Normalize(track.Language);
                if (language == "und" || string.IsNullOrEmpty(language))
                {
                    results.Add(CompatibilityStatus.Unknown);
                    continue;
                }
                if (!languages.Any(preferred => MatchesLanguage(preferred, language)))
                    continue;
            }
            results.Add(compatible);
        }

        if (results.Contains(CompatibilityStatus.Compatible))
            return CompatibilityStatus.Compatible;
        return results.Contains(CompatibilityStatus.Unknown) ? CompatibilityStatus.Unknown : CompatibilityStatus.Incompatible;
    }

    private static bool MatchesLanguage(string expected, string actual)
    {
        expected = Languages.Normalize(expected);
        return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase) ||
            actual.StartsWith(expected + "-", StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeCodec(string value) => value.Trim().ToLowerInvariant() switch
    {
        "avc" or "h.264" or "v_mpeg4/iso/avc" => "h264",
        "h.265" or "v_mpegh/iso/hevc" => "hevc",
        "e-ac3" or "e-ac-3" or "ec-3" or "a_eac3" => "eac3",
        "ac-3" or "a_ac3" => "ac3",
        "srt" or "s_text/utf8" => "subrip",
        "pgs" or "hdmv pgs" or "s_hdmv/pgs" => "hdmv_pgs_subtitle",
        "ssa" or "s_text/ass" or "s_text/ssa" => "ass",
        "a_truehd" => "truehd",
        "a_flac" => "flac",
        "a_dts" => "dts",
        var normalized => normalized
    };
}
