using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace MkvPrep.Core;

internal sealed class IntegrityVerifier(Toolchain tools)
{
    private static readonly string[] ProbeFields =
    {
        "codec_name", "profile", "width", "height", "coded_width", "coded_height", "sample_aspect_ratio",
        "display_aspect_ratio", "pix_fmt", "level", "color_range", "color_space", "color_transfer", "color_primaries",
        "chroma_location", "field_order", "sample_rate", "channels", "channel_layout", "bits_per_sample",
        "bits_per_raw_sample", "extradata_size", "extradata_hash", "side_data_list", "initial_padding"
    };

    private static readonly string[] MkvFields =
    {
        "codec_id", "codec_private_data", "codec_private_length", "audio_bits_per_sample", "audio_channels",
        "audio_sampling_frequency", "audio_output_sampling_frequency", "pixel_dimensions", "display_dimensions",
        "display_unit", "pixel_crop_left", "pixel_crop_top", "pixel_crop_right", "pixel_crop_bottom", "stereo_mode",
        "alpha_mode", "default_duration", "enabled_track", "hearing_impaired", "visual_impaired",
        "text_descriptions", "original", "commentary", "codec_delay", "seek_pre_roll",
        "max_block_addition_id", "block_addition_mappings"
    };

    private const long Missing = long.MinValue;

