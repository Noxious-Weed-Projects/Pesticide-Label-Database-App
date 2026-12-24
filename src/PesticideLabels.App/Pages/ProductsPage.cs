using PesticideLabels.Core;

namespace PesticideLabels.App.Pages;

public sealed record ProductRow(CountyProduct Product, string Name, string Subtitle, Color SubtitleColor);

/// <summary>The county product list, with search and "download all labels".</summary>
public sealed class ProductsPage : ContentPage
{
    private readonly SearchBar _search = new() { Placeholder = "Search products or EPA Reg. No." };
    private readonly CollectionView _list = new() { SelectionMode = SelectionMode.None };
    private readonly Label _status = new() { FontSize = 13, TextColor = Palette.Muted, Padding = new Thickness(14, 6) };
    private readonly Button _download = new() { Text = DownloadText, Margin = new Thickness(14, 4, 14, 10) };
    private const string DownloadText = "Download all labels for offline use";

    private List<CountyProduct> _products = [];
    private bool _downloading;
    private CancellationTokenSource? _stopDownload;

    public ProductsPage()
    {
        Title = "Rush County Pesticide Labels";

        _list.ItemTemplate = new DataTemplate(() =>
        {
            var name = new Label { FontSize = 18, FontFamily = "OpenSansSemibold" };
            name.SetBinding(Label.TextProperty, Binding.Create(static (ProductRow r) => r.Name));
            var subtitle = new Label { FontSize = 14 };
            subtitle.SetBinding(Label.TextProperty, Binding.Create(static (ProductRow r) => r.Subtitle));
            subtitle.SetBinding(Label.TextColorProperty, Binding.Create(static (ProductRow r) => r.SubtitleColor));

            var row = new VerticalStackLayout { Padding = new Thickness(16, 12), Spacing = 2, Children = { name, subtitle } };
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (sender, _) =>
            {
                if ((sender as BindableObject)?.BindingContext is ProductRow selected)
                    await Navigation.PushAsync(new ProductDetailPage(selected.Product.Id));
            };
            row.GestureRecognizers.Add(tap);
            return row;
        });
        _list.EmptyView = new Label { Text = "No products match.", Padding = 24, TextColor = Palette.Muted };

        _search.TextChanged += (_, _) => ApplyFilter();
        _download.Clicked += async (_, _) => await DownloadAllAsync();

        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto),
            },
        };
        grid.Add(new PaperBanner(), 0, 0);
        grid.Add(_search, 0, 1);
        grid.Add(_list, 0, 2);
        grid.Add(_status, 0, 3);
        grid.Add(_download, 0, 4);
        Content = grid;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            _products = await AppServices.Library.LoadProductsAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = $"The product list could not be read from this device ({ex.Message}). {PaperCopy.OnFailure}";
            return;
        }
        ApplyFilter();
        if (!_downloading)
            ShowCounts();
        if (AppServices.Library.TakeProductListWasDamaged())
        {
            await DisplayAlertAsync("The product list was reset",
                "The product list saved on this device could not be read, so the list that came with the app is shown instead. " +
                "EPA numbers that were entered or confirmed on this device have to be checked against the containers again. " +
                "The unreadable file was kept on the device as products.damaged.json.\n\n" + PaperCopy.Short, "OK");
        }
    }

    private void ShowCounts()
    {
        var withNumber = _products.Count(p => p.HasRegNo);
        var needNumber = _products.Count(p => p.Source == LabelSource.Ppls && !p.HasRegNo);
        var noLabel = _products.Count(p => p.Source == LabelSource.NoEpaLabel);
        _status.Text = $"{_products.Count} products · {withNumber} with EPA labels · {needNumber} need a registration number · {noLabel} with no EPA label";
        if (Features.RemovesUnusedDocuments)
            _status.Text += "\n" + PaperCopy.Removal;
        _status.Text += "\n" + AppServices.VersionText;
    }

    private void ApplyFilter()
    {
        var text = _search.Text?.Trim() ?? "";
        _list.ItemsSource = _products
            .Where(p => text.Length == 0
                        || p.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                        || (p.EpaRegNo?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(ToRow)
            .ToList();
    }

    private static ProductRow ToRow(CountyProduct p) => p switch
    {
        { Source: LabelSource.NoEpaLabel } => new(p, p.Name, "No EPA label — use the paper label and SDS", Palette.Muted),
        { HasRegNo: false } => new(p, p.Name, "EPA registration number needed — tap to add it", Colors.OrangeRed),
        { Confirmed: true } => new(p, p.Name, $"EPA Reg. No. {p.EpaRegNo}", Palette.Green),
        _ => new(p, p.Name, $"EPA Reg. No. {p.EpaRegNo} · not yet checked against the container", Palette.Muted),
    };

    private async Task DownloadAllAsync()
    {
        if (_downloading)
        {
            // While it runs, the button stops the download.
            _stopDownload?.Cancel();
            return;
        }
        _downloading = true;
        _download.Text = "Stop the download";
        using var stop = new CancellationTokenSource();
        _stopDownload = stop;
        try
        {
            var progress = new Progress<DownloadProgress>(p =>
                _status.Text = p.Current.Length > 0 ? $"Downloading {p.Done + 1} of {p.Total}: {p.Current}…" : "Finishing…");
            var summary = await AppServices.Library.DownloadAllLatestAsync(_products, progress, stop.Token);
            await DisplayAlertAsync("Download finished", Describe(summary), "OK");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            await DisplayAlertAsync("Download stopped",
                "The download was stopped before it finished. The labels saved so far stay on this device.\n\n" + PaperCopy.Short, "OK");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await DisplayAlertAsync("Download failed", $"{ex.Message}\n\n{PaperCopy.OnFailure}", "OK");
        }
        finally
        {
            _stopDownload = null;
            _downloading = false;
            _download.Text = DownloadText;
            ShowCounts();
        }
    }

    private string Describe(DownloadSummary summary)
    {
        var message = $"{summary.Saved} EPA label(s) downloaded, {summary.AlreadySaved} already on this device.";
        if (summary.Failed.Count > 0)
            message += $"\n\n{summary.Failed.Count} could not be downloaded:\n• " + string.Join("\n• ", summary.Failed);
        if (summary.NotChecked.Count > 0)
        {
            message += $"\n\nEPA could not be asked about {summary.NotChecked.Count} product(s). The label saved on this device was kept, " +
                       "but EPA may have accepted a newer one. Try again while connected:\n• " + string.Join("\n• ", summary.NotChecked);
        }

        var noEpaLabel = _products.Count(p => p.Source == LabelSource.NoEpaLabel);
        message += "\n\n" + PaperCopy.NotInDownloadAll;
        if (noEpaLabel > 0)
            message += $" That includes everything for the {noEpaLabel} product(s) with no EPA label.";
        if (summary.OtherDocumentsKept > 0 && Features.RemovesUnusedDocuments)
            message += $" The {summary.OtherDocumentsKept} other document(s) already saved on this device were kept for another 7 days.";

        if (Features.RemovesUnusedDocuments)
            message += "\n\n" + PaperCopy.Removal;
        return message + "\n\n" + PaperCopy.Short;
    }
}
