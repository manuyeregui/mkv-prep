using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MkvPrep.Core;

public sealed record TechnicalMetadataRow(string Field, string Value, string Section = "General");

/// <summary>Read-only technical metadata for input files and planned tracks.</summary>
public sealed class TechnicalMetadataService(Toolchain tools)
{
    private sealed record Report(JsonElement[] Tracks, string Library, string? Note);
    private sealed record CacheEntry(long Size, DateTime Modified, Report Report);
    private readonly string? mediaInfo = FindMediaInfo();
    private readonly Dictionary<string, CacheEntry> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim cacheGate = new(1);

    public async Task<IReadOnlyList<TechnicalMetadataRow>> GetFileAsync(MediaInfo media, CancellationToken token = default)
    {
        var rows = new List<TechnicalMetadataRow>();
        var report = await GetReportAsync(media.Path, token);
        var general = report.Tracks.FirstOrDefault(track => Read(track, "@type") == "General");
        if (general.ValueKind == JsonValueKind.Object)
        {
            AppendMediaInfo(rows, general, "General");
            Add(rows, "General", "MediaInfo library", report.Library);
        }
        else
        {
            Add(rows, "General", "Complete name", media.Path);
            Add(rows, "General", "Format", Read(media.ProbeFormat, "format_long_name"));
            Add(rows, "General", "File size", FormatBytes(media.SizeBytes));
            Add(rows, "General", "Duration", FormatDuration(media.Duration?.TotalSeconds));
            Add(rows, "General", "Overall bit rate", FormatBitrate(ReadLong(media.ProbeFormat, "bit_rate")));
            Add(rows, "General", "MediaInfo", report.Note);
        }

        Add(rows, "File summary", "Complete name", media.Path);
        Add(rows, "File summary", "File size (bytes)", media.SizeBytes);
        Add(rows, "File summary", "Total tracks", media.Tracks.Count);
        Add(rows, "File summary", "Video tracks", media.Tracks.Count(track => track.Kind == TrackKind.Video));
        Add(rows, "File summary", "Audio tracks", media.Tracks.Count(track => track.Kind == TrackKind.Audio));
        Add(rows, "File summary", "Subtitle tracks", media.Tracks.Count(track => track.Kind == TrackKind.Subtitles));
        Add(rows, "File summary", "HDR format", media.Hdr);
        Add(rows, "File summary", "Chapter count", media.ChapterCount);
        Add(rows, "File summary", "Attachment count", media.Attachments.Count);
        Add(rows, "File summary", "Global tag count", media.GlobalTagCount);

        foreach (var attachment in media.Attachments)
        {
            string section = $"Attachment {attachment.Id}: {attachment.Name}";
            Add(rows, section, "Name", attachment.Name);
            Add(rows, section, "Content type", attachment.ContentType);
            Add(rows, section, "Size", FormatBytes(attachment.SizeBytes));
            Add(rows, section, "Unique ID", attachment.Uid);
            Add(rows, section, "Description", attachment.Description);
            AppendProperties(rows, section, attachment.Properties);
        }
        foreach (var chapter in media.Chapters)
        {
            string section = $"Chapter {chapter.Id}";
            Add(rows, section, "Name", chapter.Name);
            Add(rows, section, "Start time", FormatDuration(chapter.StartSeconds));
            Add(rows, section, "End time", FormatDuration(chapter.EndSeconds));
            AppendProperties(rows, section, chapter.Properties);
        }
        foreach (var menu in report.Tracks.Where(track => Read(track, "@type") == "Menu"))
            AppendMediaInfo(rows, menu, "MediaInfo chapters");

        if (media.ProbeFormat.Count > 0)
            AppendProperties(rows, "FFprobe · Container", media.ProbeFormat);
        else
            AppendProperties(rows, "FFprobe · Container", (await ProbeAsync(media.Path, token)).Format);
        AppendProperties(rows, "MKVToolNix · Container", media.MkvProperties);
        foreach (string warning in media.Warnings)
            Add(rows, "Inspection messages", "Warning", warning);
        return rows;
    }

