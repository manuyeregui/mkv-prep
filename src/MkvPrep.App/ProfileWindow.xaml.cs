using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MkvPrep.Core;

namespace MkvPrep.App;

public partial class ProfileWindow : Window
{
    private readonly ProfileStore store;
    private readonly ObservableCollection<DeviceProfile> profiles;
    private DeviceProfile? current;
    private bool updatingSelection;

    public DeviceProfile? SelectedProfile { get; private set; }

    public ProfileWindow(ProfileStore store, DeviceProfile? selected)
    {
        InitializeComponent();
        this.store = store;
        profiles = new(store.Load().Select(profile => profile.Copy()));
        ProfileList.ItemsSource = profiles;
        DerivedCodecBox.SelectionChanged += (_, _) => DerivedBitrateBox.IsEnabled = SelectedCodec != "flac";
        Choose(profiles.FirstOrDefault(profile => profile.Id == selected?.Id) ?? profiles.FirstOrDefault());
    }

    private string? SelectedCodec => (DerivedCodecBox.SelectedItem as ComboBoxItem)?.Tag as string;

    private void Choose(DeviceProfile? profile)
    {
        updatingSelection = true;
        ProfileList.Items.Refresh();
        ProfileList.SelectedItem = profile;
        updatingSelection = false;
        current = profile;
        Editor.IsEnabled = profile != null;
        NameBox.Text = profile?.Name ?? "";
        VideoBox.Text = string.Join(", ", profile?.VideoCodecs ?? []);
        AudioBox.Text = string.Join(", ", profile?.AudioCodecs ?? []);
        SubtitleBox.Text = string.Join(", ", profile?.SubtitleFormats ?? []);
        AudioLanguageBox.Text = string.Join(", ", profile?.AudioLanguages ?? []);
        SubtitleLanguageBox.Text = string.Join(", ", profile?.SubtitleLanguages ?? []);
        Hdr10Box.SelectedIndex = ToIndex(profile?.Hdr10);
        Hdr10PlusBox.SelectedIndex = ToIndex(profile?.Hdr10Plus);
        DolbyVisionBox.SelectedIndex = ToIndex(profile?.DolbyVision);
        DerivedCodecBox.SelectedItem = DerivedCodecBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => (item.Tag as string) == profile?.PreferredAudioCodec) ?? DerivedCodecBox.Items[0];
        DerivedBitrateBox.IsEnabled = SelectedCodec != "flac";
        DerivedBitrateBox.Text = SelectedCodec == "flac" ? "" : profile?.PreferredAudioBitrateKbps?.ToString() ?? "";
        DerivedChannelsBox.SelectedIndex = profile?.PreferredAudioChannels is >= 1 and <= 8
            ? profile.PreferredAudioChannels.Value : 0;
    }

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingSelection)
            return;
        var next = ProfileList.SelectedItem as DeviceProfile;
        if (next == current)
            return;
        if (TryCommit())
        {
            Choose(next);
            return;
        }
        updatingSelection = true;
        ProfileList.SelectedItem = current;
        updatingSelection = false;
    }

    private bool TryCommit()
    {
        if (current is null)
            return true;

        string name = NameBox.Text.Trim();
        if (name.Length == 0 || profiles.Any(profile => profile != current &&
            string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "Choose a unique, non-empty device name.", "Profile", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        int? bitrate = null;
        if (SelectedCodec != "flac" && !string.IsNullOrWhiteSpace(DerivedBitrateBox.Text))
        {
            int maximum = SelectedCodec switch { "ac3" => 640, "mp3" => 320, _ => 6144 };
            if (!int.TryParse(DerivedBitrateBox.Text, out int parsed) || parsed < 8 || parsed > maximum)
            {
                MessageBox.Show(this, $"Preferred bitrate must be between 8 and {maximum} kbps, or blank.", "Profile", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            bitrate = parsed;
        }

        current.Name = name;
        current.VideoCodecs = ParseList(VideoBox.Text, CompatibilityEvaluator.NormalizeCodec);
        current.AudioCodecs = ParseList(AudioBox.Text, CompatibilityEvaluator.NormalizeCodec);
        current.SubtitleFormats = ParseList(SubtitleBox.Text, CompatibilityEvaluator.NormalizeCodec);
        current.AudioLanguages = ParseList(AudioLanguageBox.Text, Languages.Normalize);
        current.SubtitleLanguages = ParseList(SubtitleLanguageBox.Text, Languages.Normalize);
        current.Hdr10 = FromIndex(Hdr10Box.SelectedIndex);
        current.Hdr10Plus = FromIndex(Hdr10PlusBox.SelectedIndex);
        current.DolbyVision = FromIndex(DolbyVisionBox.SelectedIndex);
        current.PreferredAudioCodec = SelectedCodec;
        current.PreferredAudioBitrateKbps = bitrate;
        current.PreferredAudioChannels = DerivedChannelsBox.SelectedIndex > 0 ? DerivedChannelsBox.SelectedIndex : null;
        return true;
    }

    private static List<string> ParseList(string text, Func<string, string> normalize) => text
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(normalize).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static int ToIndex(bool? value) => value switch { true => 1, false => 2, null => 0 };
    private static bool? FromIndex(int value) => value switch { 1 => true, 2 => false, _ => null };

    private string UniqueName(string baseName)
    {
        string proposed = baseName;
        int suffix = 2;
        while (profiles.Any(profile => string.Equals(profile.Name, proposed, StringComparison.OrdinalIgnoreCase)))
            proposed = $"{baseName} {suffix++}";
        return proposed;
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (!TryCommit())
            return;
        var profile = new DeviceProfile { Name = UniqueName("New device") };
        profiles.Add(profile);
        Choose(profile);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (current is null || !TryCommit())
            return;
        var profile = current.Copy();
        profile.Id = Guid.NewGuid();
        profile.Name = UniqueName($"{profile.Name} (copy)");
        profiles.Add(profile);
        Choose(profile);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (current is null)
            return;
        if (MessageBox.Show(this, $"Delete the profile '{current.Name}'?", "Delete profile", MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        updatingSelection = true;
        profiles.Remove(current);
        updatingSelection = false;
        Choose(profiles.FirstOrDefault());
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save(useSelected: true);
    private void NoProfile_Click(object sender, RoutedEventArgs e) => Save(useSelected: false);

    private void Save(bool useSelected)
    {
        if (!TryCommit())
            return;
        try
        {
            store.Save(profiles);
            SelectedProfile = useSelected ? current : null;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Could not save the profiles. {ex.Message}", "Profiles", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
