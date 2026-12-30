using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MkvPrep.Core;

public enum ProcessingStage { PreparingAudio, Multiplexing, Validating, Copying, Completed, Exporting }
public enum VerificationMode { Full, Quick, None }

public sealed record ProcessingProgress(ProcessingStage Stage, double? Percent, string Message)
{
    public bool EstimateRemaining { get; init; } = true;
    public ProcessingStep? Step { get; init; }
    public int AudioTrackNumber { get; init; }
}
public sealed record ProcessingResult(string OutputPath, IReadOnlyList<string> Log, bool Verified = true, string? Warning = null, bool QuickCheck = false)
{
    public bool VerificationSkipped => !Verified && !QuickCheck && Warning is null;
}
public sealed class ProcessingException(string message, IReadOnlyList<string> log, Exception innerException)
    : IOException(message, innerException)
{
    public IReadOnlyList<string> Log { get; } = log;
}

internal sealed record PreparedTrack(PlannedTrack Plan, TrackInfo Input, int FileId, int AppliedDelayMs);

public sealed class ProcessingService(Toolchain tools)
{
    private readonly InspectionService inspection = new(tools);

    public static IReadOnlyList<ProcessingStage> GetStages(OutputPlan plan)
    {
        bool generatesAudio = plan.Tracks.Any(track => track.Include && track.Origin == TrackOrigin.DerivedAudio);
        if (plan.ExportTrack) return generatesAudio ? [ProcessingStage.PreparingAudio, ProcessingStage.Exporting] : [ProcessingStage.Exporting];
        if (IsUnchanged(plan)) return [ProcessingStage.Copying, ProcessingStage.Validating];
        if (generatesAudio) return [ProcessingStage.PreparingAudio, ProcessingStage.Multiplexing, ProcessingStage.Validating];
        return [ProcessingStage.Multiplexing, ProcessingStage.Validating];
    }

    public static PlanValidation ValidateForLiveExecution(OutputPlan plan, Toolchain? tools = null)
    {
        var selected = PlanValidator.Validate(plan, tools);
        if (!selected.IsValid || plan.Verification == VerificationMode.Full || plan.ExportTrack) return selected;
        var full = PlanValidator.Validate(plan with { Verification = VerificationMode.Full }, tools);
        if (full.IsValid)
            return selected with { EstimatedBytes = Math.Max(selected.EstimatedBytes, full.EstimatedBytes) };
        return selected with
        {
            Warnings = [.. selected.Warnings, "Full verification cannot be selected during this job. " + string.Join(" ", full.Errors)]
        };
    }

