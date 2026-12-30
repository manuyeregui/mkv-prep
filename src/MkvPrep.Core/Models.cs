using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace MkvPrep.Core;

public enum TrackKind { Video, Audio, Subtitles, Other }
public enum TrackOrigin { Original, ImportedSubtitle, DerivedAudio, ImportedTrack }

public sealed record TrackInfo
{
    public string Path { get; init; } = "";
    public int MkvId { get; init; }
    public int? StreamIndex { get; init; }
    public ulong? Uid { get; init; }
    public TrackKind Kind { get; init; }
    public string Codec { get; init; } = "";
    public string CodecId { get; init; } = "";
    public string MkvCodecName { get; init; } = "";
    public string CodecLabel => CodecDisplay.Label(Codec, this);
    public string? CodecLogoFamily => Kind == TrackKind.Audio ? CodecDisplay.AudioLogoFamily(Codec) : null;
    public string Language { get; init; } = "und";
    public string Name { get; init; } = "";
    public bool Default { get; init; }
    public bool Forced { get; init; }
    public int? Channels { get; init; }
    public string ChannelLayout { get; init; } = "";
    public long? Bitrate { get; init; }
    public long? PayloadSizeBytes { get; init; }
    public long SourceFileSizeBytes { get; init; }
    public string Technical { get; init; } = "";
    public double? StartSeconds { get; init; }
    public double? DurationSeconds { get; init; }
    public double? TrackDurationSeconds { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string Hdr { get; init; } = "";
    public bool? Atmos { get; init; }
    public string MappingNote { get; init; } = "";
    public IReadOnlyDictionary<string, JsonElement> MkvProperties { get; init; } = new Dictionary<string, JsonElement>();
    public IReadOnlyDictionary<string, JsonElement> ProbeProperties { get; init; } = new Dictionary<string, JsonElement>();
}

public sealed record ChapterInfo(long Id, double? StartSeconds, double? EndSeconds, string Name,
    IReadOnlyDictionary<string, JsonElement> Properties);

public sealed record AttachmentInfo(int Id, string Name, string ContentType, long SizeBytes, ulong? Uid,
    string Description, IReadOnlyDictionary<string, JsonElement> Properties);

public sealed record MediaInfo
{
    public string Path { get; init; } = "";
    public IReadOnlyList<TrackInfo> Tracks { get; init; } = Array.Empty<TrackInfo>();
    public long SizeBytes { get; init; }
    public TimeSpan? Duration { get; init; }
    public IReadOnlyList<ChapterInfo> Chapters { get; init; } = Array.Empty<ChapterInfo>();
    public int ChapterCount { get; init; }
    public IReadOnlyList<AttachmentInfo> Attachments { get; init; } = Array.Empty<AttachmentInfo>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public int GlobalTagCount { get; init; }
    public IReadOnlyDictionary<string, JsonElement> MkvProperties { get; init; } = new Dictionary<string, JsonElement>();
    public IReadOnlyDictionary<string, JsonElement> ProbeFormat { get; init; } = new Dictionary<string, JsonElement>();
    public string Hdr => string.Join(", ", Tracks.Where(t => t.Kind == TrackKind.Video && !string.IsNullOrEmpty(t.Hdr))
        .Select(t => t.Hdr).Distinct());
}

public sealed class PlannedTrack : INotifyPropertyChanged
{
    private bool include = true;
    private string language = "und";
    private string name = "";
    private bool isDefault;
    private bool forced;
    private int delayMs;
    private string audioCodec = "eac3";
    private int audioBitrateKbps = 640;
    private int? audioChannels;
    private int? displayId;
    private int? generatedFromDisplayId;

    public Guid Id { get; }
    public TrackInfo Source { get; }
    public TrackOrigin Origin { get; }
    public int? DisplayId { get => displayId; set => Set(ref displayId, value); }
    public int? GeneratedFromDisplayId { get => generatedFromDisplayId; set => Set(ref generatedFromDisplayId, value); }

