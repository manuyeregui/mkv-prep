using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MkvPrep.Core;

namespace MkvPrep.App;

public partial class LanguagePickerWindow : Window
{
    private static readonly CompareInfo Spanish = CultureInfo.GetCultureInfo("en").CompareInfo;
    private const CompareOptions SearchOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
    private static readonly Lazy<SubtagCatalog> Catalog = new(LoadCatalog);
    private static readonly Subtag NoRegion = new("", "No region", "No region", []);

    private readonly string currentLanguage;
    private bool ready;
    private bool refreshing;

    public string SelectedLanguage { get; private set; }

    public LanguagePickerWindow(string currentLanguage)
    {
        this.currentLanguage = currentLanguage;
        SelectedLanguage = currentLanguage;
        InitializeComponent();
        TagBox.Text = currentLanguage;
        CurrentTagText.Text = $"Current language · {currentLanguage}";
        ready = true;
        RefreshLanguageList();
        RefreshRegionList();
        RefreshTagSelection();
        Loaded += (_, _) =>
        {
            if (LanguageList.SelectedItem is { } language) LanguageList.ScrollIntoView(language);
            if (RegionList.SelectedItem is { } region) RegionList.ScrollIntoView(region);
            LanguageSearch.Focus();
        };
    }

    private void LanguageSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (ready) RefreshLanguageList();
    }

    private void RegionSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (ready) RefreshRegionList();
    }

    private void RefreshLanguageList()
    {
        refreshing = true;
        LanguageList.ItemsSource = Filter(Catalog.Value.Languages, LanguageSearch.Text);
        SelectInList(LanguageList, PrimaryCode(TagBox.Text));
        refreshing = false;
    }

    private void RefreshRegionList()
    {
        refreshing = true;
        var items = Filter(Catalog.Value.Regions, RegionSearch.Text);
        RegionList.ItemsSource = string.IsNullOrWhiteSpace(RegionSearch.Text) ? items.Prepend(NoRegion) : items;
        SelectInList(RegionList, RegionCode(TagBox.Text));
        refreshing = false;
    }

    private void LanguageList_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshing || LanguageList.SelectedItem is not Subtag chosen) return;

        string[] parts = Parts(TagBox.Text);
        if (string.Equals(PrimaryCode(TagBox.Text), chosen.Code, StringComparison.OrdinalIgnoreCase)) return;

        // Only the selected subtag is changed. Regional, script, variant and extension information remains visible in the tag.
        if (parts.Length == 0 || parts[0].Length == 0) TagBox.Text = chosen.Code;
        else if (parts[0].Equals("x", StringComparison.OrdinalIgnoreCase)) TagBox.Text = $"{chosen.Code}-{TagBox.Text}";
        else if (parts[0].Equals("i", StringComparison.OrdinalIgnoreCase)) TagBox.Text = chosen.Code;
        else
        {
            parts[0] = chosen.Code;
            TagBox.Text = string.Join('-', parts);
        }
    }

    private void RegionList_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshing || RegionList.SelectedItem is not Subtag chosen) return;

        var parts = Parts(TagBox.Text).ToList();
        int index = RegionPosition(parts);
        if (index < 0 || string.Equals(RegionCode(TagBox.Text), chosen.Code, StringComparison.OrdinalIgnoreCase)) return;

        bool hasRegion = index < parts.Count && IsRegion(parts[index]);
        if (hasRegion)
        {
            if (chosen.Code.Length == 0) parts.RemoveAt(index);
            else parts[index] = chosen.Code;
        }
        else if (chosen.Code.Length != 0) parts.Insert(index, chosen.Code);
        TagBox.Text = string.Join('-', parts);
    }

    private void TagBox_Changed(object sender, TextChangedEventArgs e)
    {
        if (ready) RefreshTagSelection();
    }

    private void RefreshTagSelection()
    {
        refreshing = true;
        string tag = TagBox.Text.Trim();
        SelectInList(LanguageList, PrimaryCode(tag));
        SelectInList(RegionList, RegionCode(tag));
        RegionList.IsEnabled = RegionSearch.IsEnabled = RegionPosition(Parts(tag)) >= 0;
        bool valid = string.Equals(TagBox.Text, currentLanguage, StringComparison.Ordinal) || Languages.IsWellFormedTag(tag);
        ApplyButton.IsEnabled = valid;
        ValidationText.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
        ValidationText.Text = valid ? "" : "Enter a valid BCP 47 language tag.";
        refreshing = false;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        SelectedLanguage = TagBox.Text == currentLanguage ? currentLanguage : TagBox.Text.Trim();
        DialogResult = true;
    }

    private static void SelectInList(ListBox list, string? code)
    {
        list.SelectedItem = list.ItemsSource?.Cast<Subtag>().FirstOrDefault(item => string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase));
    }

    private static string PrimaryCode(string tag)
    {
        string code = Parts(tag).FirstOrDefault() ?? "";
        return code.Length == 0 ? "" : Languages.Base(code);
    }

    private static string[] Parts(string tag) => tag.Trim().Split('-', StringSplitOptions.None);

    private static string? RegionCode(string tag)
    {
        string[] parts = Parts(tag);
        int index = RegionPosition(parts);
        return index < 0 ? null : index < parts.Length && IsRegion(parts[index]) ? parts[index] : "";
    }

    // BCP 47 places region after the primary language, any extlang subtags, and the optional script.
    private static int RegionPosition(IReadOnlyList<string> parts)
    {
        if (parts.Count == 0 || parts[0].Length < 2 || !parts[0].All(char.IsAsciiLetter)) return -1;
        int index = 1;
        if (parts[0].Length <= 3)
        {
            while (index <= 3 && index < parts.Count && parts[index].Length == 3 && parts[index].All(char.IsAsciiLetter)) index++;
        }
        if (index < parts.Count && parts[index].Length == 4 && parts[index].All(char.IsAsciiLetter)) index++;
        return index;
    }

    private static bool IsRegion(string code) => code.Length == 2 && code.All(char.IsAsciiLetter) || code.Length == 3 && code.All(char.IsAsciiDigit);

    private static IEnumerable<Subtag> Filter(Subtag[] entries, string text)
    {
        string query = text.Trim();
        if (query.Length == 0) return entries;
        return entries.Select(entry => (entry, rank: SearchRank(entry, query)))
            .Where(result => result.rank < 3).OrderBy(result => result.rank).Select(result => result.entry).ToArray();
    }

    private static int SearchRank(Subtag entry, string query)
    {
        if (entry.Code.Equals(query, StringComparison.OrdinalIgnoreCase) || entry.Aliases.Contains(query, StringComparer.OrdinalIgnoreCase)) return 0;
        if (Spanish.IsPrefix(entry.Name, query, SearchOptions) || Spanish.IsPrefix(entry.OriginalName, query, SearchOptions)) return 1;
        return Spanish.IndexOf(entry.Name, query, SearchOptions) >= 0 || Spanish.IndexOf(entry.OriginalName, query, SearchOptions) >= 0 ||
               entry.Code.Contains(query, StringComparison.OrdinalIgnoreCase) || entry.Aliases.Any(alias => Spanish.IndexOf(alias, query, SearchOptions) >= 0) ? 2 : 3;
    }

    private static SubtagCatalog LoadCatalog()
    {
        var nativeLanguages = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
            .Where(culture => culture.Name.Length > 0 && !culture.Name.Contains('-'))
            .ToDictionary(culture => culture.Name, StringComparer.OrdinalIgnoreCase);
        var nativeRegions = new Dictionary<string, RegionInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (CultureInfo culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var region = new RegionInfo(culture.Name);
                nativeRegions.TryAdd(region.TwoLetterISORegionName, region);
            }
            catch (ArgumentException) { }
        }

        Dictionary<string, string[]> isoAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["sq"] = ["alb"], ["hy"] = ["arm"], ["eu"] = ["baq"], ["my"] = ["bur"], ["zh"] = ["chi"],
            ["cs"] = ["cze"], ["nl"] = ["dut"], ["fr"] = ["fre"], ["ka"] = ["geo"], ["de"] = ["ger"],
            ["el"] = ["gre"], ["is"] = ["ice"], ["mk"] = ["mac"], ["mi"] = ["mao"], ["ms"] = ["may"],
            ["fa"] = ["per"], ["ro"] = ["rum"], ["sk"] = ["slo"], ["bo"] = ["tib"], ["cy"] = ["wel"]
        };
        Dictionary<string, string> commonLanguageNames = new(StringComparer.OrdinalIgnoreCase)
        {
            ["und"] = "Undetermined", ["zxx"] = "No linguistic content", ["mul"] = "Multiple languages", ["mis"] = "Uncoded language",
            ["es"] = "Spanish", ["en"] = "English", ["pt"] = "Portuguese", ["fr"] = "French", ["de"] = "German", ["it"] = "Italyn",
            ["zh"] = "Chinese", ["ja"] = "Japanese", ["ko"] = "Korean", ["ru"] = "Russian", ["ar"] = "Arabic", ["ca"] = "Catalan",
            ["eu"] = "Basque", ["gl"] = "Galician", ["hi"] = "Hindi", ["tr"] = "Turkish", ["nl"] = "Dutch", ["he"] = "Hebrew"
        };
        Dictionary<string, string> commonRegionNames = new(StringComparer.OrdinalIgnoreCase)
        {
            ["419"] = "Latin America and the Caribbean", ["001"] = "World", ["150"] = "Europe", ["EU"] = "European Union",
            ["ES"] = "Spain", ["AR"] = "Argentina", ["MX"] = "Mexico", ["US"] = "United States", ["GB"] = "United Kingdom",
            ["BR"] = "Brazil", ["PT"] = "Portugal", ["CN"] = "China", ["JP"] = "Japan", ["DE"] = "Germany", ["FR"] = "France", ["IT"] = "Italy"
        };

        using Stream resource = typeof(LanguagePickerWindow).Assembly.GetManifestResourceStream("MkvPrep.App.LanguageSubtags.tsv")
            ?? throw new InvalidOperationException("The language catalog could not be found.");
        using var reader = new StreamReader(resource);
        var languages = new List<Subtag>();
        var regions = new List<Subtag>();
        while (reader.ReadLine() is { } line)
        {
            string[] fields = line.Split('\t');
            if (fields.Length != 3) continue;
            string code = fields[1], originalName = fields[2];
            if (fields[0] == "language")
            {
                nativeLanguages.TryGetValue(code, out CultureInfo? culture);
                var aliases = new List<string>();
                if (culture is not null) aliases.AddRange([culture.ThreeLetterISOLanguageName, culture.NativeName, culture.EnglishName]);
                if (isoAliases.TryGetValue(code, out string[]? extraAliases)) aliases.AddRange(extraAliases);
                string name = commonLanguageNames.GetValueOrDefault(code) ?? culture?.EnglishName ?? originalName;
                languages.Add(new Subtag(code, name, originalName, aliases.ToArray()));
            }
            else if (fields[0] == "region")
            {
                nativeRegions.TryGetValue(code, out RegionInfo? region);
                string name = commonRegionNames.GetValueOrDefault(code) ?? region?.EnglishName ?? originalName;
                regions.Add(new Subtag(code, name, originalName, region is null ? [] : [region.ThreeLetterISORegionName, region.NativeName]));
            }
        }
        var comparer = StringComparer.Create(CultureInfo.GetCultureInfo("en"), ignoreCase: true);
        return new(languages.OrderBy(entry => entry.Name, comparer).ThenBy(entry => entry.Code).ToArray(),
            regions.OrderBy(entry => entry.Name, comparer).ThenBy(entry => entry.Code).ToArray());
    }

    private sealed record SubtagCatalog(Subtag[] Languages, Subtag[] Regions);
    private sealed record Subtag(string Code, string Name, string OriginalName, string[] Aliases)
    {
        public string DisplayCode => Code.Length == 0 ? "—" : Code;
    }
}
