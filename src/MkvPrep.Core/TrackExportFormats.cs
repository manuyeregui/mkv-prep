namespace MkvPrep.Core;

public static class TrackExportFormats
{
    public static string? Extension(PlannedTrack track) => track.Origin == TrackOrigin.DerivedAudio
        ? ExtensionForCodec(track.Codec) : Extension(track.Source);

    internal static bool IsMatroska(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mkv" or ".mka" or ".mks" or ".webm";

    private static string? ExtensionForCodec(string codec) => codec switch
    {
        "h264" => ".h264",
        "hevc" => ".h265",
        "av1" or "vp8" or "vp9" => ".ivf",
        "mpeg1video" => ".m1v",
        "mpeg2video" => ".m2v",
        "ac3" => ".ac3",
        "eac3" => ".eac3",
        "truehd" => ".thd",
        "mlp" => ".mlp",
        "dts" => ".dts",
        "flac" => ".flac",
        "aac" => ".aac",
        "mp2" => ".mp2",
        "mp3" => ".mp3",
        "opus" => ".opus",
        "vorbis" => ".ogg",
        "alac" => ".caf",
        "subrip" => ".srt",
        "ass" => ".ass",
        "ssa" => ".ssa",
        "webvtt" => ".vtt",
        "hdmv_pgs_subtitle" => ".sup",
        _ => null
    };

    internal static string? Extension(TrackInfo track) => track.CodecId switch
    {
        // The container ID resolves aliases such as SSA identified as ASS by FFprobe.
        "A_PCM/INT/LIT" or "A_PCM/INT/BIG" or "A_PCM/FLOAT/IEEE" => ".wav",
        "S_TEXT/SSA" or "S_SSA" => ".ssa",
        "S_TEXT/ASCII" or "S_TEXT/UTF8" => ".srt",
        "S_HDMV/PGS" => ".sup",
        _ => track.Codec.StartsWith("pcm_", StringComparison.Ordinal) ? ".wav" : ExtensionForCodec(track.Codec)
    };
}