    public async Task<IReadOnlyList<TechnicalMetadataRow>> GetTrackAsync(PlannedTrack track, CancellationToken token = default)
    {
        // The plan can be edited while an information request is running.
        track = track.Snapshot();
        var source = track.Source;
        var rows = new List<TechnicalMetadataRow>();
        var planRows = new List<TechnicalMetadataRow>();
        bool generated = track.Origin == TrackOrigin.DerivedAudio;
        string section = generated ? "Planned audio output" : "Output plan";
        Add(planRows, section, "Track ID", track.DisplayId ?? track.MkvId);
        Add(planRows, section, "Title", track.Name);
        Add(planRows, section, "Type", track.Kind);
        Add(planRows, section, "Language", track.Language);
        Add(planRows, section, "Default", track.Default);
        Add(planRows, section, "Forced", track.Forced);
        Add(planRows, section, "Included", track.Include);
        Add(planRows, section, "Delay", $"{track.DelayMs} ms");
        Add(planRows, section, "Source file", track.SourcePath);
        if (generated)
        {
            rows.AddRange(planRows);
            Add(rows, section, "Generated from track", track.GeneratedFromDisplayId ?? track.MkvId);
            Add(rows, section, "Output format", track.CodecLabel);
            Add(rows, section, "Output bit rate", track.AudioCodec == "flac" ? "Automatic (lossless)" : FormatBitrate(track.Bitrate));
            Add(rows, section, "Output channels", track.Channels);
            try
            {
                var configuration = AudioEncodingOptions.Resolve(source, track.AudioCodec, track.AudioChannels);
                Add(rows, section, "Output sampling rate", $"{configuration.SampleRate:N0} Hz");
                Add(rows, section, "Output channel layout", configuration.Layout);
                if (configuration.IsExperimental)
                    Add(rows, section, "Encoder", ExperimentalEac3Encoder.Name + " — verify playback on your device; Atmos objects are not retained.");
                if (configuration.UsesDolbyEncodingEngine)
                    Add(rows, section, "Encoder", DolbyEncodingEngine.Name);
                else if (configuration.IsJoc)
                    Add(rows, section, "Encoder", ExperimentalJocEncoder.Warning);
            }
            catch (InvalidOperationException exception)
            {
                Add(rows, section, "Audio configuration", exception.Message);
            }
            Add(rows, section, "State", "Audio will be generated during processing; the following metadata describes its source.");
        }

        var report = await GetReportAsync(source.Path, token);
        var match = MatchTrack(source, report.Tracks);
        string informationSection = generated ? "MediaInfo · Source track" : "MediaInfo";
        if (match.ValueKind == JsonValueKind.Object)
        {
            AppendMediaInfo(rows, match, informationSection);
            Add(rows, informationSection, "MediaInfo library", report.Library);
        }
        else
        {
            Add(rows, informationSection, "MediaInfo", report.Note ??
                "The MediaInfo entry could not be matched safely to this track. Available inspection metadata is included below.");
        }
        if (!generated) rows.AddRange(planRows);

        Add(rows, "Source track", "Source file", source.Path);
        Add(rows, "Source track", "Source track ID (MKVToolNix)", source.MkvId);
        Add(rows, "Source track", "FFprobe stream index", source.StreamIndex);
        Add(rows, "Source track", "Unique ID", source.Uid);
        Add(rows, "Source track", "Format", source.CodecLabel);
        Add(rows, "Source track", "Codec ID", source.CodecId);
        Add(rows, "Source track", "Title", source.Name);
        Add(rows, "Source track", "Language", source.Language);
        Add(rows, "Source track", "Default", source.Default);
        Add(rows, "Source track", "Forced", source.Forced);
        Add(rows, "Source track", "Duration", FormatDuration(source.DurationSeconds));
        Add(rows, "Source track", "Start time", FormatDuration(source.StartSeconds));
        Add(rows, "Source track", "Bit rate", FormatBitrate(source.Bitrate));
        Add(rows, "Source track", "Width", source.Width is int width ? $"{width} pixels" : null);
        Add(rows, "Source track", "Height", source.Height is int height ? $"{height} pixels" : null);
        Add(rows, "Source track", "HDR format", source.Hdr);
        Add(rows, "Source track", "Channel(s)", source.Channels);
        Add(rows, "Source track", "Channel layout", source.ChannelLayout);
        Add(rows, "Source track", "Atmos", source.Atmos);
        Add(rows, "Source track", "Technical details", source.Technical);
        Add(rows, "Source track", "Inspection note", source.MappingNote);
        if (source.ProbeProperties.Count > 0)
            AppendProperties(rows, "FFprobe · Stream", source.ProbeProperties);
        else if (source.StreamIndex is int index)
        {
            var probe = await ProbeAsync(source.Path, token);
            var stream = probe.Streams.FirstOrDefault(item => ReadLong(item, "index") == index);
            AppendProperties(rows, "FFprobe · Stream", Properties(stream));
        }
        AppendProperties(rows, "MKVToolNix · Track", source.MkvProperties);
        return rows;
    }