    public bool Include { get => include; set => Set(ref include, value); }
    public string Language { get => language; set => Set(ref language, value); }
    public string Name { get => name; set => Set(ref name, value); }
    public bool Default { get => isDefault; set => Set(ref isDefault, value); }
    public bool Forced { get => forced; set => Set(ref forced, value); }
    public int DelayMs { get => delayMs; set => Set(ref delayMs, value); }
    public string AudioCodec
    {
        get => audioCodec;
        set
        {
            if (Set(ref audioCodec, value))
            {
                Notify(nameof(Codec));
                Notify(nameof(UsesJocEncoder));
                Notify(nameof(UsesExperimentalJocEncoder));
                Notify(nameof(UsesExperimentalEncoding));
                Notify(nameof(CodecLabel));
                Notify(nameof(CodecLogoFamily));
                Notify(nameof(Bitrate));
                Notify(nameof(AverageBitrate));
                Notify(nameof(SizeBytes));
                Notify(nameof(Channels));
                Notify(nameof(Technical));
            }
        }
    }
    public int AudioBitrateKbps
    {
        get => audioBitrateKbps;
        set
        {
            if (Set(ref audioBitrateKbps, value))
            {
                Notify(nameof(Bitrate));
                Notify(nameof(AverageBitrate));
                Notify(nameof(SizeBytes));
                Notify(nameof(Technical));
            }
        }
    }
    public int? AudioChannels
    {
        get => audioChannels;
        set
        {
            if (Set(ref audioChannels, value))
            {
                Notify(nameof(Channels));
                Notify(nameof(UsesExperimentalEncoding));
                Notify(nameof(CodecLabel));
                Notify(nameof(Technical));
            }
        }
    }
    public TrackKind Kind => Source.Kind;
    public bool UsesJocEncoder => Origin == TrackOrigin.DerivedAudio && AudioEncodingOptions.IsJocCodec(AudioCodec);
    public bool UsesExperimentalJocEncoder => Origin == TrackOrigin.DerivedAudio && AudioCodec == ExperimentalJocEncoder.Codec;
    public string Codec => Origin == TrackOrigin.DerivedAudio ? (UsesJocEncoder ? "eac3" : AudioCodec) : Source.Codec;
    public string CodecLabel => UsesJocEncoder ? $"{Codec} ({ExperimentalJocEncoder.Label})" :
        UsesExperimentalAudioEncoder ? "E-AC-3 7.1" :
        Origin == TrackOrigin.DerivedAudio ? CodecDisplay.Label(Codec) : Source.CodecLabel;
    public string? CodecLogoFamily => Kind == TrackKind.Audio ? CodecDisplay.AudioLogoFamily(Codec) : null;
    public int? Channels => Origin == TrackOrigin.DerivedAudio ? (UsesJocEncoder ? 6 : AudioChannels ?? Source.Channels) : Source.Channels;
    public long? Bitrate => Origin == TrackOrigin.DerivedAudio
        ? AudioCodec == "flac" || AudioBitrateKbps <= 0 ? null : AudioBitrateKbps * 1000L
        : Source.Bitrate;
    public long? AverageBitrate
    {
        get
        {
            if (Origin == TrackOrigin.DerivedAudio || Source.PayloadSizeBytes is not long bytes ||
                Source.TrackDurationSeconds is not double duration || duration <= 0)
                return Bitrate;
            double average = bytes * 8d / duration;
            return average < long.MaxValue ? (long)Math.Round(average) : Bitrate;
        }
    }
    public bool IsSizeEstimated => Origin == TrackOrigin.DerivedAudio || Source.PayloadSizeBytes is null;
    public long? SizeBytes
    {
        get
        {
            if (!IsSizeEstimated) return Source.PayloadSizeBytes;
            if (Bitrate is not long bitrate || bitrate <= 0 || Source.DurationSeconds is not double duration || duration <= 0)
                return null;
            double bytes = bitrate / 8d * duration;
            return bytes < long.MaxValue ? (long)Math.Round(bytes) : null;
        }
    }
    public string SourcePath => Source.Path;
    public string SourceFileName => Path.GetFileName(SourcePath);
    public string OriginLabel => Origin == TrackOrigin.DerivedAudio ? "Generated" : SourceFileName;
    public int MkvId => Source.MkvId;
    public bool UsesExperimentalAudioEncoder => Origin == TrackOrigin.DerivedAudio &&
        AudioEncodingOptions.RequiresExperimentalEncoder(Source, AudioCodec, AudioChannels);
    public bool UsesExperimentalEncoding => UsesExperimentalJocEncoder || UsesExperimentalAudioEncoder;
    public string Technical => Origin == TrackOrigin.DerivedAudio
        ? $"{(Channels.HasValue ? $"{Channels} channels" : "Channels unconfirmed")} · {(AudioCodec == "flac" ? "Lossless, automatic bitrate" : $"{AudioBitrateKbps} kbps")}" +
            (UsesExperimentalAudioEncoder ? " · Experimental E-AC3 7.1" :
                AudioCodec == DolbyEncodingEngine.Codec ? " · " + DolbyEncodingEngine.Name : "")
        : Source.Technical;

    private PlannedTrack(TrackInfo source, TrackOrigin origin, Guid? id = null)
    {
        Source = source;
        Origin = origin;
        Id = id ?? Guid.NewGuid();
        Restore();
    }

    public static PlannedTrack Original(TrackInfo source) => new(source, TrackOrigin.Original);
    public static PlannedTrack Imported(TrackInfo source) => new(source, TrackOrigin.ImportedSubtitle);
    public static PlannedTrack External(TrackInfo source) => new(source, TrackOrigin.ImportedTrack);
    public static PlannedTrack Derived(TrackInfo source)
    {
        if (source.Kind != TrackKind.Audio) throw new ArgumentException("The source track must be audio.", nameof(source));
        return new(source, TrackOrigin.DerivedAudio);
    }

