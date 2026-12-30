using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MkvPrep.Core;

public static class DolbyEncodingEngine
{
    public const string Codec = "eac3-joc-dee";
    public const string Name = "Dolby Encoding Engine";
    public const int RecommendedBitrate = 768;
    public static IReadOnlyList<int> Bitrates { get; } = Array.AsReadOnly(new[] { 384, 448, 576, 640, 768, 1024 });
    private const string TemplateName = "atmos_mezz_encode_to_atmos_ddp_ec3.xml";

    public static string? ConfigurationError(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) ||
            !string.Equals(Path.GetFileName(executable), "dee.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(executable))
            return "Choose dee.exe from your licensed Dolby Encoding Engine installation in Tools.";
        return File.Exists(TemplatePath(executable)) ? null :
            $"Dolby Encoding Engine is missing its {TemplateName} job template. Select dee.exe from the complete installation.";
    }

    private static string TemplatePath(string executable) =>
        Path.Combine(Path.GetDirectoryName(executable)!, "xml_templates", "encode_to_atmos_ddp", TemplateName);

    internal sealed record Job(string Executable, XDocument Template);

    internal static Job PrepareJob(string? executable, int bitrate)
    {
        if (ConfigurationError(executable) is string error) throw new InvalidOperationException(error);
        if (!Bitrates.Contains(bitrate)) throw new InvalidOperationException("Unsupported Dolby E-AC3 Atmos bitrate.");
        executable = Path.GetFullPath(executable!);
        try
        {
            var template = XDocument.Load(TemplatePath(executable));
            var rate = template.Root?.Element("filter")?.Element("audio")?.Element("encode_to_atmos_ddp")?.Element("data_rate");
            if (rate is null || template.Root?.Element("input")?.Element("audio")?.Element("atmos_mezz") is null ||
                template.Root?.Element("output")?.Element("ec3") is null)
                throw new InvalidOperationException("The Dolby Encoding Engine template does not encode an Atmos master to E-AC3 Atmos.");
            rate.Value = bitrate.ToString(CultureInfo.InvariantCulture);
            return new(executable, template);
        }
        catch (XmlException exception)
        {
            throw new InvalidOperationException("Could not read the Dolby Encoding Engine job template.", exception);
        }
    }

    internal static async Task EncodeAsync(Job job, string damf, string output, double duration, List<string> log,
        StepProgress progress, CancellationToken token)
    {
        string configuration = Path.ChangeExtension(output, ".dee.xml");
        string temp = Path.ChangeExtension(output, ".dee-temp");
        Directory.CreateDirectory(temp);
        await using (var file = File.Open(configuration, FileMode.CreateNew))
            await job.Template.SaveAsync(file, SaveOptions.None, token);

        string[] args = ["-x", configuration, "-a", damf, "-o", output, "--temp", temp];
        log.Add("dee.exe " + string.Join(' ', args.Select(argument => JsonSerializer.Serialize(argument))));
        progress(ProcessingStep.MeasureLoudness, null, Name);
        var meter = new StageMeter(progress, duration);
        var result = await ProcessRunner.RunAsync(job.Executable, args, token, meter.ReadLine, meter.ReadLine,
            workingDirectory: Path.GetDirectoryName(job.Executable), closeStandardInput: true);
        if (result.ExitCode != 0)
        {
            var stderr = DiagnosticLines(result.StandardError);
            string[] diagnostics = [.. stderr, .. DiagnosticLines(result.StandardOutput)];
            var errors = diagnostics
                .Select(line => Regex.Match(line, @"\b(?:fatal(?: error)?|error)\s*:\s*(.+)", RegexOptions.IgnoreCase))
                .Where(match => match.Success)
                .Select(match => match.Groups[1].Value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (diagnostics.Any(line => line.Contains("error", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("licen", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Dolby Encoding Engine could not validate its license. Check the license in the configured installation.");

            foreach (string error in errors)
                log.Add($"{Name}: {error}");

            string detail = errors.FirstOrDefault() ??
                diagnostics.FirstOrDefault(line => line.StartsWith("error ", StringComparison.OrdinalIgnoreCase)) ??
                stderr.FirstOrDefault() ?? "The encoder did not report a cause.";
            throw new InvalidOperationException($"Dolby Encoding Engine exited with code {result.ExitCode}. {detail}");
        }
        if (new FileInfo(output) is not { Exists: true, Length: > 0 })
            throw new InvalidDataException("Dolby Encoding Engine returned without writing an E-AC3 track.");
        progress(ProcessingStep.EncodeAudio, 100, Name);
    }

    internal sealed class StageMeter(StepProgress progress, double duration)
    {
        private static readonly Regex StageLine = new(@"\bStep:\s*(measuring|encoding),\s*Stage progress:\s*(\d+(?:\.\d+)?)",
            RegexOptions.CultureInvariant);
        // The stock two-pass encode_to_atmos_ddp template in DEE 5.2.1 reports
        // measuring over 0–40 and encoding over 40–100 in the same stage counter.
        private const double MeasurementEnd = 40;
        private readonly object sync = new();
        private bool encoding;
        private double lastProgress = -1;

        public void ReadLine(string line)
        {
            var match = StageLine.Match(line);
            if (!match.Success || !double.TryParse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture, out double stage) ||
                stage is < 0 or > 100) return;
            bool encode = match.Groups[1].ValueSpan.SequenceEqual("encoding");
            lock (sync)
            {
                if (encoding && !encode) return;
                if (encode != encoding) { encoding = encode; lastProgress = -1; }
                double percent = encode ? (stage - MeasurementEnd) / (100 - MeasurementEnd) * 100 : stage / MeasurementEnd * 100;
                percent = Math.Clamp(percent, 0, 100);
                if (percent <= lastProgress) return;
                lastProgress = percent;
                string detail = encode
                    ? $"{Name} · {MediaProgress.AudioTime(duration * percent / 100)} / {MediaProgress.AudioTime(duration)} encoded"
                    : Name;
                progress(encode ? ProcessingStep.EncodeAudio : ProcessingStep.MeasureLoudness, percent, detail);
            }
        }
    }

    private static string[] DiagnosticLines(string output) => output
        .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(line => !line.Contains("Application exits with error code", StringComparison.OrdinalIgnoreCase))
        .ToArray();
}
