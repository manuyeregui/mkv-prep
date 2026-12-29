using System.Text;
using System.Text.Json;
using MkvPrep.Core;

public static class InspectionTests
{
    public static async Task RunAsync(Toolchain tools, string directory)
    {
        string folder = Path.Combine(directory, "inspección ñ");
        Directory.CreateDirectory(folder);
        var inspection = new InspectionService(tools);
        string distinct = Path.Combine(folder, "dos pistas á.mka");
        await RunFixture(tools, new[] { "-f", "lavfi", "-i", "sine=frequency=400:duration=0.4", "-f", "lavfi", "-i",
            "sine=frequency=500:duration=0.4", "-map", "0:a", "-map", "1:a", "-c:a", "flac", "-metadata:s:a:0",
            "language=eng", "-metadata:s:a:1", "language=eng", "-disposition:a:0", "0", "-disposition:a:1", "0", distinct });
        var source = await inspection.InspectAsync(distinct);
        Require(source.Tracks.Count == 2, "Dos pistas FLAC detectadas");
        Require(source.Tracks[0].StreamIndex == 0 && source.Tracks[1].StreamIndex == 1,
            "Correlación FLAC por datos de codec frente a metadatos indistinguibles");
        Require(source.Tracks.All(track => track.Language == "en" && track.Channels == 1), "Idioma y canales normalizados");
        Require(source.Tracks.All(track => track.ProbeProperties.ContainsKey("extradata_hash")), "Hash de extradata presente");
        Require(source.Tracks.All(track => track.Codec == "flac" && track.MkvCodecName == "FLAC" &&
            track.CodecLabel == "flac (FLAC)" && track.CodecLogoFamily == "flac"),
            "El codec interno y el nombre de MKVToolNix se conservan por separado");
        CheckCodecLabels();

        string ambiguous = Path.Combine(folder, "duplicadas.mka");
        await RunFixture(tools, new[] { "-f", "lavfi", "-i", "sine=frequency=400:duration=0.4", "-map", "0:a", "-map", "0:a",
            "-c:a", "flac", "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=eng", "-disposition:a:0", "0",
            "-disposition:a:1", "0", ambiguous });
        var duplicate = await inspection.InspectAsync(ambiguous);
        Require(duplicate.Tracks.Count == 2 && duplicate.Tracks.All(track => track.StreamIndex is null && track.MappingNote.Length > 0),
            "Las pistas indistinguibles no se correlacionan por índice de posición");

        string namedDuplicate = Path.Combine(folder, "duplicadas con nombre.mka");
        await RunFixture(tools, new[] { "-f", "lavfi", "-i", "sine=frequency=400:duration=0.4", "-map", "0:a", "-map", "0:a",
            "-c:a", "flac", "-metadata:s:a:1", "title=Compatibility track", "-disposition:a:0", "0", "-disposition:a:1", "0", namedDuplicate });
        var namedTracks = await inspection.InspectAsync(namedDuplicate);
        Require(namedTracks.Tracks[0].Name == "" && namedTracks.Tracks[0].StreamIndex == 0 &&
            namedTracks.Tracks[1].Name == "Compatibility track" && namedTracks.Tracks[1].StreamIndex == 1,
            "Dos streams FLAC idénticos se distinguen por el nombre presente o ausente");

        Require(Languages.Normalize("spa") == "es" && Languages.Normalize("eng") == "en" && Languages.Normalize("ger") == "de"
            && Languages.Normalize("ES_419") == "es-419" && Languages.Base("es-419") == "es", "Normalización de idiomas e IETF");

        string cue = "1\r\n00:00:00,200 --> 00:00:00,300\r\n¡Qué canción!\r\n";
        string utf8 = Path.Combine(folder, "subtítulo UTF8.srt");
        string utf16 = Path.Combine(folder, "subtítulo UTF16.srt");
        string legacy = Path.Combine(folder, "subtítulo legado.srt");
        File.WriteAllText(utf8, cue, new UTF8Encoding(false));
        File.WriteAllText(utf16, cue, Encoding.Unicode);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        File.WriteAllText(legacy, cue, Encoding.GetEncoding(1252));
        foreach (string file in new[] { utf8, utf16, legacy })
        {
            byte[] original = File.ReadAllBytes(file);
            var subtitle = await inspection.ImportSubtitleAsync(file);
            Require(subtitle.Kind == TrackKind.Subtitles && subtitle.Codec == "subrip" && subtitle.Path == file, "Importación de SRT");
            Require(subtitle.CodecLabel == "subrip (SubRip/SRT)" && subtitle.CodecLogoFamily is null, "Nombre visual de SRT importado");
            Require(SrtEncoding.Read(file).Contains("¡Qué canción!"), "Lectura de caracteres españoles");
            Require(File.ReadAllBytes(file).SequenceEqual(original), "Archivo de subtítulo original intacto");
        }
        string malformed = Path.Combine(folder, "inválido.srt");
        File.WriteAllText(malformed, "1\n00:00:02,000 --> 00:00:01,000\nTexto");
        try
        {
            await inspection.ImportSubtitleAsync(malformed);
            throw new InvalidOperationException("No se rechazó un SRT con duración negativa.");
        }
        catch (InvalidDataException) { }

        var originalTrack = PlannedTrack.Original(source.Tracks[1]);
        var derived = PlannedTrack.Derived(source.Tracks[1]);
        originalTrack.DisplayId = 7;
        derived.DisplayId = 8;
        derived.GeneratedFromDisplayId = originalTrack.DisplayId;
        Require(originalTrack.Include && derived.Include && derived.AudioChannels is null && derived.Channels == 1
            && derived.AudioCodec == "eac3" && derived.AudioBitrateKbps == 640 && !derived.Default && !derived.Forced,
            "Original conservado, canales heredados y valores de derivación");
        var plan = new OutputPlan(source, new[] { originalTrack, derived }, Path.Combine(folder, "destino.mkv"));
        var snapshot = plan.Snapshot();
        derived.Name = "Otro nombre";
        derived.DelayMs = 100;
        originalTrack.Include = false;
        Require(snapshot.Tracks[0].Include && snapshot.Tracks[1].Name == "Compatibility track" && snapshot.Tracks[1].DelayMs == 0,
            "El snapshot no se altera al editar las pistas activas");
        Require(snapshot.Tracks[0].DisplayId == 7 && snapshot.Tracks[1].DisplayId == 8 && snapshot.Tracks[1].GeneratedFromDisplayId == 7,
            "Los identificadores de proyecto y el vínculo a la pista fuente se conservan en el snapshot");
        originalTrack.Restore();
        Require(originalTrack.Include && originalTrack.Name == source.Tracks[1].Name, "Restauración de valores originales");
        Console.WriteLine("OK: inspección, correlación de pistas, nombres de codecs, idiomas, codificaciones SRT y modelo.");
    }

