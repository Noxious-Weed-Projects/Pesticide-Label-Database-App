namespace PesticideLabels.App.Pages;

/// <summary>Shows one saved label PDF inside the app.</summary>
public sealed class LabelViewerPage : ContentPage
{
    private readonly string _pdfPath;
    private readonly WebView _web = new();
    private readonly Label _status = new() { Padding = 16, TextColor = Palette.Muted, IsVisible = false };
    private bool _loaded;
    private bool _busy;
    private bool _closing;
#if ANDROID
    private bool _showing;
    private CancellationTokenSource? _drawing;
#endif

    /// <param name="caution">Shown above the document when it is, or may be, something other than the current label.</param>
    public LabelViewerPage(string pdfPath, string title, string? caution = null)
    {
        _pdfPath = pdfPath;
        Title = title;

        var open = new ToolbarItem { Text = "Open / print" };
        open.Clicked += async (_, _) => await OpenExternallyAsync();
        ToolbarItems.Add(open);
        var again = new ToolbarItem { Text = "Download again", Order = ToolbarItemOrder.Secondary };
        again.Clicked += async (_, _) => await DownloadAgainAsync();
        ToolbarItems.Add(again);

        // The viewer shows a file saved on this device. A link inside a PDF must not turn it into a web browser.
        _web.Navigating += (_, e) =>
        {
            if (!_closing && !e.Url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                e.Cancel = true;
        };

        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star),
            },
        };
        grid.Add(new PaperBanner(), 0, 0);
        if (caution is not null)
        {
            grid.Add(new Border
            {
                BackgroundColor = Palette.ErrorBackground,
                StrokeThickness = 0,
                Padding = new Thickness(14, 8),
                Content = new Label { Text = caution, TextColor = Palette.ErrorText, FontFamily = "OpenSansSemibold", FontSize = 14, LineBreakMode = LineBreakMode.WordWrap },
            }, 0, 1);
        }
        grid.Add(_status, 0, 2);
        grid.Add(_web, 0, 3);
        Content = grid;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        // A document that is open is in use, however long ago it was opened.
        AppServices.DocumentInViewer = _pdfPath;
        AppServices.Library.KeepDocument(_pdfPath);
#if ANDROID
        _showing = true;
#endif
        if (_loaded)
            return;
        _loaded = true;
        try
        {
#if ANDROID
            // Android's WebView cannot display a PDF, so the pages are drawn to images first.
            _status.IsVisible = true;
            _status.Text = "Preparing the label…";
            var progress = new Progress<(int Page, int Total)>(p => _status.Text = $"Preparing page {p.Page} of {p.Total}…");
            var folder = AppServices.PagesFolder(_pdfPath);
            string index;
            while (true)
            {
                // Leaving the viewer stops the drawing (see OnDisappearing), so it does not carry on unseen.
                using var drawing = new CancellationTokenSource();
                _drawing = drawing;
                try
                {
                    index = await Task.Run(() => PdfPages.Render(_pdfPath, folder, progress, drawing.Token));
                    break;
                }
                catch (OperationCanceledException) when (drawing.IsCancellationRequested)
                {
                    // The viewer may be showing again before the drawing has stopped: start again now.
                    if (_showing)
                        continue;
                    // Otherwise start again the next time it is shown.
                    _loaded = false;
                    return;
                }
                finally
                {
                    _drawing = null;
                }
            }
            _status.IsVisible = false;
            _web.Source = new UrlWebViewSource { Url = "file://" + index };
#else
            _web.Source = new UrlWebViewSource { Url = new Uri(_pdfPath).AbsoluteUri };
            await Task.CompletedTask;
#endif
        }
        catch (Exception ex)
        {
            _web.IsVisible = false;
            _status.IsVisible = true;
            _status.TextColor = Palette.ErrorText;
            _status.Text = $"This label could not be displayed ({ex.Message}). Try \"Open / print\". {PaperCopy.OnFailure}";
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        if (AppServices.DocumentInViewer == _pdfPath)
            AppServices.DocumentInViewer = null;
#if ANDROID
        _showing = false;
        _drawing?.Cancel();
#endif
    }

    private async Task OpenExternallyAsync()
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            await Launcher.Default.OpenAsync(new OpenFileRequest(Title, new ReadOnlyFile(_pdfPath, "application/pdf")));
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Could not open the PDF", $"{ex.Message}\n\n{PaperCopy.OnFailure}", "OK");
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// For a saved copy that is damaged or will not display: removes it from the device, so that
    /// opening the document again downloads it afresh.
    /// </summary>
    private async Task DownloadAgainAsync()
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            if (!await DisplayAlertAsync("Download this document again?",
                    "The copy saved on this device is removed. Opening the document again downloads a fresh copy, which needs the internet. " +
                    "Without a connection the document cannot be opened until there is one.\n\n" + PaperCopy.Short,
                    "Remove the saved copy", "Cancel"))
            {
                return;
            }
            AppServices.DocumentInViewer = null;
            _closing = true;
#if !ANDROID
            // The viewer has the file open; let go of it before it is deleted.
            _web.Source = new HtmlWebViewSource { Html = "<html></html>" };
            await Task.Delay(300);
#endif
#if ANDROID
            // Stop drawing pages, and do not start again when the drawing reports that it was stopped.
            _showing = false;
            _drawing?.Cancel();
#endif
            AppServices.Library.ForgetDocument(_pdfPath);
#if ANDROID
            try
            {
                var pages = AppServices.PagesFolder(_pdfPath);
                if (Directory.Exists(pages))
                    Directory.Delete(pages, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A page was still being drawn. The pages of a PDF that is gone are removed at the next cleanup.
            }
#endif
            await Navigation.PopAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _closing = false;
            AppServices.DocumentInViewer = _pdfPath;
#if !ANDROID
            if (File.Exists(_pdfPath))
                _web.Source = new UrlWebViewSource { Url = new Uri(_pdfPath).AbsoluteUri };
#endif
            await DisplayAlertAsync("Could not remove the saved copy", $"{ex.Message}\n\n{PaperCopy.OnFailure}", "OK");
        }
        finally
        {
            _busy = false;
        }
    }
}