    public async Task<ProcessingResult> RunAsync(OutputPlan plan, IProgress<ProcessingProgress>? progress = null,
        CancellationToken cancellationToken = default, ProcessingExecutionControl? control = null)
    {
        plan = plan.Snapshot();
        var effectiveVerification = plan.Verification;
        PlanValidation validation;
        if (control is not null && !plan.ExportTrack)
        {
            // Check whether we can support Full even when the job starts in Quick mode.
            // If it cannot be supported, Quick may still run, but Full cannot be selected live.
            var fullValidation = PlanValidator.Validate(plan with { Verification = VerificationMode.Full }, tools);
            effectiveVerification = control.Begin(fullValidation);
            validation = effectiveVerification == VerificationMode.Full
                ? fullValidation : PlanValidator.Validate(plan with { Verification = effectiveVerification }, tools);
            if (effectiveVerification != VerificationMode.Full && fullValidation.IsValid)
                validation = validation with { EstimatedBytes = Math.Max(validation.EstimatedBytes, fullValidation.EstimatedBytes) };
        }
        else validation = PlanValidator.Validate(plan, tools);
        if (!validation.IsValid)
        {
            control?.Complete();
            throw new InvalidOperationException(string.Join(Environment.NewLine, validation.Errors));
        }

        var log = new List<string>(validation.Warnings);
        var destination = Path.GetFullPath(plan.DestinationPath);
        var workDirectory = Path.Combine(Path.GetDirectoryName(destination)!, $".mkvprep-{Guid.NewGuid():N}");
        var provisional = Path.Combine(workDirectory, plan.ExportTrack ? "track" + Path.GetExtension(destination) : "output.mkv");
        var sourceLocks = new List<FileStream>();
        var directoryCreated = false;
        bool preserveProvisional = false;
        string? warning = null;
        try
        {
            foreach (var path in plan.Tracks.Where(t => t.Include).Select(t => t.Source.Path)
                .Prepend(plan.Source.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                sourceLocks.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            cancellationToken.ThrowIfCancellationRequested();
            var currentSource = await inspection.InspectAsync(plan.Source.Path, cancellationToken);
            CheckSourceIdentity(plan.Source, currentSource);

            if (File.Exists(workDirectory) || Directory.Exists(workDirectory))
                throw new IOException("The temporary folder already exists.");
            Directory.CreateDirectory(workDirectory);
            directoryCreated = true;
            if (IsUnchanged(plan))
            {
                effectiveVerification = await CopyVerifiedAsync(plan.Source.Path, provisional, effectiveVerification, control, progress, cancellationToken);
                if (effectiveVerification == VerificationMode.Full) log.Add("Direct copy verified using SHA-256.");
                if (effectiveVerification == VerificationMode.Quick) log.Add("Direct copy complete. File size verified; packet hashing skipped.");
            }
            else if (plan.ExportTrack)
            {
                var prepared = (await PrepareAsync(plan, workDirectory, log, progress, cancellationToken)).Single();
                await ExportTrackAsync(plan, prepared, workDirectory, provisional, log, progress, cancellationToken);
            }
            else
            {
                var prepared = await PrepareAsync(plan, workDirectory, log, progress, cancellationToken);
                var args = BuildMuxArgs(plan, prepared, provisional);
                const string message = "Writing selected tracks";
                progress?.Report(new(ProcessingStage.Multiplexing, null, message));
                await RunCheckedAsync(tools.Mkvmerge, args, log, cancellationToken, line =>
                {
                    if (MediaProgress.TryReadMuxPercent(line, out double percent))
                        progress?.Report(new(ProcessingStage.Multiplexing, percent, message));
                }, allowWarningExitCode: true);
                if (!File.Exists(provisional) || new FileInfo(provisional).Length == 0)
                    throw new IOException("mkvmerge did not produce an output file.");
                effectiveVerification = control?.LockVerification() ?? effectiveVerification;
                if (effectiveVerification != VerificationMode.None)
                {
                    progress?.Report(new(ProcessingStage.Validating, null, "") { Step = ProcessingStep.InspectOutput });
                    try
                    {
                        var result = await inspection.InspectAsync(provisional, cancellationToken);
                        await new IntegrityVerifier(tools).VerifyAsync(plan with { Verification = effectiveVerification }, prepared, result, workDirectory, log, progress, cancellationToken);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception exception)
                    {
                        warning = $"The mux completed, but validation could not confirm its integrity: {exception.Message}";
                        log.Add(warning);
                    }
                }
            }

            if (effectiveVerification == VerificationMode.None && !plan.ExportTrack)
                log.Add("Output verification skipped by request.");
            cancellationToken.ThrowIfCancellationRequested();
            string finalPath = warning is null ? destination : UnverifiedDestination(destination);
            try { File.Move(provisional, finalPath, overwrite: false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                preserveProvisional = true;
                throw new IOException($"A complete file was produced but could not be moved to its destination. The output was retained at: {provisional}", exception);
            }
            bool full = warning is null && effectiveVerification == VerificationMode.Full;
            progress?.Report(new(ProcessingStage.Completed, 100, plan.ExportTrack ? "Track exported." :
                warning is not null ? "Mux completed with validation warning." :
                full ? "File verified." : effectiveVerification == VerificationMode.None ? "Completed without verification." : "Quick check completed."));
            return new ProcessingResult(finalPath, log.AsReadOnly(), full, warning, warning is null && effectiveVerification == VerificationMode.Quick);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            log.Add(exception.Message);
            throw new ProcessingException(exception.Message, log.AsReadOnly(), exception);
        }
        finally
        {
            control?.Complete();
            foreach (var file in sourceLocks) file.Dispose();
            if (directoryCreated)
            {
                // Every file here belongs to this job. Never follow child directories or touch source files.
                try
                {
                    foreach (var file in Directory.EnumerateFiles(workDirectory))
                    {
                        if (preserveProvisional && string.Equals(file, provisional, StringComparison.OrdinalIgnoreCase)) continue;
                        try { File.Delete(file); }
                        catch (IOException) { log.Add($"Temporary file could not be cleaned up: {file}"); }
                        catch (UnauthorizedAccessException) { log.Add($"Temporary file could not be cleaned up: {file}"); }
                    }
                    if (!preserveProvisional) Directory.Delete(workDirectory);
                }
                catch (IOException) { log.Add($"Temporary folder could not be cleaned up: {workDirectory}"); }
                catch (UnauthorizedAccessException) { log.Add($"Temporary folder could not be cleaned up: {workDirectory}"); }
            }
        }
    }

    private static string UnverifiedDestination(string destination)
    {
        string directory = Path.GetDirectoryName(destination)!;
        string name = Path.GetFileNameWithoutExtension(destination);
        string candidate = Path.Combine(directory, $"{name} (unverified).mkv");
        for (int version = 2; File.Exists(candidate) || Directory.Exists(candidate); version++)
            candidate = Path.Combine(directory, $"{name} (unverified {version}).mkv");
        return candidate;
    }

    private static void CheckSourceIdentity(MediaInfo original, MediaInfo current)
    {
        if (original.SizeBytes != current.SizeBytes || original.Tracks.Count != current.Tracks.Count ||
            original.ChapterCount != current.ChapterCount || original.Attachments.Count != current.Attachments.Count)
            throw new InvalidDataException("The source file changed after inspection. Open it again.");
        for (int i = 0; i < original.Tracks.Count; i++)
        {
            var left = original.Tracks[i];
            var right = current.Tracks[i];
            if (left.MkvId != right.MkvId || left.StreamIndex != right.StreamIndex || left.Uid != right.Uid ||
                left.CodecId != right.CodecId || left.Channels != right.Channels ||
                !string.Equals(left.Language, right.Language, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A source track changed after inspection. Open the file again.");
        }
    }

    internal static bool IsUnchanged(OutputPlan plan)
    {
        if (plan.ExportTrack || !plan.KeepTags || !plan.KeepChapters || !plan.KeepAttachments || plan.Tracks.Count != plan.Source.Tracks.Count)
            return false;
        return plan.Tracks.Zip(plan.Source.Tracks).All(pair => pair.First.Include &&
            pair.First.Origin == TrackOrigin.Original && pair.First.Source.MkvId == pair.Second.MkvId &&
            pair.First.Name == pair.Second.Name && Languages.Normalize(pair.First.Language) == Languages.Normalize(pair.Second.Language) &&
            pair.First.Default == pair.Second.Default && pair.First.Forced == pair.Second.Forced && pair.First.DelayMs == 0);
    }

    private async Task ExportTrackAsync(OutputPlan plan, PreparedTrack prepared, string workDirectory, string output,
        List<string> log, IProgress<ProcessingProgress>? progress, CancellationToken token)
    {
        void Report(ProcessingStep step, double? percent) =>
            progress?.Report(new(ProcessingStage.Exporting, percent, "") { Step = step });
        Action<string> MuxProgress(ProcessingStep step) => line =>
        {
            if (MediaProgress.TryReadMuxPercent(line, out double percent)) Report(step, percent);
        };

        var input = prepared.Input;
        if (!TrackExportFormats.IsMatroska(input.Path) ||
            (prepared.Plan.Kind == TrackKind.Subtitles && prepared.AppliedDelayMs != 0))
        {
            Report(ProcessingStep.PrepareTrackExport, null);
            string staged = Path.Combine(workDirectory, "track-for-extraction.mkv");
            var track = prepared.Plan.Snapshot();
            track.Language = "und"; track.Name = ""; track.Default = track.Forced = false;
            await RunCheckedAsync(tools.Mkvmerge, BuildMuxArgs(plan, [prepared with { Plan = track }], staged), log, token,
                MuxProgress(ProcessingStep.PrepareTrackExport), allowWarningExitCode: true);
            input = (await inspection.InspectAsync(staged, token)).Tracks.Single();
        }

        if (!string.Equals(TrackExportFormats.Extension(input), Path.GetExtension(output), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The prepared track does not match the requested export format.");
        Report(ProcessingStep.ExtractTrack, null);
        await RunCheckedAsync(tools.Mkvextract, ["--ui-language", "en", "--output-charset", "UTF-8", "--gui-mode",
            input.Path, "tracks", $"{input.MkvId.ToString(CultureInfo.InvariantCulture)}:{output}"], log, token,
            MuxProgress(ProcessingStep.ExtractTrack));
        if (new FileInfo(output) is not { Exists: true, Length: > 0 })
            throw new IOException("mkvextract did not produce a track file.");
        log.Add($"Exported track {prepared.Plan.DisplayId ?? prepared.Plan.MkvId} in {Path.GetExtension(output)} format.");
    }

    private async Task<List<PreparedTrack>> PrepareAsync(OutputPlan plan, string workDirectory,
        List<string> log, IProgress<ProcessingProgress>? progress, CancellationToken token)
    {
        var prepared = new List<PreparedTrack>();
        var externalInputs = new Dictionary<string, (int FileId, IReadOnlyList<TrackInfo> Tracks)>(StringComparer.OrdinalIgnoreCase);
        int fileId = 1;
        int generatedAudio = 0;
        foreach (var track in plan.Tracks.Where(t => t.Include))
        {
            token.ThrowIfCancellationRequested();
            if (track.Origin == TrackOrigin.Original)
            {
                prepared.Add(new(track, track.Source, 0, track.DelayMs));
                continue;
            }

            if (track.Origin == TrackOrigin.ImportedTrack)
            {
                if (!externalInputs.TryGetValue(track.Source.Path, out var external))
                {
                    external = (fileId++, await inspection.InspectExternalAsync(track.Source.Path, token));
                    externalInputs.Add(track.Source.Path, external);
                }
                var current = external.Tracks.SingleOrDefault(t => t.MkvId == track.Source.MkvId);
                if (current is null || current.StreamIndex != track.Source.StreamIndex || current.Codec != track.Source.Codec ||
                    current.Uid != track.Source.Uid)
                    throw new InvalidDataException("An input track changed after inspection. Import its file again.");
                prepared.Add(new(track, current, external.FileId, track.DelayMs));
                continue;
            }

            if (track.Origin == TrackOrigin.ImportedSubtitle)
            {
                var temporary = Path.Combine(workDirectory, $"sub-{fileId}.srt");
                var normalized = SrtEncoding.PrepareForMux(track.Source.Path, track.DelayMs);
                await File.WriteAllTextAsync(temporary, normalized.Text, new UTF8Encoding(true), token);
                // Standalone SRT is inspected as such by the import service (single track, ID/index 0).
                var input = await inspection.ImportSubtitleAsync(temporary, token);
                if (normalized.AffectedCues > 0)
                    log.Add($"The selected delay places {normalized.AffectedCues} subtitle cues before 0 ms. They were clipped or omitted in the temporary copy.");
                prepared.Add(new(track, input, fileId++, normalized.DelayMs));
                continue;
            }

            if (!string.Equals(track.Source.Path, plan.Source.Path, StringComparison.OrdinalIgnoreCase))
            {
                var current = (await inspection.InspectExternalAsync(track.Source.Path, token)).SingleOrDefault(t => t.MkvId == track.Source.MkvId);
                if (current is null || current.StreamIndex != track.Source.StreamIndex || current.Codec != track.Source.Codec || current.Uid != track.Source.Uid)
                    throw new InvalidDataException("The audio input changed after inspection. Import its file again.");
            }
            int audioTrackNumber = generatedAudio + 1;
            void ReportAudio(ProcessingStep step, double? percent, string? detail = null) =>
                progress?.Report(new(ProcessingStage.PreparingAudio, percent, detail ?? "")
                { Step = step, AudioTrackNumber = audioTrackNumber });
            var firstStep = ProcessingSteps.ForAudio(track)[0];
            ReportAudio(firstStep, null, $"Source track {track.GeneratedFromDisplayId ?? track.Source.MkvId}");
            var layout = track.Source.ChannelLayout;
            var encoding = await CheckEncoderAsync(track, log, token);
            double? duration = track.Source.TrackDurationSeconds ?? track.Source.DurationSeconds ?? plan.Source.Duration?.TotalSeconds;
            var mka = Path.Combine(workDirectory, $"audio-{fileId}.mka");
            if (encoding.IsJoc)
            {
                await ExperimentalJocEncoder.EncodeAsync(tools, track.Source, encoding, track.AudioBitrateKbps, mka, log,
                    ReportAudio, token);
            }
            else if (encoding.IsExperimental)
            {
                await ExperimentalEac3Encoder.EncodeAsync(tools, track.Source.Path, track.Source.StreamIndex!.Value,
                    encoding, track.AudioBitrateKbps, mka, duration, log, ReportAudio, token, track.Source.StartSeconds ?? 0);
            }
            else
            {
                var args = new List<string>
                {
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-xerror", "-copyts",
                    "-i", track.Source.Path, "-map", $"0:{track.Source.StreamIndex}", "-vn", "-sn", "-dn",
                    "-map_metadata", "-1", "-map_chapters", "-1"
                };
                args.AddRange(AudioEncodingOptions.EncodingArguments(track.AudioCodec, track.AudioBitrateKbps));
                args.AddRange(["-ar", encoding.SampleRate.ToString(CultureInfo.InvariantCulture), "-avoid_negative_ts", "disabled"]);
                if (track.AudioChannels is int channels && track.Source.Channels != channels)
                    args.AddRange(new[] { "-ac", channels.ToString(CultureInfo.InvariantCulture) });
                args.AddRange(new[] { "-progress", "pipe:1", "-nostats", "-f", "matroska", mka });

                await RunCheckedAsync(tools.Ffmpeg, args, log, token,
                    MediaProgress.Ffmpeg(ReportAudio, ProcessingStep.EncodeAudio, duration, track.Source.StartSeconds ?? 0));
            }

            ReportAudio(ProcessingStep.InspectAudio, null);
            var audio = await inspection.InspectAsync(mka, token);
            var generated = audio.Tracks.SingleOrDefault(t => t.Kind == TrackKind.Audio)
                ?? throw new InvalidDataException("The generated audio track could not be inspected.");
            if (audio.Tracks.Count != 1 || generated.StreamIndex is null ||
                generated.Codec != track.Codec || generated.Channels != track.Channels ||
                AudioEncodingOptions.ReadSampleRate(generated) != encoding.SampleRate)
                throw new InvalidDataException("The generated audio does not match the intended codec, channels or sample rate.");
            if (encoding.IsJoc && !EquivalentLayout(encoding.Layout, generated.ChannelLayout))
                throw new InvalidDataException("The E-AC3 Atmos output does not have the expected 5.1 carrier.");
            if (!encoding.IsJoc && track.Source.Channels == generated.Channels && !string.IsNullOrWhiteSpace(layout) &&
                !EquivalentLayout(layout, generated.ChannelLayout))
                throw new InvalidDataException($"The encoder changed the layout from {layout} to {generated.ChannelLayout}.");
            if (!encoding.IsJoc && track.Source.Channels == generated.Channels && !string.Equals(layout, generated.ChannelLayout, StringComparison.Ordinal))
                log.Add($"Equivalent encoded layout: {layout} → {generated.ChannelLayout}.");
            if (track.Source.StartSeconds is not double originalStart || generated.StartSeconds is not double generatedStart)
                throw new InvalidDataException("The starting timestamp of the generated audio could not be verified.");
            // Encoder priming can advance the first compressed audio frame. Apply a correction to its
            // timestamps before checking packet coverage and final alignment in the validator.
            var correction = checked((int)Math.Round((originalStart - generatedStart) * 1000));
            if (Math.Abs((long)correction) > 100)
                throw new InvalidDataException($"Encoding shifted the audio start by {correction} ms. A safe compensation could not be determined.");
            log.Add($"Generated audio start correction: {correction:+0;-0;0} ms (encoder delay).");
            prepared.Add(new(track, generated, fileId++, checked(track.DelayMs + correction)));
            generatedAudio++;
            ReportAudio(ProcessingStep.InspectAudio, 100);
        }
        return prepared;
    }

    private static bool EquivalentLayout(string source, string output)
    {
        if (string.Equals(source, output, StringComparison.Ordinal)) return true;
        // AC-3 assigns the surround pair to side speakers. FFmpeg identifies that same
        // pair as back channels in some input formats, notably FLAC 5.1.
        return (source, output) is ("5.1", "5.1(side)") or ("5.1(side)", "5.1") or
            ("5.0", "5.0(side)") or ("5.0(side)", "5.0") or ("quad", "quad(side)") or ("quad(side)", "quad");
    }

    private async Task<AudioEncodingConfiguration> CheckEncoderAsync(PlannedTrack track, List<string> log, CancellationToken token)
    {
        var encoder = await AudioEncodingOptions.ReadEncoderAsync(tools, track.AudioCodec, token);
        var config = AudioEncodingOptions.Resolve(track.Source, track.AudioCodec, track.AudioChannels, encoder);
        if (!await AudioEncodingOptions.ProbeBitrateAsync(tools, config, track.AudioBitrateKbps, token))
            throw new InvalidOperationException($"The selected encoder did not accept {track.AudioBitrateKbps} kbps with this layout and sample rate.");
        if (!config.IsJoc && config.Channels != track.Source.Channels)
            log.Add($"Explicit downmix to {config.Channels} channels.");
        if (config.SourceSampleRate != config.SampleRate)
            log.Add($"Generated track sample rate conversion: {config.SourceSampleRate} → {config.SampleRate} Hz.");
        return config;
    }

    private static List<string> BuildMuxArgs(OutputPlan plan, IReadOnlyList<PreparedTrack> prepared, string output)
    {
        var args = new List<string> { "--ui-language", "en", "--output-charset", "UTF-8", "--gui-mode",
            "--normalize-language-ietf", "off", "-o", output };
        args.AddRange(new[] { "--track-order", string.Join(',', prepared.Select(t => $"{t.FileId}:{t.Input.MkvId}")) });
        var originals = prepared.Where(t => t.FileId == 0).ToArray();
        var types = new[] { (TrackKind.Video, "--video-tracks", "--no-video"),
            (TrackKind.Audio, "--audio-tracks", "--no-audio"),
            (TrackKind.Subtitles, "--subtitle-tracks", "--no-subtitles") };
        SelectTracks(args, originals, types);
        args.Add("--no-buttons");
        if (!plan.KeepChapters) args.Add("--no-chapters");
        if (!plan.KeepAttachments) args.Add("--no-attachments");
        if (!plan.KeepTags) args.AddRange(new[] { "--no-global-tags", "--no-track-tags" });
        else if (originals.Length > 0)
            args.AddRange(new[] { "--track-tags", string.Join(',', originals.Select(t => t.Input.MkvId)) });
        else args.Add("--no-track-tags");
        foreach (var track in originals) AddTrackOptions(args, track);
        args.Add(plan.Source.Path);

        foreach (var group in prepared.Where(t => t.FileId != 0).GroupBy(t => t.FileId).OrderBy(g => g.Key))
        {
            args.AddRange(new[] { "--no-chapters", "--no-attachments", "--no-global-tags", "--no-track-tags" });
            var tracks = group.ToArray();
            SelectTracks(args, tracks, types);
            args.Add("--no-buttons");
            foreach (var track in tracks)
            {
                if (track.Plan.Origin == TrackOrigin.ImportedSubtitle)
                    args.AddRange(new[] { "--sub-charset", $"{track.Input.MkvId}:UTF-8" });
                AddTrackOptions(args, track);
            }
            args.Add(tracks[0].Input.Path);
        }
        return args;
    }

    private static void SelectTracks(List<string> args, IReadOnlyList<PreparedTrack> tracks,
        (TrackKind kind, string select, string none)[] types)
    {
        foreach (var (kind, select, none) in types)
        {
            var ids = tracks.Where(t => t.Input.Kind == kind).Select(t => t.Input.MkvId).ToArray();
            if (ids.Length == 0) args.Add(none);
            else args.AddRange(new[] { select, string.Join(',', ids) });
        }
    }

    private static void AddTrackOptions(List<string> args, PreparedTrack track)
    {
        string id = track.Input.MkvId.ToString(CultureInfo.InvariantCulture);
        var metadata = track.Plan;
        // Existing language elements can contain regional and script subtags that the
        // legacy ISO 639-2 element cannot represent. Let mkvmerge retain them unchanged.
        if (metadata.Origin is not (TrackOrigin.Original or TrackOrigin.ImportedTrack) ||
            !string.Equals(metadata.Language, metadata.Source.Language, StringComparison.OrdinalIgnoreCase))
            args.AddRange(new[] { "--language", $"{id}:{metadata.Language}" });
        args.AddRange(new[]
        {
            "--track-name", $"{id}:{metadata.Name}",
            "--default-track-flag", $"{id}:{(metadata.Default ? "1" : "0")}",
            "--forced-display-flag", $"{id}:{(metadata.Forced ? "1" : "0")}"
        });
        if (track.AppliedDelayMs != 0)
            args.AddRange(new[] { "--sync", $"{id}:{track.AppliedDelayMs.ToString(CultureInfo.InvariantCulture)}" });
    }

    internal static async Task RunCheckedAsync(string executable, IReadOnlyList<string> args, List<string> log,
        CancellationToken token, Action<string>? onOutput = null, bool allowWarningExitCode = false,
        Action<string>? onError = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        log.Add(Path.GetFileName(executable) + " " + string.Join(' ', args.Select(a => System.Text.Json.JsonSerializer.Serialize(a))));
        var result = await ProcessRunner.RunAsync(executable, args, token, line =>
        {
            onOutput?.Invoke(line);
            if (line.Contains("Warning", StringComparison.OrdinalIgnoreCase) || line.Contains("#GUI#error", StringComparison.OrdinalIgnoreCase))
                log.Add(line);
        }, onError, environment: environment);
        if (!string.IsNullOrWhiteSpace(result.StandardError)) log.Add(result.StandardError.Trim());
        if (result.ExitCode != 0 && !(allowWarningExitCode && result.ExitCode == 1))
            throw new InvalidOperationException($"{Path.GetFileName(executable)} exited with code {result.ExitCode}. {result.StandardError} {result.StandardOutput}");
    }

    private static async Task<VerificationMode> CopyVerifiedAsync(string source, string output, VerificationMode verification,
        ProcessingExecutionControl? control, IProgress<ProcessingProgress>? progress, CancellationToken token)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        await using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true);
        // A live job may switch from Quick to Full at any point in the copy. Hash the
        // source during the existing sequential read so that a switch needs no extra read.
        using var hash = verification == VerificationMode.Full || verification == VerificationMode.Quick && control is not null
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var buffer = new byte[1024 * 1024];
        long position = 0;
        var interval = new ProgressInterval();
        progress?.Report(new(ProcessingStage.Copying, 0, "Copying the source file"));
        int count;
        while ((count = await input.ReadAsync(buffer, token)) != 0)
        {
            hash?.AppendData(buffer, 0, count);
            await target.WriteAsync(buffer.AsMemory(0, count), token);
            position += count;
            if (progress is not null && interval.Ready())
                progress.Report(new(ProcessingStage.Copying, 100d * position / input.Length,
                    $"{MediaProgress.ByteCount(position)} / {MediaProgress.ByteCount(input.Length)} copied"));
        }
        await target.FlushAsync(token);
        verification = control?.LockVerification() ?? verification;
        if (target.Length != input.Length) throw new InvalidDataException("The copied file size differs from the source.");
        if (verification == VerificationMode.None) return verification;
        if (verification == VerificationMode.Quick)
        {
            progress?.Report(new(ProcessingStage.Validating, 100, "File size matches") { Step = ProcessingStep.CheckCopySize });
            return verification;
        }
        byte[] expectedHash;
        if (hash is null)
        {
            // A job started with None can still opt into Full before the copy finishes.
            input.Position = 0;
            expectedHash = await HashCopyStreamAsync(input, buffer, ProcessingStep.HashSource, progress, token);
        }
        else expectedHash = hash.GetHashAndReset();
        await target.DisposeAsync();
        await using var copied = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        var actualHash = await HashCopyStreamAsync(copied, buffer, ProcessingStep.HashCopy, progress, token);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
            throw new InvalidDataException("The copy does not match the original file.");
        progress?.Report(new(ProcessingStage.Validating, 100, "SHA-256 matches") { Step = ProcessingStep.HashCopy });
        return verification;
    }

    private static async Task<byte[]> HashCopyStreamAsync(FileStream stream, byte[] buffer, ProcessingStep step,
        IProgress<ProcessingProgress>? progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long position = 0;
        int count;
        var interval = new ProgressInterval();
        progress?.Report(new(ProcessingStage.Validating, 0, "") { Step = step });
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            hash.AppendData(buffer, 0, count);
            position += count;
            if (progress is not null && interval.Ready())
                progress.Report(new(ProcessingStage.Validating, 100d * position / stream.Length,
                    $"{MediaProgress.ByteCount(position)} / {MediaProgress.ByteCount(stream.Length)} read") { Step = step });
        }
        return hash.GetHashAndReset();
    }
}
