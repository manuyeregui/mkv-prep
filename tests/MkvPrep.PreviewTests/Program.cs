using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using MkvPrep.App;
using MkvPrep.Core;

internal static class Program
{
    // This exercise opens a real WPF/LibVLC window for a few seconds. It requires an interactive Windows desktop.
    [STAThread]
    private static int Main()
    {
        string root = Path.Combine(Path.GetTempPath(), $"MkvPrep-prueba-preview-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string movie = Path.Combine(root, "Prueba sintética.mkv");
        string firstPath = Path.Combine(root, "Versión 1.srt");
        string secondPath = Path.Combine(root, "Versión 2.srt");
        string outsideAudio = Path.Combine(root, "External.ec3");
        string outsideVideo = Path.Combine(root, "External video.mkv");
        string[] ownedFiles = [movie, firstPath, secondPath, outsideAudio, outsideVideo];
        try
        {
            GenerateFixture(movie, firstPath, secondPath, outsideAudio);
            File.Copy(movie, outsideVideo);
            var first = PlannedTrack.Imported(new TrackInfo { Path = firstPath, Kind = TrackKind.Subtitles, Codec = "subrip", Language = "es-419" });
            var second = PlannedTrack.Imported(new TrackInfo { Path = secondPath, Kind = TrackKind.Subtitles, Codec = "subrip", Language = "es" });
            RunPreview(movie, first, second, outsideAudio, outsideVideo);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            foreach (string file in ownedFiles)
                if (File.Exists(file)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static void GenerateFixture(string movie, string firstPath, string secondPath, string outsideAudio)
    {
        File.WriteAllText(firstPath, "1\n00:00:00,500 --> 00:00:23,000\nPrimera versión con tildes.\n");
        File.WriteAllText(secondPath, "1\n00:00:01,000 --> 00:00:23,000\nTexto alternativo: canción.\n");
        var tools = Toolchain.Detect();
        var result = ProcessRunner.RunAsync(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24",
            "-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
            "-map", "0:v", "-map", "1:a", "-map", "1:a", "-map", "1:a", "-t", "25", "-c:v", "libx264", "-preset", "ultrafast",
            "-c:a", "ac3", "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=spa", "-metadata:s:a:2", "language=fra", movie], CancellationToken.None)
            .GetAwaiter().GetResult();
        if (result.ExitCode != 0)
            throw new IOException(result.StandardError);
        result = ProcessRunner.RunAsync(tools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "25", "-c:a", "eac3", "-f", "eac3", outsideAudio], CancellationToken.None).GetAwaiter().GetResult();
        if (result.ExitCode != 0) throw new IOException(result.StandardError);
    }

    private static void RunPreview(string movie, PlannedTrack first, PlannedTrack second, string outsideAudio, string outsideVideo)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/MkvPrep;component/Themes/Dark.xaml") });
        var profileDialog = new ProfileWindow(new ProfileStore(Path.Combine(Path.GetDirectoryName(movie)!, "perfiles-de-prueba.json")), null);
        profileDialog.ShowInTaskbar = false;
        profileDialog.Show();
        Assert(profileDialog.IsVisible && profileDialog.Background == app.Resources["Canvas"], "editor de perfiles con tema oscuro");
        profileDialog.Close();

        var tools = Toolchain.Detect();
        var inspector = new InspectionService(tools);
        var source = inspector.InspectAsync(movie).GetAwaiter().GetResult();
        CheckLanguagePicker();
        CheckAudioSourcePicker(source.Tracks.Where(track => track.Kind == TrackKind.Audio).Select(PlannedTrack.Original).ToArray(), tools);
        CheckAudioOptions(PlannedTrack.Derived(source.Tracks.First(track => track.Kind == TrackKind.Audio)), tools);
        app.ShutdownMode = ShutdownMode.OnLastWindowClose;
        var planned = source.Tracks.Select(PlannedTrack.Original).ToList();
        var originals = planned.Where(track => track.Kind == TrackKind.Audio).ToArray();
        originals[2].Include = false;
        var hidden = PlannedTrack.Imported(first.Source);
        hidden.Include = false;
        var generated = PlannedTrack.Derived(originals[0].Source);
        var externalAudio = PlannedTrack.External(inspector.InspectExternalAsync(outsideAudio).GetAwaiter().GetResult().Single());
        planned.AddRange([generated, externalAudio, first, second, hidden]);
        var secondSource = new InspectionService(Toolchain.Detect()).InspectAsync(outsideVideo).GetAwaiter().GetResult();
        foreach (var track in secondSource.Tracks)
        {
            var imported = PlannedTrack.External(track);
            imported.Include = imported.Kind == TrackKind.Video;
            planned.Add(imported);
        }
        var window = new PreviewWindow(movie, planned) { ShowInTaskbar = false };
        var external = (ComboBox)window.FindName("SpuBox");
        var videoChoice = (ComboBox)window.FindName("VideoBox");
        var audio = (ComboBox)window.FindName("AudioBox");
        var apply = (Button)window.FindName("ApplyButton");
        var play = (Button)window.FindName("PlayButton");
        var seek = (Slider)window.FindName("PositionSlider");
        var volume = (Slider)window.FindName("VolumeSlider");
        var delay = (TextBox)window.FindName("DelayBox");
        var status = (TextBlock)window.FindName("StatusLabel");
        var video = (VideoView)window.FindName("Video");

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        Exception? failure = null;
        int step = 0;
        int ticks = 0;
        NativePoint? cursorBeforeClick = null;
        DateTime clickStarted = default;
        timer.Tick += (_, _) =>
        {
            try
            {
                if (++ticks > 120)
                    throw new InvalidOperationException($"Tiempo agotado en etapa {step}: {status.Text}");
                MediaPlayer? player = video.MediaPlayer;
                if (player is null)
                    return;
                switch (step)
                {
                    case 0 when player.IsPlaying && player.Time > 0 && player.AudioTrack >= 0:
                        Assert(player.Length >= 24_000, "MKV abierto en VLC");
                        Assert(audio.Items.Count == 4 && external.Items.Count == 3, "only included source audio and subtitles appear; generated audio is excluded");
                        Assert(!apply.IsEnabled, "Apply is disabled before editing a delay");
                        Assert(seek.Template.FindName("PART_Track", seek) is System.Windows.Controls.Primitives.Track { Thumb.Width: 16 } &&
                            volume.Template.FindName("PART_Track", volume) is System.Windows.Controls.Primitives.Track { Thumb.Width: 16 }, "both preview sliders use the new rounded thumb theme");
                        volume.Value = 55;
                        Assert(volume.IsMoveToPointEnabled && volume.Value == 55, "preview volume slider accepts changes");
                        audio.SelectedIndex = 2;
                        step++;
                        break;
                    case 1 when player.AudioTrackDescription.Where(track => track.Id >= 0).Skip(1).First().Id == player.AudioTrack:
                        Assert(true, "selected second included source audio");
                        audio.SelectedIndex = 3;
                        step++;
                        break;
                    case 2 when player.AudioTrackDescription.Count(track => track.Id >= 0) > 3 && player.AudioTrack == player.AudioTrackDescription.Last().Id:
                        Assert(true, "external .ec3 audio selected in integrated audio selector");
                        audio.SelectedIndex = 1;
                        step++;
                        break;
                    case 3 when player.AudioTrackDescription.First(track => track.Id >= 0).Id == player.AudioTrack:
                        Assert(true, "first source audio remains selectable independently of its generated track");
                        external.SelectedIndex = 1;
                        step++;
                        break;
                    case 4 when player.Spu >= 0 && delay.IsEnabled:
                        Assert(!apply.IsEnabled, "selecting the first subtitle does not mark the plan dirty");
                        delay.Text = "350";
                        Assert(player.SpuDelay == 350_000, "desfase positivo en microsegundos");
                        Assert(apply.IsEnabled && first.DelayMs == 0, "changed timing enables Apply but remains pending");
                        external.SelectedIndex = 0;
                        step++;
                        break;
                    case 5 when player.Spu < 0:
                        Assert(apply.IsEnabled, "pending timing remains applicable without a selected subtitle");
                        external.SelectedIndex = 2;
                        step++;
                        break;
                    case 6 when player.Spu >= 0 && delay.IsEnabled && player.SpuDelay == 0:
                        Assert(apply.IsEnabled && delay.Text == "0", "another subtitle starts with its own saved timing");
                        delay.Text = "-200";
                        Assert(player.SpuDelay == -200_000, "desfase negativo en microsegundos");
                        Assert(second.DelayMs == 0 && apply.IsEnabled, "both subtitle edits remain pending");
                        external.SelectedIndex = 1;
                        step++;
                        break;
                    case 7 when player.Spu >= 0 && delay.IsEnabled && player.SpuDelay == 350_000:
                        Assert(delay.Text == "350" && apply.IsEnabled, "switching tracks restores pending timing");
                        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert(first.DelayMs == 350 && second.DelayMs == -200 && !apply.IsEnabled, "Apply saves all pending timings and immediately becomes disabled");
                        delay.Text = "450";
                        Assert(apply.IsEnabled, "editing a saved timing enables Apply");
                        delay.Text = "350";
                        Assert(!apply.IsEnabled && first.DelayMs == 350, "reverting to the saved value disables Apply");
                        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        step++;
                        break;
                    case 8 when player.State == VLCState.Paused && Equals(play.ToolTip, "Play"):
                        Assert(play.Content is System.Windows.Shapes.Path, "reproducción pausada con icono Play");
                        external.SelectedIndex = 2;
                        step++;
                        break;
                    case 9 when player.Spu >= 0 && delay.IsEnabled && player.SpuDelay == -200_000:
                        Assert(delay.Text == "-200" && !apply.IsEnabled, "second subtitle restores its applied timing without dirtying the plan");
                        external.SelectedIndex = 1;
                        step++;
                        break;
                    case 10 when player.Spu >= 0 && delay.IsEnabled && player.SpuDelay == 350_000:
                        Assert(delay.Text == "350" && !apply.IsEnabled, "first subtitle restores its applied timing without dirtying the plan");
                        cursorBeforeClick = PressSeekRail(window, seek, 15_000);
                        clickStarted = DateTime.UtcNow;
                        step++;
                        break;
                    case 11 when DateTime.UtcNow - clickStarted >= TimeSpan.FromMilliseconds(600):
                        ReleaseSeekRail(cursorBeforeClick!.Value);
                        cursorBeforeClick = null;
                        Assert(Math.Abs(seek.Value - 15_000) < 1500, "the rail click keeps its destination across timer ticks while the button is held");
                        step++;
                        break;
                    case 12 when Math.Abs(player.Time - 15_000) < 1500:
                        Assert(true, "the rail click seeks to the requested position");
                        seek.Value = 10_000;
                        step++;
                        break;
                    case 13 when Math.Abs(player.Time - 10_000) < 1500:
                        Assert(true, "non-pointer slider changes still seek to the requested position");
                        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        step++;
                        break;
                    case 14 when player.IsPlaying && Equals(play.ToolTip, "Pause"):
                        Assert(play.Content is System.Windows.Shapes.Path, "reproducción reanudada con icono Pause");
                        delay.Text = "777";
                        Assert(first.DelayMs == 350 && apply.IsEnabled, "unsaved delay is not written to the plan");
                        Assert(videoChoice.Items.Count == 3, "only included video tracks are offered");
                        videoChoice.SelectedIndex = 2;
                        step++;
                        break;
                    case 15 when player.IsPlaying && player.VideoTrack >= 0 && player.Media != null && new Uri(player.Media.Mrl).LocalPath == outsideVideo:
                        Assert(true, "external video preview selects its media source");
                        videoChoice.SelectedIndex = 0;
                        step++;
                        break;
                    case 16 when player.VideoTrack < 0:
                        Assert(true, "no video is shown when video is disabled");
                        step++;
                        timer.Stop();
                        window.Close();
                        break;
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                timer.Stop();
                window.Close();
            }
        };
        timer.Start();
        try { app.Run(window); }
        finally { if (cursorBeforeClick is { } cursor) ReleaseSeekRail(cursor); }
        timer.Stop();
        if (failure != null)
            throw failure;
        Assert(step == 17, "previsualización cerrada después de completar las pruebas");
        Assert(first.DelayMs == 350, "closing without Apply discards unapplied timing changes");
    }

    // Exercise an actual rail click, which Slider.IsMoveToPointEnabled handles without
    // mouse capture. Holding the button down lets several playback timer ticks run.
    private static NativePoint PressSeekRail(Window window, Slider slider, long milliseconds)
    {
        window.Activate();
        var track = (Track)slider.Template.FindName("PART_Track", slider);
        double fraction = (milliseconds - slider.Minimum) / (slider.Maximum - slider.Minimum);
        double x = track.Thumb.ActualWidth / 2 + fraction * (track.ActualWidth - track.Thumb.ActualWidth);
        Point point = track.PointToScreen(new Point(x, track.ActualHeight / 2));
        var target = new NativePoint((int)Math.Round(point.X), (int)Math.Round(point.Y));
        if (GetAncestor(WindowFromPoint(target), 2) != new WindowInteropHelper(window).Handle)
            throw new InvalidOperationException("The preview slider must be visible to exercise a real mouse click.");
        if (!GetCursorPos(out NativePoint original) || !SetCursorPos(target.X, target.Y))
            throw new InvalidOperationException("Could not position the pointer over the preview slider.");
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
        return original;
    }

    private static void ReleaseSeekRail(NativePoint original)
    {
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
        SetCursorPos(original.X, original.Y);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

    private static void CheckLanguagePicker()
    {
        var dialog = new LanguagePickerWindow("zh-Hant-TW") { ShowInTaskbar = false };
        var tagBox = (TextBox)dialog.FindName("TagBox");
        var languageSearch = (TextBox)dialog.FindName("LanguageSearch");
        var languageList = (ListBox)dialog.FindName("LanguageList");
        var regionSearch = (TextBox)dialog.FindName("RegionSearch");
        var regionList = (ListBox)dialog.FindName("RegionList");
        var apply = (Button)dialog.FindName("ApplyButton");
        dialog.Show();
        Assert(tagBox.Text == "zh-Hant-TW", "language picker preserves existing regional and script subtags");
        languageSearch.Text = "Spanish";
        Assert(languageList.Items.Cast<object>().Any(item => item.GetType().GetProperty("Code")?.GetValue(item) as string == "es"), "search finds Spanish by name");
        regionSearch.Text = "HK";
        var hongKong = regionList.Items.Cast<object>().Single(item => item.GetType().GetProperty("Code")?.GetValue(item) as string == "HK");
        regionList.SelectedItem = hongKong;
        Assert(tagBox.Text == "zh-Hant-HK", "region edit retains script and primary language");
        tagBox.Text = "a";
        Assert(!apply.IsEnabled, "malformed tag cannot be applied");
        dialog.Close();
    }

    private static void CheckAudioOptions(PlannedTrack track, Toolchain tools)
    {
        var dialog = new AudioWindow(track, tools) { ShowInTaskbar = false };
        var (form, actions) = AudioLayout(dialog);
        var panel = form.Children.OfType<StackPanel>().Single();
        var boxes = panel.Children.OfType<ComboBox>().ToArray();
        var codecs = boxes.Single(box => AutomationProperties.GetName(box) == "Output codec");
        var bitrate = boxes.Single(box => AutomationProperties.GetName(box) == "Output bitrate (kbps)");
        var apply = actions.Children.OfType<Button>().Single(button => button.Content as string == "Apply");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        int step = 0, ticks = 0;
        Exception? failure = null;
        timer.Tick += (_, _) =>
        {
            try
            {
                if (++ticks > 240) throw new InvalidOperationException("Timed out loading audio bitrate options.");
                switch (step)
                {
                    case 0 when bitrate.IsEnabled && bitrate.Items.Count > 0 && apply.IsEnabled:
                        Assert(!bitrate.IsEditable && (int)bitrate.SelectedValue == 640, "bitrate is a validated dropdown with 640 kbps selected");
                        var available = codecs.Items.Cast<object>().Select(item => item.GetType().GetProperty(codecs.SelectedValuePath)?.GetValue(item));
                        Assert(new[] { "aac", "flac", "ac3", "eac3" }.All(codec => available.Contains(codec)), "additional encoder choices are available");
                        codecs.SelectedValue = "flac";
                        step++;
                        break;
                    case 1 when apply.IsEnabled && bitrate.SelectedValue is int value && value == 0:
                        Assert(!bitrate.IsEnabled && bitrate.Items.Count == 1, "FLAC uses an automatic lossless bitrate");
                        codecs.SelectedValue = "ac3";
                        step++;
                        break;
                    case 2 when bitrate.IsEnabled && bitrate.Items.Count > 0:
                        bitrate.SelectedValue = 192;
                        Assert(apply.IsEnabled, "selecting AC3 refreshes the available rates");
                        timer.Stop();
                        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        break;
                }
            }
            catch (Exception error) { failure = error; timer.Stop(); dialog.Close(); }
        };
        timer.Start();
        dialog.ShowDialog();
        timer.Stop();
        if (failure is not null) throw failure;
        Assert(track.AudioCodec == "ac3" && track.AudioBitrateKbps == 192, "audio dropdown selection applies to the plan");
    }

    private static void CheckAudioSourcePicker(PlannedTrack[] tracks, Toolchain tools)
    {
        PlannedTrack NewTrack(PlannedTrack source) => PlannedTrack.Derived(source.Source);
        var empty = new AudioWindow(tracks, null, NewTrack, tools) { ShowInTaskbar = false, ShowActivated = false };
        empty.Show();
        empty.UpdateLayout();
        var (panel, actions) = AudioLayout(empty);
        var picker = panel.Children.OfType<Grid>().Single().Children.OfType<ComboBox>().Single();
        Assert(picker.SelectedIndex == -1 && empty.GeneratedTrack is null, "el selector queda vacío sin una pista de audio seleccionada");
        var editor = (StackPanel)panel.Children.OfType<ContentControl>().Single().Content;
        var fields = editor.Children.OfType<ComboBox>().ToArray();
        Assert(fields.Length == 4 && fields.All(field => field.IsVisible && !field.IsEnabled) &&
            actions.Children.OfType<Button>().Any(button => button.Content as string == "Apply" && button.IsVisible && !button.IsEnabled),
            "el formulario entero se muestra desactivado antes de elegir una pista");
        double height = empty.ActualHeight;
        double midpoint = empty.Top + height / 2;
        var warning = editor.Children.OfType<TextBlock>().Single(text => text.Text.StartsWith("Experimental E-AC3"));
        warning.Text = ExperimentalJocEncoder.Warning;
        warning.Visibility = Visibility.Visible;
        empty.UpdateLayout();
        Assert(empty.ActualHeight > height && empty.ActualHeight - height < 100 &&
            warning.ActualHeight > warning.FontSize * 2 && Math.Abs(empty.Top + empty.ActualHeight / 2 - midpoint) < 2,
            "la advertencia larga amplía el diálogo sin desplazar su centro");
        Assert(FitsAboveFooter(fields.Last(), actions) && FitsAboveFooter(warning, actions),
            "el aviso, el bitrate y los botones caben sin scroll");

        picker.SelectedIndex = 1;
        empty.UpdateLayout();
        Assert(ReferenceEquals(empty.SelectedSource, tracks[1]) && empty.GeneratedTrack?.Source == tracks[1].Source,
            "el selector cambia el origen de la pista que se va a generar");
        var (_, nextActions) = AudioLayout(empty);
        var nextEditor = (StackPanel)panel.Children.OfType<ContentControl>().Single().Content;
        Assert(Math.Abs(empty.ActualHeight - height) < 8 && FitsAboveFooter(nextEditor.Children.OfType<ComboBox>().Last(), nextActions),
            "elegir la pista sin una advertencia mantiene el formulario compacto");
        empty.Close();
        var preselected = new AudioWindow(tracks, tracks[0], NewTrack, tools);
        Assert(ReferenceEquals(preselected.SelectedSource, tracks[0]), "el diálogo preselecciona la pista de origen indicada");
        preselected.Close();

        bool FitsAboveFooter(FrameworkElement field, StackPanel footer)
        {
            var layout = (DockPanel)empty.Content;
            return field.TranslatePoint(new Point(0, field.ActualHeight), layout).Y <= footer.TranslatePoint(new Point(), layout).Y &&
                footer.TranslatePoint(new Point(0, footer.ActualHeight), layout).Y <= layout.ActualHeight;
        }
    }

    private static (StackPanel Form, StackPanel Actions) AudioLayout(AudioWindow dialog)
    {
        var layout = (DockPanel)dialog.Content;
        var form = layout.Children.OfType<StackPanel>().Single();
        var actions = (StackPanel)((ContentControl)layout.Children[0]).Content;
        return (form, actions);
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException($"FALLÓ: {label}");
        Console.WriteLine($"OK: {label}");
    }
}
