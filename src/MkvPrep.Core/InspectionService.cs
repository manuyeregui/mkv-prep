using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace MkvPrep.Core;

public sealed class InspectionService(Toolchain tools)
{
    public Task<MediaInfo> InspectAsync(string path, CancellationToken token = default) => InspectMediaAsync(path, false, token);

    public async Task<IReadOnlyList<TrackInfo>> InspectExternalAsync(string path, CancellationToken token = default) =>
        (await InspectExternalMediaAsync(path, token)).Tracks;

    public async Task<MediaInfo> InspectExternalMediaAsync(string path, CancellationToken token = default)
    {
        if (Path.GetExtension(path).Equals(".srt", StringComparison.OrdinalIgnoreCase))
        {
            var subtitle = await ImportSubtitleAsync(path, token);
            return new MediaInfo { Path = subtitle.Path, SizeBytes = subtitle.SourceFileSizeBytes, Tracks = [subtitle] };
        }

        var media = await InspectMediaAsync(path, true, token);
        var available = media.Tracks.Where(track => track.Kind is TrackKind.Video or TrackKind.Audio or TrackKind.Subtitles).ToArray();
        if (available.Length == 0) throw new InvalidDataException("This file contains no supported audio, video or subtitle tracks.");
        return media with { Tracks = available };
    }

    private async Task<MediaInfo> InspectMediaAsync(string path, bool external, CancellationToken token)
    {
        path = System.IO.Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("The source file was not found.", path);
        var mkv = await ProcessRunner.RunAsync(tools.Mkvmerge, new[] { "-J", path }, token);
        if (mkv.ExitCode > 1)
            throw new IOException($"MKVToolNix could not identify the file. {mkv.StandardError} {mkv.StandardOutput}");
        using var mkvDocument = JsonDocument.Parse(mkv.StandardOutput);
        JsonElement mkvRoot = mkvDocument.RootElement;
        JsonElement container = Get(mkvRoot, "container");
        if (Bool(container, "supported") != true || Array(mkvRoot, "errors").Any())
            throw new InvalidDataException("MKVToolNix does not recognize this file or considers it invalid.");
        bool matroska = Str(container, "type") is "Matroska" or "WebM";
        if (!external && !matroska)
            throw new InvalidDataException("The primary source must be a Matroska/WebM file.");

        var probe = await ProcessRunner.RunAsync(tools.Ffprobe, new[] { "-v", "error", "-show_streams", "-show_format",
            "-show_chapters", "-show_data_hash", "sha256", "-of", "json", path }, token);
        if (probe.ExitCode != 0) throw new IOException($"FFprobe could not inspect the file. {probe.StandardError}");
        using var probeDocument = JsonDocument.Parse(probe.StandardOutput);
        JsonElement probeRoot = probeDocument.RootElement;
        JsonElement[] mkvTracks = Array(mkvRoot, "tracks").ToArray();
        JsonElement[] streams = Array(probeRoot, "streams").ToArray();
        var mapping = Correlate(mkvTracks, streams, matroska);
        JsonElement properties = Get(container, "properties");
        JsonElement format = Get(probeRoot, "format");
        long sizeBytes = new FileInfo(path).Length;
        double? duration = Number(properties, "duration") / 1_000_000_000d ?? Number(format, "duration");
        var tracks = mkvTracks.Select((track, index) => ReadTrack(path, track,
            mapping.TryGetValue(index, out int stream) ? streams[stream] : default, duration, sizeBytes)).ToArray();
        if (external)
        {
            for (int i = 0; i < tracks.Length; i++)
            {
                // Raw audio files such as WAV often expose no stream start_time in
                // their headers. Read a bounded packet sample rather than assuming zero.
                if (tracks[i] is { Kind: TrackKind.Audio, StartSeconds: null, StreamIndex: int index })
                    tracks[i] = tracks[i] with { StartSeconds = await ReadFirstTimestampAsync(path, index, token) };
            }
        }
        var chapters = Array(probeRoot, "chapters").Select(chapter => new ChapterInfo(
            Long(chapter, "id") ?? -1, Number(chapter, "start_time"), Number(chapter, "end_time"),
            Str(Get(chapter, "tags"), "title"), Dictionary(chapter))).ToArray();
        var attachments = Array(mkvRoot, "attachments").Select(attachment => new AttachmentInfo(
            Int(attachment, "id") ?? -1, Str(attachment, "file_name"), Str(attachment, "content_type"),
            Long(attachment, "size") ?? 0, Unsigned(Get(attachment, "properties"), "uid"),
            Str(attachment, "description"), Dictionary(attachment))).ToArray();

        return new MediaInfo
        {
            Path = path, Tracks = tracks, SizeBytes = sizeBytes,
            Duration = duration is >= 0 and < 922337203685 ? TimeSpan.FromSeconds(duration.Value) : null,
            Chapters = chapters, ChapterCount = Array(mkvRoot, "chapters").Sum(c => Int(c, "num_entries") ?? 0),
            Attachments = attachments, MkvProperties = Dictionary(properties), ProbeFormat = Dictionary(format),
            GlobalTagCount = Array(mkvRoot, "global_tags").Sum(t => Int(t, "num_entries") ?? 0),
            Warnings = Array(mkvRoot, "warnings").Select(w => w.GetString() ?? "").Where(w => w.Length != 0)
                .Concat(tracks.Where(t => t.MappingNote.Length != 0).Select(t => $"Track {t.MkvId}: {t.MappingNote}")).ToArray()
        };
    }