    private static void CheckCodecLabels()
    {
        var dts = new TrackInfo { Kind = TrackKind.Audio, Codec = "dts", CodecId = "A_DTS", MkvCodecName = "DTS-HD Master Audio" };
        Require(PlannedTrack.Original(dts).CodecLabel == "dts (DTS-HD Master Audio)", "Nombre exacto de DTS-HD informado por MKVToolNix");
        var spatial = dts with { ProbeProperties = new Dictionary<string, JsonElement> { ["profile"] = JsonSerializer.SerializeToElement("DTS-HD MA + DTS:X") } };
        Require(spatial.CodecLabel == "dts (DTS-HD Master Audio + DTS:X)" && spatial.CodecLogoFamily == "dts",
            "DTS:X se distingue si FFprobe informa su perfil");
        Require((dts with { MkvCodecName = "DTS", Name = "DTS:X" }).CodecLabel == "dts (DTS)",
            "Un nombre editable no es evidencia de DTS:X");
        var atmosphere = new TrackInfo
        {
            Kind = TrackKind.Audio, Codec = "truehd", MkvCodecName = "TrueHD",
            ProbeProperties = new Dictionary<string, JsonElement> { ["profile"] = JsonSerializer.SerializeToElement("Dolby TrueHD + Dolby Atmos") }
        };
        Require(atmosphere.CodecLabel == "truehd (TrueHD Atmos)", "La etiqueta Atmos se deriva del perfil explícito");
        var generated = PlannedTrack.Derived(atmosphere);
        Require(generated.CodecLabel == "eac3 (E-AC-3)" && generated.CodecLogoFamily == "dolby",
            "Una pista generada no hereda el perfil espacial de su origen");
        generated.AudioCodec = "mp3";
        Require(generated.Codec == "mp3" && generated.CodecLabel == "mp3 (MP3)" && generated.CodecLogoFamily == "mp3" &&
            generated.Snapshot().CodecLabel == generated.CodecLabel, "El nombre y logo cambian con el codec generado y permanecen en el snapshot");
        var unknown = new TrackInfo { Kind = TrackKind.Audio, Codec = "unfamiliar" };
        Require(unknown.CodecLabel == "unfamiliar" && unknown.CodecLogoFamily == "audio", "Fallback neutral de codec no reconocido");
    }

    private static async Task RunFixture(Toolchain tools, string[] arguments)
    {
        var process = await ProcessRunner.RunAsync(tools.Ffmpeg, new[] { "-hide_banner", "-v", "error", "-n" }.Concat(arguments), default);
        if (process.ExitCode != 0) throw new InvalidOperationException(process.StandardError);
    }

    private static void Require(bool result, string description)
    {
        if (!result) throw new InvalidOperationException($"Prueba de inspección fallida: {description}");
    }
}
