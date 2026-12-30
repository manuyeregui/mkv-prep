using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using MkvPrep.Core;

namespace MkvPrep.App;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<Project> projects = [];
    private Project currentProject = new();
    private bool switchingProject;
    private ObservableCollection<PlannedTrack> tracks => currentProject.Tracks;
    private readonly ObservableCollection<QueueJob> jobs = [];
    private readonly ObservableCollection<JobStep> steps = [];
    private readonly ProfileStore profileStore = new();
    private readonly string dataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MkvPrep");
    private Toolchain tools = Toolchain.Detect();
    private TechnicalMetadataService? metadataService;
    private TechnicalMetadataService Metadata => metadataService ??= new TechnicalMetadataService(tools);
    private MediaInfo? source => currentProject.Source;
    private CancellationTokenSource? workCancellation;
    private QueueJob? activeJob;
    private ProcessingExecutionControl? executionControl;
    private ContextMenu? verificationMenu;
    private bool togglingAllTracks;
    private bool inspecting;
    private bool running;
    private bool stopQueue;
    private readonly Stopwatch elapsed = new();
    private readonly Stopwatch stageTime = new();
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private ProcessingProgress? lastProgress;
    private TimeSpan? etaAtProgress;
    private TimeSpan etaMeasuredAt;
    private double? etaPercent;
    private DeviceProfile? CurrentProfile => (ProfilesBox.SelectedItem as ProfileChoice)?.Profile;
    public static readonly DependencyProperty ActiveProfileProperty = DependencyProperty.Register(nameof(ActiveProfile), typeof(DeviceProfile), typeof(MainWindow));
    public DeviceProfile? ActiveProfile { get => (DeviceProfile?)GetValue(ActiveProfileProperty); private set => SetValue(ActiveProfileProperty, value); }

    public MainWindow()
    {
        InitializeComponent();
        projects.Add(currentProject);
        ProjectTabs.ItemsSource = projects;
        ProjectTabs.SelectedItem = currentProject;
        TracksGrid.ItemsSource = tracks;
        FilesGrid.ItemsSource = currentProject.Files;
        JobsGrid.ItemsSource = jobs;
        JobStages.ItemsSource = steps;
        LoadSettings();
        ReloadProfiles(null);
        clock.Tick += (_, _) => UpdateProgressText();
        Loaded += async (_, _) =>
        {
            await CheckToolsAsync();
            var input = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault();
            if (input is not null && File.Exists(input) && IsMatroska(input))
                await OpenFilesAsync([input], DropAction.AddCurrent);
        };
        RefreshControls();
    }

    private async Task CheckToolsAsync()
    {
        if (tools.Missing.Count > 0)
        {
            AppendLog("Missing tools: " + string.Join(", ", tools.Missing));
            StatusText.Text = "Configure the required tools from Tools";
            return;
        }
        try
        {
            foreach (var version in await tools.GetVersionsAsync()) AppendLog(version.Value);
        }
        catch (Exception ex) { AppendLog(ex.Message); }
    }

    private void LoadSettings()
    {
        try
        {
            var file = Path.Combine(dataFolder, "tools.json");
            if (File.Exists(file)) tools = JsonSerializer.Deserialize<Toolchain>(File.ReadAllText(file)) ?? tools;
        }
        catch (Exception ex) { AppendLog("Tool configuration: " + ex.Message); }
    }

    private async void ConfigureTools(object sender, RoutedEventArgs e)
    {
        var names = new[] { "FFmpeg", "FFprobe", "mkvmerge", "mkvextract", "Dolby Encoding Engine (optional)" };
        var paths = new[] { tools.Ffmpeg, tools.Ffprobe, tools.Mkvmerge, tools.Mkvextract, tools.DolbyEncodingEnginePath ?? "" };
        var dialog = new Window { Title = "External tools", Owner = this, Width = 690, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(20) };
        var entries = new TextBox[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            panel.Children.Add(new TextBlock { Text = names[i], Margin = new Thickness(0, 0, 0, 4), FontWeight = FontWeights.SemiBold });
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 13) };
            bool isDolby = i == 4;
            var entry = entries[i] = new TextBox { Text = paths[i] };
            if (isDolby) entry.ToolTip = "Select dee.exe from a complete installation with a valid Dolby license.";
            var browse = new Button { Content = "Browse…", Margin = new Thickness(7, 0, 0, 0) };
            browse.Click += (_, _) =>
            {
                var open = new OpenFileDialog { Filter = isDolby ? "Dolby Encoding Engine (dee.exe)|dee.exe" : "Executables (*.exe)|*.exe" };
                if (open.ShowDialog(dialog) == true) entry.Text = open.FileName;
            };
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse); row.Children.Add(entry); panel.Children.Add(row);
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var detect = new Button { Content = "Detect again" };
        detect.Click += (_, _) =>
        {
            var found = Toolchain.Detect();
            entries[0].Text = found.Ffmpeg; entries[1].Text = found.Ffprobe;
            entries[2].Text = found.Mkvmerge; entries[3].Text = found.Mkvextract;
        };
        var save = new Button { Content = "Save", IsDefault = true };
        save.SetResourceReference(StyleProperty, "Primary");
        save.Click += (_, _) =>
        {
            string dolbyPath = entries[4].Text.Trim();
            if (dolbyPath.Length > 0 && DolbyEncodingEngine.ConfigurationError(dolbyPath) is string problem)
            {
                MessageBox.Show(dialog, problem);
                return;
            }
            dialog.DialogResult = true;
        };
        actions.Children.Add(detect); actions.Children.Add(save); panel.Children.Add(actions);
        dialog.Content = panel;
        if (dialog.ShowDialog() != true) return;
        tools = new Toolchain(entries[0].Text.Trim(), entries[1].Text.Trim(), entries[2].Text.Trim(), entries[3].Text.Trim())
        {
            DolbyEncodingEnginePath = entries[4].Text.Trim()
        };
        metadataService = null;
        try
        {
            Directory.CreateDirectory(dataFolder);
            File.WriteAllText(Path.Combine(dataFolder, "tools.json"), JsonSerializer.Serialize(tools));
            await CheckToolsAsync();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void OpenFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Matroska and WebM (*.mkv;*.webm)|*.mkv;*.webm", Title = "Open source files", Multiselect = true };
        if (dialog.ShowDialog(this) == true)
            await OpenFilesAsync(dialog.FileNames, dialog.FileNames.Length > 1 ? ChooseDropAction(dialog.FileNames.Length) :
                projects.Contains(currentProject) && source is null ? DropAction.AddCurrent : DropAction.NewCombined);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (inspecting || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        paths = paths.Where(File.Exists).ToArray();
        if (paths.Length == 0) return;
        e.Handled = true;
        if (paths.Any(IsMatroska))
            await OpenFilesAsync(paths, paths.Length == 1 && source is null && projects.Contains(currentProject)
                ? DropAction.AddCurrent : ChooseDropAction(paths.Length));
        else if (source is not null)
            await ImportAsync(paths);
        else PromptSource();
    }

    private static bool IsMatroska(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mkv" or ".webm";

    private enum DropAction { Cancel, AddCurrent, NewCombined, NewSeparate }

    private DropAction ChooseDropAction(int count)
    {
        var dialog = new Window
        {
            Owner = this, Title = "Add media files", Width = 560, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize
        };
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = "Add media files", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(new TextBlock { Text = $"How should the selected {(count == 1 ? "file" : $"{count} files")} be added?", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) });
        bool hasProject = projects.Contains(currentProject);
        bool useEmptyProject = hasProject && source is null;
        var add = new RadioButton { Content = "Add as source files to the current multiplex project", IsEnabled = hasProject, IsChecked = useEmptyProject, Margin = new Thickness(0, 0, 0, 12), GroupName = "drop" };
        var combined = new RadioButton { Content = "Create a new multiplex project and add all files", IsChecked = !useEmptyProject, Margin = new Thickness(0, 0, 0, 12), GroupName = "drop" };
        var separate = new RadioButton { Content = "Create a separate multiplex project for each file", Margin = new Thickness(0, 0, 0, 20), GroupName = "drop" };
        panel.Children.Add(add); panel.Children.Add(combined); panel.Children.Add(separate);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var accept = new Button { Content = "Add files", IsDefault = true, Margin = new Thickness(0) };
        accept.SetResourceReference(StyleProperty, "Primary");
        accept.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(accept); panel.Children.Add(buttons);
        dialog.Content = panel;
        if (dialog.ShowDialog() != true) return DropAction.Cancel;
        return add.IsChecked == true ? DropAction.AddCurrent : separate.IsChecked == true ? DropAction.NewSeparate : DropAction.NewCombined;
    }

    private async Task OpenFilesAsync(IEnumerable<string> files, DropAction action)
    {
        if (inspecting || action == DropAction.Cancel) return;
        ShowProjects();
        var paths = files.ToArray();
        if (action == DropAction.AddCurrent && source is not null) { await ImportAsync(paths); return; }
        if (!CommitTrackEdits()) return;
        CaptureCurrentProject();
        try
        {
            inspecting = true; RefreshControls();
            if (!running) SetIdleStatus("Inspecting", "Inspecting source files…");
            bool failed = false;
            if (action == DropAction.NewSeparate)
            {
                foreach (var file in paths)
                {
                    try { await OpenProjectAsync(file, []); }
                    catch (Exception ex) { failed = true; ShowError(ex); }
                }
            }
            else
            {
                var primary = paths.FirstOrDefault(IsMatroska);
                if (primary is not null)
                    await OpenProjectAsync(primary, paths.Where(p => !string.Equals(p, primary, StringComparison.OrdinalIgnoreCase)),
                        action == DropAction.AddCurrent && projects.Contains(currentProject) ? currentProject : null);
            }
            if (!running) SetIdleStatus(failed ? "Failed" : "", failed ? "Some source files could not be opened" : "Source inspection complete");
        }
        catch (Exception ex) { if (!running) SetIdleStatus("Failed", ex.Message); ShowError(ex); }
        finally { inspecting = false; RefreshControls(); }
    }

    private async Task OpenProjectAsync(string file, IEnumerable<string> externalFiles, Project? target = null)
    {
        if (!IsMatroska(file)) throw new InvalidOperationException($"A new multiplex project requires an MKV or WebM source. To add {Path.GetFileName(file)}, import it into an existing project.");
        var media = await new InspectionService(tools).InspectAsync(file, CancellationToken.None);
        CaptureCurrentProject();
        var project = target ?? new Project();
        project.Source = media;
        project.Files.Add(new SourceFileRow(media));
        project.Destination = Path.Combine(Path.GetDirectoryName(media.Path)!, Path.GetFileNameWithoutExtension(media.Path) + " - prepared.mkv");
        foreach (var info in media.Tracks) AddProjectTrack(project, PlannedTrack.Original(info));
        switchingProject = true;
        if (target is null) projects.Add(project);
        ProjectTabs.SelectedItem = project;
        switchingProject = false;
        ActivateProject(project);
        ShowProjects();
        AppendLog($"Source: {media.Path} ({project.Tracks.Count} tracks)");
        foreach (string warning in media.Warnings) AppendLog(warning);
        await ImportTracksIntoProjectAsync(project, externalFiles);
    }

    private void CaptureCurrentProject()
    {
        if (DestinationBox is null || !projects.Contains(currentProject)) return;
        currentProject.Destination = DestinationBox.Text;
        currentProject.KeepChapters = KeepChapters.IsChecked == true;
        currentProject.KeepAttachments = KeepAttachments.IsChecked == true;
        currentProject.KeepTags = KeepTags.IsChecked == true;
        currentProject.Verification = SelectedVerification;
        currentProject.ProfileId = CurrentProfile?.Id;
        currentProject.SelectedTrack = TracksGrid.SelectedItem as PlannedTrack;
        currentProject.WorkspaceIndex = WorkspaceTabs.SelectedIndex;
    }

    private void ActivateProject(Project project)
    {
        currentProject = project;
        TracksGrid.ItemsSource = project.Tracks;
        FilesGrid.ItemsSource = project.Files;
        ResetTableWidths(TracksGrid);
        ResetTableWidths(FilesGrid);
        var media = project.Source;
        UpdateSourceSummary();
        KeepChapters.Content = media is null ? "Keep chapters" : $"Keep chapters ({media.ChapterCount})";
        KeepAttachments.Content = media is null ? "Keep attachments" : $"Keep attachments ({media.Attachments.Count})";
        KeepAttachments.ToolTip = media is null ? null : string.Join(Environment.NewLine, media.Attachments.Select(a => $"{a.Name} ({a.ContentType})"));
        KeepChapters.IsChecked = project.KeepChapters;
        KeepAttachments.IsChecked = project.KeepAttachments;
        KeepTags.IsChecked = project.KeepTags;
        DestinationBox.Text = project.Destination;
        VerificationBox.SelectedIndex = (int)project.Verification;
        RefreshIncludeAll();
        ReloadProfiles(project.ProfileId);
        TracksGrid.SelectedItem = project.SelectedTrack ?? project.Tracks.FirstOrDefault();
        if (TracksGrid.SelectedItem is PlannedTrack selected) TracksGrid.ScrollIntoView(selected);
        WorkspaceTabs.SelectedIndex = project.WorkspaceIndex;
        UpdateTrackDetails(); UpdateCompatibility(); RefreshControls();
    }

    private static void ResetTableWidths(DataGrid grid)
    {
        foreach (var column in grid.Columns.Where(column => column.Width.IsAuto))
            column.Width = DataGridLength.Auto;
    }

    private void ProjectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (switchingProject || e.Source != ProjectTabs || ProjectTabs.SelectedItem is not Project project || ReferenceEquals(project, currentProject)) return;
        if (!CommitTrackEdits())
        {
            switchingProject = true; ProjectTabs.SelectedItem = currentProject; switchingProject = false;
            return;
        }
        CaptureCurrentProject(); ActivateProject(project);
    }

    private void CloseProject(object sender, RoutedEventArgs e)
    {
        if (inspecting || sender is not FrameworkElement { DataContext: Project project }) return;
        e.Handled = true;
        bool selected = ReferenceEquals(project, currentProject);
        switchingProject = true;
        foreach (var track in project.Tracks) track.PropertyChanged -= TrackChanged;
        int nearest = Math.Max(0, projects.IndexOf(project) - 1);
        projects.Remove(project);
        var next = projects.Count == 0 ? null : selected ? projects[nearest] : currentProject;
        ProjectTabs.SelectedItem = next;
        switchingProject = false;
        if (selected) ActivateProject(next ?? new Project());
        ShowProjects();
    }

    private void NewProject(object sender, RoutedEventArgs e)
    {
        if (inspecting || !CommitTrackEdits()) return;
        CaptureCurrentProject();
        var project = new Project();
        switchingProject = true;
        projects.Add(project);
        ProjectTabs.SelectedItem = project;
        switchingProject = false;
        ActivateProject(project);
        ShowProjects();
        ProjectStrip.ScrollToRightEnd();
    }

    private void ToggleQueueView(object sender, RoutedEventArgs e)
    {
        if (GlobalQueueTabs.Visibility == Visibility.Visible) { ShowProjects(); return; }
        if (!CommitTrackEdits()) return;
        CaptureCurrentProject();
        ProjectStrip.Visibility = SourceCard.Visibility = WorkspaceTabs.Visibility = EmptyProjects.Visibility = Visibility.Collapsed;
        QueueNavigation.Visibility = GlobalQueueTabs.Visibility = Visibility.Visible;
        QueueViewButton.Content = "Back to projects";
        GlobalQueueTabs.SelectedIndex = 0;
        if (activeJob is not null) JobsGrid.SelectedItem = activeJob;
        UpdateQueueButtons();
    }

    private void ShowProjects()
    {
        ProjectStrip.Visibility = Visibility.Visible;
        SourceCard.Visibility = WorkspaceTabs.Visibility = projects.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyProjects.Visibility = projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueNavigation.Visibility = GlobalQueueTabs.Visibility = Visibility.Collapsed;
        QueueViewButton.Content = "Job queue";
    }

    private void AddTrack(PlannedTrack track, int? index = null)
    {
        AddProjectTrack(currentProject, track, index);
    }

    private void AddProjectTrack(Project project, PlannedTrack track, int? index = null)
    {
        if (track.DisplayId is null || project.Tracks.Any(t => t.DisplayId == track.DisplayId))
        {
            var used = project.Tracks.Select(t => t.DisplayId ?? t.MkvId).ToHashSet();
            track.DisplayId = track.Origin != TrackOrigin.DerivedAudio && track.MkvId >= 0 && !used.Contains(track.MkvId)
                ? track.MkvId : used.Count == 0 ? 0 : used.Max() + 1;
        }
        track.PropertyChanged += TrackChanged;
        int groupStart = project.Tracks.TakeWhile(t => (int)t.Kind < (int)track.Kind).Count();
        int groupEnd = project.Tracks.TakeWhile(t => (int)t.Kind <= (int)track.Kind).Count();
        project.Tracks.Insert(index is int position ? Math.Clamp(position, groupStart, groupEnd) : groupEnd, track);
        if (ReferenceEquals(project, currentProject)) RefreshIncludeAll();
    }

    private async void ImportTracks(object sender, RoutedEventArgs e)
    {
        if (source is null) { PromptSource(); return; }
        var dialog = new OpenFileDialog { Filter = "Media files|*.mkv;*.mka;*.mks;*.mp4;*.mov;*.avi;*.webm;*.ts;*.m2ts;*.h264;*.h265;*.hevc;*.srt;*.ass;*.ssa;*.sup;*.vtt;*.sub;*.idx;*.aac;*.m4a;*.ac3;*.eac3;*.ec3;*.dts;*.flac;*.mp3;*.wav;*.ogg;*.opus;*.thd;*.mlp;*.mp2;*.caf;*.ivf|All files (*.*)|*.*", Multiselect = true, Title = "Import file" };
        if (dialog.ShowDialog(this) == true) await ImportAsync(dialog.FileNames);
    }

    private async Task ImportAsync(IEnumerable<string> paths)
    {
        if (source is null || inspecting) return;
        inspecting = true; RefreshControls();
        try { await ImportTracksIntoProjectAsync(currentProject, paths); }
        finally { inspecting = false; RefreshControls(); }
    }

    private async Task ImportTracksIntoProjectAsync(Project project, IEnumerable<string> paths)
    {
        var inspector = new InspectionService(tools);
        foreach (var path in paths)
        {
            try
            {
                var media = await inspector.InspectExternalMediaAsync(path, CancellationToken.None);
                bool isSrt = Path.GetExtension(path).Equals(".srt", StringComparison.OrdinalIgnoreCase);
                foreach (var info in media.Tracks)
                {
                    var track = isSrt ? PlannedTrack.Imported(info) : PlannedTrack.External(info);
                    AddProjectTrack(project, track);
                    TracksGrid.SelectedItem = track;
                }
                if (!project.Files.Any(file => string.Equals(file.FilePath, media.Path, StringComparison.OrdinalIgnoreCase)))
                    project.Files.Add(new SourceFileRow(media));
                AppendLog("Imported tracks: " + path);
            }
            catch (Exception ex) { ShowError(ex); }
        }
        UpdateCompatibility();
        if (ReferenceEquals(project, currentProject)) { UpdateSourceSummary(); }
    }

    private void UpdateSourceSummary()
    {
        if (source is not { } media)
        {
            SourceTitle.Text = "Open or drop an MKV file";
            SourceDetails.Text = "Tracks will appear after analysis.";
            SourcePath.Text = "";
            SourcePath.ToolTip = null;
            return;
        }
        var files = currentProject.Files;
        SourceTitle.Text = files.Count > 1 ? $"{files.Count} input files" : Path.GetFileName(media.Path);
        SourcePath.Text = files.Count > 1 ? string.Join(" · ", files.Select(file => file.FileName)) : media.Path;
        SourcePath.ToolTip = string.Join(Environment.NewLine, files.Select(file => file.FilePath));
        if (files.Count > 1)
        {
            SourceDetails.Text = $"{FormatSize(files.Sum(file => file.SizeBytes))} · {files.Sum(file => file.TrackCount)} tracks";
            return;
        }
        var video = media.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Video);
        var parts = new List<string> { FormatSize(media.SizeBytes), media.Duration?.ToString(@"hh\:mm\:ss") ?? "Unknown duration" };
        parts.Add(video is null ? "No video" : $"{video.Width} × {video.Height} · {video.CodecLabel}");
        if (!string.IsNullOrWhiteSpace(media.Hdr)) parts.Add(media.Hdr);
        SourceDetails.Text = string.Join(" · ", parts);
    }

    private void GenerateAudio(object sender, RoutedEventArgs e)
    {
        if (!CommitTrackEdits()) return;
        var candidates = tracks.Where(IsAudioSource).ToArray();
        if (candidates.Length == 0) return;
        var selected = TracksGrid.SelectedItem as PlannedTrack;
        if (selected is { Origin: TrackOrigin.DerivedAudio } generated)
            selected = candidates.FirstOrDefault(track => track.DisplayId == generated.GeneratedFromDisplayId && track.Source == generated.Source)
                ?? candidates.FirstOrDefault(track => track.Source == generated.Source);
        var dialog = new AudioWindow(candidates, selected, CreateGeneratedTrack, tools) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.GeneratedTrack is { } derived && dialog.SelectedSource is { } original)
        {
            AddTrack(derived, tracks.IndexOf(original) + 1);
            TracksGrid.SelectedItem = derived;
            UpdateCompatibility();
        }
    }

    private static bool IsAudioSource(PlannedTrack track) => track.Kind == TrackKind.Audio && track.Origin != TrackOrigin.DerivedAudio;

    private PlannedTrack CreateGeneratedTrack(PlannedTrack original)
    {
        var derived = PlannedTrack.Derived(original.Source);
        derived.GeneratedFromDisplayId = original.DisplayId ?? original.MkvId;
        derived.Language = original.Language;
        if (CurrentProfile is { } profile)
        {
            derived.AudioCodec = profile.PreferredAudioCodec ?? derived.AudioCodec;
            derived.AudioBitrateKbps = profile.PreferredAudioBitrateKbps ?? derived.AudioBitrateKbps;
            derived.AudioChannels = profile.PreferredAudioChannels;
        }
        return derived;
    }

    private void OpenTrackMenu(object sender, ContextMenuEventArgs e)
    {
        if (sender is not DataGridRow { Item: PlannedTrack track, ContextMenu: { } menu } || inspecting || !CommitTrackEdits())
        {
            e.Handled = true;
            return;
        }
        TracksGrid.SelectedItem = track;
        menu.SetResourceReference(BackgroundProperty, "Surface");
        menu.SetResourceReference(ForegroundProperty, "Ink");
        menu.Items.Clear();
        Add("Generate audio track…", GenerateAudio, track.Kind == TrackKind.Audio && tracks.Any(IsAudioSource));
        Add("Edit…", EditAudio, track.Origin == TrackOrigin.DerivedAudio);
        Add("Export track…", ExportTrack, TrackExportFormats.Extension(track) is not null);
        Add("Export Atmos master…", ExportAtmosMaster, track.Origin != TrackOrigin.DerivedAudio &&
            AtmosMasterExporter.IsAvailable && AtmosMasterExporter.SupportsSource(track.Source));
        menu.Items.Add(new Separator());
        Add("Move up", MoveUp, CanMoveTrack(-1));
        Add("Move down", MoveDown, CanMoveTrack(1));

        void Add(string header, RoutedEventHandler handler, bool enabled)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += handler;
            menu.Items.Add(item);
        }
    }

    private async void ExportTrack(object sender, RoutedEventArgs e)
    {
        if (source is not { } projectSource || TracksGrid.SelectedItem is not PlannedTrack selected || !CommitTrackEdits() ||
            TrackExportFormats.Extension(selected) is not { } extension) return;

        var dialog = new SaveFileDialog
        {
            Title = "Export track", AddExtension = true, OverwritePrompt = false,
            FileName = $"{Path.GetFileNameWithoutExtension(selected.SourceFileName)} - track {selected.DisplayId ?? selected.MkvId}",
            InitialDirectory = Path.GetDirectoryName(selected.SourcePath),
            DefaultExt = extension,
            Filter = $"Track file (*{extension})|*{extension}"
        };
        if (dialog.ShowDialog(this) != true) return;

        var track = selected.Snapshot();
        track.Include = true;
        var plan = new OutputPlan(projectSource, [track], dialog.FileName, KeepChapters: false, KeepAttachments: false, KeepTags: false,
            Verification: VerificationMode.None) { ExportTrack = true };
        if (ValidateForQueue(plan) is not null) await QueuePlanAsync(plan);
    }

    private void ExportAtmosMaster(object sender, RoutedEventArgs e)
    {
        if (TracksGrid.SelectedItem is not PlannedTrack track || track.Origin == TrackOrigin.DerivedAudio ||
            !AtmosMasterExporter.SupportsSource(track.Source) || !AtmosMasterExporter.IsAvailable)
            return;

        var folder = new OpenFolderDialog { Title = "Choose where to save the Atmos master folder" };
        if (folder.ShowDialog(this) != true) return;
        string name = Path.GetFileNameWithoutExtension(track.SourcePath) + $" - Atmos master (track {track.DisplayId ?? track.MkvId})";
        string destination = Path.Combine(folder.FolderName, name);
        for (int number = 2; Directory.Exists(destination) || File.Exists(destination); number++)
            destination = Path.Combine(folder.FolderName, $"{name} ({number})");

        using var cancel = new CancellationTokenSource();
        var dialog = new Window
        {
            Owner = this, Title = "Export Atmos master", Width = 460, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(22) };
        var status = new TextBlock
        {
            Text = "Exporting the selected TrueHD Atmos track as a Dolby Atmos Master Format file set…",
            TextWrapping = TextWrapping.Wrap
        };
        panel.Children.Add(status);
        var bar = new ProgressBar { IsIndeterminate = true, Maximum = 100, Height = 6, Margin = new Thickness(0, 12, 0, 0) };
        bar.SetResourceReference(ProgressBar.ForegroundProperty, "Accent");
        panel.Children.Add(bar);
        var cancelButton = new Button
        {
            Content = "Cancel", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0)
        };
        cancelButton.Click += (_, _) => dialog.Close();
        panel.Children.Add(cancelButton);
        dialog.Content = panel;

        bool finished = false, exported = false;
        Exception? failure = null;
        dialog.Closing += (_, closing) =>
        {
            if (finished) return;
            closing.Cancel = true;
            if (cancel.IsCancellationRequested) return;
            cancel.Cancel();
            status.Text = "Canceling the export…";
            cancelButton.IsEnabled = false;
        };
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                var progress = new Progress<ProcessingProgress>(value =>
                {
                    if (finished || cancel.IsCancellationRequested) return;
                    bar.IsIndeterminate = value.Percent is null;
                    bar.Value = value.Percent ?? 0;
                    string detail = ProgressDetail(value);
                    status.Text = value.Percent is double percent ? $"{Math.Floor(percent):0}% · {detail}" : detail;
                });
                await AtmosMasterExporter.ExportAsync(tools, track.Source, destination, cancel.Token, progress);
                exported = true;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex) { failure = ex; }
            finally
            {
                finished = true;
                dialog.Close();
            }
        };
        dialog.ShowDialog();
        if (failure is not null) { ShowError(failure); return; }
        if (exported)
        {
            AppendLog($"Atmos master exported to {destination}");
            MessageBox.Show(this, $"Open the .atmos file in the exported folder with a licensed encoder. Keep all three files together.\n\n{destination}",
                "Atmos master exported", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void EditAudio(object sender, RoutedEventArgs e)
    {
        if (TracksGrid.SelectedItem is PlannedTrack { Origin: TrackOrigin.DerivedAudio } track)
        {
            new AudioWindow(track, tools) { Owner = this }.ShowDialog();
            UpdateCompatibility();
        }
        else MessageBox.Show(this, "Select a generated audio track.", "Edit audio");
    }

    private void TrackSelected(object sender, SelectionChangedEventArgs e) => UpdateTrackDetails();
    private void TrackEdited(object sender, DataGridCellEditEndingEventArgs e) => Dispatcher.BeginInvoke(UpdateCompatibility);

    private void ShowTrackInformation(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PlannedTrack track }) return;
        var title = string.IsNullOrWhiteSpace(track.Name) ? $"Track {track.DisplayId ?? track.MkvId} · {track.CodecLabel}" : track.Name;
        new TechnicalInfoWindow(title, token => Metadata.GetTrackAsync(track.Snapshot(), token)) { Owner = this }.ShowDialog();
    }

    private void ShowFileInformation(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SourceFileRow file }) return;
        new TechnicalInfoWindow(file.FileName, token => Metadata.GetFileAsync(file.Media, token)) { Owner = this }.ShowDialog();
    }

    private void ChooseTrackLanguage(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PlannedTrack track }) return;
        TracksGrid.SelectedItem = track;
        var picker = new LanguagePickerWindow(track.Language) { Owner = this };
        if (picker.ShowDialog() == true) track.Language = picker.SelectedLanguage;
    }
    private void TrackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (togglingAllTracks || sender is PlannedTrack changed && !tracks.Contains(changed)) return;
        if (e.PropertyName == nameof(PlannedTrack.Include)) RefreshIncludeAll();
        UpdateTrackDetails(); UpdateCompatibility();
    }

    private void RefreshIncludeAll()
    {
        IncludeAllTracks.IsEnabled = tracks.Count > 0;
        IncludeAllTracks.IsChecked = tracks.Count == 0 || tracks.All(track => !track.Include) ? false
            : tracks.All(track => track.Include) ? true : null;
    }

    private void ToggleAllTracks(object sender, RoutedEventArgs e)
    {
        bool include = tracks.Any(track => !track.Include);
        togglingAllTracks = true;
        try { foreach (var track in tracks) track.Include = include; }
        finally { togglingAllTracks = false; }
        RefreshIncludeAll();
        UpdateTrackDetails(); UpdateCompatibility();
    }

    private void UpdateTrackDetails()
    {
        if (TrackDetails is null || TrackCompatibility is null) return;
        UpdateTrackButtons();
        if (TracksGrid.SelectedItem is not PlannedTrack track)
        {
            TrackDetails.Text = "Select a track to view its technical details."; TrackCompatibility.Text = ""; return;
        }
        TrackDetails.Text = $"{track.CodecLabel} · Track {track.DisplayId ?? track.MkvId}" +
            (track.Origin == TrackOrigin.DerivedAudio ? $" · Generated from track {track.GeneratedFromDisplayId ?? track.MkvId}" : $" · Source ID {track.MkvId}") +
            $" · Stream FFmpeg {track.Source.StreamIndex?.ToString() ?? "unidentified"} · {track.Technical}" +
            (track.Bitrate is long bitrate ? $" · {bitrate / 1000} kbps" : "") +
            $" · {track.SourceFileName}";
        TrackDetails.ToolTip = $"{track.SourcePath}\nSource codec ID: {track.Source.CodecId}" +
            (string.IsNullOrWhiteSpace(track.Source.MappingNote) ? "" : $"\n{track.Source.MappingNote}");
        var compatibility = CompatibilityEvaluator.ForTrack(CurrentProfile, track);
        TrackCompatibility.Text = $"Compatibility: {StatusLabel(compatibility)}";
        TrackCompatibility.SetResourceReference(TextBlock.ForegroundProperty, compatibility switch
        {
            CompatibilityStatus.Compatible => "GeneratedBadgeText",
            CompatibilityStatus.Incompatible => "Error",
            _ => "Muted"
        });
    }

    private void MoveUp(object sender, RoutedEventArgs e) => MoveTrack(-1);
    private void MoveDown(object sender, RoutedEventArgs e) => MoveTrack(1);
    private bool CanMoveTrack(int delta)
    {
        int index = TracksGrid.SelectedIndex, destination = index + delta;
        return index >= 0 && destination >= 0 && destination < tracks.Count && tracks[index].Kind == tracks[destination].Kind;
    }

    private void MoveTrack(int delta)
    {
        if (!CanMoveTrack(delta)) return;
        int index = TracksGrid.SelectedIndex;
        var chosen = tracks[index]; tracks.Move(index, index + delta); TracksGrid.SelectedItem = chosen;
    }

    private void RestoreAllTracks(object sender, RoutedEventArgs e)
    {
        if (tracks.Count == 0 || !CommitTrackEdits() || MessageBox.Show(this,
            "Restore the default settings for every track in this project? All tracks will be included, and their names, languages, flags, delays, and generated audio settings will be reset.",
            "Restore all tracks", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        foreach (var track in tracks) track.Restore();
        RefreshIncludeAll();
        UpdateCompatibility();
    }

    private void ReloadProfiles(Guid? selected)
    {
        try
        {
            var choices = new List<ProfileChoice> { new("No profile", null) };
            choices.AddRange(profileStore.Load().Select(p => new ProfileChoice(p.Name, p)));
            ProfilesBox.ItemsSource = choices;
            ProfilesBox.SelectedItem = choices.FirstOrDefault(p => p.Profile?.Id == selected) ?? choices[0];
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void EditProfiles(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ProfileWindow(profileStore, CurrentProfile) { Owner = this };
            if (dialog.ShowDialog() == true) ReloadProfiles(dialog.SelectedProfile?.Id);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        ActiveProfile = CurrentProfile;
        UpdateCompatibility(); UpdateTrackDetails();
    }

    private void UpdateCompatibility()
    {
        if (CompatibilityText is null) return;
        if (source is null) { CompatibilityText.Text = "Open a movie to analyze compatibility."; return; }
        var summary = CompatibilityEvaluator.Evaluate(CurrentProfile, tracks);
        if (CurrentProfile is null) { CompatibilityText.Text = summary.Description; return; }
        CompatibilityText.Text = $"{summary.Scenario} · {summary.Description}";
        CompatibilityText.Inlines.Add(new LineBreak());
        AppendCompatibilityIcon("Audio", summary.Audio);
        CompatibilityText.Inlines.Add(new Run(" · "));
        AppendCompatibilityIcon("Subtitles", summary.Subtitles);
        CompatibilityText.Inlines.Add(new Run(" · "));
        AppendCompatibilityIcon("Video", summary.Video);
    }

    private void AppendCompatibilityIcon(string label, CompatibilityStatus status)
    {
        CompatibilityText.Inlines.Add(new Run($"{label} "));
        var icon = new ContentControl { Content = status, ToolTip = status.ToString() };
        icon.SetResourceReference(ContentControl.ContentTemplateProperty, "ProfileCompatibilityIcon");
        System.Windows.Automation.AutomationProperties.SetName(icon, status.ToString());
        CompatibilityText.Inlines.Add(new InlineUIContainer(icon) { BaselineAlignment = BaselineAlignment.Center });
    }

    private static string StatusLabel(CompatibilityStatus status) => status switch
    {
        CompatibilityStatus.Compatible => "Compatible according to profile", CompatibilityStatus.Incompatible => "Incompatible according to profile", _ => "Unknown"
    };

    private void Preview(object sender, RoutedEventArgs e)
    {
        if (source is null) { PromptSource(); return; }
        try { new PreviewWindow(source.Path, tracks.ToArray(), tools) { Owner = this }.ShowDialog(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ChooseDestination(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "MKV (*.mkv)|*.mkv", DefaultExt = ".mkv", OverwritePrompt = false, FileName = Path.GetFileName(DestinationBox.Text) };
        var folder = Path.GetDirectoryName(DestinationBox.Text);
        if (Directory.Exists(folder)) dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(this) == true) DestinationBox.Text = dialog.FileName;
    }

    private bool CommitTrackEdits()
    {
        if (!TracksGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !TracksGrid.CommitEdit(DataGridEditingUnit.Row, true))
        {
            MessageBox.Show(this, "Correct the values in the track list before continuing.", "Output plan"); return false;
        }
        return true;
    }

    private OutputPlan? ConfirmPlan()
    {
        if (source is null) { PromptSource(); return null; }
        if (!CommitTrackEdits()) return null;
        var plan = new OutputPlan(source, tracks.ToArray(), DestinationBox.Text.Trim(), KeepChapters.IsChecked == true,
            KeepAttachments.IsChecked == true, KeepTags.IsChecked == true,
            SelectedVerification).Snapshot();
        var validation = ValidateForQueue(plan);
        return validation is not null && ShowPlan(plan, validation, true) ? plan : null;
    }

    private PlanValidation? ValidateForQueue(OutputPlan plan)
    {
        var validation = ProcessingService.ValidateForLiveExecution(plan, tools);
        if (!validation.IsValid)
        {
            MessageBox.Show(this, string.Join("\n", validation.Errors), "Review plan", MessageBoxButton.OK, MessageBoxImage.Warning); return null;
        }
        if (jobs.Any(job => (ReferenceEquals(job, activeJob) || job.State == "Pending") &&
            string.Equals(Path.GetFullPath(job.Destination), Path.GetFullPath(plan.DestinationPath), StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "A running or pending job already uses this output path. Choose a different destination.", "Review plan", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        return validation;
    }

    private bool ShowPlan(OutputPlan plan, PlanValidation validation, bool confirm)
    {
        var content = new List<string> { plan.DestinationPath, "", $"Estimated required space: {FormatSize(validation.EstimatedBytes)}", $"Verification: {VerificationLabel(plan.Verification)}", "", "Output tracks (in order)" };
        content.AddRange(plan.Tracks.Where(t => t.Include).Select(t => $"Track {t.DisplayId ?? t.MkvId}: {t.CodecLabel} · {t.Language} · {t.Name} · {t.OriginLabel}" + (t.Origin == TrackOrigin.DerivedAudio ? $" from track {t.GeneratedFromDisplayId ?? t.MkvId}" : "") + (t.DelayMs == 0 ? "" : $" · {t.DelayMs:+#;-#} ms")));
        content.AddRange(new[] { "", "Excluded tracks", string.Join("\n", plan.Tracks.Where(t => !t.Include).Select(t => $"• {t.CodecLabel} · {t.Language} · {t.Name}")), "", $"Chapters: {(plan.KeepChapters ? "keep" : "omit")} · Attachments: {(plan.KeepAttachments ? "keep" : "omit")} · Tags: {(plan.KeepTags ? "keep" : "omit")}" });
        if (validation.Warnings.Count > 0) content.AddRange(new[] { "", "Review", string.Join("\n", validation.Warnings.Select(w => "• " + w)) });
        var dialog = new Window { Owner = this, Title = "Job summary", Width = 660, Height = 550, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin = new Thickness(18) };
        var experimentalWarnings = new List<string>();
        if (plan.Tracks.Any(t => t.Include && t.UsesExperimentalJocEncoder))
            experimentalWarnings.Add(ExperimentalJocEncoder.Warning);
        if (plan.Tracks.Any(t => t.Include && t.UsesExperimentalAudioEncoder))
            experimentalWarnings.Add("Experimental E-AC3 7.1 selected. Verify playback on your device, including channel mapping and synchronization.");
        foreach (string warning in experimentalWarnings)
        {
            var experimental = new TextBlock
            {
                Text = warning,
                TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12)
            };
            experimental.SetResourceReference(TextBlock.ForegroundProperty, "ExperimentalText");
            DockPanel.SetDock(experimental, Dock.Top);
            panel.Children.Add(experimental);
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = confirm ? "Back" : "Close", IsCancel = true };
        actions.Children.Add(cancel);
        if (confirm)
        {
            var proceed = new Button { Content = "Confirm plan", IsDefault = true };
            proceed.SetResourceReference(StyleProperty, "Primary");
            proceed.Click += (_, _) => dialog.DialogResult = true;
            actions.Children.Add(proceed);
        }
        DockPanel.SetDock(actions, Dock.Bottom); panel.Children.Add(actions);
        panel.Children.Add(new TextBox { Text = string.Join("\n", content), TextWrapping = TextWrapping.Wrap, IsReadOnly = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(14), VerticalContentAlignment = VerticalAlignment.Top });
        dialog.Content = panel;
        return dialog.ShowDialog() == true;
    }

    private void ShowVerificationInfo(object sender, RoutedEventArgs e)
    {
        var dialog = new Window { Owner = this, Title = "Verification modes", Width = 600, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Output verification", FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        var descriptions = new[]
        {
            ("Full — packet integrity", "After multiplexing, compares preserved tracks with their source packets, including payloads, timing and metadata. Rereading the files can take considerably longer. It can identify discrepancies in packet counts, timestamps or content."),
            ("Quick — metadata only", "After multiplexing, checks the output structure, expected tracks, codecs and metadata. It takes less time because the complete compressed packet comparison is skipped."),
            ("None — skip verification", "Publishes the output after a successful copy or multiplex without running a separate verification pass."),
            ("If a discrepancy is found", "A container may represent timestamps or packet boundaries differently. A discrepancy is recorded in the log. When multiplexing succeeds but verification fails, the completed file is retained with an (unverified) filename so you can inspect it."),
            ("Changing the active job", "Open the menu on the Verifying stage to see the selected mode. You can change it until verification begins or the job finishes.")
        };
        foreach (var (title, description) in descriptions)
        {
            panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 5) });
            var body = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            body.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(body);
        }
        var close = new Button { Content = "Close", IsCancel = true, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0) };
        close.Click += (_, _) => dialog.Close();
        panel.Children.Add(close);
        dialog.Content = panel; dialog.ShowDialog();
    }

    private async void ProcessOrQueue(object sender, RoutedEventArgs e)
    {
        var plan = ConfirmPlan();
        if (plan is not null) await QueuePlanAsync(plan);
    }

    private async Task QueuePlanAsync(OutputPlan plan)
    {
        var job = new QueueJob(plan); jobs.Add(job);
        UpdateQueueButtons();
        if (running) return;
        await ExecuteJobsAsync(jobs.Where(j => j.State == "Pending").ToArray());
    }

    private async void RunQueue(object sender, RoutedEventArgs e)
    {
        if (running) return;
        await ExecuteJobsAsync(jobs.Where(j => j.State == "Pending").ToArray());
    }

    private async Task ExecuteJobsAsync(IReadOnlyList<QueueJob> batch)
    {
        if (batch.Count == 0) return;
        running = true; stopQueue = false; RefreshControls();
        var processor = new ProcessingService(tools);
        while (!stopQueue && jobs.FirstOrDefault(j => j.State == "Pending") is QueueJob job)
        {
            using var cancellation = new CancellationTokenSource();
            workCancellation = cancellation;
            activeJob = job;
            executionControl = new ProcessingExecutionControl(job.Plan.Verification);
            var audioTracks = job.Plan.Tracks.Where(track => track.Include && track.Origin == TrackOrigin.DerivedAudio).ToArray();
            SetSteps(job.Plan);
            AudioStepsPanel.IsExpanded = false;
            JobProgressBar.SetResourceReference(ProgressBar.ForegroundProperty, "Accent");
            JobProgressBar.SetResourceReference(ProgressBar.BackgroundProperty, "Raised");
            JobProgressBar.Value = 0;
            JobProgressBar.IsIndeterminate = true;
            TaskbarItemInfo.ProgressValue = 0;
            TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Indeterminate;
            elapsed.Restart(); stageTime.Restart(); lastProgress = null; ResetEta(); clock.Start();
            ElapsedText.Text = "Elapsed (job): 00:00:00";
            RemainingText.Text = "Remaining (stage): —";
            SetIdleStatus("Preparing", "Preparing job");
            job.State = "Preparing"; job.Detail = "";
            RefreshControls();
            AppendLog("Job: " + job.Destination);
            var progress = new Progress<ProcessingProgress>(p =>
            {
                if (!ReferenceEquals(workCancellation, cancellation)) return;
                bool stepChanged = lastProgress?.Stage != p.Stage || lastProgress.Step != p.Step ||
                    lastProgress.AudioTrackNumber != p.AudioTrackNumber;
                if (stepChanged)
                {
                    stageTime.Restart(); ResetEta();
                    ShowAudioSteps(p, audioTracks);
                    ActivateStep(p.Stage);
                }
                else if (lastProgress?.Percent is double before && p.Percent is double after && after < before)
                    p = p with { Percent = before };
                if (p.EstimateRemaining && p.Percent is double percent && percent > 2 && percent < 100 &&
                    stageTime.Elapsed.TotalSeconds > 3 && (etaPercent is null || percent > etaPercent))
                {
                    etaPercent = percent;
                    etaMeasuredAt = stageTime.Elapsed;
                    etaAtProgress = TimeSpan.FromSeconds(Math.Min(TimeSpan.MaxValue.TotalSeconds - 1,
                        stageTime.Elapsed.TotalSeconds * (100 - percent) / percent));
                }
                else if (!p.EstimateRemaining || p.Percent is null or >= 100) ResetEta();
                lastProgress = p;
                job.State = StageLabel(p.Stage);
                job.Detail = ProgressDetail(p);
                JobProgressBar.IsIndeterminate = p.Percent is null;
                JobProgressBar.Value = Math.Clamp(p.Percent ?? 0, 0, 100);
                TaskbarItemInfo.ProgressValue = JobProgressBar.Value / 100;
                TaskbarItemInfo.ProgressState = p.Percent is null ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal;
                UpdateProgressText();
            });
            try
            {
                var result = await processor.RunAsync(job.Plan, progress, cancellation.Token, executionControl);
                job.Log = string.Join(Environment.NewLine, result.Log);
                job.State = job.Plan.ExportTrack ? "Completed / exported" :
                    result.Verified ? "Completed / verified" : result.QuickCheck ? "Completed / quick check" :
                    result.VerificationSkipped ? "Completed / verification skipped" : "Completed / unverified";
                job.Detail = result.Warning is { Length: > 0 } warning ? $"{result.OutputPath} — {warning}" : result.OutputPath;
                JobProgressBar.Value = 100;
                CompleteSteps(result.VerificationSkipped);
                if (result.Warning is not null)
                {
                    var verification = steps.FirstOrDefault(step => step.Stage == ProcessingStage.Validating) ?? steps.LastOrDefault();
                    if (verification is not null) verification.State = "Failed";
                    JobProgressBar.SetResourceReference(ProgressBar.ForegroundProperty, "Error");
                    JobProgressBar.SetResourceReference(ProgressBar.BackgroundProperty, "ErrorBackground");
                }
                AppendLog(job.Log);
            }
            catch (OperationCanceledException) { job.State = "Canceled"; job.Detail = "Job canceled"; }
            catch (ProcessingException ex)
            {
                job.State = "Failed"; job.Detail = ex.Message;
                job.Log = string.Join(Environment.NewLine, ex.Log) + Environment.NewLine + ex;
                AppendLog(job.Log);
            }
            catch (Exception ex) { job.State = "Failed"; job.Detail = ex.Message; job.Log = ex.ToString(); AppendLog(job.Log); }
            finally
            {
                if (verificationMenu is { } menu) menu.IsOpen = false;
                if (job.State == "Failed")
                {
                    var failed = steps.FirstOrDefault(step => step.State == "Active") ?? steps.FirstOrDefault(step => step.State == "Pending") ?? steps.LastOrDefault();
                    if (failed is not null) failed.State = "Failed";
                    JobProgressBar.SetResourceReference(ProgressBar.ForegroundProperty, "Error");
                    JobProgressBar.SetResourceReference(ProgressBar.BackgroundProperty, "ErrorBackground");
                }
                else if (job.State == "Canceled")
                {
                    foreach (var step in steps.Where(step => step.State == "Active")) step.State = "Pending";
                }
                if (executionControl is not null) job.Plan = job.Plan with { Verification = executionControl.Verification };
                executionControl = null; activeJob = null;
                JobStagesPanel.Visibility = Visibility.Collapsed;
                ProgressContext.Visibility = AudioStepsPanel.Visibility = Visibility.Collapsed;
                AudioSteps.ItemsSource = null;
                steps.Clear();
                TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;
                workCancellation = null; clock.Stop(); elapsed.Stop(); lastProgress = null; ResetEta();
                JobProgressBar.IsIndeterminate = false;
                if (job.State == "Canceled") JobProgressBar.Value = 0;
                else if (job.State == "Failed" && JobProgressBar.Value == 0) JobProgressBar.IsIndeterminate = false;
                SetIdleStatus(job.State, job.Detail);
                ElapsedText.Text = $"Elapsed (job): {FormatTime(elapsed.Elapsed)}";
                RemainingText.Text = "Remaining (stage): —";
                AppendLog($"{job.State} · {elapsed.Elapsed:hh\\:mm\\:ss} · {job.Detail}"); SaveJobLog(job);
            }
        }
        running = false; RefreshControls();
    }

    private static string StageLabel(ProcessingStage stage) => stage switch
    {
        ProcessingStage.PreparingAudio => "Generating audio", ProcessingStage.Multiplexing => "Multiplexing",
        ProcessingStage.Exporting => "Exporting track",
        ProcessingStage.Validating => "Verifying", ProcessingStage.Copying => "Copying", _ => "Finalizing"
    };

    private VerificationMode SelectedVerification => VerificationBox.SelectedIndex switch
    {
        1 => VerificationMode.Quick, 2 => VerificationMode.None, _ => VerificationMode.Full
    };

    private static string VerificationLabel(VerificationMode mode) => mode switch
    {
        VerificationMode.Full => "Full (packet integrity)",
        VerificationMode.Quick => "Quick (metadata only)",
        _ => "None (skip verification)"
    };

    private void SetSteps(OutputPlan plan)
    {
        steps.Clear();
        foreach (var stage in ProcessingService.GetStages(plan))
            steps.Add(new JobStep(stage));
        JobStagesPanel.Visibility = Visibility.Visible;
    }

    private void ActivateStep(ProcessingStage stage)
    {
        if (stage is ProcessingStage.Validating or ProcessingStage.Completed && verificationMenu is { } menu)
            menu.IsOpen = false;
        if (stage == ProcessingStage.Completed) { CompleteSteps(executionControl?.Verification == VerificationMode.None); return; }
        int index = steps.ToList().FindIndex(step => step.Stage == stage);
        if (index < 0) return;
        for (int i = 0; i < steps.Count; i++) steps[i].State = i < index ? "Done" : i == index ? "Active" : "Pending";
    }

    private void CompleteSteps(bool skipVerification)
    {
        foreach (var step in steps) step.State = skipVerification && step.IsVerification ? "Skipped" : "Done";
    }

    private void ShowAudioSteps(ProcessingProgress progress, IReadOnlyList<PlannedTrack> tracks)
    {
        int trackNumber = progress.AudioTrackNumber;
        if (progress.Step is not { } current || trackNumber < 1 || trackNumber > tracks.Count)
        {
            ProgressContext.Visibility = AudioStepsPanel.Visibility = Visibility.Collapsed;
            AudioSteps.ItemsSource = null;
            return;
        }
        var phases = ProcessingSteps.ForAudio(tracks[trackNumber - 1]).ToList();
        int active = phases.IndexOf(current);
        ProgressContext.Text = $"Audio track {trackNumber} of {tracks.Count} · Step {active + 1} of {phases.Count}";
        ProgressContext.Visibility = AudioStepsPanel.Visibility = Visibility.Visible;
        AudioSteps.ItemsSource = phases.Select((phase, i) => new AudioStepRow(ProcessingSteps.Label(phase),
            i < active ? "Done" : i == active ? "Active" : "Pending")).ToArray();
    }

    private sealed record AudioStepRow(string Label, string State)
    {
        public string AccessibleLabel => $"{Label}, {State}";
    }

    private void OpenVerificationMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: JobStep { State: "Pending" } step } button) return;
        var control = executionControl;
        var job = activeJob;
        if (control is not { CanChangeVerification: true } || job is null) return;
        var current = control.Verification;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.SetResourceReference(BackgroundProperty, "Surface");
        menu.SetResourceReference(ForegroundProperty, "Ink");
        foreach (var mode in Enum.GetValues<VerificationMode>())
        {
            var option = new MenuItem
            {
                Header = VerificationLabel(mode), IsCheckable = true, IsChecked = current == mode,
                IsEnabled = current != mode && step.State == "Pending" &&
                    control.CanSelectVerification(mode) && workCancellation is { IsCancellationRequested: false }
            };
            option.Click += (_, _) =>
            {
                if (!steps.Contains(step) || step.State != "Pending") return;
                if (!ReferenceEquals(executionControl, control) || workCancellation is not { IsCancellationRequested: false }) return;
                if (!control.TrySetVerificationMode(mode))
                {
                    MessageBox.Show(this, control.VerificationChangeError ?? "Verification is locked.", "Change verification", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                job.Plan = job.Plan with { Verification = mode };
                AppendLog($"Active job verification changed to {mode}.");
            };
            menu.Items.Add(option);
        }
        button.ContextMenu = menu;
        verificationMenu = menu;
        menu.Closed += (_, _) =>
        {
            button.ContextMenu = null;
            if (ReferenceEquals(verificationMenu, menu)) verificationMenu = null;
        };
        menu.IsOpen = true;
    }

    private void UpdateQueueButtons()
    {
        if (JobsGrid is null || CancelTaskButton is null) return;
        var selected = JobsGrid.SelectedItem as QueueJob;
        RunQueueButton.IsEnabled = !running && jobs.Any(j => j.State == "Pending");
        ReviewJobButton.IsEnabled = ViewLogButton.IsEnabled = selected is not null;
        RemovePendingButton.IsEnabled = selected?.State == "Pending" && !ReferenceEquals(selected, activeJob);
        RetryButton.IsEnabled = selected?.State is "Failed" or "Canceled";
        CancelTaskButton.IsEnabled = activeJob is not null && ReferenceEquals(selected, activeJob) && workCancellation is { IsCancellationRequested: false };
    }

    private void ResetEta() { etaAtProgress = null; etaPercent = null; etaMeasuredAt = TimeSpan.Zero; }

    private void SetIdleStatus(string stage, string detail)
    {
        bool showOutcome = activeJob is null &&
            (stage.StartsWith("Completed", StringComparison.OrdinalIgnoreCase) || stage is "Failed" or "Canceled");
        StatusText.Text = showOutcome ? $"{stage} · {detail}" : detail;
        StatusText.ToolTip = StatusText.Text;
    }

    private static string FormatTime(TimeSpan time) => $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";

    private static string ProgressDetail(ProcessingProgress progress)
    {
        string detail = progress.Message.Trim().TrimEnd('.', '…');
        if (progress.Step is not { } step) return detail;
        string label = ProcessingSteps.Label(step);
        return detail.Length == 0 ? label : $"{label} · {detail}";
    }

    private void UpdateProgressText()
    {
        ElapsedText.Text = $"Elapsed (job): {FormatTime(elapsed.Elapsed)}";
        UpdateQueueButtons();
        if (lastProgress is not { } progress) return;
        string stage = StageLabel(progress.Stage);
        string detail = ProgressDetail(progress);
        if (progress.Percent is double progressPercent)
            detail = string.IsNullOrEmpty(detail) ? $"{Math.Floor(progressPercent):0}%" : $"{Math.Floor(progressPercent):0}% · {detail}";
        SetIdleStatus(stage, detail);
        string remaining = progress.Step is null ? "Remaining (stage)" : "Remaining (step)";
        TimeSpan sinceMeasurement = stageTime.Elapsed - etaMeasuredAt;
        RemainingText.Text = etaAtProgress is TimeSpan estimate && sinceMeasurement < estimate && sinceMeasurement < TimeSpan.FromSeconds(20)
            ? $"{remaining}: ~{FormatTime(estimate - sinceMeasurement)}" : $"{remaining}: —";
    }

    private void CancelWork(object sender, RoutedEventArgs e)
    {
        workCancellation?.Cancel();
        RefreshControls();
    }
    private void CancelSelectedTask(object sender, RoutedEventArgs e)
    {
        if (activeJob is not null && ReferenceEquals(JobsGrid.SelectedItem, activeJob)) CancelWork(sender, e);
    }
    private void JobSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateQueueButtons();
    private void ReviewJob(object sender, RoutedEventArgs e)
    {
        if (JobsGrid.SelectedItem is QueueJob job) ShowPlan(job.Plan, ProcessingService.ValidateForLiveExecution(job.Plan, tools), false);
    }
    private void RemoveJob(object sender, RoutedEventArgs e)
    {
        if (JobsGrid.SelectedItem is QueueJob { State: "Pending" } job && !ReferenceEquals(job, activeJob)) jobs.Remove(job);
        UpdateQueueButtons();
    }
    private void RetryJob(object sender, RoutedEventArgs e)
    {
        if (JobsGrid.SelectedItem is QueueJob { State: "Failed" or "Canceled" } job) { job.State = "Pending"; job.Detail = ""; }
        UpdateQueueButtons();
    }
    private void ViewJobLog(object sender, RoutedEventArgs e)
    {
        if (JobsGrid.SelectedItem is not QueueJob job) return;
        var dialog = new Window { Owner = this, Title = "Job log", Width = 770, Height = 500, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.Content = new TextBox { Text = job.Log + Environment.NewLine + job.Detail, IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(14), VerticalContentAlignment = VerticalAlignment.Top };
        dialog.ShowDialog();
    }

    private void SaveJobLog(QueueJob job)
    {
        try
        {
            var dir = Path.Combine(dataFolder, "jobs"); Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"{job.Id:N}.txt"), $"{DateTimeOffset.Now:O}\n{job.Destination}\n{job.State}\n{job.Detail}\n{job.Log}");
        }
        catch (Exception ex) { AppendLog("Could not save the log: " + ex.Message); }
    }

    private void RefreshControls()
    {
        ProcessButton.IsEnabled = source is not null && !inspecting;
        ProcessButton.Content = running ? "Add to queue" : "Start multiplexing";
        ProjectVerificationLabel.Text = running ? "Next job verification" : "Verification";
        CancelButton.IsEnabled = activeJob is not null && workCancellation is { IsCancellationRequested: false };
        ProjectTabs.IsEnabled = !inspecting;
        NewProjectButton.IsEnabled = !inspecting;
        UpdateTrackButtons();
        UpdateQueueButtons();
    }

    private void UpdateTrackButtons()
    {
        GenerateAudioButton.IsEnabled = !inspecting && tracks.Any(IsAudioSource);
        RestoreAllButton.IsEnabled = !inspecting && tracks.Count > 0;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (running || inspecting)
        {
            e.Cancel = true;
            if (running && MessageBox.Show(this, "Cancel the running job and wait for cleanup?", "Close", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            { stopQueue = true; workCancellation?.Cancel(); }
        }
    }
    private void PromptSource() => MessageBox.Show(this, "Open an MKV file first.", "MKV Prep");
    private void ShowError(Exception ex) { AppendLog(ex.ToString()); MessageBox.Show(this, ex.Message, "MKV Prep", MessageBoxButton.OK, MessageBoxImage.Error); }
    private void AppendLog(string text) { if (LogBox is not null) { LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}\n"); LogBox.ScrollToEnd(); } }
    private static string FormatSize(long size) => size >= 1024L * 1024 * 1024 ? $"{size / (1024d * 1024 * 1024):F2} GiB" : $"{size / (1024d * 1024):F2} MiB";
    private sealed record ProfileChoice(string Name, DeviceProfile? Profile);

    private sealed class JobStep(ProcessingStage stage) : INotifyPropertyChanged
    {
        private string state = "Pending";
        public ProcessingStage Stage { get; } = stage;
        public bool IsVerification => Stage == ProcessingStage.Validating;
        public string Label => IsVerification && State == "Skipped" ? "Verifying · Skipped" : StageLabel(Stage);
        public string State
        {
            get => state;
            set
            {
                if (state == value) return;
                state = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
                if (IsVerification) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class Project : INotifyPropertyChanged
    {
        private MediaInfo? source;
        public MediaInfo? Source
        {
            get => source;
            set
            {
                source = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SourcePath)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        public ObservableCollection<PlannedTrack> Tracks { get; } = [];
        public ObservableCollection<SourceFileRow> Files { get; } = [];
        public string Title => Source is null ? "New project" : Path.GetFileName(Source.Path);
        public string SourcePath => Source?.Path ?? "New project";
        public string Destination { get; set; } = "";
        public bool KeepChapters { get; set; } = true;
        public bool KeepAttachments { get; set; } = true;
        public bool KeepTags { get; set; } = true;
        public VerificationMode Verification { get; set; } = VerificationMode.Full;
        public Guid? ProfileId { get; set; }
        public PlannedTrack? SelectedTrack { get; set; }
        public int WorkspaceIndex { get; set; }
    }

    private sealed class SourceFileRow(MediaInfo media)
    {
        public MediaInfo Media => media;
        public string FileName => Path.GetFileName(media.Path);
        public string Extension => Path.GetExtension(media.Path).TrimStart('.').ToUpperInvariant();
        public string FilePath => media.Path;
        public string Folder => Path.GetDirectoryName(media.Path) ?? "";
        public int TrackCount => media.Tracks.Count;
        public int VideoCount => media.Tracks.Count(track => track.Kind == TrackKind.Video);
        public int AudioCount => media.Tracks.Count(track => track.Kind == TrackKind.Audio);
        public int SubtitleCount => media.Tracks.Count(track => track.Kind == TrackKind.Subtitles);
        public long SizeBytes => media.SizeBytes;
        public string Size => SizeBytes < 1024 ? $"{SizeBytes} B" : SizeBytes < 1024 * 1024 ? $"{SizeBytes / 1024d:F1} KiB" : FormatSize(SizeBytes);
        public TimeSpan? Duration => media.Duration;
        public string DurationText => Duration is { } duration ? $"{(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}" : "—";
        public long? Bitrate
        {
            get
            {
                if (media.ProbeFormat.TryGetValue("bit_rate", out var rate) && long.TryParse(rate.ToString(), out long bits) && bits > 0)
                    return bits;
                return Duration is { TotalSeconds: > 0 } length ? (long)Math.Round(SizeBytes * 8d / length.TotalSeconds) : null;
            }
        }
    }

    private sealed class QueueJob(OutputPlan plan) : INotifyPropertyChanged
    {
        private string state = "Pending", detail = "";
        public Guid Id { get; } = Guid.NewGuid();
        public OutputPlan Plan { get; set; } = plan;
        public string Destination => Plan.DestinationPath;
        public string Operation => Plan.ExportTrack ? "Export track" : "Multiplex";
        public string State { get => state; set { state = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State))); } }
        public string Detail { get => detail; set { detail = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Detail))); } }
        public string Log { get; set; } = "";
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