    private async Task<Report> GetReportAsync(string path, CancellationToken token)
    {
        if (mediaInfo is null)
            return new([], "", "MediaInfo CLI was not found. Showing the available MKVToolNix and FFprobe inspection data.");

        await cacheGate.WaitAsync(token);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return new([], "", "The input file is no longer available.");
            path = file.FullName;
            if (cache.TryGetValue(path, out var existing) && existing.Size == file.Length && existing.Modified == file.LastWriteTimeUtc)
                return existing.Report;

            try
            {
                var output = new StringBuilder();
                const int maxReportChars = 32 * 1024 * 1024;
                var result = await ProcessRunner.RunAsync(mediaInfo, ["--Output=JSON", "--Full", "--File_TestContinuousFileNames=0", path],
                    token, onOutput: line =>
                    {
                        if (line.Length >= maxReportChars - output.Length)
                            throw new IOException("The MediaInfo report exceeds 32 million characters.");
                        output.AppendLine(line);
                    }, captureOutput: false);
                if (result.ExitCode != 0)
                    return new([], "", $"MediaInfo could not inspect this file (exit code {result.ExitCode}).");
                // Some Windows builds emit a UTF-8 byte-order mark before the JSON.
                using var document = JsonDocument.Parse(output.ToString().TrimStart('\uFEFF'));
                var tracks = Member(Member(document.RootElement, "media"), "track");
                if (tracks.ValueKind != JsonValueKind.Array)
                    return new([], "", "MediaInfo returned no technical metadata for this file.");
                var library = Member(document.RootElement, "creatingLibrary");
                var report = new Report(tracks.EnumerateArray().Select(track => track.Clone()).ToArray(),
                    $"{Read(library, "name")} {Read(library, "version")}".Trim(), null);
                cache[path] = new(file.Length, file.LastWriteTimeUtc, report);
                return report;
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                return new([], "", $"MediaInfo inspection unavailable: {exception.Message}");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new([], "", $"MediaInfo inspection unavailable: {exception.Message}");
        }
        finally
        {
            cacheGate.Release();
        }
    }

    private async Task<(IReadOnlyDictionary<string, JsonElement> Format, JsonElement[] Streams)> ProbeAsync(string path, CancellationToken token)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(tools.Ffprobe, ["-v", "error", "-show_streams", "-show_format", "-of", "json", path], token);
            if (result.ExitCode == 0)
            {
                using var document = JsonDocument.Parse(result.StandardOutput);
                var streams = Member(document.RootElement, "streams");
                return (Properties(Member(document.RootElement, "format")),
                    streams.ValueKind == JsonValueKind.Array ? streams.EnumerateArray().Select(stream => stream.Clone()).ToArray() : []);
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        return (new Dictionary<string, JsonElement>(), []);
    }

    private static JsonElement MatchTrack(TrackInfo source, JsonElement[] entries)
    {
        string type = source.Kind switch
        {
            TrackKind.Video => "Video",
            TrackKind.Audio => "Audio",
            TrackKind.Subtitles => "Text",
            _ => "Other"
        };
        var candidates = entries.Where(entry => Read(entry, "@type") == type).ToArray();
        if (source.Uid is ulong uid)
        {
            var matchingUid = candidates.Where(entry => ReadUnsigned(entry, "UniqueID") == uid).ToArray();
            if (matchingUid.Length == 1) return matchingUid[0];
            // An explicitly different Matroska track UID is stronger evidence than position.
            if (candidates.Any(entry => ReadUnsigned(entry, "UniqueID").HasValue)) return default;
        }

        ulong? sourceNumber = ReadUnsigned(source.MkvProperties, "number") ?? ReadUnsigned(source.ProbeProperties, "id");
        if (sourceNumber.HasValue)
        {
            var matchingNumber = candidates.Where(entry => ReadUnsigned(entry, "ID") == sourceNumber && Consistent(source, entry)).ToArray();
            if (matchingNumber.Length == 1) return matchingNumber[0];
        }

        if (source.StreamIndex is int index)
        {
            var matchingOrder = candidates.Where(entry => ReadLong(entry, "StreamOrder") == index && Consistent(source, entry)).ToArray();
            if (matchingOrder.Length == 1) return matchingOrder[0];
        }

        if (candidates.Length == 1 && Consistent(source, candidates[0]) &&
            (source.StreamIndex.HasValue || Path.GetExtension(source.Path).Equals(".srt", StringComparison.OrdinalIgnoreCase)))
            return candidates[0];
        return default;
    }

