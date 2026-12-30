using System.Globalization;
using System.Text.Json;

namespace MkvPrep.Core;

/// <summary>Converts a TrueHD object presentation to an independent E-AC3 JOC stream.</summary>
public static class ExperimentalJocEncoder
{
    public const string Codec = "eac3-joc";
    public const string Label = "E-AC3 Atmos";
    public const string Warning = "Experimental E-AC3 JOC. Some TVs and soundbars play only 5.1 even when the JOC data passes verification. Re-encoding can change spatial metadata. Keep the original TrueHD track and test Atmos playback on your device.";
    public const int SampleRate = 48000;
    public const int Bitrate = 1024;
    // Budget for the multichannel master (ADM or DAMF), metadata and the extracted TrueHD stream.
    public const int ScratchBytesPerSecond = 7_000_000;
    private const int FrameSamples = 1536;
    internal const double DurationTolerance = 2d * FrameSamples / SampleRate;

    public static bool IsAvailable => FindDecoder(requireEncoder: true) is not null;

    public static bool SupportsSource(TrackInfo source) => source is
        { Kind: TrackKind.Audio, Codec: "truehd", Atmos: true, StreamIndex: not null, Channels: > 0 } &&
        AudioEncodingOptions.ReadSampleRate(source) == SampleRate;

    internal sealed record PacketTimeline(double Start, double End, long Packets)
    {
        public double Duration => End - Start;
    }

    internal static string? FindDecoder(bool requireEncoder = false)
    {
        string? InDirectory(string directory)
        {
            string decoder = Path.Combine(directory, "tools", "experimental-joc", "oadec.exe");
            return File.Exists(decoder) && (!requireEncoder || File.Exists(EncoderBeside(decoder))) ? decoder : null;
        }

        if (InDirectory(AppContext.BaseDirectory) is { } installed) return installed;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MkvPrep.sln"))) return InDirectory(directory.FullName);
        return null;
    }

    private static string EncoderBeside(string decoder) => Path.Combine(Path.GetDirectoryName(decoder)!, "jocforge.exe");

