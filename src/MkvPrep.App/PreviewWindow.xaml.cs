using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using MkvPrep.Core;

namespace MkvPrep.App;

public partial class PreviewWindow : Window
{
    private sealed record Choice(PlannedTrack? Track, string Label);
    private sealed record NativeTrack(int Id, string? Name);
    private sealed record PendingSlave(PlannedTrack Track, HashSet<int> PreviousIds, DateTime Started);
    private sealed record PendingSeek(long Position, long PreviousPosition, DateTime Started);

    private readonly string sourcePath;
    private readonly IReadOnlyList<PlannedTrack> allTracks;
    private readonly Toolchain tools;
    private readonly DispatcherTimer timer;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<(TrackKind Kind, int MkvId), int> nativeIds = [];
    private readonly Dictionary<Guid, int> slaveIds = [];
    private readonly Dictionary<Guid, int> draftDelays = [];
    private readonly List<string> tempFiles = [];
    private readonly string tempDirectory = Path.Combine(Path.GetTempPath(), $"MkvPrep-preview-{Guid.NewGuid():N}");
    private LibVLC? vlc;
    private MediaPlayer? player;
    private Media? media;
    private PendingSlave? pending;
    private PendingSeek? pendingSeek;
    private string playbackPath = "";
    private bool refreshing;
    private bool closed;
    private bool initialized;
    private bool working;
    private bool videoDisabled;
    private bool draggingPosition;
    private DateTime startedAt;
    private DateTime messageUntil;
    private long restoreTime;
    private bool restorePaused;