    private async Task<double?> ReadFirstTimestampAsync(string path, int streamIndex, CancellationToken token)
    {
        var probe = await ProcessRunner.RunAsync(tools.Ffprobe,
            ["-v", "error", "-select_streams", streamIndex.ToString(CultureInfo.InvariantCulture),
             "-read_intervals", "%+#128", "-show_entries", "packet=stream_index,pts_time", "-of", "json", path], token);
        if (probe.ExitCode != 0) return null;
        using var document = JsonDocument.Parse(probe.StandardOutput);
        return Number(Array(document.RootElement, "packets").FirstOrDefault(), "pts_time");
    }

    public Task<TrackInfo> ImportSubtitleAsync(string path, CancellationToken token = default)
    {
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            string fullPath = System.IO.Path.GetFullPath(path);
            if (!string.Equals(System.IO.Path.GetExtension(fullPath), ".srt", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose an SRT subtitle file.");
            SrtEncoding.Read(fullPath);
            token.ThrowIfCancellationRequested();
            long sizeBytes = new FileInfo(fullPath).Length;
            return new TrackInfo { Path = fullPath, Kind = TrackKind.Subtitles, Codec = "subrip", CodecId = "S_TEXT/UTF8",
                MkvCodecName = "SubRip/SRT",
                MkvId = 0, StreamIndex = 0, Name = System.IO.Path.GetFileNameWithoutExtension(fullPath), Language = "und",
                PayloadSizeBytes = sizeBytes, SourceFileSizeBytes = sizeBytes,
                Technical = "SubRip (SRT)" };
        }, token);
    }

    // The two programs use separate ID spaces. Match candidates by independent evidence from each inspection.
    // Identical or conflicting candidates remain unresolved, so they cannot be used to select an FFmpeg stream.
    internal static Dictionary<int, int> Correlate(JsonElement[] tracks, JsonElement[] streams, bool compareMatroskaFlags = true)
    {
        var candidates = new Dictionary<int, List<int>>();
        for (int i = 0; i < tracks.Length; i++)
        {
            JsonElement track = tracks[i];
            var matches = Enumerable.Range(0, streams.Length).Where(j => Matches(track, streams[j], compareMatroskaFlags)).ToList();
            var hashed = matches.Where(j => ExtradataMatches(track, streams[j])).ToList();
            var preferred = hashed.Count > 0 ? hashed : matches;
            if (compareMatroskaFlags && preferred.Count > 1)
            {
                // In Matroska the track name also distinguishes an unnamed track from
                // a named one. Use exact title evidence to break otherwise identical
                // matches, without rejecting a unique stream due to missing probe tags.
                string name = Str(Get(track, "properties"), "track_name");
                var exactNames = preferred.Where(j => string.Equals(name, Str(Get(streams[j], "tags"), "title"), StringComparison.Ordinal)).ToList();
                if (exactNames.Count > 0) preferred = exactNames;
            }
            candidates[i] = preferred;
        }

        var result = new Dictionary<int, int>();
        while (candidates.Count != 0)
        {
            var singles = candidates.Where(pair => pair.Value.Count == 1)
                .GroupBy(pair => pair.Value[0]).Where(group => group.Count() == 1)
                .Select(group => group.Single()).ToArray();
            if (singles.Length == 0) break;
            foreach (var pair in singles)
            {
                int stream = pair.Value[0];
                result[pair.Key] = stream;
                candidates.Remove(pair.Key);
                foreach (var other in candidates.Values) other.Remove(stream);
            }
        }
        return result;
    }

