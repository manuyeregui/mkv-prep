using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Shapes;
using MkvPrep.Core;

namespace MkvPrep.App;

public sealed class AudioWindow : Window
{
    private sealed record ChannelChoice(string Label, int? Channels, bool Experimental = false)
    {
        public override string ToString() => Label;
    }
    private sealed record CodecChoice(string Codec, string Label);
    private sealed record EncoderChoice(string Codec, string Label, bool Experimental = false, bool Available = true);
    private sealed record BitrateChoice(string Label, int Kbps, bool Recommended);
    private sealed record SourceChoice(PlannedTrack Track)
    {
        public string Label => $"#{Track.DisplayId ?? Track.MkvId} · {Track.CodecLabel} · " +
            (string.IsNullOrWhiteSpace(Track.Name) ? Track.SourceFileName : Track.Name);
    }

    private readonly ContentControl editorActions = new()
    {
        Margin = new Thickness(24, 0, 24, 20), HorizontalContentAlignment = HorizontalAlignment.Stretch
    };

    public PlannedTrack? SelectedSource { get; private set; }
    public PlannedTrack? GeneratedTrack { get; private set; }

    public AudioWindow(IReadOnlyList<PlannedTrack> sources, PlannedTrack? selected,
        Func<PlannedTrack, PlannedTrack> createTrack, Toolchain tools)
    {
        var panel = CreateWindow("Generate audio track");
        var choices = sources.Select(track => new SourceChoice(track)).ToArray();
        var source = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(SourceChoice.Label) };
        AutomationProperties.SetName(source, "Source track");
        TextSearch.SetTextPath(source, nameof(SourceChoice.Label));
        var picker = new Grid();
        picker.Children.Add(source);
        var placeholder = new TextBlock { Text = "Select a source audio track", IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 30, 0) };
        placeholder.SetResourceReference(ForegroundProperty, "Muted");
        picker.Children.Add(placeholder);
        AddField(panel, "Source track", picker);

        var editor = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        panel.Children.Add(editor);
        void ShowSourceEditor()
        {
            SelectedSource = (source.SelectedItem as SourceChoice)?.Track;
            GeneratedTrack = SelectedSource is { } original ? createTrack(original) : null;
            placeholder.Visibility = SelectedSource is null ? Visibility.Visible : Visibility.Collapsed;
            editor.Content = CreateEditor(GeneratedTrack, tools);
        }
        source.SelectedIndex = Array.FindIndex(choices, choice => ReferenceEquals(choice.Track, selected));
        source.SelectionChanged += (_, _) => ShowSourceEditor();
        ShowSourceEditor();
        if (source.SelectedIndex < 0) Loaded += (_, _) => source.Focus();
    }

    public AudioWindow(PlannedTrack track, Toolchain tools) =>
        CreateWindow("Edit generated audio").Children.Add(CreateEditor(track, tools));

    private StackPanel CreateWindow(string title)
    {
        Title = title;
        Width = 530;
        SetResourceReference(StyleProperty, typeof(Window));
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeChanged += KeepCentered;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 0) };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        var layout = new DockPanel();
        DockPanel.SetDock(editorActions, Dock.Bottom);
        layout.Children.Add(editorActions);
        layout.Children.Add(panel);
        Content = layout;
        return panel;
    }

    private void KeepCentered(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded || !e.HeightChanged || e.PreviousSize.Height <= 0 || !double.IsFinite(Top)) return;

        double midpoint = Top + e.PreviousSize.Height / 2;
        double top = midpoint - e.NewSize.Height / 2;
        Rect workArea = SystemParameters.WorkArea;
        if (workArea.Contains(Left + ActualWidth / 2, midpoint))
            top = Math.Clamp(top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - e.NewSize.Height));
        Top = top;
    }

    private StackPanel CreateEditor(PlannedTrack? track, Toolchain tools)
    {
        var panel = new StackPanel();
        var details = new StackPanel();
        string sourceBitrate = track?.Source.Bitrate is long bitrateValue ? $" · {bitrateValue / 1000:N0} kbps" : "";
        string sourceDetails = track is null ? "—" :
            $"{track.Source.CodecLabel} · {track.Source.Channels?.ToString() ?? "?"} channels · {track.Source.Language}{sourceBitrate}";
        details.Children.Add(new TextBlock { Text = sourceDetails, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var explanation = new TextBlock { Text = "The source track is kept by default. Standard encoders omit Atmos objects.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        explanation.SetResourceReference(ForegroundProperty, "Muted");
        details.Children.Add(explanation);
        var sourceCard = new Border { Child = details, Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 4, 0, 12) };
        sourceCard.SetResourceReference(StyleProperty, "Card");
        panel.Children.Add(sourceCard);

        var codec = new ComboBox
        {
            IsEnabled = false,
            SelectedValuePath = nameof(CodecChoice.Codec),
            DisplayMemberPath = nameof(CodecChoice.Label)
        };
        TextSearch.SetTextPath(codec, nameof(CodecChoice.Label));
        var encoderStyle = new Style(typeof(ComboBoxItem), TryFindResource(typeof(ComboBoxItem)) as Style);
        encoderStyle.Setters.Add(new Setter(IsEnabledProperty, new Binding(nameof(EncoderChoice.Available))));
        var encoder = new ComboBox
        {
            IsEnabled = false,
            SelectedValuePath = nameof(EncoderChoice.Codec),
            ItemContainerStyle = encoderStyle,
            ItemTemplate = CreateExperimentalChoiceTemplate()
        };
        TextSearch.SetTextPath(encoder, nameof(EncoderChoice.Label));
        EncoderChoice[] automaticEncoder = [new("", "Automatic")];
        encoder.ItemsSource = automaticEncoder;
        encoder.SelectedIndex = 0;
        var bitrate = new ComboBox
        {
            IsEnabled = false,
            SelectedValuePath = "Kbps",
            ItemTemplate = CreateBitrateTemplate(),
            ToolTip = "Recommended is a quality-oriented estimate based on the source codec and bitrate, output codec, channel count and sample rate. A higher rate can reduce additional encoding loss. It cannot recover detail already lost in the source. Only rates accepted by the selected encoder are offered."
        };
        TextSearch.SetTextPath(bitrate, nameof(BitrateChoice.Label));
        var options = new List<ChannelChoice> { new("Preserve channels and layout", null) };
        if (track?.Source.Channels >= 1) options.Add(new("Mono (1 channel)", 1));
        if (track?.Source.Channels >= 2) options.Add(new("Stereo (2 channels)", 2));
        if (track?.Source.Channels >= 6) options.Add(new("5.1 (6 channels)", 6));
        if (track?.Source.Channels >= 8) options.Add(new("7.1 (8 channels)", 8));
        var channels = new ComboBox
        {
            IsEnabled = false,
            ItemsSource = options,
            ItemTemplate = CreateExperimentalChoiceTemplate(),
            SelectedItem = track is null ? null : options.FirstOrDefault(c => c.Channels == track.AudioChannels) ?? options[0]
        };
        TextSearch.SetTextPath(channels, nameof(ChannelChoice.Label));
        AddField(panel, "Output codec", codec);
        AddField(panel, "Encoder", encoder);
        var encoderHint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, -2, 0, 8)
        };
        encoderHint.SetResourceReference(ForegroundProperty, "Muted");
        panel.Children.Add(encoderHint);
        AddField(panel, "Channel configuration", channels);
        var experimentalWarning = new TextBlock
        {
            Text = "Experimental E-AC3 7.1 encoder. The generated track cannot retain Atmos objects. Verify 7.1 playback and channel mapping on your device.",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, -2, 0, 8)
        };
        experimentalWarning.SetResourceReference(ForegroundProperty, "ExperimentalText");
        panel.Children.Add(experimentalWarning);
        AddField(panel, "Output bitrate (kbps)", bitrate);
        var status = new TextBlock { Text = track is null ? "" : "Checking audio encoders…", TextWrapping = TextWrapping.Wrap, MinHeight = 18 };
        status.SetResourceReference(ForegroundProperty, "Muted");
        panel.Children.Add(status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true });
        var save = new Button { Content = "Apply", IsDefault = true, IsEnabled = false };
        save.SetResourceReference(StyleProperty, "Primary");
        actions.Children.Add(save);
        editorActions.Content = actions;
        if (track is null) return panel;

        var encoders = new Dictionary<string, AudioEncoderCapabilities>();
        var cache = new Dictionary<(AudioEncodingConfiguration Config, int Preferred), IReadOnlyList<int>>();
        var lifetime = new CancellationTokenSource();
        var lifetimeToken = lifetime.Token;
        CancellationTokenSource? lookup = null;
        int preferred = track.AudioBitrateKbps > 0 ? track.AudioBitrateKbps : 640;
        string configurationText = "";
        bool changingCodec = false;
        bool supportsAtmos = ExperimentalJocEncoder.SupportsSource(track.Source);
        string? preferredJocEncoder = AudioEncodingOptions.IsJocCodec(track.AudioCodec) ? track.AudioCodec : null;
        EncoderChoice[] atmosEncoders = [];
        var jocCarrier = new ChannelChoice("5.1 carrier with spatial objects", 6);
        ChannelChoice ordinaryChannels = channels.SelectedItem as ChannelChoice ?? options[0];

        bool AtmosSelected() => codec.SelectedValue is ExperimentalJocEncoder.Codec;
        string? SelectedCodec() => AtmosSelected()
            ? (encoder.SelectedItem is EncoderChoice { Available: true } choice ? choice.Codec : null)
            : codec.SelectedValue as string;

        async Task ChangeCodecAsync()
        {
            if (lifetimeToken.IsCancellationRequested) return;
            bool joc = AtmosSelected();
            changingCodec = true;
            encoder.ItemsSource = joc ? atmosEncoders : automaticEncoder;
            encoder.SelectedItem = joc
                ? atmosEncoders.FirstOrDefault(choice => choice.Codec == preferredJocEncoder) ??
                    atmosEncoders.FirstOrDefault(choice => choice.Available)
                : automaticEncoder[0];
            encoder.IsEnabled = joc;
            string? diagnostic = joc ? AudioEncodingOptions.JocEncoderError(DolbyEncodingEngine.Codec, tools) : null;
            encoderHint.Text = diagnostic ?? "";
            encoderHint.Visibility = diagnostic is null ? Visibility.Collapsed : Visibility.Visible;
            if (joc)
            {
                if (channels.IsEnabled)
                    ordinaryChannels = channels.SelectedItem as ChannelChoice ?? options[0];
                channels.ItemsSource = new[] { jocCarrier };
                channels.SelectedItem = jocCarrier;
            }
            else
            {
                if (channels.IsEnabled)
                    ordinaryChannels = channels.SelectedItem as ChannelChoice ?? options[0];
                var choices = options.Select(choice => choice with
                {
                    Experimental = AudioEncodingOptions.RequiresExperimentalEncoder(track.Source, SelectedCodec() ?? "", choice.Channels)
                }).ToArray();
                channels.ItemsSource = choices;
                channels.SelectedItem = choices.First(choice => choice.Channels == ordinaryChannels.Channels);
            }
            channels.IsEnabled = !joc;
            changingCodec = false;
            await RefreshBitrates();
        }

        async Task RefreshBitrates()
        {
            if (lifetimeToken.IsCancellationRequested) return;
            lookup?.Cancel();
            bitrate.ItemsSource = null;
            bitrate.IsEnabled = save.IsEnabled = false;
            configurationText = "";
            experimentalWarning.Visibility = Visibility.Collapsed;
            if (SelectedCodec() is not string selectedCodec || channels.SelectedItem is not ChannelChoice choice)
            {
                status.Text = AtmosSelected() ? "Choose an available Atmos encoder." : "Choose an available codec.";
                status.SetResourceReference(ForegroundProperty, "Muted");
                return;
            }
            bool experimentalJoc = selectedCodec == ExperimentalJocEncoder.Codec;
            if (experimentalJoc || AudioEncodingOptions.RequiresExperimentalEncoder(track.Source, selectedCodec, choice.Channels))
            {
                experimentalWarning.Text = experimentalJoc ? ExperimentalJocEncoder.Warning :
                    "Experimental E-AC3 7.1 encoder. The generated track cannot retain Atmos objects. Verify 7.1 playback and channel mapping on your device.";
                experimentalWarning.Visibility = Visibility.Visible;
            }
            using var currentLookup = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            lookup = currentLookup;
            var token = currentLookup.Token;
            try
            {
                var config = AudioEncodingOptions.Resolve(track.Source, selectedCodec, choice.Channels, encoders[selectedCodec]);
                status.SetResourceReference(ForegroundProperty, "Muted");
                status.Text = "Checking available bitrates for this configuration…";
                var key = (config, config.IsExperimental ? 0 : preferred);
                if (!cache.TryGetValue(key, out var available))
                {
                    available = await AudioEncodingOptions.ProbeBitratesAsync(tools, config,
                        AudioEncodingOptions.CandidateBitrates(config, preferred), token);
                    token.ThrowIfCancellationRequested();
                    cache[key] = available;
                }
                if (token.IsCancellationRequested) return;
                int? recommended = AudioEncodingOptions.RecommendedBitrate(track.Source, config, available);
                bitrate.ItemsSource = available.Select(rate => new BitrateChoice(rate == 0 ? "Automatic (lossless codec)" : rate.ToString(), rate, rate == recommended)).ToArray();
                bitrate.SelectedValue = selectedCodec == "flac" && available.Contains(0) ? 0
                    : config.UsesDolbyEncodingEngine && track.AudioCodec != selectedCodec ? recommended
                    : available.Contains(preferred) ? preferred
                    : config.IsExperimental || config.IsJoc ? recommended : null;
                bitrate.IsEnabled = available.Count > 0 && selectedCodec != "flac";
                configurationText = config.SourceSampleRate == config.SampleRate
                    ? $"{config.SampleRate:N0} Hz · {config.Layout}"
                    : $"Generated track will be resampled: {config.SourceSampleRate:N0} → {config.SampleRate:N0} Hz · {config.Layout}";
                string noAcceptedRates = config.IsExperimental
                    ? "The experimental E-AC3 7.1 encoder did not pass the bitrate tests."
                    : "No bitrate is available for this encoder and configuration.";
                status.Text = available.Count == 0 ? noAcceptedRates
                    : bitrate.SelectedItem is null ? $"{configurationText}. Choose an available bitrate."
                    : configurationText;
                if (available.Count == 0 || bitrate.SelectedItem is null)
                    status.SetResourceReference(ForegroundProperty, config.IsExperimental || experimentalJoc ? "ExperimentalText" : "Warning");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception)
            {
                if (token.IsCancellationRequested) return;
                status.SetResourceReference(ForegroundProperty, experimentalWarning.Visibility == Visibility.Visible ? "ExperimentalText" : "Warning");
                status.Text = exception.Message;
            }
            finally
            {
                if (ReferenceEquals(lookup, currentLookup)) lookup = null;
            }
        }

        panel.Loaded += async (_, _) =>
        {
            if (lifetimeToken.IsCancellationRequested) return;
            try
            {
                var queries = AudioEncodingOptions.SupportedCodecs.Where(candidate => !AudioEncodingOptions.IsJocCodec(candidate) ||
                    ExperimentalJocEncoder.SupportsSource(track.Source)).Select(async candidate =>
                {
                    try { return await AudioEncodingOptions.ReadEncoderAsync(tools, candidate, lifetimeToken); }
                    catch (InvalidOperationException) { return null; }
                });
                foreach (var capability in await Task.WhenAll(queries))
                    if (capability is not null) encoders[capability.Codec] = capability;
                if (lifetimeToken.IsCancellationRequested) return;
                if (encoders.Count == 0 && !supportsAtmos) throw new InvalidOperationException("No supported audio encoders are available.");
                atmosEncoders =
                [
                    new(DolbyEncodingEngine.Codec, DolbyEncodingEngine.Name, Available: encoders.ContainsKey(DolbyEncodingEngine.Codec)),
                    new(ExperimentalJocEncoder.Codec, "JOCForge", Experimental: true, Available: encoders.ContainsKey(ExperimentalJocEncoder.Codec))
                ];
                var outputChoices = encoders.Keys.Where(key => !AudioEncodingOptions.IsJocCodec(key))
                    .Select(key => new CodecChoice(key, CodecDisplay.Name(key))).ToList();
                if (supportsAtmos) outputChoices.Add(new(ExperimentalJocEncoder.Codec, ExperimentalJocEncoder.Label));
                codec.ItemsSource = outputChoices;
                codec.SelectedValue = preferredJocEncoder is not null ? ExperimentalJocEncoder.Codec : track.AudioCodec;
                codec.IsEnabled = true;
                codec.SelectionChanged += async (_, _) => await ChangeCodecAsync();
                channels.SelectionChanged += async (_, _) => { if (!changingCodec) await RefreshBitrates(); };
                encoder.SelectionChanged += async (_, _) =>
                {
                    if (changingCodec || !AtmosSelected()) return;
                    preferredJocEncoder = SelectedCodec();
                    await RefreshBitrates();
                };
                await ChangeCodecAsync();
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                if (lifetimeToken.IsCancellationRequested) return;
                status.SetResourceReference(ForegroundProperty, "Warning");
                status.Text = exception.Message;
            }
        };
        panel.Unloaded += (_, _) =>
        {
            if (lifetimeToken.IsCancellationRequested) return;
            lifetime.Cancel();
            lifetime.Dispose();
        };
        bitrate.SelectionChanged += (_, _) =>
        {
            if (bitrate.SelectedValue is int selected)
            {
                if (selected > 0) preferred = selected;
                if (!string.IsNullOrEmpty(configurationText))
                {
                    status.Text = configurationText;
                    status.SetResourceReference(ForegroundProperty, "Muted");
                }
                save.IsEnabled = true;
            }
            else save.IsEnabled = false;
        };
        save.Click += (_, _) =>
        {
            if (lifetimeToken.IsCancellationRequested) return;
            if (SelectedCodec() is not string selectedCodec || bitrate.SelectedValue is not int kbps)
            {
                MessageBox.Show(this, "Choose a valid bitrate for the selected codec."); return;
            }
            if (channels.SelectedItem is not ChannelChoice choice || track.Source.Channels is null)
            {
                MessageBox.Show(this, "Choose a supported channel configuration."); return;
            }
            if (!AudioEncodingOptions.IsJocCodec(selectedCodec) && choice.Channels < track.Source.Channels &&
                MessageBox.Show(this, $"Generate the track with {choice.Channels} channels from {track.Source.Channels}?", "Downmix channels", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            track.AudioCodec = selectedCodec;
            track.AudioBitrateKbps = kbps;
            track.AudioChannels = choice.Channels;
            DialogResult = true;
        };
        return panel;
    }

    private static void AddField(Panel panel, string label, FrameworkElement field)
    {
        panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        AutomationProperties.SetName(field, label);
        field.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(field);
    }

    private static DataTemplate CreateBitrateTemplate()
    {
        var row = new FrameworkElementFactory(typeof(DockPanel));
        var recommended = new FrameworkElementFactory(typeof(TextBlock));
        recommended.SetValue(DockPanel.DockProperty, Dock.Right);
        recommended.SetValue(FrameworkElement.MarginProperty, new Thickness(16, 0, 0, 0));
        recommended.SetValue(TextBlock.TextProperty, "Recommended");
        recommended.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        recommended.SetResourceReference(TextBlock.ForegroundProperty, "GeneratedBadgeText");
        recommended.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(BitrateChoice.Recommended))
        {
            Converter = new BooleanToVisibilityConverter()
        });
        row.AppendChild(recommended);

        var value = new FrameworkElementFactory(typeof(TextBlock));
        value.SetBinding(TextBlock.TextProperty, new Binding(nameof(BitrateChoice.Label)));
        row.AppendChild(value);
        return new DataTemplate(typeof(BitrateChoice)) { VisualTree = row };
    }

    private static DataTemplate CreateExperimentalChoiceTemplate()
    {
        var row = new FrameworkElementFactory(typeof(DockPanel));
        var badge = new FrameworkElementFactory(typeof(StackPanel));
        badge.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        badge.SetValue(DockPanel.DockProperty, Dock.Right);
        badge.SetValue(FrameworkElement.MarginProperty, new Thickness(16, 0, 0, 0));
        badge.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(EncoderChoice.Experimental))
        {
            Converter = new BooleanToVisibilityConverter()
        });

        var icon = new FrameworkElementFactory(typeof(Path));
        icon.SetResourceReference(FrameworkElement.StyleProperty, "ExperimentalIcon");
        badge.AppendChild(icon);

        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetValue(TextBlock.TextProperty, "Experimental");
        text.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        text.SetResourceReference(TextBlock.ForegroundProperty, "ExperimentalText");
        badge.AppendChild(text);
        row.AppendChild(badge);

        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(CodecChoice.Label)));
        row.AppendChild(label);
        return new DataTemplate { VisualTree = row };
    }
}
