using System.Globalization;
using System.Text.Json;
using static MkvPrep.Core.ExperimentalJocEncoder;

namespace MkvPrep.Core;

/// <summary>Exports the selected TrueHD object presentation as a Dolby Atmos Master Format set.</summary>
public static class AtmosMasterExporter
{
    private static readonly string[] MasterSuffixes = [".atmos", ".atmos.metadata", ".atmos.audio"];

    public static bool IsAvailable => FindDecoder() is not null;

    public static bool SupportsSource(TrackInfo source) => ExperimentalJocEncoder.SupportsSource(source) &&
        source.StreamIndex >= 0 && !string.IsNullOrWhiteSpace(source.Path);

    public static async Task ExportAsync(Toolchain tools, TrackInfo source, string destinationDirectory,
        CancellationToken token = default, IProgress<ProcessingProgress>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        string decoder = FindDecoder() ?? throw new InvalidOperationException("The Atmos master decoder is unavailable.");
        if (!SupportsSource(source) || source.StreamIndex is not int index)
            throw new InvalidOperationException("Atmos master export requires an identified 48 kHz TrueHD Atmos source.");

        string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        if (Path.Exists(destination))
            throw new IOException("Choose a new folder name for the Atmos master. The destination already exists.");
        string parent = Path.GetDirectoryName(destination) ?? throw new IOException("Choose a parent folder for the Atmos master.");
        if (!Directory.Exists(parent))
            throw new DirectoryNotFoundException("The parent folder for the Atmos master does not exist.");

        void Report(ProcessingStep step, double? percent, string? detail = null) =>
            progress?.Report(new(ProcessingStage.PreparingAudio, percent, detail ?? "") { Step = step });
        Report(ProcessingStep.CheckSourceTiming, null);
        var timeline = await ScanTimelineAsync(tools, source.Path, index.ToString(CultureInfo.InvariantCulture), 40d / SampleRate, token,
            (percent, detail) => Report(ProcessingStep.CheckSourceTiming, percent, detail));

        // Stage beside the destination so moving a complete master never copies partial files into it.
        string staging = Path.Combine(parent, $".mkvprep-damf-{Guid.NewGuid():N}");
        string stagedMaster = Path.Combine(staging, "master");
        string truehd = Path.Combine(staging, "source.thd");
        var log = new List<string>();
        try
        {
            Directory.CreateDirectory(stagedMaster);
            Report(ProcessingStep.ExtractTrueHd, null);
            await ExtractTrueHdAsync(tools, source.Path, index, truehd, log, token, Report, timeline.Duration);
            Report(ProcessingStep.PrepareAtmosMaster, null, "DAMF");
            await WriteMasterAsync(decoder, truehd, Path.Combine(stagedMaster, "master"), timeline.Duration, log, token,
                (percent, detail) => Report(ProcessingStep.PrepareAtmosMaster, percent, detail));
            if (Directory.EnumerateFileSystemEntries(stagedMaster).Count() != MasterSuffixes.Length)
                throw new InvalidDataException("The decoder did not produce a complete Atmos master with position metadata.");

            File.Delete(truehd);
            token.ThrowIfCancellationRequested();
            Directory.Move(stagedMaster, destination);
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task<long> WriteMasterAsync(string decoder, string truehd, string master, double sourceDuration,
        List<string> log, CancellationToken token, Action<double?, string>? progress = null)
    {
        using var report = await RunReportAsync(decoder, ["decode", truehd, "--format", "damf", "-o", master,
            "--on-error", "stop", "--json"], log, token, progress);
        var objects = Member(report.RootElement, "object_output");
        var sets = Member(objects, "sets");
        long metadataEvents = Count(objects, "metadata_events");
        if (Member(objects, "target") is not { ValueKind: JsonValueKind.String } target || target.GetString() != "damf" ||
            Member(objects, "audio_written").ValueKind != JsonValueKind.True || metadataEvents <= 0 ||
            sets.ValueKind != JsonValueKind.Array || sets.GetArrayLength() != 1 ||
            MasterSuffixes.Any(suffix => new FileInfo(master + suffix) is not { Exists: true, Length: > 0 }))
            throw new InvalidDataException("The decoder did not produce a complete Atmos master with position metadata.");

        long samples = Count(sets[0], "samples");
        if (Count(sets[0], "rate") != SampleRate || samples <= 0 ||
            Math.Abs(samples / (double)SampleRate - sourceDuration) > DurationTolerance)
            throw new InvalidDataException("The Atmos master does not match the source track duration or sample rate.");

        log.Add($"DAMF master: {Count(sets[0], "channels")} tracks, {samples} samples, {metadataEvents} metadata events.");
        var losses = Member(objects, "losses");
        if (losses.ValueKind == JsonValueKind.Object && losses.EnumerateObject().Any())
            log.Add("DAMF export reported metadata changes: " + losses.GetRawText());
        return samples;
    }
}