    private static bool Consistent(TrackInfo source, JsonElement candidate)
    {
        string candidateTitle = Read(candidate, "Title");
        string candidateLanguage = Read(candidate, "Language");
        string codecId = Read(candidate, "CodecID");
        return !Conflict(source.Channels, ReadLong(candidate, "Channels")) &&
            !Conflict(source.Width, ReadLong(candidate, "Width")) &&
            !Conflict(source.Height, ReadLong(candidate, "Height")) &&
            !Conflict(ReadLong(source.ProbeProperties, "sample_rate"), ReadLong(candidate, "SamplingRate")) &&
            (source.Name.Length == 0 || candidateTitle.Length == 0 || source.Name.Equals(candidateTitle, StringComparison.Ordinal)) &&
            (source.Language == "und" || candidateLanguage.Length == 0 || candidateLanguage == "und" ||
             Languages.Base(source.Language) == Languages.Base(candidateLanguage)) &&
            (source.CodecId.Length == 0 || codecId.Length == 0 || source.CodecId.Equals(codecId, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Conflict(long? left, long? right) => left.HasValue && right.HasValue && left != right;

    private static void AppendMediaInfo(List<TechnicalMetadataRow> rows, JsonElement track, string section)
    {
        var fields = Properties(track);
        // Keep the most useful fields at the top and retain the rest of the full report below them.
        string[] priority = Read(track, "@type") == "General"
            ? ["CompleteName", "Format", "Format_Version", "FileSize", "Duration", "OverallBitRate_Mode", "OverallBitRate", "FrameRate", "Title", "Encoded_Date", "Encoded_Application", "Encoded_Library", "UniqueID", "Cover", "Attachments"]
            : ["ID", "ID_Original_SourceMedium", "Format", "Format_Info", "Format_Commercial_IfAny", "Format_Profile", "HDR_Format", "HDR_Format_String", "CodecID", "CodecID_Info", "Duration", "BitRate_Mode", "BitRate", "Width", "Height", "DisplayAspectRatio", "FrameRate_Mode", "FrameRate", "Channel(s)", "Channels", "ChannelLayout", "SamplingRate", "ColorSpace", "ChromaSubsampling", "BitDepth", "Compression_Mode", "StreamSize", "Elements_Count", "Title", "Language", "Default", "Forced", "UniqueID"];
        foreach (var pair in fields.OrderBy(pair =>
                 {
                     int index = Array.IndexOf(priority, pair.Key);
                     return index >= 0 ? index : int.MaxValue;
                 }))
        {
            string key = pair.Key;
            // MediaInfo's Full JSON repeats fields in several alternate display formats.
            // Prefer its localized human-readable units and retain one exact value when it adds information.
            if (key.StartsWith('@') || key is "Count" ||
                (Regex.IsMatch(key, @"_String\d*$") && fields.ContainsKey(Regex.Replace(key, @"_String\d*$", ""))))
                continue;
            if (pair.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                AppendElement(rows, section, key == "extra" ? "" : Humanize(key), pair.Value);
                continue;
            }
            string value = Scalar(pair.Value);
            string formatted = Read(fields, key + "_String");
            if (formatted.Length == 0) formatted = value;
            if (key == "Format_Version" && formatted.All(char.IsDigit)) formatted = $"Version {formatted}";
            Add(rows, section, Humanize(key), formatted);
            if (value != formatted && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) &&
                !formatted.Contains(value, StringComparison.Ordinal))
                Add(rows, section + " · Exact values", Humanize(key), value);
        }
    }

    private static void AppendProperties(List<TechnicalMetadataRow> rows, string section, IReadOnlyDictionary<string, JsonElement> properties)
    {
        foreach (var pair in properties)
            AppendElement(rows, section, Humanize(pair.Key), pair.Value);
    }

    private static void AppendElement(List<TechnicalMetadataRow> rows, string section, string label, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in value.EnumerateObject())
                AppendElement(rows, section, label.Length == 0 ? Humanize(child.Name) : $"{label} · {Humanize(child.Name)}", child.Value);
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (var child in value.EnumerateArray())
                AppendElement(rows, section, $"{label} {++index}", child);
        }
        else
            Add(rows, section, label, Scalar(value));
    }

