using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MkvPrep.Core;

public sealed record AudioEncoderCapabilities(string Codec, IReadOnlyList<int> SampleRates, string Layouts, bool ExperimentalEac3Available = false)
{
    public bool SupportsLayout(string layout) =>
        Regex.IsMatch(Layouts, $@"(?:^|\s){Regex.Escape(layout)}(?:\s|$)");
}

public sealed record AudioEncodingConfiguration(string Codec, int SourceSampleRate, int SampleRate, int Channels, string Layout)
{
    public bool IsExperimental => Codec == "eac3" && Channels == 8 && Layout == "7.1";
    public bool IsJoc => AudioEncodingOptions.IsJocCodec(Codec);
    public bool UsesDolbyEncodingEngine => Codec == DolbyEncodingEngine.Codec;
}

public static class AudioEncodingOptions
{
    private static readonly int[] DolbySampleRates = [48000, 44100, 32000];
    private const string NativeLayouts = "mono stereo 3.0(back) 3.0 quad(side) quad 4.0 5.0(side) 5.0 2 channels (FC+LFE) 2.1 4 channels (FL+FR+LFE+BC) 3.1 4.1 5.1(side) 5.1";
    private const string OtherLayouts = "mono stereo 3.0 quad 4.0 5.0 5.0(side) 5.1 5.1(side) 6.1 7.1";
    public static IReadOnlyList<string> SupportedCodecs { get; } = ["eac3", "ac3", "aac", "opus", "mp3", "flac",
        DolbyEncodingEngine.Codec, ExperimentalJocEncoder.Codec];
    private static readonly int[] Ac3Bitrates = [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640];
    private static readonly int[] EnhancedBitrates = [288, 352, 416, 480, 544, 608, 704, 768, 832, 896, 960, 1024, 1152, 1280, 1536, 1792, 2048, 2560, 3072, 3584, 4096, 4608, 5120, 5632, 6144];
    private static readonly int[] GeneralBitrates = [8, 12, 16, 20, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640, 704, 768, 896, 1024, 1280, 1536];
    private static readonly int[] Mp3Bitrates = [8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 192, 224, 256, 320];

    public static string EncoderName(string codec) => codec switch { "opus" => "libopus", "mp3" => "libmp3lame", _ => codec };

    public static bool IsJocCodec(string codec) => codec is DolbyEncodingEngine.Codec or ExperimentalJocEncoder.Codec;

    public static string? JocEncoderError(string codec, Toolchain? tools) => codec switch
    {
        DolbyEncodingEngine.Codec => DolbyEncodingEngine.ConfigurationError(tools?.DolbyEncodingEnginePath) ??
            (AtmosMasterExporter.IsAvailable ? null : "The Atmos master decoder (oadec) is unavailable."),
        ExperimentalJocEncoder.Codec when !ExperimentalJocEncoder.IsAvailable =>
            "The experimental E-AC3 JOC encoder tools are unavailable.",
        _ => null
    };

    public static IReadOnlyList<string> EncodingArguments(string codec, int bitrateKbps) => codec == "flac"
        ? ["-c:a", EncoderName(codec)] : ["-c:a", EncoderName(codec), "-b:a", $"{bitrateKbps}k"];

    private static AudioEncoderCapabilities DefaultCapabilities(string codec) => codec switch
    {
        "eac3" or "ac3" => new(codec, DolbySampleRates, NativeLayouts),
        "aac" => new(codec, [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350], OtherLayouts),
        "opus" => new(codec, [48000, 24000, 16000, 12000, 8000], OtherLayouts),
        "mp3" => new(codec, [48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000], "mono stereo"),
        "flac" => new(codec, [], OtherLayouts),
        _ => throw new InvalidOperationException("Unknown audio encoder.")
    };