    private static bool Matches(JsonElement track, JsonElement stream, bool compareMatroskaFlags)
    {
        TrackKind kind = Kind(Str(track, "type"));
        if (kind == TrackKind.Other || kind != Kind(Str(stream, "codec_type"))) return false;
        var properties = Get(track, "properties");
        string codecId = Str(properties, "codec_id");
        string mkvCodec = CanonicalCodec(codecId, Str(track, "codec"));
        string probeCodec = Str(stream, "codec_name");
        if (string.IsNullOrEmpty(probeCodec) || (!string.Equals(mkvCodec, probeCodec, StringComparison.OrdinalIgnoreCase)
            && !(codecId.Length == 0 && mkvCodec == "ass" && probeCodec == "ssa")
            && !((codecId.StartsWith("A_PCM/", StringComparison.Ordinal) || codecId.Length == 0 && mkvCodec == "pcm") && probeCodec.StartsWith("pcm_", StringComparison.Ordinal)))) return false;

        var tags = Get(stream, "tags");
        string trackLanguage = Languages.Base(Str(properties, "language_ietf") is { Length: > 0 } ietf ? ietf : Str(properties, "language"));
        string probeLanguage = Languages.Base(Str(tags, "language"));
        if (trackLanguage != "und" && probeLanguage != "und" && trackLanguage != probeLanguage) return false;
        if (Conflict(Str(properties, "track_name"), Str(tags, "title"))) return false;
        foreach (string statistic in new[] { "BPS", "DURATION", "NUMBER_OF_FRAMES", "NUMBER_OF_BYTES" })
        {
            if (Conflict(TrackStatistic(properties, "tag_" + statistic), TrackStatistic(tags, statistic))) return false;
        }
        if (Conflict(Int(properties, "audio_channels"), Int(stream, "channels"))) return false;
        if (Conflict(Int(properties, "audio_sampling_frequency"), Int(stream, "sample_rate"))) return false;
        string dimensions = Str(properties, "pixel_dimensions");
        if (dimensions.Length > 0 && Int(stream, "width") is int width && Int(stream, "height") is int height
            && dimensions != $"{width}x{height}") return false;
        JsonElement disposition = Get(stream, "disposition");
        if (compareMatroskaFlags && Conflict(Bool(properties, "default_track"), Bool(disposition, "default"))) return false;
        if (compareMatroskaFlags && Conflict(Bool(properties, "forced_track"), Bool(disposition, "forced"))) return false;
        return true;
    }

    private static bool ExtradataMatches(JsonElement track, JsonElement stream)
    {
        var properties = Get(track, "properties");
        string hex = Str(properties, "codec_private_data");
        string hash = Str(stream, "extradata_hash");
        if (hex.Length == 0 || hash.Length == 0) return false;
        try
        {
            byte[] data = Convert.FromHexString(hex);
            if (HashMatches(data, hash)) return true;
            // Matroska FLAC CodecPrivate embeds the fLaC marker and metadata-block header.
            // FFprobe's FLAC stream extradata is the bare STREAMINFO payload.
            if (Str(properties, "codec_id") == "A_FLAC" && data.Length >= 42 && data.AsSpan(0, 4).SequenceEqual("fLaC"u8)
                && (data[4] & 0x7f) == 0 && data[5] == 0 && data[6] == 0 && data[7] == 34)
                return HashMatches(data.AsSpan(8, 34), hash);
        }
        catch (FormatException) { }
        return false;
    }

    private static bool HashMatches(ReadOnlySpan<byte> data, string hash) =>
        string.Equals("SHA256:" + Convert.ToHexString(SHA256.HashData(data)), hash, StringComparison.OrdinalIgnoreCase);

