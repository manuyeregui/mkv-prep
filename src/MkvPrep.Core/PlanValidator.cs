using System.Text.RegularExpressions;

namespace MkvPrep.Core;

public sealed record PlanValidation(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, long EstimatedBytes)
{
    public bool IsValid => Errors.Count == 0;
}

public static class PlanValidator
{
    public static PlanValidation Validate(OutputPlan plan, Toolchain? tools = null)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var included = plan.Tracks.Where(t => t.Include).ToList();
        var unchanged = ProcessingService.IsUnchanged(plan);
        double estimatedBytes = plan.ExportTrack ? 0 : Math.Max(0, plan.Source.SizeBytes);
        string? outputExtension = ".mkv";
        if (plan.ExportTrack)
        {
            if (included.Count != 1 || plan.KeepAttachments || plan.KeepChapters || plan.KeepTags)
                errors.Add("A track export must contain exactly one track and no container metadata.");
            var track = included.Count == 1 ? included[0] : null;
            outputExtension = track is null ? null : TrackExportFormats.Extension(track);
            if (outputExtension is null) errors.Add("This track cannot be exported in the selected format.");
            if (plan.Verification != VerificationMode.None)
                errors.Add("Track export uses the extractor's result instead of MKV verification.");
            if (track is { Origin: TrackOrigin.Original } && File.Exists(track.SourcePath))
                estimatedBytes = track.Source.PayloadSizeBytes ?? new FileInfo(track.SourcePath).Length;
            if (track is { Kind: TrackKind.Subtitles, DelayMs: not 0 } && TrackExportFormats.IsMatroska(track.SourcePath)) estimatedBytes *= 2;
        }
        var externalInputs = plan.Tracks.Where(t => t.Origin == TrackOrigin.ImportedTrack).ToArray();
        foreach (string path in included.Where(t => t.Origin == TrackOrigin.ImportedTrack).Select(t => t.Source.Path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(path))
                estimatedBytes += new FileInfo(path).Length * (plan.ExportTrack && !TrackExportFormats.IsMatroska(path) ? 2d : 1d);
            else errors.Add($"Input file is no longer available: {path}");
        }

        if (!File.Exists(plan.Source.Path)) errors.Add("The source MKV is no longer available.");
        if (included.Count == 0) errors.Add("Select at least one track to keep or generate.");
        if (!plan.ExportTrack && included.All(t => t.Kind != TrackKind.Video))
            warnings.Add("The plan retains no video tracks.");