    public void Restore()
    {
        Include = true;
        Language = Source.Language;
        Name = Origin == TrackOrigin.DerivedAudio ? "Compatibility track" : Source.Name;
        Default = Origin == TrackOrigin.DerivedAudio ? false : Source.Default;
        Forced = Origin == TrackOrigin.DerivedAudio ? false : Source.Forced;
        DelayMs = 0;
        AudioCodec = "eac3";
        AudioBitrateKbps = 640;
        AudioChannels = null;
    }

    public PlannedTrack Snapshot() => new(Source, Origin, Id)
    {
        Include = Include, Language = Language, Name = Name, Default = Default, Forced = Forced,
        DelayMs = DelayMs, AudioCodec = AudioCodec, AudioBitrateKbps = AudioBitrateKbps, AudioChannels = AudioChannels,
        DisplayId = DisplayId, GeneratedFromDisplayId = GeneratedFromDisplayId
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(name);
        return true;
    }

    private void Notify(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record OutputPlan(MediaInfo Source, IReadOnlyList<PlannedTrack> Tracks, string DestinationPath,
    bool KeepChapters = true, bool KeepAttachments = true, bool KeepTags = true, VerificationMode Verification = VerificationMode.Full)
{
    public bool ExportTrack { get; init; }

    public OutputPlan Snapshot() => this with { Tracks = Tracks.Select(t => t.Snapshot()).ToArray() };
}

public static class Languages
{
    private static readonly Dictionary<string, string> Aliases = CreateAliases();
    private static readonly HashSet<string> GrandfatheredTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "art-lojban", "cel-gaulish", "en-GB-oed", "i-ami", "i-bnn", "i-default", "i-enochian", "i-hak", "i-klingon", "i-lux",
        "i-mingo", "i-navajo", "i-pwn", "i-tao", "i-tay", "i-tsu", "no-bok", "no-nyn", "sgn-BE-FR", "sgn-BE-NL",
        "sgn-CH-DE", "zh-guoyu", "zh-hakka", "zh-min", "zh-min-nan", "zh-xiang"
    };

    // RFC 5646 section 2.2.9. Registry membership is left to the muxer; this checks the structure and repeated subtags.
    public static bool IsWellFormedTag(string? language)
    {
        if (string.IsNullOrEmpty(language)) return false;
        if (GrandfatheredTags.Contains(language)) return true;

        string[] parts = language.Split('-');
        if (parts.Any(part => part.Length is < 1 or > 8 || !part.All(char.IsAsciiLetterOrDigit))) return false;
        if (parts[0].Equals("x", StringComparison.OrdinalIgnoreCase)) return parts.Length > 1;
        if (parts[0].Length is < 2 or > 8 || !parts[0].All(char.IsAsciiLetter)) return false;

        int index = 1;
        if (parts[0].Length <= 3)
        {
            while (index <= 3 && index < parts.Length && parts[index].Length == 3 && parts[index].All(char.IsAsciiLetter)) index++;
        }
        if (index < parts.Length && parts[index].Length == 4 && parts[index].All(char.IsAsciiLetter)) index++;
        if (index < parts.Length && (parts[index].Length == 2 && parts[index].All(char.IsAsciiLetter) || parts[index].Length == 3 && parts[index].All(char.IsAsciiDigit))) index++;

        var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (index < parts.Length && (parts[index].Length >= 5 || parts[index].Length == 4 && char.IsAsciiDigit(parts[index][0])))
        {
            if (!variants.Add(parts[index])) return false;
            index++;
        }

        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (index < parts.Length && parts[index].Length == 1 && !parts[index].Equals("x", StringComparison.OrdinalIgnoreCase))
        {
            if (!extensions.Add(parts[index++])) return false;
            int start = index;
            while (index < parts.Length && parts[index].Length >= 2) index++;
            if (start == index) return false;
        }

        if (index < parts.Length && parts[index].Equals("x", StringComparison.OrdinalIgnoreCase)) return index + 1 < parts.Length;
        return index == parts.Length;
    }

    public static string Normalize(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return "und";
        var parts = language.Trim().Replace('_', '-').ToLowerInvariant().Split('-');
        if (Aliases.TryGetValue(parts[0], out string? alias)) parts[0] = alias;
        return string.Join('-', parts);
    }

    public static string Base(string? language) => Normalize(language).Split('-')[0];

    private static Dictionary<string, string> CreateAliases()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
        {
            string two = culture.TwoLetterISOLanguageName;
            string three = culture.ThreeLetterISOLanguageName;
            if (two.Length == 2 && three.Length == 3) map.TryAdd(three, two);
        }
        foreach (var pair in new Dictionary<string, string> { ["eng"] = "en", ["spa"] = "es", ["fre"] = "fr",
            ["ger"] = "de", ["chi"] = "zh", ["rum"] = "ro", ["dut"] = "nl", ["cze"] = "cs", ["gre"] = "el",
            ["per"] = "fa", ["alb"] = "sq", ["arm"] = "hy", ["baq"] = "eu", ["bur"] = "my", ["ice"] = "is",
            ["mac"] = "mk", ["may"] = "ms", ["slo"] = "sk", ["tib"] = "bo", ["wel"] = "cy", ["geo"] = "ka" })
            map[pair.Key] = pair.Value;
        return map;
    }
}