    private static TrackInfo ReadTrack(string path, JsonElement track, JsonElement stream, double? containerDuration, long fileSizeBytes)
    {
        var props = Get(track, "properties");
        var tags = Get(stream, "tags");
        long? byteCount = StatisticLong(props, "tag_NUMBER_OF_BYTES") ?? StatisticLong(tags, "NUMBER_OF_BYTES");
        double? statisticsDuration = TrackDuration(props, tags);
        double? streamDuration = Number(stream, "duration");
        long? streamBitrate = Long(stream, "bit_rate");
        string codecId = Str(props, "codec_id");
        string mkvCodecName = Str(track, "codec");
        string codec = Str(stream, "codec_name");
        if (codec.Length == 0) codec = CanonicalCodec(codecId, mkvCodecName);
        double? trackDuration = streamDuration ?? statisticsDuration;
        string language = Str(props, "language_ietf");
        if (language.Length == 0) language = Languages.Normalize(Str(props, "language"));
        TrackKind kind = Kind(Str(track, "type"));
        string profile = Str(stream, "profile");
        string layout = Str(stream, "channel_layout");
        int? width = Int(stream, "width");
        int? height = Int(stream, "height");
        string[] dimensions = Str(props, "pixel_dimensions").Split('x');
        if (dimensions.Length == 2)
        {
            if (int.TryParse(dimensions[0], out int w)) width ??= w;
            if (int.TryParse(dimensions[1], out int h)) height ??= h;
        }
        string hdr = DetectHdr(props, stream);
        int? channels = Int(stream, "channels") ?? Int(props, "audio_channels");
        string technical = kind switch
        {
            TrackKind.Video => Combine(width.HasValue && height.HasValue ? $"{width} × {height}" : "", profile, Str(stream, "pix_fmt"), hdr),
            TrackKind.Audio => Combine(layout.Length > 0 ? layout : channels.HasValue ? $"{channels} channels" : "", profile,
                (Int(stream, "sample_rate") ?? Int(props, "audio_sampling_frequency")) is int sampleRate ? $"{sampleRate} Hz" : ""),
            _ => mkvCodecName
        };
        return new TrackInfo
        {
            Path = path, MkvId = Int(track, "id") ?? throw new InvalidDataException("Track has no MKVToolNix ID."),
            Uid = Unsigned(props, "uid"), StreamIndex = Int(stream, "index"), Kind = kind, Codec = codec, CodecId = codecId,
            MkvCodecName = mkvCodecName,
            Name = Str(props, "track_name"), Language = language,
            Default = Bool(props, "default_track") ?? true, Forced = Bool(props, "forced_track") ?? false,
            Channels = channels, ChannelLayout = layout,
            Bitrate = streamBitrate ?? StatisticLong(props, "tag_BPS") ?? StatisticLong(tags, "BPS"),
            PayloadSizeBytes = TrustTrackByteCount(codec, byteCount, fileSizeBytes, trackDuration, streamBitrate) ? byteCount : null,
            SourceFileSizeBytes = fileSizeBytes,
            Width = width, Height = height, Hdr = hdr, Technical = technical,
            Atmos = kind == TrackKind.Audio && (mkvCodecName.Contains("Atmos", StringComparison.OrdinalIgnoreCase)
                || profile.Contains("Atmos", StringComparison.OrdinalIgnoreCase)
                || Str(stream, "codec_long_name").Contains("Atmos", StringComparison.OrdinalIgnoreCase)) ? true : null,
            StartSeconds = Number(props, "minimum_timestamp") / 1_000_000_000d ?? Number(stream, "start_time"),
            DurationSeconds = trackDuration ?? containerDuration,
            TrackDurationSeconds = statisticsDuration ?? streamDuration,
            MappingNote = stream.ValueKind == JsonValueKind.Undefined ? "Could not safely correlate this track with an FFprobe stream." : "",
            MkvProperties = Dictionary(props), ProbeProperties = Dictionary(stream)
        };
    }

    private static string DetectHdr(JsonElement props, JsonElement stream)
    {
        var result = new List<string>();
        string transfer = Str(stream, "color_transfer");
        int? mkvTransfer = Int(props, "color_transfer_characteristics");
        string sideData = Get(stream, "side_data_list").ValueKind == JsonValueKind.Array ? Get(stream, "side_data_list").GetRawText() : "";
        if (sideData.Contains("DOVI", StringComparison.OrdinalIgnoreCase) || sideData.Contains("Dolby Vision", StringComparison.OrdinalIgnoreCase))
            result.Add("Dolby Vision");
        if (sideData.Contains("2094-40", StringComparison.OrdinalIgnoreCase) || sideData.Contains("HDR10+", StringComparison.OrdinalIgnoreCase))
            result.Add("HDR10+");
        if (transfer == "smpte2084" || mkvTransfer == 16)
        {
            bool mastering = sideData.Contains("Mastering display metadata", StringComparison.OrdinalIgnoreCase)
                || (Get(props, "chromaticity_coordinates").ValueKind != JsonValueKind.Undefined && Get(props, "max_luminance").ValueKind != JsonValueKind.Undefined);
            result.Add(mastering ? "HDR10" : "HDR (PQ)");
        }
        if (transfer == "arib-std-b67" || mkvTransfer == 18) result.Add("HLG");
        return string.Join(", ", result);
    }