    public PreviewWindow(string sourcePath, IReadOnlyList<PlannedTrack> tracks, Toolchain? tools = null)
    {
        InitializeComponent();
        PositionSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(PositionSlider_DragStarted), true);
        PositionSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(PositionSlider_DragCompleted), true);
        this.sourcePath = sourcePath;
        this.allTracks = tracks;
        this.tools = tools ?? Toolchain.Detect();
        SourceLabel.Text = Path.GetFileName(sourcePath);
        SourceLabel.ToolTip = sourcePath;

        refreshing = true;
        SetChoices(VideoBox, TrackKind.Video);
        SetChoices(AudioBox, TrackKind.Audio);
        SetChoices(SpuBox, TrackKind.Subtitles);
        if (Selected(VideoBox) is { } initialVideo && !SamePath(initialVideo.SourcePath, sourcePath))
            ChooseLocalAudio(initialVideo.SourcePath);
        DelayBox.Text = (Selected(SpuBox)?.DelayMs ?? 0).ToString(CultureInfo.InvariantCulture);
        refreshing = false;
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += Timer_Tick;
    }

    private void SetChoices(ComboBox box, TrackKind kind)
    {
        var available = allTracks.Where(track => track.Include && track.Kind == kind && track.Origin != TrackOrigin.DerivedAudio)
            .Select(track => new Choice(track, ChoiceLabel(track))).ToList();
        var none = new Choice(null, $"No {(kind == TrackKind.Subtitles ? "subtitles" : kind.ToString().ToLowerInvariant())}");
        box.ItemsSource = new[] { none }.Concat(available).ToArray();
        box.SelectedItem = available.FirstOrDefault(choice => choice.Track!.Default) ??
            (kind == TrackKind.Subtitles ? none : available.FirstOrDefault()) ?? none;
    }

    private static string ChoiceLabel(PlannedTrack track)
    {
        string name = string.IsNullOrWhiteSpace(track.Name)
            ? $"Track {track.DisplayId ?? track.MkvId}"
            : track.Name;
        string details = $"{track.CodecLabel} · {track.Language} · {track.SourceFileName}";
        return $"{name} · {details}";
    }

    private static PlannedTrack? Selected(ComboBox box) => (box.SelectedItem as Choice)?.Track;

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            string? custom = Environment.GetEnvironmentVariable("MKVPREP_VLC_DIR");
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC");
            if (!string.IsNullOrWhiteSpace(custom)) LibVLCSharp.Shared.Core.Initialize(custom);
            else if (File.Exists(Path.Combine(installed, "libvlc.dll"))) LibVLCSharp.Shared.Core.Initialize(installed);
            else LibVLCSharp.Shared.Core.Initialize();

            // Neighboring files must never become unintended subtitle choices.
            vlc = new LibVLC("--no-sub-autodetect-file");
            player = new MediaPlayer(vlc) { EnableHardwareDecoding = true };
            Video.MediaPlayer = player;
            StartPlayback(Selected(VideoBox)?.SourcePath ?? sourcePath);
            timer.Start();
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Could not start preview. Check the x64 VLC installation. {ex.Message}";
            VideoBox.IsEnabled = AudioBox.IsEnabled = SpuBox.IsEnabled = DelayControls.IsEnabled = false;
        }
    }

    private void StartPlayback(string path, long time = 0, bool paused = false)
    {
        if (player is null || vlc is null) return;
        player.Stop();
        pending = null;
        pendingSeek = null;
        draggingPosition = false;
        PositionSlider.IsEnabled = false;
        nativeIds.Clear();
        slaveIds.Clear();
        initialized = false;
        restoreTime = time;
        restorePaused = paused;
        startedAt = DateTime.UtcNow;
        playbackPath = path;
        media?.Dispose();
        media = new Media(vlc, path, FromType.FromPath);
        videoDisabled = Selected(VideoBox) is null;
        if (videoDisabled) media.AddOption(":no-video");
        player.Volume = 0;
        if (!player.Play(media)) Notify("The player could not open this media file.");
        else StatusLabel.Text = "Opening media…";
        SourceLabel.Text = Path.GetFileName(path);
        SourceLabel.ToolTip = path;
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (player is null) return;
        if (player.IsPlaying) player.SetPause(true);
        else if (player.State == VLCState.Paused) player.SetPause(false);
        else if (player.State is VLCState.Ended or VLCState.Error or VLCState.Stopped or VLCState.NothingSpecial)
            StartPlayback(Selected(VideoBox)?.SourcePath ?? sourcePath);
    }

    private async void Timer_Tick(object? sender, EventArgs e)
    {
        if (player is null || closed) return;
        var playbackAction = player.IsPlaying ? "Pause" : "Play";
        if (AutomationProperties.GetName(PlayButton) != playbackAction)
        {
            PlayGlyph.Data = (System.Windows.Media.Geometry)Resources[playbackAction + "Icon"];
            PlayButton.ToolTip = playbackAction;
            AutomationProperties.SetName(PlayButton, playbackAction);
        }
        if (player.State == VLCState.Error)
            StatusLabel.Text = "VLC could not play this file or one of its formats.";
        if (player.State is not (VLCState.Playing or VLCState.Paused))
        {
            UpdateApplyState();
            return;
        }

        long duration = Math.Max(0, player.Length);
        long position = Math.Max(0, player.Time);
        refreshing = true;
        PositionSlider.Maximum = Math.Max(1, duration);
        PositionSlider.IsEnabled = duration > 0 && player.IsSeekable;
        long displayedPosition = DisplayedPosition(position);
        if (!draggingPosition)
            PositionSlider.Value = Math.Min(displayedPosition, PositionSlider.Maximum);
        TimeLabel.Text = $"{FormatTime(Math.Min(displayedPosition, duration))} / {FormatTime(duration)}";
        refreshing = false;

        if (!initialized)
        {
            if (position <= 0 && DateTime.UtcNow - startedAt < TimeSpan.FromSeconds(3)) return;
            MapNativeTracks();
            initialized = true;
            SelectVideo();
            if (!initialized) return;
            if (restoreTime > 0 && player.IsSeekable) SeekTo(Math.Min(restoreTime, duration));
            if (restorePaused && player.IsPlaying) player.SetPause(true);
            restoreTime = 0;
            restorePaused = false;
        }

        if (working) return;
        if (pending is not null) ResolvePending();
        if (pending is not null) return;
        working = true;
        try
        {
            if (!await EnsureSelection(AudioBox, TrackKind.Audio)) return;
            if (!closed && player is not null)
            {
                player.Volume = (int)VolumeSlider.Value;
                await EnsureSelection(SpuBox, TrackKind.Subtitles);
                if (!closed) UpdateDelay();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed) Notify(ex.Message); }
        finally
        {
            working = false;
            SetLoading(pending is not null);
            if (closed) CleanupTemps();
        }
    }

    private void MapNativeTracks()
    {
        foreach (var kind in new[] { TrackKind.Video, TrackKind.Audio, TrackKind.Subtitles })
        {
            // Include unchecked source tracks in this correspondence, even though the UI never offers them.
            // VLC reports only supported streams. Do not guess identities when its count does not match the source.
            var source = allTracks.Where(track => track.Kind == kind && track.Origin != TrackOrigin.DerivedAudio && SamePath(track.SourcePath, playbackPath))
                .DistinctBy(track => track.MkvId).OrderBy(track => track.MkvId).ToArray();
            var native = Descriptions(kind).Where(track => track.Id >= 0).ToArray();
            if (source.Length == native.Length)
            {
                for (int i = 0; i < source.Length; i++) nativeIds[(kind, source[i].MkvId)] = native[i].Id;
            }
            else
            {
                foreach (var track in source.Where(track => !string.IsNullOrWhiteSpace(track.Source.Name) &&
                    source.Count(candidate => string.Equals(candidate.Source.Name, track.Source.Name, StringComparison.OrdinalIgnoreCase)) == 1))
                {
                    var names = native.Where(item => string.Equals(item.Name, track.Source.Name, StringComparison.OrdinalIgnoreCase) ||
                        (item.Name?.StartsWith(track.Source.Name + " -", StringComparison.OrdinalIgnoreCase) ?? false)).ToArray();
                    if (names.Length == 1 && !nativeIds.Any(pair => pair.Key.Kind == kind && pair.Value == names[0].Id))
                        nativeIds[(kind, track.MkvId)] = names[0].Id;
                }
            }
        }
    }

    private static bool SamePath(string first, string second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    private NativeTrack[] Descriptions(TrackKind kind) => player is null ? [] : kind switch
    {
        TrackKind.Audio => player.AudioTrackDescription.Select(track => new NativeTrack(track.Id, track.Name)).ToArray(),
        TrackKind.Subtitles => player.SpuDescription.Select(track => new NativeTrack(track.Id, track.Name)).ToArray(),
        TrackKind.Video => player.VideoTrackDescription.Select(track => new NativeTrack(track.Id, track.Name)).ToArray(),
        _ => []
    };

    private int CurrentId(TrackKind kind) => player is null ? -1 : kind switch
    {
        TrackKind.Audio => player.AudioTrack,
        TrackKind.Subtitles => player.Spu,
        TrackKind.Video => player.VideoTrack,
        _ => -1
    };

    private bool Activate(TrackKind kind, int id) => player is not null && (CurrentId(kind) == id || kind switch
    {
        TrackKind.Audio => player.SetAudioTrack(id),
        TrackKind.Subtitles => player.SetSpu(id),
        TrackKind.Video => player.SetVideoTrack(id),
        _ => false
    });

    private int? ResolvedId(PlannedTrack track)
    {
        if (slaveIds.TryGetValue(track.Id, out int slave)) return slave;
        return SamePath(track.SourcePath, playbackPath) && nativeIds.TryGetValue((track.Kind, track.MkvId), out int original) ? original : null;
    }

    private void SelectVideo()
    {
        if (Selected(VideoBox) is not { } track)
        {
            Activate(TrackKind.Video, -1);
            return;
        }
        if (ResolvedId(track) is not int id || !Activate(TrackKind.Video, id))
        {
            if (!Activate(TrackKind.Video, -1) && player is not null)
            {
                refreshing = true;
                VideoBox.SelectedIndex = 0;
                refreshing = false;
                StartPlayback(playbackPath, DisplayedPosition(Math.Max(0, player.Time)), player.State == VLCState.Paused);
            }
            Notify("VLC could not identify the selected video track.");
        }
    }

    private void ChooseLocalAudio(string path)
    {
        if (Selected(AudioBox) is { } existing && SamePath(existing.SourcePath, path)) return;
        var local = AudioBox.ItemsSource.Cast<Choice>().Where(choice => choice.Track is { } track && SamePath(track.SourcePath, path)).ToArray();
        AudioBox.SelectedItem = local.FirstOrDefault(choice => choice.Track!.Default) ?? local.FirstOrDefault() ?? AudioBox.Items[0];
    }

    private async Task<bool> EnsureSelection(ComboBox box, TrackKind kind)
    {
        if (player is null || closed) return false;
        if (Selected(box) is not { } track)
        {
            Activate(kind, -1);
            return true;
        }
        if (ResolvedId(track) is int id)
        {
            if (!Activate(kind, id))
            {
                RejectSelection(box, "VLC could not activate the selected track.");
                return false;
            }
            if (kind == TrackKind.Audio && player.AudioDelay != track.DelayMs * 1000L)
                player.SetAudioDelay(track.DelayMs * 1000L);
            return true;
        }
        if (SamePath(track.SourcePath, playbackPath))
        {
            RejectSelection(box, "VLC could not identify the selected track in this file.");
            return false;
        }
        SetLoading(true);
        StatusLabel.Text = $"Loading selected {kind.ToString().ToLowerInvariant()} track…";
        try
        {
            string path = await PrepareSlaveAsync(track);
            if (closed || player is null) return false;
            var previous = Descriptions(kind).Select(description => description.Id).ToHashSet();
            var type = kind == TrackKind.Audio ? MediaSlaveType.Audio : MediaSlaveType.Subtitle;
            if (!player.AddSlave(type, new Uri(path).AbsoluteUri, select: true))
            {
                RejectSelection(box, "VLC could not load the selected track.");
                return false;
            }
            pending = new(track, previous, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            RejectSelection(box, $"Could not prepare the selected track. {ex.Message}");
        }
        return false;
    }

    private async Task<string> PrepareSlaveAsync(PlannedTrack track)
    {
        string path = track.SourcePath;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (track.Kind == TrackKind.Subtitles && extension == ".srt")
        {
            // Normalize text encoding in a private copy, leaving the subtitle source untouched.
            string temporary = NewTemp(".srt");
            await File.WriteAllTextAsync(temporary, SrtEncoding.Read(path), new UTF8Encoding(true), lifetime.Token);
            return temporary;
        }
        if (track.Kind == TrackKind.Subtitles && extension is ".sup" or ".ass" or ".ssa" or ".vtt" or ".idx" or ".sub") return path;
        if (track.Kind == TrackKind.Audio && extension is ".ac3" or ".eac3" or ".ec3" or ".dts" or ".flac" or ".wav" or ".mp3" or ".aac" or ".truehd") return path;
        if (track.Source.StreamIndex is not int stream)
            throw new InvalidOperationException("The selected stream cannot be isolated for playback.");

        // Only isolate the chosen stream when a different container needs to be attached. Never copy or encode its video.
        string targetExtension = track.Kind == TrackKind.Audio ? ".mka" : track.Source.Codec switch
        {
            "subrip" => ".srt", "ass" or "ssa" => ".ass", "hdmv_pgs_subtitle" => ".sup", "webvtt" => ".vtt", _ => ".mks"
        };
        string output = NewTemp(targetExtension);
        var result = await ProcessRunner.RunAsync(tools.Ffmpeg,
            ["-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-i", path, "-map", $"0:{stream}", "-map_metadata", "-1", "-c", "copy", output], lifetime.Token);
        if (result.ExitCode != 0) throw new IOException(result.StandardError);
        return output;
    }

    private string NewTemp(string extension)
    {
        Directory.CreateDirectory(tempDirectory);
        string path = Path.Combine(tempDirectory, $"{Guid.NewGuid():N}{extension}");
        tempFiles.Add(path);
        return path;
    }

    private void ResolvePending()
    {
        if (pending is not { } current) return;
        var ids = Descriptions(current.Track.Kind).Where(track => track.Id >= 0 && !current.PreviousIds.Contains(track.Id)).Select(track => track.Id).Distinct().ToArray();
        if (ids.Length == 1 && Activate(current.Track.Kind, ids[0]))
        {
            slaveIds[current.Track.Id] = ids[0];
            pending = null;
            SetLoading(false);
        }
        else if (DateTime.UtcNow - current.Started > TimeSpan.FromSeconds(8))
        {
            pending = null;
            RejectSelection(current.Track.Kind == TrackKind.Audio ? AudioBox : SpuBox, "VLC could not identify the new track.");
        }
    }

    private void SetLoading(bool loading)
    {
        if (closed) return;
        VideoBox.IsEnabled = AudioBox.IsEnabled = SpuBox.IsEnabled = !loading;
        DelayControls.IsEnabled = !loading && Selected(SpuBox) is not null;
        UpdateApplyState();
    }

    private void RejectSelection(ComboBox box, string message)
    {
        pending = null;
        refreshing = true;
        box.SelectedIndex = 0;
        if (box == SpuBox) DelayBox.Text = "0";
        refreshing = false;
        Activate(box == AudioBox ? TrackKind.Audio : TrackKind.Subtitles, -1);
        Notify(message);
        SetLoading(false);
    }

    private void Notify(string message)
    {
        StatusLabel.Text = message;
        messageUntil = DateTime.UtcNow.AddSeconds(5);
    }

    private void VideoBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing || player is null || pending is not null || working) return;
        long time = DisplayedPosition(Math.Max(0, player.Time));
        bool paused = player.State == VLCState.Paused;
        if (Selected(VideoBox) is not { } track)
        {
            StartPlayback(playbackPath, time, paused);
            return;
        }
        if (SamePath(track.SourcePath, playbackPath) && !videoDisabled) SelectVideo();
        else
        {
            refreshing = true;
            ChooseLocalAudio(track.SourcePath);
            refreshing = false;
            StartPlayback(track.SourcePath, time, paused);
        }
    }

    private void AudioBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshing && player is not null) player.Volume = 0;
    }

    private void SpuBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing) return;
        refreshing = true;
        DelayBox.Text = (Selected(SpuBox) is { } track ? draftDelays.GetValueOrDefault(track.Id, track.DelayMs) : 0).ToString(CultureInfo.InvariantCulture);
        refreshing = false;
        if (player is not null) Activate(TrackKind.Subtitles, -1);
        DelayControls.IsEnabled = player is not null && pending is null && !working && Selected(SpuBox) is not null;
        UpdateApplyState();
    }

    private static string FormatTime(long ms)
    {
        var time = TimeSpan.FromMilliseconds(ms);
        return $"{(int)time.TotalHours:D2}:{time.Minutes:D2}:{time.Seconds:D2}";
    }

    private void PositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (refreshing || player?.IsSeekable != true) return;
        if (draggingPosition)
        {
            TimeLabel.Text = $"{FormatTime((long)e.NewValue)} / {FormatTime(Math.Max(0, player.Length))}";
            return;
        }

        // A click on the rail changes Value immediately but does not capture the mouse.
        // Commit that change (and keyboard changes) without waiting for a mouse-up event.
        restoreTime = 0;
        SeekTo((long)e.NewValue);
    }

    private void PositionSlider_DragStarted(object sender, DragStartedEventArgs e) => draggingPosition = true;

    private void PositionSlider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!draggingPosition) return;
        draggingPosition = false;
        if (!e.Canceled)
        {
            restoreTime = 0;
            SeekTo((long)PositionSlider.Value);
        }
    }

    private void SeekTo(long requestedPosition)
    {
        if (player is not { IsSeekable: true } currentPlayer) return;
        long duration = Math.Max(0, currentPlayer.Length);
        if (duration == 0) return;

        long position = Math.Clamp(requestedPosition, 0, duration);
        pendingSeek = new(position, Math.Max(0, currentPlayer.Time), DateTime.UtcNow);
        currentPlayer.Time = position;

        refreshing = true;
        PositionSlider.Value = Math.Min(position, PositionSlider.Maximum);
        TimeLabel.Text = $"{FormatTime(position)} / {FormatTime(duration)}";
        refreshing = false;
    }

    private long DisplayedPosition(long playbackPosition)
    {
        if (draggingPosition) return (long)PositionSlider.Value;
        if (pendingSeek is not { } seek) return playbackPosition;

        // VLC seeks asynchronously. Keep the requested position visible while its previous
        // timestamp is still being reported, then resume normal playback updates.
        var elapsed = DateTime.UtcNow - seek.Started;
        double tolerance = 1000 + (player?.IsPlaying == true ? elapsed.TotalMilliseconds : 0);
        bool reached = Math.Abs(playbackPosition - seek.Position) <= tolerance &&
            (Math.Abs(seek.Position - seek.PreviousPosition) <= 1000 || Math.Abs(playbackPosition - seek.Position) < Math.Abs(playbackPosition - seek.PreviousPosition));
        if (elapsed < TimeSpan.FromSeconds(5) && (elapsed < timer.Interval || !reached)) return seek.Position;

        pendingSeek = null;
        return playbackPosition;
    }

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (player != null && initialized && pending is null) player.Volume = (int)e.NewValue;
    }

    private void DelayBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (refreshing || player is null) return;
        messageUntil = DateTime.MinValue;
        if (Selected(SpuBox) is { } track)
        {
            if (int.TryParse(DelayBox.Text, out int value) && value != track.DelayMs)
                draftDelays[track.Id] = value;
            else
                draftDelays.Remove(track.Id);
        }
        UpdateDelay();
    }

    private void ChangeDelay(int delta)
    {
        if (Selected(SpuBox) is null) return;
        if (!int.TryParse(DelayBox.Text, out int oldDelay)) oldDelay = 0;
        DelayBox.Text = Math.Clamp((long)oldDelay + delta, int.MinValue, int.MaxValue).ToString(CultureInfo.InvariantCulture);
    }

    private void Decrease_Click(object sender, RoutedEventArgs e) => ChangeDelay(-100);
    private void Increase_Click(object sender, RoutedEventArgs e) => ChangeDelay(100);

    private void UpdateDelay()
    {
        UpdateApplyState();
        if (player is null) return;
        if (pending is not null || player.State is not (VLCState.Playing or VLCState.Paused)) return;
        if (Selected(SpuBox) is not { } track || ResolvedId(track) != player.Spu || player.Spu < 0)
        {
            if (DateTime.UtcNow >= messageUntil) StatusLabel.Text = "Select a subtitle track to check its timing." + PendingSummary();
            return;
        }
        if (!int.TryParse(DelayBox.Text, out int delay)) { StatusLabel.Text = "Enter a whole number of milliseconds."; return; }
        long microseconds = delay * 1000L;
        if (player.SpuDelay != microseconds && !player.SetSpuDelay(microseconds)) return;
        if (DateTime.UtcNow >= messageUntil)
            StatusLabel.Text = $"Subtitle delay: {delay} ms" + (draftDelays.Count == 0 ? " · saved to plan" : PendingSummary());
    }

    private string PendingSummary() => draftDelays.Count switch
    {
        0 => "",
        1 => " · 1 unsaved timing change",
        _ => $" · {draftDelays.Count} unsaved timing changes"
    };

    private void UpdateApplyState()
    {
        bool validDelay = Selected(SpuBox) is null || int.TryParse(DelayBox.Text, out _);
        ApplyButton.IsEnabled = validDelay && draftDelays.Count > 0;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!ApplyButton.IsEnabled) return;
        foreach (var track in allTracks.Where(track => track.Include && track.Kind == TrackKind.Subtitles))
            if (draftDelays.TryGetValue(track.Id, out int delay)) track.DelayMs = delay;
        draftDelays.Clear();
        UpdateApplyState();
        Notify("Subtitle timing saved to the output plan.");
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        closed = true;
        timer.Stop();
        lifetime.Cancel();
        try
        {
            player?.Stop();
            Video.MediaPlayer = null;
            player?.Dispose();
            media?.Dispose();
            vlc?.Dispose();
        }
        finally { if (!working) CleanupTemps(); }
    }

    private void CleanupTemps()
    {
        // Only paths created by this preview window are deleted. User media are never modified.
        foreach (string file in tempFiles)
        {
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