    public static async Task<AudioEncoderCapabilities> ReadEncoderAsync(Toolchain tools, string codec, CancellationToken token)
    {
        CheckCodec(codec);
        if (IsJocCodec(codec))
        {
            if (JocEncoderError(codec, tools) is string error) throw new InvalidOperationException(error);
            return new(codec, [ExperimentalJocEncoder.SampleRate], "5.1(side)");
        }
        string encoderName = EncoderName(codec);
        var response = await ProcessRunner.RunAsync(tools.Ffmpeg, ["-hide_banner", "-h", $"encoder={encoderName}"], token);
        var help = response.StandardOutput + response.StandardError;
        var layouts = Regex.Match(help, @"Supported channel layouts:\s*([^\r\n]+)");
        var rates = Regex.Match(help, @"Supported sample rates:\s*([^\r\n]+)");
        if (response.ExitCode != 0 || !help.Contains($"Encoder {encoderName} ", StringComparison.Ordinal))
            throw new InvalidOperationException($"Could not query FFmpeg capabilities for {codec.ToUpperInvariant()}.");
        var known = DefaultCapabilities(codec);
        var supportedRates = rates.Success ? rates.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rate) ? rate : 0)
            .Where(rate => rate > 0).Distinct().ToArray() : known.SampleRates;
        return new(codec, supportedRates, layouts.Success ? layouts.Groups[1].Value : known.Layouts,
            codec == "eac3" && ExperimentalEac3Encoder.IsAvailable(tools));
    }

    public static bool RequiresExperimentalEncoder(TrackInfo source, string codec, int? requestedChannels) =>
        codec == "eac3" && source.Channels == 8 && (requestedChannels ?? source.Channels) == 8 && source.ChannelLayout == "7.1";

    public static AudioEncodingConfiguration Resolve(TrackInfo source, string codec, int? requestedChannels, AudioEncoderCapabilities? encoder = null)
    {
        CheckCodec(codec);
        if (IsJocCodec(codec))
        {
            if (!ExperimentalJocEncoder.SupportsSource(source))
                throw new InvalidOperationException("E-AC3 Atmos requires an identified 48 kHz TrueHD source with Atmos objects.");
            if (requestedChannels is not (null or 6) || encoder is not null && encoder.Codec != codec)
                throw new InvalidOperationException("E-AC3 Atmos uses a fixed 5.1 carrier with spatial objects.");
            return new(codec, ExperimentalJocEncoder.SampleRate, ExperimentalJocEncoder.SampleRate, 6, "5.1(side)");
        }
        if (source.Channels is not int sourceChannels || sourceChannels < 1)
            throw new InvalidOperationException("The source audio channel count is unknown.");
        int channels = requestedChannels ?? sourceChannels;
        bool experimental = RequiresExperimentalEncoder(source, codec, requestedChannels);
        if (codec == "eac3" && channels == 8 && !experimental)
            throw new InvalidOperationException("Experimental E-AC3 7.1 requires a source with the standard 7.1 layout. Choose an explicit downmix for other layouts.");
        int maxChannels = experimental ? 8 : codec switch { "mp3" => 2, "ac3" or "eac3" => 6, _ => 8 };
        if (channels < 1 || channels > maxChannels || channels > sourceChannels)
            throw new InvalidOperationException($"Choose up to {maxChannels} compatible channels without adding channels.");
        if (channels != sourceChannels && channels is not (1 or 2 or 6 or 8))
            throw new InvalidOperationException("Choose to preserve the layout, mono, stereo, 5.1 or 7.1.");

        string layout = channels == sourceChannels ? source.ChannelLayout : "";
        if (string.IsNullOrWhiteSpace(layout))
            layout = channels switch { 1 => "mono", 2 => "stereo", 6 when channels != sourceChannels => "5.1", 8 when channels != sourceChannels => "7.1", _ => "" };

        IReadOnlyList<int> sampleRates;
        if (experimental)
        {
            if (encoder is not null && (encoder.Codec != codec || !encoder.ExperimentalEac3Available))
                throw new InvalidOperationException("The experimental E-AC3 7.1 encoder is unavailable. Choose an explicit downmix or install the experimental encoder tools.");
            sampleRates = ExperimentalEac3Encoder.SampleRates;
        }
        else
        {
            encoder ??= DefaultCapabilities(codec);
            if (encoder.Codec != codec || !encoder.SupportsLayout(layout) || string.IsNullOrEmpty(layout))
                throw new InvalidOperationException($"This encoder cannot preserve the '{source.ChannelLayout}' channel layout. Choose an explicit downmix.");
            sampleRates = encoder.SampleRates;
        }

        int sourceRate = ReadSampleRate(source);
        if (sourceRate <= 0)
            throw new InvalidOperationException("The source audio sample rate is unknown.");
        int rate = sampleRates.Count == 0 ? sourceRate : sampleRates.OrderBy(sampleRate => Math.Abs((long)sampleRate - sourceRate)).First();
        return new(codec, sourceRate, rate, channels, layout);
    }

    public static IReadOnlyList<int> CandidateBitrates(AudioEncodingConfiguration config, int? preferred = null)
    {
        if (config.UsesDolbyEncodingEngine) return DolbyEncodingEngine.Bitrates;
        if (config.IsJoc) return [ExperimentalJocEncoder.Bitrate];
        if (config.IsExperimental) return ExperimentalEac3Encoder.Bitrates;
        if (config.Codec == "ac3") return Ac3Bitrates;
        if (config.Codec == "flac") return [0];
        if (config.Codec != "eac3")
        {
            IEnumerable<int> choices = config.Codec == "mp3" ? Mp3Bitrates : GeneralBitrates;
            if (preferred is int preference) choices = choices.Append(preference);
            return choices.Where(rate => IsValidBitrate(config, rate)).Distinct().Order().ToArray();
        }
        int maximum = MaximumEac3Bitrate(config.SampleRate);
        // Enhanced AC-3 can use a range of rates. Offer common increments and the
        // highest attainable integer kbps, plus a stored preference if valid.
        var candidates = Ac3Bitrates.Concat(EnhancedBitrates).Append(maximum);
        if (preferred is int value) candidates = candidates.Append(value);
        return candidates.Where(rate => IsValidBitrate(config, rate)).Distinct().Order().ToArray();
    }

    /// <summary>
    /// Suggests a quality-oriented starting point from the rates accepted by the encoder.
    /// A rate recommendation is an estimate because compressed bitrate alone cannot measure audio quality.
    /// </summary>
    public static int? RecommendedBitrate(TrackInfo source, AudioEncodingConfiguration config, IReadOnlyList<int> accepted)
    {
        var available = accepted.Where(rate => IsValidBitrate(config, rate)).ToArray();
        if (available.Length == 0) return null;
        if (config.UsesDolbyEncodingEngine)
            return available.OrderBy(rate => Math.Abs(rate - DolbyEncodingEngine.RecommendedBitrate)).ThenByDescending(rate => rate).First();
        if (config.IsJoc) return ExperimentalJocEncoder.Bitrate;
        if (config.Codec == "flac") return 0; // The lossless encoder controls the rate.

        // The output quality target depends on codec efficiency, the number of channels and
        // the available audio bandwidth. Upsampling cannot create additional source detail.
        double target = ReferenceBitrate(config.Codec, config.Channels,
            Math.Min(config.SampleRate, config.SourceSampleRate));
        // The experimental 7.1 stream uses a separate dependent surround payload.
        // Its 1024 kbps preset retains a 640 kbps independent core plus 384 kbps for the surrounds.
        if (config.IsExperimental) target *= 1024d / 768d;

        // A lossless input has no meaningful compressed-rate ceiling for a lossy conversion.
        // For a lossy input, normalize the input bitrate against the corresponding reference
        // quality level so that efficient codecs, surround audio and downmixing are accounted for.
        // Leave 25% headroom when re-encoding to help avoid further generation loss.
        if (source.Bitrate is > 0 && !IsLosslessSource(source))
        {
            int sourceChannels = source.Channels.GetValueOrDefault(config.Channels);
            string sourceCodec = source.Codec.ToLowerInvariant();
            if (sourceCodec is not ("ac3" or "eac3" or "aac" or "opus" or "mp3" or "dts"))
                sourceCodec = config.Codec;
            double reference = ReferenceBitrate(sourceCodec, sourceChannels, config.SourceSampleRate);
            double sourceQuality = source.Bitrate.Value / 1000d / reference;
            target *= Math.Clamp(sourceQuality * 1.25, 0.35, 1.0);
        }

        // Select a rate that was actually probed, preferring the higher value on a tie.
        return available.OrderBy(rate => Math.Abs(rate - target)).ThenByDescending(rate => rate).First();
    }

    private static bool IsLosslessSource(TrackInfo source)
    {
        string codec = source.Codec.ToLowerInvariant();
        if (codec is "flac" or "truehd" or "mlp" or "alac" or "tta" or "pcm" || codec.StartsWith("pcm_"))
            return true;
        return codec == "dts" && (source.CodecLabel.Contains("Master Audio", StringComparison.OrdinalIgnoreCase) ||
            source.CodecLabel.Contains("DTS-HD MA", StringComparison.OrdinalIgnoreCase) ||
            source.CodecLabel.Contains("DTS:X", StringComparison.OrdinalIgnoreCase));
    }

    private static double ReferenceBitrate(string codec, int channels, int sampleRate)
    {
        // Quality-oriented file encoding reference points, with extra headroom over
        // common streaming rates. Dolby: Blu-ray AC-3 5.1 at 640 kbps.
        // Apple HLS audio bitrate recommendations and Xiph Opus Recommended Settings:
        // https://professional.dolby.com/tv/dolby-digital/
        // https://developer.apple.com/streaming/hls-authoring-specification-for-apple-devices.html
        // https://wiki.xiph.org/Opus_Recommended_Settings
        (int Mono, int Stereo, int Surround, int Eight) reference = codec switch
        {
            "ac3" => (128, 256, 640, 640),
            "eac3" => (96, 224, 640, 768),
            "aac" => (96, 192, 448, 576),
            "opus" => (64, 128, 256, 384),
            "mp3" => (128, 256, 320, 320),
            "dts" => (384, 768, 1536, 2048),
            _ => (96, 192, 448, 576)
        };
        double rate = channels switch
        {
            <= 1 => reference.Mono,
            2 => reference.Stereo,
            <= 6 => reference.Stereo + (reference.Surround - reference.Stereo) * (channels - 2) / 4d,
            _ => reference.Surround + (reference.Eight - reference.Surround) * (channels - 6) / 2d
        };
        // A lower sample rate can require fewer bits, but fixed overhead means
        // the useful bitrate does not shrink linearly with sample frequency.
        return rate * Math.Clamp(Math.Sqrt(sampleRate / 48000d), 0.4, 1.4);
    }

    public static bool IsValidBitrate(AudioEncodingConfiguration config, int bitrateKbps) => config.Codec switch
    {
        ExperimentalJocEncoder.Codec or DolbyEncodingEngine.Codec =>
            config is { Channels: 6, SampleRate: ExperimentalJocEncoder.SampleRate, Layout: "5.1(side)" } &&
            (config.UsesDolbyEncodingEngine ? DolbyEncodingEngine.Bitrates.Contains(bitrateKbps) : bitrateKbps == ExperimentalJocEncoder.Bitrate),
        "ac3" => Ac3Bitrates.Contains(bitrateKbps),
        "eac3" when config.IsExperimental => ExperimentalEac3Encoder.SampleRates.Contains(config.SampleRate) && ExperimentalEac3Encoder.Bitrates.Contains(bitrateKbps),
        "eac3" => config.Channels is >= 1 and <= 6 && bitrateKbps >= 32 && bitrateKbps <= MaximumEac3Bitrate(config.SampleRate),
        "aac" => bitrateKbps >= 8 && bitrateKbps <= Math.Min(1536, config.SampleRate * (long)config.Channels * 6 / 1000),
        "opus" => bitrateKbps >= 6 && bitrateKbps <= Math.Min(510, 256 * config.Channels),
        "mp3" => Mp3Bitrates.Contains(bitrateKbps) && (config.SampleRate >= 32000 ? bitrateKbps >= 32 && bitrateKbps != 144 : bitrateKbps <= 160),
        "flac" => bitrateKbps == 0,
        _ => false
    };

    public static async Task<IReadOnlyList<int>> ProbeBitratesAsync(Toolchain tools, AudioEncodingConfiguration config,
        IEnumerable<int> candidates, CancellationToken token)
    {
        // FFmpeg reports layout and sampling capabilities, but doesn't expose a
        // complete matrix of viable bit allocations for its native encoders.
        // Exercise each candidate with a short, generated signal per channel.
        // This touches no user's media, and the real encode is still verified.
        var accepted = new ConcurrentBag<int>();
        await Parallel.ForEachAsync(candidates.Where(rate => IsValidBitrate(config, rate)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (rate, ct) =>
            {
                if (await ProbeBitrateAsync(tools, config, rate, ct)) accepted.Add(rate);
            });
        return accepted.Order().ToArray();
    }

    public static async Task<bool> ProbeBitrateAsync(Toolchain tools, AudioEncodingConfiguration config, int bitrateKbps, CancellationToken token)
    {
        if (!IsValidBitrate(config, bitrateKbps)) return false;
        if (config.IsJoc) return JocEncoderError(config.Codec, tools) is null;
        if (config.IsExperimental) return await ExperimentalEac3Encoder.ProbeBitrateAsync(tools, config, bitrateKbps, token);
        string signal = string.Join('|', Enumerable.Range(0, config.Channels).Select(channel =>
            $"0.5*sin(2*PI*{440 + channel * 37}*t)"));
        string source = $"aevalsrc={signal}:s={config.SampleRate}:c={config.Layout}:d=0.12";
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-xerror", "-f", "lavfi", "-i", source };
        args.AddRange(EncodingArguments(config.Codec, bitrateKbps));
        args.AddRange(["-f", "null", "-"]);
        var response = await ProcessRunner.RunAsync(tools.Ffmpeg, args, token);
        return response.ExitCode == 0 && string.IsNullOrWhiteSpace(response.StandardError);
    }

    public static int SamplesPerFrame(string codec, int sampleRate, int bitrateKbps)
    {
        if (codec == "ac3") return 1536;
        // Native E-AC3 uses frames of 1, 2, 3 or 6 blocks of 256 samples.
        // See libavcodec/ac3enc.c validate_options, frame payload limited to 2048 words.
        foreach (int samples in new[] { 1536, 768, 512, 256 })
            if ((long)bitrateKbps * 1000 <= 2048L * sampleRate / samples * 16)
                return samples;
        throw new InvalidOperationException("The bitrate is incompatible with the E-AC3 frame size at this sample rate.");
    }

    private static int MaximumEac3Bitrate(int sampleRate) => (int)(sampleRate * 128L / 1000);

    internal static int ReadSampleRate(TrackInfo source)
    {
        if (source.ProbeProperties.TryGetValue("sample_rate", out var probe) &&
            int.TryParse(probe.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int rate) && rate > 0)
            return rate;
        if (source.MkvProperties.TryGetValue("audio_sampling_frequency", out var mkv) &&
            double.TryParse(mkv.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double frequency) &&
            frequency > 0 && frequency <= int.MaxValue)
            return (int)Math.Round(frequency);
        return 0;
    }

    private static void CheckCodec(string codec)
    {
        if (!SupportedCodecs.Contains(codec)) throw new InvalidOperationException("The selected audio codec is not supported.");
    }
}