    public async Task VerifyAsync(OutputPlan plan, IReadOnlyList<PreparedTrack> prepared, MediaInfo result,
        string workDirectory, List<string> log, IProgress<ProcessingProgress>? progress, CancellationToken token)
    {
        if (result.Tracks.Count != prepared.Count)
            Fail($"Expected {prepared.Count} tracks, but the output contains {result.Tracks.Count}.");
        for (int i = 0; i < prepared.Count; i++)
        {
            var expected = prepared[i];
            var actual = result.Tracks[i];
            if (expected.Plan.Kind != actual.Kind || expected.Input.Codec != actual.Codec ||
                (plan.Verification == VerificationMode.Full && actual.StreamIndex is null) ||
                Languages.Normalize(expected.Plan.Language) != Languages.Normalize(actual.Language) ||
                expected.Plan.Name != actual.Name || expected.Plan.Default != actual.Default || expected.Plan.Forced != actual.Forced)
                Fail($"Output track {i + 1} identity or metadata differs from the plan.");
            VerifyUnchangedLanguage(expected.Plan, actual, i);
            if (plan.Verification == VerificationMode.Quick && expected.Plan.Origin == TrackOrigin.ImportedTrack)
            {
                // Raw streams and non-Matroska containers may represent codec private
                // headers and stream metadata differently. Quick mode checks their
                // track identity, selected language/name/flags and basic parameters;
                // packet/extradata equivalence is the separate full verification.
                if ((expected.Input.Width is int width && actual.Width is int actualWidth && width != actualWidth) ||
                    (expected.Input.Height is int height && actual.Height is int actualHeight && height != actualHeight) ||
                    (expected.Input.Channels is int channels && actual.Channels is int actualChannels && channels != actualChannels))
                    Fail($"External track {i + 1} has different dimensions or channel count.");
                int sourceRate = AudioEncodingOptions.ReadSampleRate(expected.Input);
                int outputRate = AudioEncodingOptions.ReadSampleRate(actual);
                if (sourceRate > 0 && outputRate > 0 && sourceRate != outputRate)
                    Fail($"External track {i + 1} has a different sample rate.");
                log.Add($"External track {i + 1}: basic parameters checked; codec private representation and packet data were not compared in quick mode.");
                continue;
            }
            if (expected.Plan.Origin != TrackOrigin.ImportedSubtitle)
            {
                if (expected.Input.Uid is ulong uid && actual.Uid != uid && expected.Plan.Origin == TrackOrigin.Original)
                    Fail($"Original track UID {expected.Plan.Source.MkvId} changed.");
                if (expected.Input.StreamIndex is not null && actual.StreamIndex is not null)
                    CompareProperties(expected.Input.ProbeProperties, actual.ProbeProperties, ProbeFields, $"track {i + 1} / FFprobe");
                else if (plan.Verification == VerificationMode.Quick)
                    log.Add($"Track {i + 1}: FFprobe mapping is ambiguous; MKVToolNix track metadata was checked instead.");
                CompareProperties(expected.Input.MkvProperties, actual.MkvProperties,
                    MkvFields.Concat(expected.Input.MkvProperties.Keys.Where(k =>
                        k.Contains("color", StringComparison.OrdinalIgnoreCase) || k.Contains("luminance", StringComparison.OrdinalIgnoreCase) ||
                        k.Contains("projection", StringComparison.OrdinalIgnoreCase) || k.Contains("chromaticity", StringComparison.OrdinalIgnoreCase) ||
                        k.Contains("light", StringComparison.OrdinalIgnoreCase) || k.Contains("block_add", StringComparison.OrdinalIgnoreCase) ||
                        k.Contains("dolby", StringComparison.OrdinalIgnoreCase) || k.Contains("flag", StringComparison.OrdinalIgnoreCase))),
                    $"track {i + 1} / MKV");
            }
        }

        await VerifyContainerAsync(plan, result, prepared, workDirectory, token);
        if (plan.Verification == VerificationMode.Quick)
        {
            log.Add("Quick check passed: track identities, codecs, available metadata, chapters, attachments and tags were checked. Compressed packet SHA-256 hashes and individual timestamps were not compared.");
            progress?.Report(new(ProcessingStage.Validating, 100, "Quick check complete") { Step = ProcessingStep.InspectOutput });
            return;
        }
        progress?.Report(new(ProcessingStage.Validating, 0, "") { Step = ProcessingStep.ReadReferencePackets });
        var references = prepared.Select(p => p.Input).Concat(
            prepared.Where(p => p.Plan.Origin == TrackOrigin.DerivedAudio).Select(p => p.Plan.Source))
            .GroupBy(t => t.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var sourceRecords = new Dictionary<(string, int), PacketRecordSet>();
        try
        {
            int fileNumber = 0, referenceNumber = 0;
            var totalReferenceBytes = references.Sum(group => (double)new FileInfo(group.Key).Length);
            double previousReferenceBytes = 0;
            foreach (var group in references)
            {
                referenceNumber++;
                var records = new Dictionary<int, PacketRecordSet>();
                foreach (var track in group)
                {
                    if (track.StreamIndex is not int index) throw new InvalidDataException("Unverified FFprobe stream identity.");
                    if (records.ContainsKey(index)) continue;
                    var record = new PacketRecordSet(Path.Combine(workDirectory, $"packets-{fileNumber++}.bin"), track.Kind == TrackKind.Audio);
                    sourceRecords.Add((group.Key, index), record);
                    records.Add(index, record);
                }
                long groupBytes = new FileInfo(group.Key).Length;
                await ScanPacketsAsync(group.Key, packet =>
                {
                    if (records.TryGetValue(packet.Index, out var item)) item.Append(packet);
                }, fraction => progress?.Report(new(ProcessingStage.Validating,
                    100 * (previousReferenceBytes + fraction * groupBytes) / Math.Max(1, totalReferenceBytes),
                    $"File {referenceNumber} of {references.Length}") { Step = ProcessingStep.ReadReferencePackets }), token);
                previousReferenceBytes += groupBytes;
                foreach (var item in records.Values) item.FinishWriting();
            }

            var outputRecords = new Dictionary<int, PacketComparison>();
            for (int i = 0; i < prepared.Count; i++)
            {
                var track = prepared[i];
                var source = sourceRecords[(track.Input.Path, track.Input.StreamIndex!.Value)];
                if (source.Count == 0)
                    Fail($"Could not read reference packets for track {i + 1}.");
                var sourceTick = TimeBaseMicros(track.Input);
                var outputTick = TimeBaseMicros(result.Tracks[i]);
                // Both muxers can independently round timestamps to their container
                // time bases; permit one tick from each side for all streams.
                var tolerance = sourceTick + outputTick + 1;
                outputRecords.Add(result.Tracks[i].StreamIndex!.Value, new(source, track.AppliedDelayMs * 1000L, tolerance, i));
            }
            try
            {
                progress?.Report(new(ProcessingStage.Validating, 0, "") { Step = ProcessingStep.CompareOutputPackets });
                await ScanPacketsAsync(result.Path, packet =>
                {
                    if (outputRecords.TryGetValue(packet.Index, out var comparison))
                        comparison.Compare(packet);
                }, fraction => progress?.Report(new(ProcessingStage.Validating, 100 * fraction, "")
                { Step = ProcessingStep.CompareOutputPackets }), token);
                foreach (var comparison in outputRecords.Values) comparison.Finish();
                long inferredDurations = outputRecords.Values.Sum(comparison => comparison.InferredDurations);
                if (inferredDurations > 0)
                    log.Add($"{inferredDurations} output packet durations were inferred by the muxer because the source exposed none. Their payloads and presentation timestamps still matched.");
            }
            finally
            {
                foreach (var comparison in outputRecords.Values) comparison.Dispose();
            }

            foreach (var track in prepared.Where(t => t.Plan.Origin == TrackOrigin.DerivedAudio))
            {
                var original = sourceRecords[(track.Plan.Source.Path, track.Plan.Source.StreamIndex!.Value)];
                var audio = sourceRecords[(track.Input.Path, track.Input.StreamIndex!.Value)];
                CheckDerivedAudio(track, original, audio);
            }
            log.Add($"Verified compressed packet SHA-256, count, order, flags, duration and timestamps for {prepared.Count} tracks.");
            log.Add("Compared available codec private data and track metadata. Checked chapters, attachments and tags against the plan.");
            progress?.Report(new(ProcessingStage.Validating, 100, "Full integrity check passed") { Step = ProcessingStep.CompareOutputPackets });
        }
        finally
        {
            foreach (var item in sourceRecords.Values) item.Dispose();
        }
    }

    private static void VerifyUnchangedLanguage(PlannedTrack expected, TrackInfo actual, int index)
    {
        if (expected.Origin is not (TrackOrigin.Original or TrackOrigin.ImportedTrack) ||
            !string.Equals(expected.Language, expected.Source.Language, StringComparison.OrdinalIgnoreCase)) return;

        var original = expected.Source.MkvProperties;
        if (original.TryGetValue("language_ietf", out var ietf) && ietf.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(ietf.GetString()) &&
            (!actual.MkvProperties.TryGetValue("language_ietf", out var actualIetf) ||
             actualIetf.ValueKind != JsonValueKind.String ||
             !string.Equals(ietf.GetString(), actualIetf.GetString(), StringComparison.OrdinalIgnoreCase)))
            Fail($"Track {index + 1} did not retain its language region, script or variant tag.");

        if (original.TryGetValue("language", out var legacy) && legacy.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(legacy.GetString()) &&
            (!actual.MkvProperties.TryGetValue("language", out var actualLegacy) || actualLegacy.ValueKind != JsonValueKind.String ||
             Languages.Normalize(legacy.GetString()) != Languages.Normalize(actualLegacy.GetString())))
            Fail($"Track {index + 1} did not retain its ISO 639 language.");
    }

    private async Task VerifyContainerAsync(OutputPlan plan, MediaInfo output, IReadOnlyList<PreparedTrack> tracks,
        string workDirectory, CancellationToken token)
    {
        if ((plan.KeepChapters ? plan.Source.ChapterCount : 0) != output.ChapterCount)
            Fail("Chapter count differs from the plan.");
        if ((plan.KeepAttachments ? plan.Source.Attachments.Count : 0) != output.Attachments.Count)
            Fail("Attachment count differs from the plan.");
        var chapterUidMap = new Dictionary<string, string>();
        var editionUidMap = new Dictionary<string, string>();
        if (plan.KeepChapters && plan.Source.ChapterCount != 0)
        {
            var left = await ExtractXmlAsync(plan.Source.Path, "chapters", Path.Combine(workDirectory, "source-chapters.xml"), token);
            var right = await ExtractXmlAsync(output.Path, "chapters", Path.Combine(workDirectory, "output-chapters.xml"), token);
            // mkvmerge can assign fresh chapter UIDs when the source was authored by other
            // muxers. Validate chapter order and all content, and follow the ID mapping in tags.
            MapChapterUids(left, right, "ChapterAtom", "ChapterUID", chapterUidMap);
            MapChapterUids(left, right, "EditionEntry", "EditionUID", editionUidMap);
            if (!IsXmlSubset(left.Root!, right.Root!)) Fail("Original chapter content differs.");
        }
        if (plan.KeepAttachments && plan.Source.Attachments.Count != 0)
        {
            for (int i = 0; i < plan.Source.Attachments.Count; i++)
            {
                var left = plan.Source.Attachments[i];
                var right = output.Attachments[i];
                if (left.Name != right.Name || left.ContentType != right.ContentType || left.SizeBytes != right.SizeBytes ||
                    left.Uid != right.Uid || left.Description != right.Description)
                    Fail("An original attachment's metadata changed.");
                var sourceHash = await AttachmentHashAsync(plan.Source.Path, left.Id, Path.Combine(workDirectory, "attachment-left.bin"), token);
                var outputHash = await AttachmentHashAsync(output.Path, right.Id, Path.Combine(workDirectory, "attachment-right.bin"), token);
                if (!CryptographicOperations.FixedTimeEquals(sourceHash, outputHash)) Fail("An attachment's contents differ.");
            }
        }
        var outputTags = await ExtractXmlAsync(output.Path, "tags", Path.Combine(workDirectory, "output-tags.xml"), token);
        var validOutputUids = output.Tracks.Select(t => t.Uid).ToHashSet();
        foreach (var uidElement in outputTags.Descendants("TrackUID"))
        {
            if (ulong.TryParse(uidElement.Value, out var uid) && uid != 0 && !validOutputUids.Contains(uid))
                Fail("An output tag refers to a track that does not exist.");
        }
        if (plan.KeepTags)
        {
            CompareProperties(plan.Source.MkvProperties, output.MkvProperties, new[] { "title" }, "segmento");
            var left = await ExtractXmlAsync(plan.Source.Path, "tags", Path.Combine(workDirectory, "source-tags.xml"), token);
            var right = outputTags;
            var retainedUids = tracks.Where(t => t.Plan.Origin == TrackOrigin.Original).Select(t => t.Input.Uid).ToHashSet();
            foreach (var tag in left.Root!.Elements("Tag"))
            {
                var target = tag.Element("Targets");
                var trackUids = target?.Elements("TrackUID").Select(e => ulong.Parse(e.Value)).ToArray() ?? Array.Empty<ulong>();
                if (trackUids.Any(uid => uid != 0 && !retainedUids.Contains(uid))) continue;
                if (!plan.KeepAttachments && target?.Element("AttachmentUID") != null) continue;
                if (!plan.KeepChapters && (target?.Element("ChapterUID") != null || target?.Element("EditionUID") != null)) continue;
                if (target != null)
                {
                    foreach (var uid in target.Elements("ChapterUID"))
                        if (chapterUidMap.TryGetValue(uid.Value, out var replacement)) uid.Value = replacement;
                    foreach (var uid in target.Elements("EditionUID"))
                        if (editionUidMap.TryGetValue(uid.Value, out var replacement)) uid.Value = replacement;
                }
                var useful = tag.Elements("Simple").Where(simple => !IsAutoTag(simple.Element("Name")?.Value)).ToArray();
                if (useful.Length == 0) continue;
                var found = right.Root!.Elements("Tag").Any(candidate =>
                    (target == null || candidate.Element("Targets") is XElement candidateTarget && IsXmlSubset(target, candidateTarget)) &&
                    useful.All(simple => candidate.Elements("Simple").Any(other => IsXmlSubset(simple, other))));
                if (!found) Fail("Could not verify an original tag that should have been retained.");
            }
        }
        else if (outputTags.Descendants("Simple").Any(simple => !IsAutoTag(simple.Element("Name")?.Value)))
            Fail("Output contains user tags despite their requested removal.");
    }

    private static void MapChapterUids(XDocument left, XDocument right, string itemName, string uidName, Dictionary<string, string> map)
    {
        var original = left.Descendants(itemName).ToArray();
        var output = right.Descendants(itemName).ToArray();
        if (original.Length != output.Length) Fail("Chapter or edition structure changed.");
        for (int i = 0; i < original.Length; i++)
        {
            var originalUid = original[i].Element(uidName);
            var outputUid = output[i].Element(uidName);
            if (originalUid != null)
            {
                if (outputUid == null) Fail("Could not identify a chapter or edition after remuxing.");
                map.Add(originalUid.Value, outputUid!.Value);
                originalUid.Value = outputUid.Value;
            }
        }
    }

    private static bool IsAutoTag(string? name) => name is "BPS" or "DURATION" or "NUMBER_OF_FRAMES" or "NUMBER_OF_BYTES" ||
        (name?.StartsWith("_STATISTICS_", StringComparison.Ordinal) ?? false);

    private static bool IsXmlSubset(XElement original, XElement output)
    {
        if (original.Name != output.Name) return false;
        if (!original.HasElements)
            return original.Name.LocalName.Contains("Language", StringComparison.OrdinalIgnoreCase)
                ? Languages.Normalize(original.Value) == Languages.Normalize(output.Value)
                : original.Value == output.Value;
        var candidates = output.Elements().ToList();
        foreach (var child in original.Elements())
        {
            var match = candidates.FindIndex(other => IsXmlSubset(child, other));
            if (match < 0) return false;
            candidates.RemoveAt(match);
        }
        return true;
    }

    private async Task<XDocument> ExtractXmlAsync(string path, string mode, string destination, CancellationToken token)
    {
        var result = await ProcessRunner.RunAsync(tools.Mkvextract, new[] { path, mode, destination }, token);
        if (result.ExitCode != 0) Fail($"Could not extract {mode} for verification. {result.StandardError}");
        if (!File.Exists(destination) && mode == "tags") return new XDocument(new XElement("Tags"));
        return XDocument.Load(destination);
    }

    private async Task<byte[]> AttachmentHashAsync(string path, int id, string temporary, CancellationToken token)
    {
        var result = await ProcessRunner.RunAsync(tools.Mkvextract, new[] { path, "attachments", $"{id}:{temporary}" }, token);
        if (result.ExitCode != 0 || !File.Exists(temporary)) Fail("Could not extract an attachment for verification.");
        try
        {
            await using var data = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            return await SHA256.HashDataAsync(data, token);
        }
        finally { File.Delete(temporary); }
    }

    private static void CompareProperties(IReadOnlyDictionary<string, JsonElement> expected,
        IReadOnlyDictionary<string, JsonElement> actual, IEnumerable<string> keys, string context)
    {
        foreach (var key in keys.Distinct())
        {
            if (!expected.TryGetValue(key, out var before)) continue;
            if (!actual.TryGetValue(key, out var after) || !JsonElement.DeepEquals(before, after))
                Fail($"Could not verify metadata {key} ({context}).");
        }
    }

    private async Task ScanPacketsAsync(string path, Action<Packet> usePacket, Action<double> report, CancellationToken token)
    {
        var length = new FileInfo(path).Length;
        long previousProgress = 0;
        var result = await ProcessRunner.RunAsync(tools.Ffprobe,
            new[] { "-v", "error", "-show_packets", "-show_data_hash", "sha256",
                "-show_entries", "packet=stream_index,pts_time,dts_time,duration_time,size,pos,data_hash,flags:packet_side_data",
                "-of", "compact=p=1:nk=0", path }, token, line =>
            {
                token.ThrowIfCancellationRequested();
                if (!line.StartsWith("packet|", StringComparison.Ordinal))
                    Fail("FFprobe produced a packet line in an unrecognized format.");
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var field in line.Split('|').Skip(1))
                {
                    int equal = field.IndexOf('=');
                    if (equal > 0) fields.Add(field[..equal], field[(equal + 1)..]);
                }
                if (!fields.TryGetValue("data_hash", out var hash) || !hash.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
                    Fail("No packet hash is available.");
                var side = string.Join('|', fields.Where(f => f.Key.Contains("side_dat", StringComparison.Ordinal)).Select(f => f.Key + "=" + f.Value));
                var packet = new Packet(int.Parse(fields["stream_index"]), Timestamp(fields, "pts_time"),
                    Timestamp(fields, "dts_time"), Timestamp(fields, "duration_time"), int.Parse(fields["size"]),
                    Convert.FromHexString(hash![7..]), fields.GetValueOrDefault("flags", ""), side);
                usePacket(packet);
                if (long.TryParse(fields.GetValueOrDefault("pos"), out var pos) && pos - previousProgress > Math.Max(length / 100, 1024))
                {
                    previousProgress = pos;
                    report(Math.Clamp((double)pos / length, 0, 1));
                }
            }, captureOutput: false);
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
            Fail($"FFprobe could not read all packets of {Path.GetFileName(path)}. {result.StandardError}");
        report(1);
    }

    private static long Timestamp(IReadOnlyDictionary<string, string> data, string key) =>
        decimal.TryParse(data.GetValueOrDefault(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? checked((long)Math.Round(value * 1_000_000)) : Missing;

    private static long TimeBaseMicros(TrackInfo track)
    {
        if (!track.ProbeProperties.TryGetValue("time_base", out var element)) return 1000;
        var fields = element.GetString()!.Split('/');
        if (fields.Length != 2 || !double.TryParse(fields[0], out var numerator) ||
            !double.TryParse(fields[1], out var denominator) || denominator <= 0) return 1000;
        return Math.Max(1, (long)Math.Ceiling(numerator / denominator * 1_000_000));
    }

    private static void CheckDerivedAudio(PreparedTrack track, PacketRecordSet original, PacketRecordSet derived)
    {
        var rateElement = track.Input.ProbeProperties.GetValueOrDefault("sample_rate");
        if (!int.TryParse(rateElement.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sampleRate) || sampleRate <= 0)
            Fail("Could not verify the generated audio sample rate.");
        string codec = track.Plan.AudioCodec;
        // Native AC3/E-AC3 use fixed sizes for each encoder configuration. Other
        // codecs can use varying frame sizes or VBR; use measured packet duration.
        var frameDuration = track.Plan.UsesExperimentalAudioEncoder
            ? ExperimentalEac3Encoder.FrameSamples / (double)sampleRate * 1_000_000
            : codec is "ac3" or "eac3"
            ? AudioEncodingOptions.SamplesPerFrame(codec, sampleRate, track.Plan.AudioBitrateKbps) / (double)sampleRate * 1_000_000
            : derived.TotalDuration / (double)Math.Max(derived.Count, 1);
        if (frameDuration <= 0) frameDuration = 20_000;
        var tolerance = (long)Math.Ceiling(frameDuration * 2 + 1000);
        var correction = (track.AppliedDelayMs - (long)track.Plan.DelayMs) * 1000;
        if (original.Count == 0 || derived.Count == 0 || original.First == Missing || derived.First == Missing ||
            Math.Abs(original.First - (derived.First + correction)) > tolerance ||
            Math.Abs(original.Last - (derived.Last + correction)) > tolerance)
            Fail("The start or end of the generated audio does not preserve source synchronization.");
        if (original.Gaps.Count != derived.Gaps.Count ||
            original.Gaps.Zip(derived.Gaps).Any(pair => Math.Abs(pair.First.Start - pair.Second.Start - correction) > tolerance ||
                Math.Abs(pair.First.End - pair.Second.End - correction) > tolerance))
            Fail("Generated audio timestamp gaps differ from the source.");
        if (codec is "ac3" or "eac3")
        {
            var kbps = derived.TotalBytes * 8000d / (derived.Count * frameDuration);
            if (Math.Abs(kbps - track.Plan.AudioBitrateKbps) > Math.Max(2, track.Plan.AudioBitrateKbps * .025))
                Fail($"Generated bitrate ({kbps:F0} kbps) differs from the requested bitrate ({track.Plan.AudioBitrateKbps} kbps).");
        }
    }

    private static void Fail(string message) => throw new InvalidDataException(message);

    private sealed record Packet(int Index, long Pts, long Dts, long Duration, int Size, byte[] Hash, string Flags, string SideData);

    private sealed class PacketRecordSet : IDisposable
    {
        private readonly BinaryWriter writer;
        private bool closed;
        private readonly bool trackGaps;
        public string Path { get; }
        public long Count { get; private set; }
        public long First { get; private set; } = Missing;
        public long Last { get; private set; } = Missing;
        public long TotalDuration { get; private set; }
        public long TotalBytes { get; private set; }
        public List<(long Start, long End)> Gaps { get; } = new();

        public PacketRecordSet(string path, bool trackGaps)
        {
            Path = path;
            this.trackGaps = trackGaps;
            writer = new BinaryWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536));
        }

        public void Append(Packet packet)
        {
            if (packet.Pts == Missing) Fail("A retained packet lacks a verifiable presentation timestamp.");
            if (packet.SideData.Contains("Matroska BlockAdditional", StringComparison.OrdinalIgnoreCase) ||
                packet.SideData.Contains("New Extradata", StringComparison.OrdinalIgnoreCase) ||
                packet.SideData.Contains("Encryption info", StringComparison.OrdinalIgnoreCase))
                Fail("FFprobe cannot hash the binary side data in retained packets.");
            writer.Write(packet.Pts);
            writer.Write(packet.Dts);
            writer.Write(packet.Duration);
            writer.Write(packet.Size);
            writer.Write(packet.Hash);
            writer.Write(packet.Flags);
            writer.Write(packet.SideData);
            Count++;
            TotalBytes += packet.Size;
            if (packet.Duration != Missing) TotalDuration += packet.Duration;
            if (packet.Pts == Missing) return;
            if (First == Missing || packet.Pts < First) First = packet.Pts;
            long end = packet.Pts + (packet.Duration == Missing ? 0 : packet.Duration);
            if (trackGaps && Last != Missing && packet.Pts - Last > 80_000)
                Gaps.Add((Last, packet.Pts));
            if (Last == Missing || end > Last) Last = end;
        }

        public void FinishWriting()
        {
            writer.Dispose();
            closed = true;
        }

        public void Dispose()
        {
            if (!closed) writer.Dispose();
        }
    }

    private sealed class PacketComparison : IDisposable
    {
        private readonly BinaryReader reader;
        private readonly PacketRecordSet source;
        private readonly long delay, tolerance;
        private readonly int index;
        private long count;
        public long InferredDurations { get; private set; }

        public PacketComparison(PacketRecordSet source, long delay, long tolerance, int index)
        {
            this.source = source;
            this.delay = delay;
            this.tolerance = tolerance;
            this.index = index;
            reader = new BinaryReader(new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536));
        }

        public void Compare(Packet packet)
        {
            if (count >= source.Count) Fail($"Track {index + 1} contains unexpected packets.");
            count++;
            var pts = reader.ReadInt64();
            var dts = reader.ReadInt64();
            var duration = reader.ReadInt64();
            var size = reader.ReadInt32();
            var hash = reader.ReadBytes(32);
            var flags = reader.ReadString();
            var side = reader.ReadString();
            if (packet.Size != size || !CryptographicOperations.FixedTimeEquals(hash, packet.Hash) ||
                packet.Flags != flags || packet.SideData != side)
                Fail($"Track {index + 1}, packet {count}: payload or flags differ.");
            CheckTimestamp("PTS", pts, packet.Pts, delay);
            CheckTimestamp("DTS", dts, packet.Dts, delay);
            if (duration == Missing && packet.Duration != Missing)
                InferredDurations++;
            else
                CheckTimestamp("duration", duration, packet.Duration, 0);
        }

        private void CheckTimestamp(string field, long original, long actual, long offset)
        {
            if (original == Missing && actual == Missing) return;
            if (original != Missing && actual != Missing && Math.Abs(original + offset - actual) <= tolerance) return;
            string expected = original == Missing ? "unavailable" : $"{(original + offset) / 1000d:F3} ms";
            string observed = actual == Missing ? "unavailable" : $"{actual / 1000d:F3} ms";
            string difference = original == Missing || actual == Missing ? "unknown" : $"{Math.Abs(original + offset - actual) / 1000d:F3} ms";
            Fail($"Track {index + 1}, compressed packet {count}: {field} expected {expected}, output {observed} (difference {difference}; rounding tolerance {tolerance / 1000d:F3} ms).");
        }

        public void Finish()
        {
            if (count != source.Count)
                Fail($"Track {index + 1} contains {count} packets of the {source.Count} expected.");
        }

        public void Dispose() => reader.Dispose();
    }
}
