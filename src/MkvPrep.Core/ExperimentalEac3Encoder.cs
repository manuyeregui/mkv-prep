using System.Globalization;
using System.Text;

namespace MkvPrep.Core;

/// <summary>Experimental 7.1 E-AC3 using a native 5.1 core and a dependent surround substream.</summary>
public static class ExperimentalEac3Encoder
{
    public const string Name = "Experimental E-AC3 7.1 (md71-derived encoder)";
    public const int FrameSamples = 1536;
    private const int SampleRate = 48000;
    private const string DependentPan = "pan=quad|c0=c6|c1=c7|c2=c4|c3=c5";

    // Both streams use six-block E-AC3 frames. Rates are combined output bitrates.
    private static readonly IReadOnlyDictionary<int, (int Core, int Dependent)> Presets =
        new Dictionary<int, (int, int)> { [640] = (384, 256), [768] = (448, 320), [1024] = (640, 384), [1536] = (960, 576) };
    public static IReadOnlyList<int> Bitrates { get; } = Presets.Keys.Order().ToArray();
    public static IReadOnlyList<int> SampleRates { get; } = [SampleRate];

    private static string? FindEncoder()
    {
        var installed = Path.Combine(AppContext.BaseDirectory, "tools", "experimental-eac3", "ffmpeg_eac371.exe");
        if (File.Exists(installed)) return installed;
        // Development builds and the integration suite can use the same source-tree package.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "MkvPrep.sln"))) continue;
            var bundled = Path.Combine(directory.FullName, "tools", "experimental-eac3", "ffmpeg_eac371.exe");
            if (File.Exists(bundled)) return bundled;
        }
        return null;
    }

    public static bool IsAvailable(Toolchain tools) => FindEncoder() is not null &&
        File.Exists(tools.Ffmpeg) && File.Exists(tools.Ffprobe) && File.Exists(tools.Mkvmerge);

    public static async Task<bool> ProbeBitrateAsync(Toolchain tools, AudioEncodingConfiguration config, int bitrateKbps, CancellationToken token)
    {
        if (!IsAvailable(tools) || !config.IsExperimental || config.SampleRate != SampleRate || !Presets.ContainsKey(bitrateKbps)) return false;
        string directory = Path.Combine(Path.GetTempPath(), $"MkvPrep-eac3-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var source = Path.Combine(directory, "sample.mka");
            var output = Path.Combine(directory, "encoded.mka");
            var log = new List<string>();
            await ProcessingService.RunCheckedAsync(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-nostdin", "-n",
                "-f", "lavfi", "-i", "anullsrc=r=48000:cl=7.1", "-t", "0.256", "-c:a", "flac", "-f", "matroska", source], log, token);
            await EncodeAsync(tools, source, 0, config, bitrateKbps, output, TimeSpan.FromSeconds(.256).TotalSeconds, log, null, token);
            var media = await new InspectionService(tools).InspectAsync(output, token);
            return media.Tracks.Count == 1 && media.Tracks[0] is { Codec: "eac3", Channels: 8, ChannelLayout: "7.1", StreamIndex: not null }
                && AudioEncodingOptions.ReadSampleRate(media.Tracks[0]) == SampleRate;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return false;
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task EncodeAsync(Toolchain tools, string source, int streamIndex, AudioEncodingConfiguration config,
        int bitrateKbps, string output, double? duration, List<string> log, StepProgress? progress, CancellationToken token,
        double start = 0)
    {
        string encoder = FindEncoder() ?? throw new InvalidOperationException("The experimental E-AC3 7.1 encoder is unavailable.");
        if (!config.IsExperimental || config.SampleRate != SampleRate || !Presets.TryGetValue(bitrateKbps, out var rates))
            throw new InvalidOperationException("Unsupported experimental E-AC3 7.1 encoder configuration.");

        string stem = Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output));
        string core = stem + "-core.mka", coreRaw = stem + "-core.eac3", dependent = stem + "-surround.eac3";
        string combined = stem + "-combined.eac3", timestamps = stem + "-timestamps.txt";

        log.Add($"{Name}: {rates.Core} kbps independent 5.1 core + {rates.Dependent} kbps dependent surround (total {bitrateKbps} kbps).");
        List<string> InputArgs() => ["-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-xerror", "-copyts", "-i", source];

        var coreArgs = InputArgs();
        // Reproduce the tested md71 core downmix, preserving the front and LFE channels
        // while mixing the corresponding side and rear surrounds for 5.1 playback.
        string coreFilter = $"[0:{streamIndex}]asplit[f][s];[f]pan=3.1|c0=c0|c1=c1|c2=c2|c3=c3[r];" +
            "[s]pan=stereo|c0=0.5*c4+0.5*c6|c1=0.5*c5+0.5*c7,compand=attacks=0:decays=0:" +
            "points=-90/-84|-8/-2|-6/-1|-0/-0.1,aformat=channel_layouts=stereo[d];[r][d]amerge[a]";
        coreArgs.AddRange(["-filter_complex", coreFilter, "-map", "[a]", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-ar", "48000", "-c:a", "eac3", "-b:a", $"{rates.Core}k",
            "-avoid_negative_ts", "disabled", "-progress", "pipe:1", "-nostats", "-f", "matroska", core]);
        progress?.Invoke(ProcessingStep.EncodeAudio, null, "5.1 core");
        await ProcessingService.RunCheckedAsync(tools.Ffmpeg, coreArgs, log, token,
            MediaProgress.Ffmpeg(progress, ProcessingStep.EncodeAudio, duration, start));

        var dependentArgs = InputArgs();
        dependentArgs.AddRange(["-map", $"0:{streamIndex}", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-af", DependentPan, "-ar", "48000", "-c:a", "eac3", "-b:a", $"{rates.Dependent}k",
            "-avoid_negative_ts", "disabled", "-progress", "pipe:1", "-nostats", "-f", "eac3", dependent]);
        progress?.Invoke(ProcessingStep.EncodeSurround, null);
        await ProcessingService.RunCheckedAsync(encoder, dependentArgs, log, token,
            MediaProgress.Ffmpeg(progress, ProcessingStep.EncodeSurround, duration, start));

        progress?.Invoke(ProcessingStep.CombineSurround, null);
        await ProcessingService.RunCheckedAsync(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-i", core,
            "-map", "0:a:0", "-c:a", "copy", "-f", "eac3", coreRaw], log, token);
        long frames = await Task.Run(() => InterleaveFrames(coreRaw, dependent, combined, rates, token, progress), token);
        progress?.Invoke(ProcessingStep.WrapAudio, null, "Preparing timestamps");
        await ExportTimestampsAsync(tools, core, timestamps, frames, log, token);
        await ProcessingService.RunCheckedAsync(tools.Mkvmerge, ["--ui-language", "en", "--output-charset", "UTF-8", "--gui-mode",
            "--disable-lacing", "--timestamp-scale", "1000000", "-o", output, "--timestamps", $"0:{timestamps}", combined], log, token,
            line => { if (MediaProgress.TryReadMuxPercent(line, out double percent)) progress?.Invoke(ProcessingStep.WrapAudio, percent); });
        progress?.Invoke(ProcessingStep.VerifyAudioTiming, null);
        await CheckTimestampsAsync(tools, output, timestamps, frames, token, progress);
        log.Add($"Experimental output checked: {frames} complete independent/dependent frame pairs and preserved core timing.");
    }

    // At 48 kHz, 1536 samples represent 32 ms. Each CBR frame is rate (kbps) * 4 bytes.
    // A dependent substream replaces the four surrounds in the 5.1-compatible independent core.
    // Byte-for-byte interleaving produces the same stream as md71's unmodified mux mode.
    private static long InterleaveFrames(string corePath, string dependentPath, string outputPath,
        (int Core, int Dependent) rates, CancellationToken token, StepProgress? progress)
    {
        using var core = new FileStream(corePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        using var dependent = new FileStream(dependentPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        int coreBytes = rates.Core * 4, dependentBytes = rates.Dependent * 4;
        long frames = core.Length / coreBytes;
        if (frames <= 0 || core.Length % coreBytes != 0 || dependent.Length != frames * dependentBytes)
            throw new InvalidDataException("The experimental encoder returned mismatched or incomplete core and surround frames.");

        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
        byte[] first = new byte[coreBytes], second = new byte[dependentBytes];
        var interval = new ProgressInterval();
        for (long frame = 0; frame < frames; frame++)
        {
            token.ThrowIfCancellationRequested();
            core.ReadExactly(first);
            dependent.ReadExactly(second);
            CheckFrame(first, 0);
            CheckFrame(second, 1);
            output.Write(first);
            output.Write(second);
            if (progress is not null && interval.Ready()) progress(ProcessingStep.CombineSurround, 100d * (frame + 1) / frames);
        }
        return frames;
    }

    private static void CheckFrame(byte[] data, int streamType)
    {
        int size = ((((data[2] & 7) << 8) | data[3]) + 1) * 2;
        if (data[0] != 0x0B || data[1] != 0x77 || data[2] >> 6 != streamType || ((data[2] >> 3) & 7) != 0 ||
            size != data.Length || data[4] >> 6 != 0 || ((data[4] >> 4) & 3) != 3 || data[5] >> 3 != 16)
            throw new InvalidDataException("The experimental encoder returned an invalid or unexpected E-AC3 frame.");
        int channelMode = data[4] & 15;
        if (streamType == 0 && channelMode != 15)
            throw new InvalidDataException("The experimental encoder did not produce a 5.1 independent core.");
        if (streamType == 1)
        {
            // The tested 4-channel dependent header maps the side and rear surround pairs.
            int channelMap = ((data[7] & 15) << 12) | (data[8] << 4) | (data[9] >> 4);
            if (channelMode != 12 || (data[6] & 0x20) == 0 || (data[7] & 0x10) == 0 || channelMap != 0x1A00)
                throw new InvalidDataException("The experimental encoder returned an unexpected dependent surround channel map.");
        }
    }

    private static async Task ExportTimestampsAsync(Toolchain tools, string core, string timestamps, long expectedFrames,
        List<string> log, CancellationToken token)
    {
        using var writer = new StreamWriter(timestamps, append: false, new UTF8Encoding(false));
        writer.WriteLine("# timestamp format v2");
        long frames = 0;
        decimal shift = 0;
        await ReadPacketTimestampsAsync(tools, core, milliseconds =>
        {
            if (frames == 0) shift = Math.Max(0m, -milliseconds);
            writer.WriteLine((milliseconds + shift).ToString("0.######", CultureInfo.InvariantCulture));
            frames++;
        }, token);
        if (frames != expectedFrames) throw new InvalidDataException("The experimental core's packet count differs from its compressed frame count.");
        if (shift != 0) log.Add($"Experimental timestamps shifted by {shift.ToString(CultureInfo.InvariantCulture)} ms to avoid negative Matroska timestamps; source start correction follows.");
    }

    private static async Task CheckTimestampsAsync(Toolchain tools, string output, string timestamps, long expectedFrames,
        CancellationToken token, StepProgress? progress)
    {
        using var reader = new StreamReader(timestamps, Encoding.UTF8);
        _ = reader.ReadLine();
        long frames = 0;
        var interval = new ProgressInterval();
        await ReadPacketTimestampsAsync(tools, output, milliseconds =>
        {
            if (!decimal.TryParse(reader.ReadLine(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal expected) || Math.Abs(milliseconds - expected) > 1m)
                throw new InvalidDataException("The experimental 7.1 mux changed the core audio timestamps.");
            frames++;
            if (progress is not null && interval.Ready()) progress(ProcessingStep.VerifyAudioTiming, 100d * frames / expectedFrames);
        }, token);
        if (frames != expectedFrames || reader.ReadLine() is not null)
            throw new InvalidDataException("The experimental 7.1 mux changed the number of audio packets.");
    }

    private static async Task ReadPacketTimestampsAsync(Toolchain tools, string file, Action<decimal> useTimestamp, CancellationToken token)
    {
        var result = await ProcessRunner.RunAsync(tools.Ffprobe, ["-v", "error", "-select_streams", "a:0", "-show_entries", "packet=pts_time",
            "-of", "default=noprint_wrappers=1:nokey=1", file], token, onOutput: line =>
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            if (!decimal.TryParse(line.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal seconds))
                throw new InvalidDataException("The experimental encoder could not verify an audio packet timestamp.");
            useTimestamp(seconds * 1000m);
        }, captureOutput: false);
        if (result.ExitCode != 0) throw new InvalidDataException("FFprobe could not verify the experimental audio timestamps. " + result.StandardError);
    }
}