    private static void Add(List<TechnicalMetadataRow> rows, string section, string field, object? value)
    {
        string text = value switch
        {
            null => "",
            bool flag => flag ? "Yes" : "No",
            IFormattable formatted => formatted.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? ""
        };
        if (!string.IsNullOrWhiteSpace(text))
            rows.Add(new(field, text, section));
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.##} {units[unit]} ({bytes:N0} bytes)";
    }

    private static string? FormatBitrate(long? bits) => bits is > 0
        ? bits >= 1_000_000 ? $"{bits / 1_000_000d:0.###} Mb/s ({bits:N0} b/s)" : $"{bits / 1_000d:0.###} kb/s ({bits:N0} b/s)"
        : null;

    private static string? FormatDuration(double? seconds) => seconds is double duration && double.IsFinite(duration) &&
        Math.Abs(duration) < TimeSpan.MaxValue.TotalSeconds
        ? TimeSpan.FromSeconds(duration).ToString("c", CultureInfo.InvariantCulture) : null;

    private static string Humanize(string key) => key switch
    {
        "UniqueID" or "uid" => "Unique ID",
        "ID" => "ID",
        "CodecID" => "Codec ID",
        "CodecID_Info" => "Codec ID/Info",
        "Format_Info" => "Format/Info",
        "Format_Commercial_IfAny" => "Commercial name",
        "Encoded_Application" => "Writing application",
        "Encoded_Library" => "Writing library",
        "Encoded_Library_Settings" => "Encoding settings",
        "Encoded_Date" => "Encoded date",
        "BitRate" => "Bit rate",
        "OverallBitRate" => "Overall bit rate",
        "BitRate_Mode" => "Bit rate mode",
        "OverallBitRate_Mode" => "Overall bit rate mode",
        "Channels" => "Channel(s)",
        "SamplingRate" => "Sampling rate",
        "FrameRate" => "Frame rate",
        "FrameRate_Mode" => "Frame rate mode",
        "StreamSize" => "Stream size",
        "Elements_Count" => "Count of elements",
        "MD5_Unencoded" => "MD5 of the unencoded content",
        _ => MakeWords(key)
    };

    private static string MakeWords(string key)
    {
        string name = key.TrimStart('@').Replace('_', ' ');
        name = Regex.Replace(name, @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
        // Keep acronyms intact while displaying field names consistently.
        return name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];
    }

    private static string? FindMediaInfo()
    {
        string executable = OperatingSystem.IsWindows() ? "MediaInfo.exe" : "mediainfo";
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programsX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] directories = [
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "tools", "MediaInfo"),
            Path.Combine(programs, "MediaInfo_CLI"),
            Path.Combine(programsX86, "MediaInfo_CLI"),
            Path.Combine(local, "Microsoft", "WinGet", "Links"),
            .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        ];
        foreach (string directory in directories)
        {
            // A GUI-only installation's MediaInfo.exe is not the CLI.
            if (Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar)).Equals("MediaInfo", StringComparison.OrdinalIgnoreCase) &&
                !directory.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)) continue;
            string candidate = Path.Combine(directory.Trim('"'), executable);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    private static IReadOnlyDictionary<string, JsonElement> Properties(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object ? element.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.Clone())
            : new Dictionary<string, JsonElement>();
    private static JsonElement Member(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;
    private static string Read(JsonElement element, string key) => Scalar(Member(element, key));
    private static string Read(IReadOnlyDictionary<string, JsonElement> properties, string key) =>
        properties.TryGetValue(key, out var value) ? Scalar(value) : "";
    private static string Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "Yes",
        JsonValueKind.False => "No",
        _ => ""
    };
    private static long? ReadLong(JsonElement element, string key) =>
        long.TryParse(Read(element, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    private static long? ReadLong(IReadOnlyDictionary<string, JsonElement> properties, string key) =>
        long.TryParse(Read(properties, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    private static ulong? ReadUnsigned(JsonElement element, string key) => ParseUnsigned(Read(element, key));
    private static ulong? ReadUnsigned(IReadOnlyDictionary<string, JsonElement> properties, string key) => ParseUnsigned(Read(properties, key));
    private static ulong? ParseUnsigned(string value) =>
        value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.TryParse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : null
            : ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
}