    private static TrackKind Kind(string kind) => kind switch
    {
        "video" => TrackKind.Video,
        "audio" => TrackKind.Audio,
        "subtitle" or "subtitles" => TrackKind.Subtitles,
        _ => TrackKind.Other
    };

    private static string CanonicalCodec(string id, string display) => id switch
    {
        "V_MPEG4/ISO/AVC" => "h264", "V_MPEGH/ISO/HEVC" => "hevc", "V_MPEGI/ISO/VVC" => "vvc",
        "V_AV1" => "av1", "V_VP9" => "vp9", "V_VP8" => "vp8", "V_MPEG2" => "mpeg2video",
        "V_MPEG1" => "mpeg1video", "V_MS/VFW/FOURCC" when display.Contains("VC-1", StringComparison.OrdinalIgnoreCase) => "vc1",
        "V_MPEG4/ISO/ASP" or "V_MPEG4/ISO/SP" or "V_MPEG4/ISO/AP" => "mpeg4",
        "V_THEORA" => "theora", "V_FFV1" => "ffv1", "V_PRORES" => "prores",
        "A_FLAC" => "flac", "A_AC3" or "A_AC3/BSID9" or "A_AC3/BSID10" => "ac3", "A_EAC3" => "eac3",
        "A_TRUEHD" => "truehd", "A_MLP" => "mlp", "A_DTS" or "A_DTS/EXPRESS" or "A_DTS/LOSSLESS" => "dts",
        "A_OPUS" => "opus", "A_VORBIS" => "vorbis", "A_MPEG/L3" => "mp3", "A_MPEG/L2" => "mp2", "A_MPEG/L1" => "mp1",
        "A_ALAC" => "alac", "A_WAVPACK4" => "wavpack", "A_TTA1" => "tta",
        "S_TEXT/UTF8" => "subrip", "S_TEXT/ASS" => "ass", "S_TEXT/SSA" => "ssa", "S_HDMV/PGS" => "hdmv_pgs_subtitle",
        "S_VOBSUB" => "dvd_subtitle", "S_DVBSUB" => "dvb_subtitle", "S_TEXT/WEBVTT" => "webvtt",
        _ when id.StartsWith("A_AAC", StringComparison.Ordinal) => "aac",
        _ when display.Contains("SubStationAlpha", StringComparison.OrdinalIgnoreCase) => "ass",
        _ when display.Contains("PGS", StringComparison.OrdinalIgnoreCase) => "hdmv_pgs_subtitle",
        _ when display.Contains("VobSub", StringComparison.OrdinalIgnoreCase) => "dvd_subtitle",
        _ when display.Contains("WebVTT", StringComparison.OrdinalIgnoreCase) => "webvtt",
        _ when display.Contains("SubRip", StringComparison.OrdinalIgnoreCase) => "subrip",
        _ when display.Contains("H.264", StringComparison.OrdinalIgnoreCase) || display.Contains("AVC/", StringComparison.OrdinalIgnoreCase) => "h264",
        _ when display.Contains("H.265", StringComparison.OrdinalIgnoreCase) || display.Contains("HEVC", StringComparison.OrdinalIgnoreCase) => "hevc",
        _ when display.Contains("DTS", StringComparison.OrdinalIgnoreCase) => "dts",
        _ when display.Contains("TrueHD", StringComparison.OrdinalIgnoreCase) => "truehd",
        _ when display.Contains("AAC", StringComparison.OrdinalIgnoreCase) => "aac",
        _ when display.Contains("E-AC-3", StringComparison.OrdinalIgnoreCase) || display.Contains("E-AC3", StringComparison.OrdinalIgnoreCase) || display.Contains("Dolby Digital Plus", StringComparison.OrdinalIgnoreCase) => "eac3",
        _ when display.Contains("AC-3", StringComparison.OrdinalIgnoreCase) || display.Contains("Dolby Digital", StringComparison.OrdinalIgnoreCase) => "ac3",
        _ when display.Contains("Layer III", StringComparison.OrdinalIgnoreCase) || display.Contains("MP3", StringComparison.OrdinalIgnoreCase) => "mp3",
        _ when display.Contains("Layer II", StringComparison.OrdinalIgnoreCase) => "mp2",
        _ when display.Contains("PCM", StringComparison.OrdinalIgnoreCase) => "pcm",
        _ when id.Length != 0 => id.ToLowerInvariant(),
        _ => display.ToLowerInvariant()
    };

