using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MkvPrep.Core;

var tools = Toolchain.Detect();
if (tools.Missing.Count > 0) throw new InvalidOperationException("Faltan herramientas: " + string.Join(", ", tools.Missing));
var directory = Path.Combine(Path.GetTempPath(), "MKV Prep pruebas " + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
Console.OutputEncoding = Encoding.UTF8;
try
{
    await InspectionTests.RunAsync(tools, directory);
    var srt = Path.Combine(directory, "Español canción.srt");
    var english = Path.Combine(directory, "English.srt");
    var sdh = Path.Combine(directory, "English SDH.srt");
    var attachment = Path.Combine(directory, "adjunto.txt");
    var metadata = Path.Combine(directory, "capitulos.txt");
    await File.WriteAllTextAsync(srt, "1\n00:00:01,000 --> 00:00:02,000\n¡Hola, canción!\n");
    await File.WriteAllTextAsync(english, "1\n00:00:01,100 --> 00:00:02,000\nHello!\n");
    await File.WriteAllTextAsync(sdh, "1\n00:00:00,800 --> 00:00:01,800\n[Music]\n");
    await File.WriteAllTextAsync(attachment, "Fixture attachment content");
    await File.WriteAllTextAsync(metadata, ";FFMETADATA1\ntitle=Demo\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=3000\ntitle=Chapter one\n");
    var sourcePath = Path.Combine(directory, "Película origen.mkv");

    await Run(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=24:duration=3",
        "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=5.1:d=3",
        "-i", english, "-i", sdh, "-f", "ffmetadata", "-i", metadata,
        "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:s", "-map_chapters", "5", "-map_metadata", "5",
        "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a:0", "flac", "-c:a:1", "flac", "-ac:a:0", "2", "-c:s", "srt",
        "-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=Original stereo", "-metadata:s:a:1", "language=fra", "-metadata:s:a:1", "title=Original 5.1",
        "-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=English", "-metadata:s:s:1", "language=eng", "-metadata:s:s:1", "title=English SDH",
        "-disposition:v:0", "default", "-disposition:a:0", "default", "-disposition:a:1", "0", "-disposition:s:0", "0", "-disposition:s:1", "0",
        "-attach", attachment, "-metadata:s:t:0", "mimetype=text/plain", sourcePath]);

    var inspector = new InspectionService(tools);
    var staleStatsPath = Path.Combine(directory, "Copied audio statistics.mkv");
    await Run(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-f", "lavfi",
        "-i", "anullsrc=r=48000:cl=5.1:d=2.016", "-map", "0:a", "-map", "0:a", "-c:a", "eac3",
        "-b:a:0", "640k", "-b:a:1", "192k",
        "-metadata:s:a", "BPS=640000", "-metadata:s:a", "NUMBER_OF_BYTES=161280",
        "-metadata:s:a:0", "title=Main", "-metadata:s:a:1", "title=Compatibility", staleStatsPath]);
    var taggedAudio = (await inspector.InspectAsync(staleStatsPath)).Tracks.Select(PlannedTrack.Original).ToArray();
    Assert(taggedAudio[0].SizeBytes == 161280 && !taggedAudio[0].IsSizeEstimated,
        "conserva un tamaño de audio respaldado por el stream");
    Assert(taggedAudio[1].AverageBitrate == 192000 && taggedAudio[1].SizeBytes is > 47000 and < 50000 && taggedAudio[1].IsSizeEstimated,
        "descarta un tamaño copiado de otra pista E-AC-3");

    var source = await inspector.InspectAsync(sourcePath);
    var sourceHash = Hash(sourcePath);
    Assert(source.Tracks.Count == 5, "cinco pistas originales");
    Assert(source.ChapterCount == 1 && source.Attachments.Count == 1, "capítulos y adjunto inspeccionados");
    Assert(source.Tracks.All(t => t.StreamIndex.HasValue), "correlación de IDs");
    var originals = source.Tracks.Select(PlannedTrack.Original).ToList();
    var audio = originals.Where(t => t.Kind == TrackKind.Audio).ToArray();
    Assert(audio[0].Channels == 2 && audio[1].Channels == 6, "estéreo y 5.1 detectados");
    var subtitle = PlannedTrack.Imported(await inspector.ImportSubtitleAsync(srt));
    subtitle.Language = "es"; subtitle.Name = "Spanish"; subtitle.Default = true; subtitle.DelayMs = 200;
    var profile = new DeviceProfile { Name = "Prueba", AudioCodecs = ["eac3", "ac3"], SubtitleFormats = ["srt"], SubtitleLanguages = ["es"], VideoCodecs = ["h264"] };
    var derived = PlannedTrack.Derived(audio[1].Source);
    Assert(derived.Name == "Compatibility track" && derived.AudioBitrateKbps == 640 && !derived.Default && !derived.Forced, "valores de audio derivados");
    var recommendationSource = audio[1].Source with { Bitrate = 64000 };
    var surroundConfiguration = AudioEncodingOptions.Resolve(recommendationSource, "eac3", null);
    var stereoConfiguration = AudioEncodingOptions.Resolve(recommendationSource, "eac3", 2);
    Assert(AudioEncodingOptions.RecommendedBitrate(recommendationSource, surroundConfiguration, [192, 384, 640]) == 640,
        "recomendación de fuente sin pérdida mantiene una referencia 5.1 de alta calidad");
    Assert(AudioEncodingOptions.RecommendedBitrate(recommendationSource with { Codec = "ac3", Bitrate = 192000 }, surroundConfiguration, [192, 256, 384, 640]) == 256,
        "recomendación usa tasa comprimida y eficiencia de la fuente con pérdida");
    Assert(AudioEncodingOptions.RecommendedBitrate(recommendationSource, stereoConfiguration, [192, 224, 384, 640]) == 224,
        "recomendación ajustada a los canales de salida");
    Assert(AudioEncodingOptions.RecommendedBitrate(recommendationSource, surroundConfiguration, [192, 384]) == 384 &&
        AudioEncodingOptions.RecommendedBitrate(recommendationSource, surroundConfiguration, []) is null,
        "recomendación solo utiliza bitrates disponibles");
    Assert(AudioEncodingOptions.RecommendedBitrate(recommendationSource, AudioEncodingOptions.Resolve(recommendationSource, "flac", null), [0]) == 0,
        "recomendación FLAC automática");
    Assert(CompatibilityEvaluator.Evaluate(profile, originals).Scenario == "D", "perfil caso D");
    Assert(CompatibilityEvaluator.Evaluate(profile, originals.Append(subtitle)).Scenario == "C", "perfil caso C");
    Assert(CompatibilityEvaluator.Evaluate(profile, originals.Append(derived)).Scenario == "B", "perfil caso B");
    Assert(CompatibilityEvaluator.Evaluate(profile, originals.Append(subtitle).Append(derived)).Scenario == "A", "perfil caso A");
    var store = new ProfileStore(Path.Combine(directory, "perfiles.json"));
    store.Save([profile]); Assert(store.Load().Single().SubtitleLanguages.Single() == "es", "persistencia de perfil");
    Assert(Languages.Normalize("spa") == "es" && Languages.Normalize("es-419") == "es-419", "idiomas normalizados");
    Assert(Languages.IsWellFormedTag("es-AR") && Languages.IsWellFormedTag("zh-Hant-TW") &&
        Languages.IsWellFormedTag("es-419") && Languages.IsWellFormedTag("x-private") &&
        !Languages.IsWellFormedTag("a") && !Languages.IsWellFormedTag("es-AR-AR"), "estructura BCP 47 válida y rechaza etiquetas mal formadas");

    // First exercise the full hybrid path, selecting the second audio stream explicitly.
    originals.First(t => t.Name == "English SDH").Include = false;
    originals.First(t => t.Name == "English").Name = "English original";
    originals.Insert(originals.IndexOf(audio[1]) + 1, derived);
    originals.Add(subtitle);
    var destination = Path.Combine(directory, "Película preparada.mkv");
    var plan = new OutputPlan(source, originals, destination);
    var snapshot = plan.Snapshot(); subtitle.DelayMs = 500; Assert(snapshot.Tracks.Last().DelayMs == 200, "snapshot independiente"); subtitle.DelayMs = 200;
    var validation = PlanValidator.Validate(plan);
    Assert(validation.IsValid, string.Join(" | ", validation.Errors));
    var processor = new ProcessingService(tools);
    var progress = new ConsoleProgress();
    var stagesWithProgress = new HashSet<(ProcessingStage Stage, ProcessingStep? Step)>();
    var audioSteps = new List<ProcessingStep>();
    var result = await processor.RunAsync(plan, new ActionProgress(value =>
    {
        progress.Report(value);
        if (value.Percent is >= 0 and <= 100) stagesWithProgress.Add((value.Stage, value.Step));
        if (value.AudioTrackNumber == 1 && value.Step is { } step && (audioSteps.Count == 0 || audioSteps[^1] != step))
            audioSteps.Add(step);
    }));
    Assert(audioSteps.SequenceEqual(ProcessingSteps.ForAudio(derived)) &&
        stagesWithProgress.Contains((ProcessingStage.PreparingAudio, ProcessingStep.EncodeAudio)) &&
        stagesWithProgress.Contains((ProcessingStage.Multiplexing, null)) &&
        stagesWithProgress.Contains((ProcessingStage.Validating, ProcessingStep.ReadReferencePackets)) &&
        stagesWithProgress.Contains((ProcessingStage.Validating, ProcessingStep.CompareOutputPackets)),
        "la codificación, el mux y la verificación muestran avance medido por separado");
    var output = await inspector.InspectAsync(result.OutputPath);
    Assert(output.Tracks.Count == originals.Count(t => t.Include), "selección y cantidad de pistas");
    Assert(output.Tracks[3].Codec == "eac3" && output.Tracks[3].Channels == 6 && Languages.Base(output.Tracks[3].Language) == "fr", "derivada desde segunda fuente, 5.1 e idioma");
    Assert(!result.Log.Any(line => line.Contains("ffmpeg_eac371", StringComparison.OrdinalIgnoreCase)), "E-AC3 5.1 usa el codificador habitual");
    Assert(output.Tracks.Last().Name == "Spanish" && output.Tracks.Last().Default, "subtítulo importado y flags");
    Assert(output.ChapterCount == 1 && output.Attachments.Count == 1, "capítulo y adjunto conservados");
    Assert(Hash(sourcePath) == sourceHash, "archivo de origen intacto");
    Console.WriteLine("Registro de validación:\n" + string.Join("\n", result.Log));

    var exportSubtitle = PlannedTrack.Original(source.Tracks.Single(track => track.Name == "English"));
    var nativeExport = new OutputPlan(source, [exportSubtitle], Path.Combine(directory, "Exported subtitle.srt"),
        KeepChapters: false, KeepAttachments: false, KeepTags: false, Verification: VerificationMode.None)
    { ExportTrack = true };
    var extraction = await processor.RunAsync(nativeExport, progress);
    Assert((await File.ReadAllTextAsync(extraction.OutputPath)).Contains("Hello!") &&
        ProcessingService.GetStages(nativeExport).SequenceEqual([ProcessingStage.Exporting]),
        "la exportación nativa extrae solo la pista pedida y usa su propia etapa");
    Assert(!PlanValidator.Validate(nativeExport with { DestinationPath = destination }).IsValid,
        "una exportación no puede sobrescribir un destino existente");

    exportSubtitle.Name = "Retimed subtitle";
    exportSubtitle.DelayMs = 200;
    var subtitleExport = nativeExport with { DestinationPath = Path.Combine(directory, "Retimed subtitle.srt") };
    var exportedSubtitle = await processor.RunAsync(subtitleExport, progress);
    static TimeSpan[] CueTimes(string path) => File.ReadLines(path).Single(line => line.Contains(" --> "))
        .Split(" --> ").Select(time => TimeSpan.Parse(time.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    Assert(CueTimes(exportedSubtitle.OutputPath).Zip(CueTimes(extraction.OutputPath))
        .All(pair => pair.First - pair.Second == TimeSpan.FromMilliseconds(200)),
        "la exportación SRT aplica el desfase de subtítulos del proyecto");

    var audioExport = nativeExport with { Tracks = [derived], DestinationPath = Path.Combine(directory, "Generated audio.eac3") };
    var exportedAudio = await processor.RunAsync(audioExport, progress);
    Assert((await inspector.InspectExternalAsync(exportedAudio.OutputPath)).Single().Codec == "eac3" &&
        ProcessingService.GetStages(audioExport).SequenceEqual([ProcessingStage.PreparingAudio, ProcessingStage.Exporting]),
        "las pistas generadas se codifican y se exportan en su formato de audio");
    Assert(!PlanValidator.Validate(audioExport with { DestinationPath = Path.Combine(directory, "Generated audio.mka") }).IsValid,
        "la exportación de pista exige su extensión nativa");

    // A second hybrid path exercises stereo output, a negative subtitle offset and omission of the attachment.
    var stereo = PlannedTrack.Derived(audio[0].Source); stereo.AudioCodec = "ac3"; stereo.AudioBitrateKbps = 192;
    var negative = subtitle.Snapshot(); negative.DelayMs = -200;
    var stereoPlan = new OutputPlan(source, source.Tracks.Select(PlannedTrack.Original).Concat([stereo, negative]).ToArray(), Path.Combine(directory, "Estéreo.mkv"), KeepAttachments: false);
    var stereoResult = await processor.RunAsync(stereoPlan, progress);
    var stereoOutput = await inspector.InspectAsync(stereoResult.OutputPath);
    Assert(stereoOutput.Tracks.Any(t => t.Codec == "ac3" && t.Channels == 2), "AC3 estéreo sin upmix");
    Assert(stereoOutput.Attachments.Count == 0, "adjunto omitido explícitamente");

    var unsupportedTrack = PlannedTrack.Derived(audio[1].Source with { Channels = 8, ChannelLayout = "7.1" });
    unsupportedTrack.AudioCodec = "ac3";
    var unsupportedPlan = new OutputPlan(source, source.Tracks.Select(PlannedTrack.Original).Append(unsupportedTrack).ToArray(), Path.Combine(directory, "7.1.mkv"));
    Assert(!PlanValidator.Validate(unsupportedPlan).IsValid, "AC3 7.1 requiere downmix explícito");
    unsupportedTrack.AudioChannels = 6;
    Assert(PlanValidator.Validate(unsupportedPlan).Warnings.Any(w => w.Contains("downmix", StringComparison.OrdinalIgnoreCase) || w.Contains("reduction", StringComparison.OrdinalIgnoreCase) || w.Contains("reducción", StringComparison.OrdinalIgnoreCase)), "advierte downmix explícito");

    // Distinct tones in all eight channels, including LFE, detect swaps, missing channels and unintended mixing.
    int[] frequencies = [220, 330, 440, 60, 550, 660, 770, 880];
    string surroundPath = Path.Combine(directory, "Origen 7.1 ñ.mka");
    string signal = string.Join('|', frequencies.Select(frequency => $"0.09*sin(2*PI*{frequency}*t)"));
    await Run(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-f", "lavfi", "-i", $"aevalsrc={signal}:s=48000:c=7.1:d=3.137",
        "-output_ts_offset", "1.234", "-c:a", "flac", "-f", "matroska", surroundPath]);
    var surroundSource = await inspector.InspectAsync(surroundPath);
    string surroundHash = Hash(surroundPath);
    var sourceAudio = surroundSource.Tracks.Single();
    var atmosSource = sourceAudio with { Codec = "truehd", Atmos = true };
    var dolbyTrack = PlannedTrack.Derived(atmosSource);
    dolbyTrack.AudioCodec = DolbyEncodingEngine.Codec;
    dolbyTrack.AudioBitrateKbps = DolbyEncodingEngine.RecommendedBitrate;
    var dolbyConfig = AudioEncodingOptions.Resolve(atmosSource, dolbyTrack.AudioCodec, dolbyTrack.AudioChannels);
    Assert(dolbyTrack is { Codec: "eac3", Channels: 6, UsesJocEncoder: true, UsesExperimentalEncoding: false } &&
        dolbyTrack.Snapshot().AudioCodec == DolbyEncodingEngine.Codec &&
        AudioEncodingOptions.CandidateBitrates(dolbyConfig).SequenceEqual(new[] { 384, 448, 576, 640, 768, 1024 }),
        "DEE conserva el motor elegido y distingue Atmos del codificador experimental");
    var dolbyPlan = new OutputPlan(surroundSource with { Tracks = [atmosSource] }, [dolbyTrack], Path.Combine(directory, "Dolby Atmos.mkv"));
    var dolbyValidation = PlanValidator.Validate(dolbyPlan, tools with { DolbyEncodingEnginePath = null });
    Assert(dolbyValidation.Errors.Any(error => error.Contains("dee.exe")) && !dolbyValidation.Warnings.Any(warning => warning.Contains("experimental", StringComparison.OrdinalIgnoreCase)),
        "la falta de DEE bloquea ese plan sin marcarlo experimental");
    var experimentalTrack = PlannedTrack.Derived(sourceAudio);
    experimentalTrack.AudioCodec = "eac3";
    experimentalTrack.AudioBitrateKbps = 1536;
    var experimentalPlan = new OutputPlan(surroundSource, [PlannedTrack.Original(sourceAudio), experimentalTrack], Path.Combine(directory, "E-AC3 7.1.mkv"));
    var experimentalValidation = PlanValidator.Validate(experimentalPlan);
    Assert(experimentalValidation.IsValid && experimentalValidation.Warnings.Any(w => w.Contains("experimental", StringComparison.OrdinalIgnoreCase)), "E-AC3 7.1 exige advertencia experimental");
    Assert(experimentalTrack.UsesExperimentalAudioEncoder && !PlannedTrack.Original(sourceAudio).UsesExperimentalAudioEncoder, "solo la generación de E-AC3 7.1 es experimental");
    var missingCapability = new AudioEncoderCapabilities("eac3", [48000], "mono stereo 5.1(side)");
    bool missingRejected = false;
    try { AudioEncodingOptions.Resolve(sourceAudio, "eac3", null, missingCapability); }
    catch (InvalidOperationException) { missingRejected = true; }
    Assert(missingRejected, "no permite 7.1 cuando falta el codificador experimental");
    if (ExperimentalEac3Encoder.IsAvailable(tools))
    {
        var experimentalResult = await processor.RunAsync(experimentalPlan, progress);
        Assert(experimentalResult.Verified, "verificación completa E-AC3 7.1: " + experimentalResult.Warning);
        var experimentalOutput = await inspector.InspectAsync(experimentalResult.OutputPath);
        var encoded = experimentalOutput.Tracks.Single(t => t.Codec == "eac3");
        Assert(encoded is { Channels: 8, ChannelLayout: "7.1", StreamIndex: not null }, "conserva ocho canales y layout 7.1");
        Assert(experimentalResult.Log.Any(line => line.StartsWith("ffmpeg_eac371.exe", StringComparison.OrdinalIgnoreCase)) &&
            Hash(surroundPath) == surroundHash, "utiliza el codificador experimental y conserva el origen");
        var decodedPath = Path.Combine(directory, "7.1-decoded.f32");
        await Run(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-xerror", "-n", "-i", experimentalResult.OutputPath,
            "-map", $"0:{encoded.StreamIndex}", "-c:a", "pcm_f32le", "-f", "f32le", decodedPath]);
        Assert(ChannelsMatch(decodedPath, frequencies), "los ocho tonos conservan sus canales originales");
    }
    else Console.WriteLine("Experimental E-AC3 7.1 tool not installed; native regression and unavailable-tool validation exercised.");

    var videoOnlyPath = Path.Combine(directory, "Solo video.mkv");
    await Run(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-i", sourcePath, "-map", "0:v:0", "-c", "copy", "-map_chapters", "-1", "-map_metadata", "-1", videoOnlyPath]);
    var videoOnly = await inspector.InspectAsync(videoOnlyPath);
    Assert(videoOnly.Tracks.Count == 1 && videoOnly.Tracks[0].Kind == TrackKind.Video, "entrada sin audio ni subtítulos");
    var srtOnlyPlan = new OutputPlan(videoOnly, [PlannedTrack.Original(videoOnly.Tracks[0]), subtitle.Snapshot()], Path.Combine(directory, "Solo SRT.mkv"));
    var srtOnly = await processor.RunAsync(srtOnlyPlan, progress);
    Assert((await inspector.InspectAsync(srtOnly.OutputPath)).Tracks.Count == 2, "remux SRT sin audio");
    Assert(!srtOnly.Log.Any(l => l.StartsWith("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)), "remux SRT no codifica audio");

    var copyPlan = new OutputPlan(source, source.Tracks.Select(PlannedTrack.Original).ToArray(), Path.Combine(directory, "Copia.mkv"));
    var copy = await processor.RunAsync(copyPlan, progress);
    Assert(Hash(copy.OutputPath) == sourceHash, "copia directa idéntica verificada");

    // Starting in Quick mode still makes Full verification available during the
    // copy. The choice must become immutable before the first verification event.
    var liveCopyPlan = copyPlan with { DestinationPath = Path.Combine(directory, "Copia con modo dinámico.mkv"), Verification = VerificationMode.Quick };
    var liveCopyControl = new ProcessingExecutionControl(liveCopyPlan.Verification);
    bool changedToFull = false, lockedDuringCopyVerification = false;
    var liveCopy = await processor.RunAsync(liveCopyPlan, new ActionProgress(p =>
    {
        if (p.Stage == ProcessingStage.Copying && !changedToFull)
            changedToFull = liveCopyControl.TrySetVerificationMode(VerificationMode.Full);
        if (p.Stage == ProcessingStage.Validating)
            lockedDuringCopyVerification = !liveCopyControl.CanChangeVerification && !liveCopyControl.TrySetVerificationMode(VerificationMode.Quick);
    }), control: liveCopyControl);
    Assert(changedToFull && lockedDuringCopyVerification && liveCopy.Verified && !liveCopyControl.CanChangeVerification && Hash(liveCopy.OutputPath) == sourceHash,
        "cambia Quick a Full durante la copia y bloquea cambios al entrar en comprobación");

    var liveMuxPlan = srtOnlyPlan with { DestinationPath = Path.Combine(directory, "Mux con modo dinámico.mkv") };
    var liveMuxControl = new ProcessingExecutionControl(liveMuxPlan.Verification);
    bool changedToQuick = false, lockedDuringMuxVerification = false;
    var liveMux = await processor.RunAsync(liveMuxPlan, new ActionProgress(p =>
    {
        if (p.Stage == ProcessingStage.Multiplexing && !changedToQuick)
            changedToQuick = liveMuxControl.TrySetVerificationMode(VerificationMode.Quick);
        if (p.Stage == ProcessingStage.Validating)
            lockedDuringMuxVerification = !liveMuxControl.TrySetVerificationMode(VerificationMode.Full);
    }), control: liveMuxControl);
    Assert(changedToQuick && lockedDuringMuxVerification && liveMux.QuickCheck && !liveMux.Verified && !liveMuxControl.CanChangeVerification,
        "cambia Full a Quick durante mux y comprobación usa la selección final");
    Assert(liveMuxPlan.Verification == VerificationMode.Full && liveCopyPlan.Verification == VerificationMode.Quick,
        "el cambio en vivo no altera los planes originales");

    var skipControl = new ProcessingExecutionControl(VerificationMode.Full);
    bool skippedValidationStage = true;
    var skipResult = await processor.RunAsync(liveMuxPlan with { DestinationPath = Path.Combine(directory, "Mux sin verificación.mkv") },
        new ActionProgress(p =>
        {
            if (p.Stage == ProcessingStage.Multiplexing) skipControl.TrySetVerificationMode(VerificationMode.None);
            if (p.Stage == ProcessingStage.Validating) skippedValidationStage = false;
        }), control: skipControl);
    Assert(skipResult.VerificationSkipped && skippedValidationStage && File.Exists(skipResult.OutputPath), "None omite la verificación de un mux sin marcarlo como fallido");

    var lateFull = new ProcessingExecutionControl(VerificationMode.None);
    var lateFullCopy = await processor.RunAsync(copyPlan with { Verification = VerificationMode.None, DestinationPath = Path.Combine(directory, "Copia None a Full.mkv") },
        new ActionProgress(p =>
        {
            if (p.Stage == ProcessingStage.Copying) lateFull.TrySetVerificationMode(VerificationMode.Full);
        }), control: lateFull);
    Assert(lateFullCopy.Verified && Hash(lateFullCopy.OutputPath) == sourceHash, "una copia iniciada sin verificación admite Full antes de finalizar");
    Assert(ProcessingService.GetStages(liveCopyPlan).SequenceEqual([ProcessingStage.Copying, ProcessingStage.Validating]) &&
        ProcessingService.GetStages(liveMuxPlan).SequenceEqual([ProcessingStage.Multiplexing, ProcessingStage.Validating]) &&
        ProcessingService.GetStages(plan).SequenceEqual([ProcessingStage.PreparingAudio, ProcessingStage.Multiplexing, ProcessingStage.Validating]),
        "etapas de ejecución corresponden a las operaciones necesarias");

    var ambiguousSource = await inspector.InspectAsync(Path.Combine(directory, "inspección ñ", "duplicadas.mka"));
    var ambiguousTracks = ambiguousSource.Tracks.Select(PlannedTrack.Original).ToArray();
    ambiguousTracks[0].Name = "First audio";
    var quickOnlyPlan = new OutputPlan(ambiguousSource, ambiguousTracks, Path.Combine(directory, "Solo Quick.mkv"), Verification: VerificationMode.Quick);
    var quickOnlyControl = new ProcessingExecutionControl(VerificationMode.Quick);
    bool unavailableFullRejected = false;
    var quickOnly = await processor.RunAsync(quickOnlyPlan, new ActionProgress(p =>
    {
        if (p.Stage == ProcessingStage.Multiplexing)
            unavailableFullRejected = !quickOnlyControl.TrySetVerificationMode(VerificationMode.Full) &&
                quickOnlyControl.VerificationChangeError?.Contains("ambiguous", StringComparison.OrdinalIgnoreCase) == true;
    }), control: quickOnlyControl);
    Assert(unavailableFullRejected && quickOnly.QuickCheck && !quickOnly.Verified,
        "Full se rechaza durante Quick con una explicación si las pistas no pueden correlacionarse");

    Assert(!PlanValidator.Validate(copyPlan).IsValid, "rechaza destino existente");
    Assert(!PlanValidator.Validate(copyPlan with { DestinationPath = sourcePath }).IsValid, "rechaza origen como destino");
    var oversized = copyPlan with { Source = source with { SizeBytes = 10L * 1024 * 1024 * 1024 * 1024 }, DestinationPath = Path.Combine(directory, "Espacio insuficiente.mkv") };
    if (new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace < oversized.Source.SizeBytes)
        Assert(!PlanValidator.Validate(oversized).IsValid, "rechaza estimación superior al espacio disponible");
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    var cancelledPath = Path.Combine(directory, "Cancelado.mkv");
    try
    {
        await processor.RunAsync(copyPlan with { DestinationPath = cancelledPath }, cancellationToken: cancelled.Token);
        throw new Exception("Se esperaba cancelación.");
    }
    catch (OperationCanceledException) { Assert(!File.Exists(cancelledPath), "no publica resultado cancelado"); }
    using var during = new CancellationTokenSource();
    var duringPath = Path.Combine(directory, "Cancelado durante mux.mkv");
    try
    {
        await processor.RunAsync(srtOnlyPlan with { DestinationPath = duringPath }, new ActionProgress(p => { if (p.Stage == ProcessingStage.Multiplexing) during.Cancel(); }), during.Token);
        throw new Exception("Se esperaba cancelación durante mux.");
    }
    catch (OperationCanceledException) { Assert(!File.Exists(duringPath), "cancelación durante mux conserva seguridad"); }
    var failurePath = Path.Combine(directory, "Fallo de proceso.mkv");
    var brokenTools = tools with { Ffmpeg = Path.Combine(directory, "no existe.exe") };
    try
    {
        await new ProcessingService(brokenTools).RunAsync(stereoPlan with { DestinationPath = failurePath });
        throw new Exception("Se esperaba error de ejecución.");
    }
    catch (ProcessingException) { Assert(!File.Exists(failurePath), "ejecutable faltante no publica un archivo"); }
    Assert(Hash(sourcePath) == sourceHash, "origen intacto después de todos los trabajos");

    // Create a Matroska fixture that actually carries the new language elements, then
    // force a remux with a language edit and preserve the other regional/script tags.
    var regionalPath = Path.Combine(directory, "Idiomas de origen.mkv");
    await Run(tools.Mkvmerge, ["--ui-language", "en", "--normalize-language-ietf", "off", "-o", regionalPath,
        "--language", "1:es-AR", "--language", "2:zh-Hant-TW", "--language", "3:es-419", "--language", "4:en-GB", sourcePath]);
    var regionalSource = await inspector.InspectAsync(regionalPath);
    var regionalHash = Hash(regionalPath);
    Assert(regionalSource.Tracks[1].Language == "es-AR" && regionalSource.Tracks[2].Language == "zh-Hant-TW" &&
        regionalSource.Tracks[3].Language == "es-419" && regionalSource.Tracks[4].Language == "en-GB", "inspección conserva región y escritura BCP 47");
    var regionalTracks = regionalSource.Tracks.Select(PlannedTrack.Original).ToList();
    regionalTracks[4].Language = "pt-BR";
    var regionalDerived = PlannedTrack.Derived(regionalSource.Tracks[1]);
    regionalDerived.AudioCodec = "ac3"; regionalDerived.AudioBitrateKbps = 192;
    Assert(regionalDerived.Language == "es-AR", "derivada hereda etiqueta regional completa");
    regionalTracks.Insert(2, regionalDerived);
    var regionalPlan = new OutputPlan(regionalSource, regionalTracks, Path.Combine(directory, "Idiomas de salida.mkv"));
    var regionalResult = await inspector.InspectAsync((await processor.RunAsync(regionalPlan, progress)).OutputPath);
    Assert(regionalResult.Tracks[1].Language == "es-AR" && regionalResult.Tracks[2].Language == "es-AR" &&
        regionalResult.Tracks[3].Language == "zh-Hant-TW" && regionalResult.Tracks[4].Language == "es-419" &&
        regionalResult.Tracks[5].Language == "pt-BR", "remux conserva regiones y aplica cambio elegido de idioma");
    Assert(Hash(regionalPath) == regionalHash, "origen con idiomas regionales intacto");

    var externalAudioPath = Path.Combine(directory, "Audio externo.mka");
    var externalVideoPath = Path.Combine(directory, "Video externo.mkv");
    var externalAssPath = Path.Combine(directory, "Subtítulo externo.ass");
    var externalWavPath = Path.Combine(directory, "Audio WAV externo.wav");
    await Run(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-f", "lavfi", "-i", "sine=frequency=650:duration=3",
        "-c:a", "flac", "-metadata:s:a:0", "title=External audio", externalAudioPath]);
    await Run(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-f", "lavfi", "-i", "testsrc2=size=128x72:rate=24:duration=3",
        "-c:v", "libx264", "-metadata:s:v:0", "title=External video", externalVideoPath]);
    await Run(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-i", srt, "-c:s", "ass", externalAssPath]);
    await Run(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-f", "lavfi", "-i", "sine=frequency=520:sample_rate=48000:duration=3", "-c:a", "pcm_s16le", externalWavPath]);
    var externalAudio = (await inspector.InspectExternalAsync(externalAudioPath)).Single();
    var externalVideo = (await inspector.InspectExternalAsync(externalVideoPath)).Single();
    var externalAss = (await inspector.InspectExternalAsync(externalAssPath)).Single();
    var externalWav = (await inspector.InspectExternalAsync(externalWavPath)).Single();
    Assert(externalAudio.Kind == TrackKind.Audio && externalVideo.Kind == TrackKind.Video && externalAss.Kind == TrackKind.Subtitles, "importación genérica de audio, video y ASS");
    Assert(new[] { externalAudio, externalVideo, externalAss }.All(t => t.StreamIndex is not null), "IDs verificables de pistas externas");
    Assert(externalWav.Kind == TrackKind.Audio && externalWav.Codec == "pcm_s16le" && externalWav.StreamIndex is not null, "identificación de audio PCM de un WAV externo");
    var externalPlan = new OutputPlan(source, source.Tracks.Select(PlannedTrack.Original).Concat(new[] { externalAudio, externalVideo, externalAss }.Select(PlannedTrack.External)).ToArray(),
        Path.Combine(directory, "Pistas externas.mkv"), Verification: VerificationMode.Quick);
    var externalResult = await processor.RunAsync(externalPlan, progress);
    if (externalResult.Warning is not null) Console.WriteLine("External track check: " + externalResult.Warning);
    var externalOutput = await inspector.InspectAsync(externalResult.OutputPath);
    Assert(externalOutput.Tracks.Count == source.Tracks.Count + 3 && externalOutput.Tracks.Last().Codec == "ass", "remux agrega pistas externas seleccionadas");
    Assert(!externalResult.Verified && externalResult.QuickCheck, "verificación rápida explícita sin afirmar integridad completa");

    var wavOriginal = PlannedTrack.External(externalWav); wavOriginal.Include = false;
    var wavDerived = PlannedTrack.Derived(externalWav); wavDerived.AudioCodec = "aac"; wavDerived.AudioBitrateKbps = 96;
    var wavPlan = new OutputPlan(source, source.Tracks.Select(PlannedTrack.Original).Concat([wavOriginal, wavDerived]).ToArray(),
        Path.Combine(directory, "Audio AAC desde WAV.mkv"), Verification: VerificationMode.Quick);
    var wavResult = await processor.RunAsync(wavPlan, progress);
    Assert(wavResult.QuickCheck && (await inspector.InspectAsync(wavResult.OutputPath)).Tracks.Last().Codec == "aac", "derivación AAC desde un WAV externo excluido del mux");

    // Deliberately corrupt the expected metadata in a synthetic plan, not the input file.
    // A successful mux with a failed verification must remain available for inspection.
    var fakeProperties = source.Tracks[0].ProbeProperties.ToDictionary(p => p.Key, p => p.Value);
    fakeProperties["width"] = JsonSerializer.SerializeToElement(999);
    var mismatchedTrack = PlannedTrack.Original(source.Tracks[0] with { ProbeProperties = fakeProperties });
    mismatchedTrack.Name = "Intentional validation mismatch";
    var mismatchPath = Path.Combine(directory, "Verificación con advertencia.mkv");
    var mismatchPlan = new OutputPlan(source, new[] { mismatchedTrack }.Concat(source.Tracks.Skip(1).Select(PlannedTrack.Original)).ToArray(), mismatchPath);
    var mismatchResult = await processor.RunAsync(mismatchPlan, progress);
    Assert(!mismatchResult.Verified && !mismatchResult.QuickCheck && !string.IsNullOrWhiteSpace(mismatchResult.Warning), "discrepancia posterior informada como no verificada");
    Assert(File.Exists(mismatchResult.OutputPath) && !File.Exists(mismatchPath) && mismatchResult.OutputPath.Contains("unverified", StringComparison.OrdinalIgnoreCase), "resultado de mux conservado bajo nombre no verificado");
    Assert(Hash(sourcePath) == sourceHash, "discrepancia de validación conserva el origen");
    Console.WriteLine("TODAS LAS PRUEBAS DE INTEGRACIÓN PASARON.");
}
finally
{
    Console.WriteLine("Fixtures de la ejecución: " + directory);
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception("FALLÓ: " + message);
    Console.WriteLine("OK: " + message);
}

static string Hash(string path)
{
    using var file = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(file));
}

static async Task Run(string executable, string[] arguments)
{
    var result = await ProcessRunner.RunAsync(executable, arguments, CancellationToken.None);
    if (result.ExitCode != 0) throw new IOException(result.StandardError + result.StandardOutput);
}

static bool ChannelsMatch(string path, IReadOnlyList<int> frequencies)
{
    byte[] pcm = File.ReadAllBytes(path);
    int channels = frequencies.Count, start = 24000, length = 48000;
    if (pcm.Length < (start + length) * channels * sizeof(float)) return false;
    for (int channel = 0; channel < channels; channel++)
    {
        var amplitudes = new double[channels];
        for (int tone = 0; tone < channels; tone++)
        {
            double real = 0, imaginary = 0;
            double step = 2 * Math.PI * frequencies[tone] / 48000;
            for (int i = 0; i < length; i++)
            {
                float sample = BitConverter.ToSingle(pcm, ((start + i) * channels + channel) * sizeof(float));
                real += sample * Math.Cos(step * i);
                imaginary += sample * Math.Sin(step * i);
            }
            amplitudes[tone] = 2 * Math.Sqrt(real * real + imaginary * imaginary) / length;
        }
        if (amplitudes[channel] < 0.04 || amplitudes.Where((_, index) => index != channel).Any(amplitude => amplitude > amplitudes[channel] / 10)) return false;
    }
    return true;
}

sealed class ConsoleProgress : IProgress<ProcessingProgress>
{
    private ProcessingStage? previous;
    public void Report(ProcessingProgress value)
    {
        if (previous == value.Stage) return;
        Console.WriteLine($"{value.Stage}: {value.Message}"); previous = value.Stage;
    }
}

sealed class ActionProgress(Action<ProcessingProgress> action) : IProgress<ProcessingProgress>
{
    public void Report(ProcessingProgress value) => action(value);
}