    internal static async Task EncodeAsync(Toolchain tools, TrackInfo source, AudioEncodingConfiguration configuration,
        int bitrate, string output, List<string> log,
        StepProgress progress, CancellationToken token)
    {
        var dolbyJob = configuration.UsesDolbyEncodingEngine
            ? DolbyEncodingEngine.PrepareJob(tools.DolbyEncodingEnginePath, bitrate) : null;
        string decoder = FindDecoder(requireEncoder: dolbyJob is null) ??
            throw new InvalidOperationException("The tools required for the selected E-AC3 Atmos encoder are unavailable.");
        if (!SupportsSource(source) || source.StreamIndex is not int index)
            throw new InvalidOperationException("E-AC3 Atmos requires an identified 48 kHz TrueHD source with Atmos objects.");

        string stem = Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output));
        string truehd = stem + ".thd", master = stem + "-master", raw = stem + ".ec3";
        if (dolbyJob is null) log.Add(Warning);
        progress(ProcessingStep.CheckSourceTiming, null);
        var input = await ScanTimelineAsync(tools, source.Path, index.ToString(CultureInfo.InvariantCulture), 40d / SampleRate, token,
            (percent, detail) => progress(ProcessingStep.CheckSourceTiming, percent, detail));
        if (input.Start < -.001)
            throw new InvalidDataException("Atmos conversion requires a TrueHD stream with a nonnegative start timestamp.");

        progress(ProcessingStep.ExtractTrueHd, null);
        await ExtractTrueHdAsync(tools, source.Path, index, truehd, log, token, progress, input.Duration);

        long originalSamples;
        progress(ProcessingStep.PrepareAtmosMaster, null, dolbyJob is null ? "ADM" : "DAMF");
        void ReportMaster(double? percent, string detail) => progress(ProcessingStep.PrepareAtmosMaster, percent, detail);
        if (dolbyJob is not null)
        {
            originalSamples = await AtmosMasterExporter.WriteMasterAsync(decoder, truehd, master, input.Duration, log, token, ReportMaster);
            await DolbyEncodingEngine.EncodeAsync(dolbyJob, master + ".atmos", raw, originalSamples / (double)SampleRate, log, progress, token);
        }
        else
        {
            string adm = master + ".wav";
            using var extraction = await RunReportAsync(decoder, ["decode", truehd, "--format", "adm", "-o", master,
                "--warp-mode", "normal", "--adm-interpolation", "real", "--json"], log, token, ReportMaster);
            var objects = Member(extraction.RootElement, "object_output");
            var sets = Member(objects, "sets");
            if (sets.ValueKind != JsonValueKind.Array || sets.GetArrayLength() != 1 || Count(objects, "metadata_events") <= 0 || !File.Exists(adm))
                throw new InvalidDataException("The decoder did not produce one ADM master with Atmos position data.");
            originalSamples = Count(sets[0], "samples");
            if (Count(sets[0], "rate") != SampleRate || originalSamples <= 0 ||
                Math.Abs(originalSamples / (double)SampleRate - input.Duration) > DurationTolerance)
                throw new InvalidDataException("The exported Atmos master does not match the TrueHD track duration or sample rate.");
            log.Add($"ADM master: {Count(sets[0], "channels")} tracks, {originalSamples} samples, {Count(objects, "metadata_events")} metadata events. ADM interpolation: real.");
            var losses = Member(objects, "losses");
            if (losses.ValueKind == JsonValueKind.Object && losses.EnumerateObject().Any())
                log.Add("ADM export reported metadata changes: " + losses.GetRawText());
            await EncodeWithJocForgeAsync(decoder, adm, raw, originalSamples, log, progress, token);
        }

        progress(ProcessingStep.VerifyAtmos, null);
        using var verification = await RunReportAsync(decoder, ["verify", raw, "--json"], log, token,
            (percent, detail) => progress(ProcessingStep.VerifyAtmos, percent, detail));
        var report = verification.RootElement;
        var joc = Member(report, "joc");
        var emdf = Member(report, "emdf");
        long frames = Count(report, "frames"), encodedSamples = Count(report, "samples");
        if (Member(report, "clean").ValueKind != JsonValueKind.True ||
            Member(Member(report, "joc_extension"), "flag").ValueKind != JsonValueKind.True || frames <= 0 ||
            Count(report, "sample_rate") != SampleRate || Count(report, "bit_rate") != bitrate * 1000L ||
            Count(emdf, "joc_payloads") != frames || Count(emdf, "oamd_ok") != frames ||
            Count(joc, "parsed") != frames || Count(joc, "errors") != 0 ||
            Math.Abs(encodedSamples - originalSamples) > 2 * FrameSamples)
            throw new InvalidDataException("The encode did not pass JOC, object metadata or duration checks. No fallback track was created.");

        int offsetMs = checked((int)Math.Round(Math.Max(0, input.Start) * 1000));
        progress(ProcessingStep.WrapAudio, null);
        await ProcessingService.RunCheckedAsync(tools.Mkvmerge, ["--ui-language", "en", "--output-charset", "UTF-8", "--gui-mode", "--disable-lacing",
            "--timestamp-scale", "1000000", "-o", output, "--sync", $"0:{offsetMs.ToString(CultureInfo.InvariantCulture)}", raw], log, token,
            line => { if (MediaProgress.TryReadMuxPercent(line, out double percent)) progress(ProcessingStep.WrapAudio, percent); });
        progress(ProcessingStep.VerifyAudioTiming, null);
        var wrapped = await ScanTimelineAsync(tools, output, "a:0", (double)FrameSamples / SampleRate, token,
            (percent, detail) => progress(ProcessingStep.VerifyAudioTiming, percent, detail));
        if (Math.Abs(wrapped.Start - input.Start) > .002 || wrapped.Packets != frames ||
            Math.Abs(wrapped.Duration - input.Duration) > DurationTolerance)
            throw new InvalidDataException("The generated JOC track did not preserve the source timeline during muxing.");
        log.Add($"E-AC3 JOC checked: {frames} frames with JOC and object metadata, {encodedSamples} samples. Matroska audio timestamps checked.");
    }

    private static async Task EncodeWithJocForgeAsync(string decoder, string adm, string raw, long originalSamples, List<string> log,
        StepProgress progress, CancellationToken token)
    {
        progress(ProcessingStep.MeasureLoudness, null, "JOCForge");
        long published = 0, totalUnits = 0;
        var interval = new ProgressInterval();
        await ProcessingService.RunCheckedAsync(EncoderBeside(decoder), ["encode", adm, raw, "--joc-layout", "idx3",
            "--data-rate", Bitrate.ToString(CultureInfo.InvariantCulture)], log, token, onError: line =>
        {
            if (line.StartsWith("Waiting for a matching loudness measurement", StringComparison.Ordinal))
                progress(ProcessingStep.MeasureLoudness, null, "Waiting for the existing analysis");
            else if (line.StartsWith("Starting full-file Meter prepass", StringComparison.Ordinal))
                progress(ProcessingStep.MeasureLoudness, null);
            else if (TryReadMeterUnits(line, out var measured, out var meterTotal))
                progress(ProcessingStep.MeasureLoudness, 100d * measured / meterTotal);
            else if (line.StartsWith("programme measurement ready:", StringComparison.Ordinal))
                progress(ProcessingStep.EncodeAudio, null, "JOCForge");
            else if (TryReadPublishedUnits(line, out var done, out var total) &&
                done > published && (totalUnits == 0 || total == totalUnits))
            {
                published = done;
                totalUnits = total;
                if (done != total && !interval.Ready()) return;
                double seconds = Math.Min(done * (double)FrameSamples, originalSamples) / SampleRate;
                double duration = originalSamples / (double)SampleRate;
                progress(ProcessingStep.EncodeAudio, 100d * done / total,
                    $"JOCForge · {MediaProgress.AudioTime(seconds)} / {MediaProgress.AudioTime(duration)} encoded");
            }
        }, environment: new Dictionary<string, string>
        {
            ["JOCFORGE_BUFFERED_ADM_OUTPUT"] = "1",
            ["JOCFORGE_COMPACT_OUTPUT_STATE"] = "1"
        });

    }

    // The JOCForge CLI reports complete, checked access units on stderr.
    internal static bool TryReadPublishedUnits(string line, out long done, out long total)
    {
        done = total = 0;
        const string marker = " published=";
        int at = line.IndexOf(marker, StringComparison.Ordinal);
        if (!line.StartsWith("AU append committed: ", StringComparison.Ordinal) || at < 0) return false;
        var value = line.AsSpan(at + marker.Length);
        int end = value.IndexOf(' ');
        if (end >= 0) value = value[..end];
        return TryReadUnits(value, out done, out total) && done > 0;
    }

    private static bool TryReadMeterUnits(string line, out long done, out long total)
    {
        done = total = 0;
        if (!line.StartsWith("Meter prepass [", StringComparison.Ordinal)) return false;
        int start = line.IndexOf('('), end = line.IndexOf(')');
        return start >= 0 && end > start && TryReadUnits(line.AsSpan((start + 1)..end), out done, out total);
    }

    private static bool TryReadUnits(ReadOnlySpan<char> value, out long done, out long total)
    {
        done = total = 0;
        int slash = value.IndexOf('/');
        return slash > 0 &&
            long.TryParse(value[..slash], NumberStyles.None, CultureInfo.InvariantCulture, out done) &&
            long.TryParse(value[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out total) &&
            done >= 0 && total > 0 && total >= done;
    }

    internal static Task ExtractTrueHdAsync(Toolchain tools, string path, int index, string output, List<string> log, CancellationToken token,
        StepProgress? progress = null, double? duration = null) =>
        ProcessingService.RunCheckedAsync(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-xerror", "-nostdin", "-n",
            "-i", path, "-map", $"0:{index.ToString(CultureInfo.InvariantCulture)}", "-c:a", "copy",
            "-progress", "pipe:1", "-nostats", "-f", "truehd", output], log, token,
            MediaProgress.Ffmpeg(progress, ProcessingStep.ExtractTrueHd, duration));

    internal static async Task<JsonDocument> RunReportAsync(string executable, string[] args, List<string> log, CancellationToken token,
        Action<double?, string>? progress = null)
    {
        string? events = progress is null ? null : args[1] + ".events.jsonl";
        if (events is not null) args = [..args, "--events", events];
        log.Add(Path.GetFileName(executable) + " " + string.Join(' ', args.Select(arg => JsonSerializer.Serialize(arg))));
        var run = ProcessRunner.RunAsync(executable, args, token);
        if (events is not null && progress is not null)
            await ReadCodecProgressAsync(events, run, progress);
        var result = await run;
        if (!string.IsNullOrWhiteSpace(result.StandardError)) log.Add(result.StandardError.Trim());
        if (result.ExitCode != 0) throw new InvalidDataException($"{Path.GetFileName(executable)} could not process this object stream: {result.StandardError.Trim()}");
        try { return JsonDocument.Parse(result.StandardOutput); }
        catch (JsonException exception) { throw new InvalidDataException("The object audio decoder did not return a readable report.", exception); }
    }

    private static async Task ReadCodecProgressAsync(string path, Task run, Action<double?, string> report)
    {
        StreamReader? reader = null;
        string partial = "";
        long previous = -1;
        try
        {
            do
            {
                await Task.WhenAny(run, Task.Delay(500));
                if (!File.Exists(path)) continue;
                reader ??= new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous));
                string chunk = partial + await reader.ReadToEndAsync();
                int end = chunk.LastIndexOf('\n');
                if (end < 0) { partial = chunk; continue; }
                partial = chunk[(end + 1)..];
                foreach (string line in chunk[..end].Split('\n'))
                {
                    using var entry = JsonDocument.Parse(line);
                    if (Member(entry.RootElement, "type") is not { ValueKind: JsonValueKind.String } kind ||
                        kind.GetString() != "progress") continue;
                    long bytes = Count(entry.RootElement, "bytes"), total = Count(entry.RootElement, "total");
                    if (bytes <= previous) continue;
                    previous = bytes;
                    report(total > 0 ? Math.Clamp(100d * bytes / total, 0, 100) : null,
                        total > 0 ? $"{MediaProgress.ByteCount(bytes)} / {MediaProgress.ByteCount(total)} read" : $"{MediaProgress.ByteCount(bytes)} read");
                }
            } while (!run.IsCompleted);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        finally { reader?.Dispose(); }
    }

    internal static JsonElement Member(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    internal static long Count(JsonElement element, string name) => Member(element, name) is { ValueKind: JsonValueKind.Number } value &&
        value.TryGetInt64(out long count) ? count : -1;

    internal static async Task<PacketTimeline> ScanTimelineAsync(Toolchain tools, string path, string stream,
        double nominalDuration, CancellationToken token, Action<double?, string>? progress = null)
    {
        double start = 0, previous = 0, duration = 0;
        long packets = 0;
        long length = new FileInfo(path).Length, position = 0;
        var interval = new ProgressInterval();
        var result = await ProcessRunner.RunAsync(tools.Ffprobe, ["-v", "error", "-select_streams", stream,
            "-show_entries", "packet=pts_time,duration_time,pos", "-of", "compact=p=0:nk=0", path], token, onOutput: line =>
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var fields = line.Split('|');
            double pts = PacketSeconds(fields, "pts_time=");
            if (!double.IsFinite(pts)) throw new InvalidDataException("An audio packet has no usable timestamp for Atmos conversion.");
            if (packets == 0) start = pts;
            else if (pts < previous - .002 || pts - previous > duration + .020)
                throw new InvalidDataException("Atmos conversion cannot preserve this audio timestamp discontinuity.");
            double packetDuration = PacketSeconds(fields, "duration_time=");
            duration = double.IsFinite(packetDuration) && packetDuration > 0 ? packetDuration : nominalDuration;
            previous = pts;
            packets++;
            if (progress is not null && interval.Ready())
            {
                double offset = PacketSeconds(fields, "pos=");
                if (offset is >= 0 and < long.MaxValue) position = Math.Max(position, (long)offset);
                progress(position > 0 && length > 0 ? Math.Clamp(100d * position / length, 0, 100) : null,
                    $"{MediaProgress.AudioTime(Math.Max(0, pts - start))} checked");
            }
        }, captureOutput: false);
        if (result.ExitCode != 0 || packets == 0) throw new InvalidDataException("Could not verify the audio packet timeline. " + result.StandardError);
        return new(start, previous + duration, packets);
    }

    private static double PacketSeconds(string[] fields, string prefix)
    {
        var field = fields.FirstOrDefault(item => item.StartsWith(prefix, StringComparison.Ordinal));
        return field is not null && double.TryParse(field.AsSpan(prefix.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
            ? seconds : double.NaN;
    }
}
