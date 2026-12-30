using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MkvPrep.Core;

public enum ProcessingStep
{
    CheckSourceTiming, ExtractTrueHd, PrepareAtmosMaster, MeasureLoudness, EncodeAudio, EncodeSurround,
    CombineSurround, VerifyAtmos, WrapAudio, VerifyAudioTiming, InspectAudio,
    InspectOutput, ReadReferencePackets, CompareOutputPackets, HashSource, HashCopy, CheckCopySize,
    PrepareTrackExport, ExtractTrack
}

public static class ProcessingSteps
{
    public static IReadOnlyList<ProcessingStep> ForAudio(PlannedTrack track) => track.UsesJocEncoder
        ? [ProcessingStep.CheckSourceTiming, ProcessingStep.ExtractTrueHd, ProcessingStep.PrepareAtmosMaster,
           ProcessingStep.MeasureLoudness, ProcessingStep.EncodeAudio, ProcessingStep.VerifyAtmos,
           ProcessingStep.WrapAudio, ProcessingStep.VerifyAudioTiming, ProcessingStep.InspectAudio]
        : track.UsesExperimentalAudioEncoder
            ? [ProcessingStep.EncodeAudio, ProcessingStep.EncodeSurround, ProcessingStep.CombineSurround,
               ProcessingStep.WrapAudio, ProcessingStep.VerifyAudioTiming, ProcessingStep.InspectAudio]
            : [ProcessingStep.EncodeAudio, ProcessingStep.InspectAudio];

    public static string Label(ProcessingStep step) => step switch
    {
        ProcessingStep.CheckSourceTiming => "Checking TrueHD timestamps",
        ProcessingStep.ExtractTrueHd => "Extracting TrueHD",
        ProcessingStep.PrepareAtmosMaster => "Preparing the Atmos master",
        ProcessingStep.MeasureLoudness => "Measuring loudness",
        ProcessingStep.EncodeAudio => "Encoding audio",
        ProcessingStep.EncodeSurround => "Encoding the 7.1 surround stream",
        ProcessingStep.CombineSurround => "Combining 7.1 frames",
        ProcessingStep.VerifyAtmos => "Checking Atmos object data",
        ProcessingStep.WrapAudio => "Writing the generated audio container",
        ProcessingStep.VerifyAudioTiming => "Checking generated audio timestamps",
        ProcessingStep.InspectAudio => "Inspecting the generated track",
        ProcessingStep.InspectOutput => "Checking output tracks and metadata",
        ProcessingStep.ReadReferencePackets => "Reading reference packets",
        ProcessingStep.CompareOutputPackets => "Comparing output packets",
        ProcessingStep.HashSource => "Reading the source for SHA-256 verification",
        ProcessingStep.HashCopy => "Checking SHA-256 of the copy",
        ProcessingStep.CheckCopySize => "Checking the copied file size",
        ProcessingStep.PrepareTrackExport => "Preparing the selected track",
        ProcessingStep.ExtractTrack => "Extracting the selected track",
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };
}

internal delegate void StepProgress(ProcessingStep step, double? percent, string? detail = null);

internal static partial class MediaProgress
{
    public static Action<string> Ffmpeg(StepProgress? report, ProcessingStep step, double? duration, double start = 0) => line =>
    {
        const string marker = "out_time_us=";
        if (report is null || !line.StartsWith(marker, StringComparison.Ordinal) ||
            !long.TryParse(line.AsSpan(marker.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out long time)) return;
        double seconds = Math.Max(0, time / 1_000_000d - start);
        report(step, duration is > 0 ? Math.Clamp(100 * seconds / duration.Value, 0, 100) : null,
            duration is > 0 ? $"{AudioTime(Math.Min(seconds, duration.Value))} / {AudioTime(duration.Value)}" : AudioTime(seconds));
    };

    public static string AudioTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(double.IsFinite(seconds) ? Math.Clamp(seconds, 0, TimeSpan.MaxValue.TotalSeconds - 1) : 0);
        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    }

    public static bool TryReadMuxPercent(string line, out double percent)
    {
        var match = MuxProgress().Match(line);
        return double.TryParse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture, out percent) && percent is >= 0 and <= 100;
    }

    [GeneratedRegex(@"(?:Progress: |#GUI#progress\s+)(\d+)%")]
    private static partial Regex MuxProgress();

    public static string ByteCount(double bytes) => bytes >= 1e9 ? $"{bytes / 1e9:0.0} GB" : $"{bytes / 1e6:0.0} MB";
}

internal sealed class ProgressInterval
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private long last;

    public bool Ready()
    {
        long now = clock.ElapsedMilliseconds;
        if (now - last < 400) return false;
        last = now;
        return true;
    }
}