    private static bool Conflict<T>(T? first, T? second) where T : struct =>
        first.HasValue && second.HasValue && !EqualityComparer<T>.Default.Equals(first.Value, second.Value);
    private static bool Conflict(string first, string second) => first.Length != 0 && second.Length != 0 && first != second;
    private static string Combine(params string[] values) => string.Join(" · ", values.Where(v => v.Length != 0));

    private static string TrackStatistic(JsonElement value, string statistic)
    {
        if (value.ValueKind != JsonValueKind.Object) return "";
        var matches = value.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String
            && (p.Name.Equals(statistic, StringComparison.OrdinalIgnoreCase)
                || p.Name.Equals(statistic + "-eng", StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Value.GetString() ?? "").Distinct().ToArray();
        return matches.Length == 1 ? matches[0].Trim() : "";
    }

    private static long? StatisticLong(JsonElement value, string statistic) =>
        long.TryParse(TrackStatistic(value, statistic), NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) ? number : null;

    private static bool TrustTrackByteCount(string codec, long? byteCount, long fileSizeBytes, double? duration, long? streamBitrate)
    {
        if (byteCount is not long bytes || bytes < 0 || bytes > fileSizeBytes) return false;
        if (codec is not ("ac3" or "eac3") || duration is not double seconds || seconds <= 0 ||
            streamBitrate is not long bitrate || bitrate <= 0)
            return true;

        // A remux or transcode can carry over obsolete Matroska statistics.
        // Keep the tag when the two sources broadly agree. Otherwise let the UI
        // show an estimate based on the bitrate FFprobe read from the stream.
        double taggedAverage = bytes * 8d / seconds;
        return Math.Abs(taggedAverage - bitrate) <= 0.25d * bitrate;
    }

    private static double? TrackDuration(JsonElement props, JsonElement tags)
    {
        string duration = TrackStatistic(props, "tag_DURATION");
        if (duration.Length == 0) duration = TrackStatistic(tags, "DURATION");
        string[] parts = duration.Split(':');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int hours) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            !double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double seconds) ||
            minutes >= 60 || seconds is < 0 or >= 60 || !double.IsFinite(seconds))
            return null;
        return hours * 3600d + minutes * 60d + seconds;
    }

    private static JsonElement Get(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var found) ? found : default;
    private static IEnumerable<JsonElement> Array(JsonElement value, string key) =>
        Get(value, key) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().ToArray() : System.Array.Empty<JsonElement>();
    private static string Str(JsonElement value, string key) =>
        Get(value, key) is { ValueKind: JsonValueKind.String } text ? text.GetString() ?? "" : "";
    private static double? Number(JsonElement value, string key) => double.TryParse(Text(value, key), NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
        && double.IsFinite(n) ? n : null;
    private static int? Int(JsonElement value, string key) => int.TryParse(Text(value, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : null;
    private static long? Long(JsonElement value, string key) => long.TryParse(Text(value, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : null;
    private static ulong? Unsigned(JsonElement value, string key) => ulong.TryParse(Text(value, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong n) ? n : null;
    private static string Text(JsonElement value, string key) => Get(value, key) switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString() ?? "",
        { ValueKind: JsonValueKind.Number } number => number.GetRawText(),
        _ => ""
    };
    private static bool? Bool(JsonElement value, string key) => Get(value, key) switch
    {
        { ValueKind: JsonValueKind.True } => true, { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.Number } number when number.TryGetInt32(out int n) => n != 0,
        _ => null
    };
    private static IReadOnlyDictionary<string, JsonElement> Dictionary(JsonElement value) => new ReadOnlyDictionary<string, JsonElement>(
        value.ValueKind == JsonValueKind.Object ? value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()) : new());
}
