using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MkvPrep.Core;

namespace MkvPrep.App;

public partial class TechnicalInfoWindow : Window
{
    private readonly CancellationTokenSource lifetime = new();
    private ICollectionView? metadataView;
    private int totalRows;

    public TechnicalInfoWindow(string title, Func<CancellationToken, Task<IReadOnlyList<TechnicalMetadataRow>>> load)
    {
        InitializeComponent();
        Title = title;
        Loaded += async (_, _) =>
        {
            SearchBox.Focus();
            var token = lifetime.Token;
            try
            {
                var rows = await load(token);
                if (token.IsCancellationRequested) return;
                totalRows = rows.Count;
                metadataView = CollectionViewSource.GetDefaultView(rows);
                metadataView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(TechnicalMetadataRow.Section)));
                MetadataGrid.ItemsSource = metadataView;
                ApplySearch();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) LoadingText.Text = $"Could not read the information.\n{ex.Message}";
            }
        };
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
        };
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) => ApplySearch();

    private void ApplySearch()
    {
        if (metadataView is null) return;
        var terms = SearchBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        metadataView.Filter = terms.Length == 0 ? null : item => item is TechnicalMetadataRow row && terms.All(term =>
            row.Field.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            row.Value.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            row.Section.Contains(term, StringComparison.OrdinalIgnoreCase));

        int matches = metadataView.OfType<TechnicalMetadataRow>().Count();
        SearchCount.Text = terms.Length == 0 ? $"{totalRows:N0} fields" : $"{matches:N0} {(matches == 1 ? "result" : "results")}";
        LoadingText.Text = terms.Length == 0 ? "No technical information is available." : "No matching information.";
        LoadingText.Visibility = matches == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (metadataView.OfType<TechnicalMetadataRow>().FirstOrDefault() is { } first)
            MetadataGrid.ScrollIntoView(first);
    }
}
