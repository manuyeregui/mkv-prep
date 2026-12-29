using System.Text;
using System.Text.RegularExpressions;

namespace MkvPrep.Core;

public static class SrtEncoding
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex Timing = new(@"^(\d{2,}):(\d{2}):(\d{2})[,.](\d{3})\s+-->\s+(\d{2,}):(\d{2}):(\d{2})[,.](\d{3})(?<position>\s.*)?$", RegexOptions.CultureInvariant);

    public static string Read(string path)
    {
        var file = new FileInfo(path);
        if (file.Length > 64L * 1024 * 1024)
            throw new InvalidDataException("The SRT exceeds 64 MiB. Check that it is a text subtitle file.");
        var bytes = File.ReadAllBytes(path);
        string text;
        try
        {
            text = bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? StrictUtf8.GetString(bytes, 3, bytes.Length - 3)
                : bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }) ? new UnicodeEncoding(false, true, true).GetString(bytes, 2, bytes.Length - 2)
                : bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }) ? new UnicodeEncoding(true, true, true).GetString(bytes, 2, bytes.Length - 2)
                : StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ||
                bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }) ||
                bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }))
                throw new InvalidDataException("The SRT declares an invalid Unicode encoding.");
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = Encoding.GetEncoding(1252).GetString(bytes);
        }
        if (text.Any(ch => char.IsControl(ch) && ch != '\t' && ch != '\r' && ch != '\n'))
            throw new InvalidDataException("The SRT contains invalid control characters.");
        var cues = Cues(text);
        foreach (var cue in cues)
        {
            var lines = cue.Split('\n');
            if (lines.Length < 3 || !long.TryParse(lines[0].Trim(), out _) || !Timing.IsMatch(lines[1].Trim()))
                throw new InvalidDataException("An SRT cue is missing a valid number, timestamps or text.");
            var match = Timing.Match(lines[1].Trim());
            if (ReadTime(match, 1) >= ReadTime(match, 5))
                throw new InvalidDataException("An SRT cue has an invalid duration.");
        }
        return text;
    }

    // mkvmerge cannot keep a subtitle cue in a negative playback interval. For an
    // imported text file only, clip cues that cross zero and omit fully negative ones.
    // This works on the application's temporary SRT, leaving the imported file untouched.
    internal static (string Text, int DelayMs, int AffectedCues) PrepareForMux(string path, int delayMs)
    {
        var text = Read(path);
        if (delayMs >= 0) return (text, delayMs, 0);
        var cues = Cues(text);
        if (cues.All(cue => ReadTime(Timing.Match(cue.Split('\n')[1].Trim()), 1) + delayMs >= 0))
            return (text, delayMs, 0);

        var normalized = new StringBuilder();
        int number = 0, affected = 0;
        foreach (var cue in cues)
        {
            var lines = cue.Split('\n');
            var match = Timing.Match(lines[1].Trim());
            var start = ReadTime(match, 1) + delayMs;
            var end = ReadTime(match, 5) + delayMs;
            if (start < 0) affected++;
            if (end <= 0) continue;
            normalized.AppendLine((++number).ToString());
            normalized.AppendLine($"{FormatTime(Math.Max(0, start))} --> {FormatTime(end)}{match.Groups["position"].Value}");
            foreach (var line in lines.Skip(2)) normalized.AppendLine(line);
            normalized.AppendLine();
        }
        if (number == 0) throw new InvalidDataException("The selected delay moves all subtitle cues before the movie.");
        return (normalized.ToString(), 0, affected);
    }

    private static string[] Cues(string text) => Regex.Split(text.Replace("\r\n", "\n").Replace('\r', '\n').Trim(), @"\n[ \t]*\n+");

    private static string FormatTime(long milliseconds) =>
        $"{milliseconds / 3600000:D2}:{milliseconds / 60000 % 60:D2}:{milliseconds / 1000 % 60:D2},{milliseconds % 1000:D3}";

    private static long ReadTime(Match match, int start)
    {
        var hours = long.Parse(match.Groups[start].Value);
        var minutes = long.Parse(match.Groups[start + 1].Value);
        var seconds = long.Parse(match.Groups[start + 2].Value);
        var ms = long.Parse(match.Groups[start + 3].Value);
        if (minutes > 59 || seconds > 59)
            throw new InvalidDataException("An SRT timestamp has minutes or seconds out of range.");
        return checked(((hours * 60 + minutes) * 60 + seconds) * 1000 + ms);
    }
}
