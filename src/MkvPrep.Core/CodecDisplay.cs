using System.Text.Json;

namespace MkvPrep.Core;

/// <summary>Human-readable codec descriptions, independent of the codec identifier used by the muxer.</summary>
public static class CodecDisplay
{
    public static string Label(string codec, TrackInfo? source = null)
    {
        string name = source is null ? Name(codec) : SourceName(source);
        if (string.IsNullOrWhiteSpace(codec)) return name;
        return string.IsNullOrWhiteSpace(name) || name.Equals(codec, StringComparison.Ordinal)
            ? codec : $"{codec} ({name})";
    }

    public static string AudioLogoFamily(string codec) => codec.ToLowerInvariant() switch
    {
        "ac3" or "eac3" or "truehd" => "dolby",
        "dts" => "dts",
        "aac" => "aac",
        "flac" => "flac",
        "opus" => "opus",
        "mp3" => "mp3",
        "alac" => "alac",
        "vorbis" => "vorbis",
        "wavpack" => "wavpack",
        "tta" => "tta",
        "pcm" => "pcm",
        var value when value.StartsWith("pcm_", StringComparison.Ordinal) => "pcm",
        _ => "audio"
    };

    private static string SourceName(TrackInfo source)
    {
        string reportedName = source.MkvCodecName.Trim();
        string profile = ProbeString(source, "profile");
        string longName = ProbeString(source, "codec_long_name");

        // Use the name provided by mkvmerge, with a positive FFprobe profile only
        // where it supplies a more detailed variant than that name. Track names and
        // other user-editable tags are deliberately excluded as codec evidence.
        if (source.Kind == TrackKind.Audio)
        {
            switch (source.Codec.ToLowerInvariant())
            {
                case "dts":
                    if (Contains(reportedName, "DTS:X IMAX")) return reportedName;
                    if (Contains(profile, "DTS:X IMAX") || Contains(longName, "DTS:X IMAX"))
                        return "DTS-HD Master Audio + DTS:X IMAX";
                    if (Contains(reportedName, "DTS:X")) return reportedName;
                    if (Contains(profile, "DTS:X") || Contains(longName, "DTS:X"))
                        return "DTS-HD Master Audio + DTS:X";

                    if (reportedName.Length == 0 || reportedName.Equals("DTS", StringComparison.OrdinalIgnoreCase))
                    {
                        string variant = profile.ToUpperInvariant() switch
                        {
                            "DTS-HD MA" or "DTS-HD MASTER AUDIO" => "DTS-HD Master Audio",
                            "DTS-HD HRA" or "DTS-HD HIGH RESOLUTION AUDIO" => "DTS-HD High Resolution",
                            "DTS-ES" => "DTS-ES",
                            "DTS 96/24" => "DTS 96/24",
                            "DTS EXPRESS" => "DTS Express",
                            _ => ""
                        };
                        if (variant.Length > 0) return variant;
                    }
                    break;
                case "truehd":
                case "eac3":
                    if (Contains(reportedName, "Atmos")) return reportedName;
                    if (source.Atmos == true || Contains(profile, "Atmos") || Contains(longName, "Atmos"))
                        return source.Codec.Equals("truehd", StringComparison.OrdinalIgnoreCase) ? "TrueHD Atmos" : "E-AC-3 Atmos";
                    break;
            }
        }

        if (reportedName.Length > 0) return reportedName;
        string fallback = Name(source.Codec);
        return fallback.Length > 0 ? fallback : longName;
    }

    public static string Name(string codec) => codec.ToLowerInvariant() switch
    {
        "h264" => "AVC/H.264/MPEG-4p10",
        "hevc" => "HEVC/H.265/MPEG-H",
        "vvc" => "VVC/H.266",
        "av1" => "AV1",
        "vp8" => "VP8",
        "vp9" => "VP9",
        "mpeg1video" => "MPEG-1 Video",
        "mpeg2video" => "MPEG-2 Video",
        "ac3" => "AC-3",
        "eac3" => "E-AC-3",
        "truehd" => "TrueHD",
        "dts" => "DTS",
        "flac" => "FLAC",
        "aac" => "AAC",
        "opus" => "Opus",
        "mp3" => "MP3",
        "mp2" => "MPEG Layer II",
        "mp1" => "MPEG Layer I",
        "alac" => "ALAC",
        "vorbis" => "Vorbis",
        "wavpack" => "WavPack",
        "tta" => "TTA",
        "subrip" => "SubRip/SRT",
        "hdmv_pgs_subtitle" => "HDMV PGS",
        "dvd_subtitle" => "VobSub",
        "dvb_subtitle" => "DVB Subtitle",
        "ass" => "SubStationAlpha",
        "ssa" => "SubStationAlpha",
        "webvtt" => "WebVTT",
        "pcm" => "PCM",
        var value when value.StartsWith("pcm_", StringComparison.Ordinal) => "PCM",
        _ => ""
    };

    private static string ProbeString(TrackInfo source, string key) =>
        source.ProbeProperties.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static bool Contains(string value, string part) => value.Contains(part, StringComparison.OrdinalIgnoreCase);
}