        try
        {
            if (string.IsNullOrWhiteSpace(plan.DestinationPath))
                throw new ArgumentException("Choose a destination.");
            var destination = Path.GetFullPath(plan.DestinationPath);
            if (outputExtension is not null && !Path.GetExtension(destination).Equals(outputExtension, StringComparison.OrdinalIgnoreCase))
                errors.Add($"The destination must have the {outputExtension} extension.");
            if (string.Equals(Path.GetFullPath(plan.Source.Path), destination, StringComparison.OrdinalIgnoreCase))
                errors.Add("The destination must differ from the source.");
            if (File.Exists(destination) || Directory.Exists(destination))
                errors.Add("The destination exists already. Choose a new name.");
            var directory = Path.GetDirectoryName(destination);
            if (directory == null || !Directory.Exists(directory))
                errors.Add("The destination folder does not exist.");
            if (Path.GetFileName(destination).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                errors.Add("The destination name contains invalid characters.");
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            errors.Add($"Invalid destination path. {exception.Message}");
        }

        foreach (var track in included)
        {
            bool retainedLanguage = (track.Origin is TrackOrigin.Original or TrackOrigin.ImportedTrack) &&
                string.Equals(track.Language, track.Source.Language, StringComparison.OrdinalIgnoreCase);
            if (!plan.ExportTrack && !unchanged && !retainedLanguage && !Languages.IsWellFormedTag(track.Language))
                errors.Add($"Invalid language in track {track.Source.MkvId}. Use an ISO or BCP 47 tag.");
            if (track.Origin == TrackOrigin.Original && !plan.Source.Tracks.Any(t => SameTrack(t, track.Source)) ||
                track.Origin == TrackOrigin.DerivedAudio && !plan.Source.Tracks.Any(t => SameTrack(t, track.Source)) && !externalInputs.Any(t => SameTrack(t.Source, track.Source)))
                errors.Add($"Track {track.Source.MkvId} does not belong to an inspected input file.");
            if (!unchanged && track.Kind == TrackKind.Other)
                errors.Add($"Track {track.Source.MkvId} is of a type this version cannot reliably mux.");
            if (track.Kind != TrackKind.Subtitles && track.Forced && !track.Source.Forced)
                warnings.Add($"Track {track.Source.MkvId} has a new forced flag for type {track.Kind}.");
            if (!unchanged && plan.Verification == VerificationMode.Full && (track.Origin is TrackOrigin.Original or TrackOrigin.ImportedTrack) && track.Source.StreamIndex is null)
                errors.Add($"The FFprobe identity for track {track.Source.MkvId} is ambiguous. A full packet check cannot verify it.");
            if (track.Origin == TrackOrigin.ImportedSubtitle)
            {
                if (!File.Exists(track.Source.Path)) errors.Add($"The SRT is no longer available: {track.Source.Path}");
                else estimatedBytes += new FileInfo(track.Source.Path).Length * 2;
            }
            if (track.Origin == TrackOrigin.DerivedAudio)
            {
                if (track.Source.Kind != TrackKind.Audio || track.Source.StreamIndex is null)
                    errors.Add("There is no verified FFmpeg audio stream identity for a generated track.");
                try
                {
                    var config = AudioEncodingOptions.Resolve(track.Source, track.AudioCodec, track.AudioChannels);
                    if (!AudioEncodingOptions.IsValidBitrate(config, track.AudioBitrateKbps))
                        errors.Add($"The bitrate of {track.AudioBitrateKbps} kbps is incompatible with {track.AudioCodec.ToUpperInvariant()} at {config.SampleRate} Hz.");
                    if (config.IsExperimental)
                        warnings.Add($"Track {track.DisplayId ?? track.MkvId}: E-AC3 7.1 uses an experimental encoder. Verify 7.1 playback and channel mapping on your device. Atmos objects are not retained in the generated audio.");
                    if (config.IsJoc)
                    {
                        if (AudioEncodingOptions.JocEncoderError(config.Codec, tools) is string error) errors.Add(error);
                        if (!config.UsesDolbyEncodingEngine)
                            warnings.Add($"Track {track.DisplayId ?? track.MkvId}: {ExperimentalJocEncoder.Warning}");
                    }
                    if (!config.IsJoc && config.Channels < track.Source.Channels)
                        warnings.Add($"Explicit downmix from {track.Source.Channels} to {config.Channels} channels requested.");
                    if (config.SourceSampleRate != config.SampleRate)
                        warnings.Add($"The generated track will be resampled from {config.SourceSampleRate} to {config.SampleRate} Hz.");
                    double? durationSeconds = track.Source.DurationSeconds;
                    if (string.Equals(track.Source.Path, plan.Source.Path, StringComparison.OrdinalIgnoreCase) && plan.Source.Duration is TimeSpan primaryDuration)
                        durationSeconds = Math.Max(durationSeconds ?? 0, primaryDuration.TotalSeconds);
                    if (durationSeconds is > 0)
                    {
                        // A FLAC track may approach the size of uncompressed PCM. Estimate using
                        // 32-bit samples and account for both temporary and final copies.
                        double equivalentKbps = track.AudioCodec == "flac" ? config.SampleRate * (double)config.Channels * 32 / 1000 : track.AudioBitrateKbps;
                        // 7.1 encoding temporarily stores the core in Matroska and raw form,
                        // the dependent stream, combined raw stream and the generated Matroska track.
                        double bytesPerKbpsSecond = config.IsExperimental ? 125d * 5 : 250d;
                        estimatedBytes += Math.Ceiling(durationSeconds.Value * Math.Max(0, equivalentKbps) * bytesPerKbpsSecond * 1.05);
                        if (config.IsJoc)
                            estimatedBytes += Math.Ceiling(durationSeconds.Value * ExperimentalJocEncoder.ScratchBytesPerSecond);
                    }
                    else errors.Add("The audio source duration is unavailable, so disk space for the derived track cannot be estimated.");
                }
                catch (InvalidOperationException exception) { errors.Add(exception.Message); }

                if (!File.Exists(track.Source.Path)) errors.Add($"Audio source is no longer available: {track.Source.Path}");
                if (!included.Any(t => (t.Origin is TrackOrigin.Original or TrackOrigin.ImportedTrack) && SameTrack(t.Source, track.Source)))
                    warnings.Add($"Source audio track {track.Source.MkvId} is excluded. Only its generated version will remain.");
            }
        }
        if (included.Where(t => t.Origin is TrackOrigin.Original or TrackOrigin.ImportedTrack)
            .GroupBy(t => (t.Source.Path.ToUpperInvariant(), t.Source.MkvId)).Any(g => g.Count() > 1))
            errors.Add("The same input track appears more than once in the plan.");

        foreach (var group in included.GroupBy(t => t.Kind))
        {
            if (group.Count(t => t.Default) > 1)
                warnings.Add($"More than one track of type {group.Key} is marked as default.");
        }
        if (!plan.KeepAttachments && included.Any(t => t.Codec is "ass" or "ssa"))
            warnings.Add("ASS/SSA subtitles may require font attachments.");

        // Overestimate deliberately: original full size plus new audio (twice), subtitles,
        // packet timing records for validation, and container overhead.
        if (!unchanged)
        {
            estimatedBytes *= 1.05;
            estimatedBytes += 64L * 1024 * 1024;
            if (plan.KeepAttachments && plan.Source.Attachments.Count > 0)
                estimatedBytes += plan.Source.Attachments.Max(a => (double)a.SizeBytes);
            if (plan.Verification == VerificationMode.Full && plan.Source.Duration is TimeSpan sourceDuration)
                estimatedBytes += Math.Max(0, sourceDuration.TotalSeconds) * included.Count * 100 * 80d;
        }
        long estimate = estimatedBytes >= long.MaxValue ? long.MaxValue : (long)Math.Ceiling(estimatedBytes);
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(plan.DestinationPath));
            if (!string.IsNullOrWhiteSpace(root) && new DriveInfo(root).AvailableFreeSpace < estimate)
                errors.Add($"Insufficient disk space (estimated: {estimate / (1024d * 1024 * 1024):F2} GiB).");
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            errors.Add($"Could not check free disk space. {exception.Message}");
        }
        return new PlanValidation(errors, warnings, estimate);
    }

    private static bool SameTrack(TrackInfo left, TrackInfo right) => left.MkvId == right.MkvId &&
        left.StreamIndex == right.StreamIndex && string.Equals(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
}
