using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace MkvPrep.Core;

public sealed record Toolchain(string Ffmpeg, string Ffprobe, string Mkvmerge, string Mkvextract)
{
    public string? DolbyEncodingEnginePath { get; init; }

    public static Toolchain Detect()
    {
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new Toolchain(
            Locate("ffmpeg", System.IO.Path.Combine(programs, "ffmpeg", "bin"),
                System.IO.Path.Combine(local, "Microsoft", "WinGet", "Links")),
            Locate("ffprobe", System.IO.Path.Combine(programs, "ffmpeg", "bin"),
                System.IO.Path.Combine(local, "Microsoft", "WinGet", "Links")),
            Locate("mkvmerge", System.IO.Path.Combine(programs, "MKVToolNix")),
            Locate("mkvextract", System.IO.Path.Combine(programs, "MKVToolNix")));
    }

    public IReadOnlyList<string> Missing => new[] { Ffmpeg, Ffprobe, Mkvmerge, Mkvextract }
        .Where(path => !File.Exists(path)).ToArray();

    public async Task<IReadOnlyDictionary<string, string>> GetVersionsAsync(CancellationToken token = default)
    {
        var versions = new Dictionary<string, string>();
        foreach (var pair in new[] { (Ffmpeg, "-version"), (Ffprobe, "-version"),
            (Mkvmerge, "--version"), (Mkvextract, "--version") })
        {
            try
            {
                var result = await ProcessRunner.RunAsync(pair.Item1, new[] { pair.Item2 }, token);
                versions[pair.Item1] = result.StandardOutput.Split('\n').FirstOrDefault()?.Trim() ?? "";
                if (result.ExitCode != 0) versions[pair.Item1] = $"Error {result.ExitCode}: {result.StandardError}";
            }
            catch (IOException exception) { versions[pair.Item1] = exception.Message; }
        }
        return versions;
    }

    private static string Locate(string name, params string[] directories)
    {
        string executable = OperatingSystem.IsWindows() ? name + ".exe" : name;
        string[] pathDirectories = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string directory in pathDirectories.Concat(directories))
        {
            try
            {
                string path = System.IO.Path.Combine(directory.Trim('"'), executable);
                if (File.Exists(path)) return System.IO.Path.GetFullPath(path);
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
        }
        return executable;
    }
}

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(string exe, IEnumerable<string> args, CancellationToken token,
        Action<string>? onOutput = null, Action<string>? onError = null, bool captureOutput = true,
        IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null, bool closeStandardInput = false)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = closeStandardInput,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        if (workingDirectory is not null) start.WorkingDirectory = workingDirectory;
        foreach (string argument in args) start.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (name, value) in environment) start.Environment[name] = value;

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new IOException($"Could not start {exe}.");
        }
        catch (Win32Exception exception)
        {
            throw new IOException($"Could not start {exe}: {exception.Message}", exception);
        }

        using var registration = token.Register(() => TryStop(process));
        if (closeStandardInput) process.StandardInput.Close();
        var output = new StringBuilder();
        var error = new StringBuilder();
        var stdout = DrainAsync(process.StandardOutput, captureOutput ? output : null, onOutput, process);
        var stderr = DrainAsync(process.StandardError, error, onError, process, 1_048_576);

        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new ProcessResult(process.ExitCode, output.ToString(), error.ToString());
    }

    private static async Task DrainAsync(StreamReader reader, StringBuilder? target, Action<string>? consumer,
        Process process, int limit = int.MaxValue)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (target is not null && target.Length < limit)
                    target.AppendLine(line.Length <= limit - target.Length ? line : line[..(limit - target.Length)]);
                consumer?.Invoke(line);
            }
        }
        catch
        {
            TryStop(process);
            throw;
        }
    }

    private static void TryStop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
        catch (NotSupportedException) { }
    }
}
