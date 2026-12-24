using PesticideLabels.Core;

namespace PesticideLabels.App.Pages;

/// <summary>One county product: its EPA details and labels, and its label and Safety Data Sheet from CDMS.</summary>
public sealed class ProductDetailPage : ContentPage
{
    private const int LabelsShownAtFirst = 4;

    private readonly string _productId;
    private readonly VerticalStackLayout _body = new() { Padding = 16, Spacing = 12 };
    private readonly ActivityIndicator _busy = new() { IsVisible = false, HorizontalOptions = LayoutOptions.Start };
    private readonly VerticalStackLayout _sds = new() { Spacing = 10, Margin = new Thickness(0, 14, 0, 0) };
    private readonly ActivityIndicator _sdsBusy = new() { IsVisible = false, HorizontalOptions = LayoutOptions.Start };
    private CountyProduct? _product;
    private bool _showAllLabels;
    private bool _showSupplemental;
    private bool _opening;
    private int _loadVersion;
    private int _sdsLoad;
    private bool _showAllCandidates;

    public ProductDetailPage(string productId)
    {
        _productId = productId;
        var grid = new Grid { RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star) } };
        grid.Add(new PaperBanner(), 0, 0);
        grid.Add(new ScrollView { Content = _body }, 0, 1);
        Content = grid;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            await LoadAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await DisplayAlertAsync("Could not read the product list", $"{ex.Message}\n\n{PaperCopy.OnFailure}", "OK");
        }
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        var products = await AppServices.Library.LoadProductsAsync();
        _product = products.FirstOrDefault(p => p.Id == _productId);
        if (_product is null)
        {
            await Navigation.PopAsync();
            return;
        }
        Title = _product.Name;

        // CDMS is a different site, so it is looked up alongside EPA.
        var sds = LoadSdsAsync(version);

        if (!_product.HasRegNo)
        {
            Render(null, null);
            await sds;
            return;
        }

        // Show what is saved on the device straight away, then check EPA for anything newer.
        var saved = await AppServices.Library.GetSavedProductAsync(_product.EpaRegNo!);
        if (version != _loadVersion)
            return;
        Render(saved.Product is null ? null : saved, "Checking EPA for the current label list…");

        var live = await AppServices.Library.GetProductAsync(_product.EpaRegNo!);
        if (version != _loadVersion)
            return;
        Render(live, null);
        await sds;
    }

    private void Render(ProductLookup? lookup, string? working)
    {
        RenderLabels(lookup, working);
        _body.Add(_sds);
    }

    private void RenderLabels(ProductLookup? lookup, string? working)
    {
        var product = _product!;
        _body.Children.Clear();

        _body.Add(new Label { Text = product.Name, FontSize = 26, FontFamily = "OpenSansSemibold" });

        if (product.Source == LabelSource.NoEpaLabel)
        {
            _body.Add(Notice("No EPA label for this product",
                (product.Note ?? "Use the paper label and SDS from the supplier.") + " The manufacturer's label may be on CDMS, below.", warning: true));
            _body.Add(EditButton("This product does have an EPA Reg. No."));
            return;
        }

        if (!product.HasRegNo)
        {
            _body.Add(Notice("EPA registration number needed",
                "Several EPA products match this name. Read the EPA Reg. No. from the container and enter it so the right label is shown. " +
                "Until then, use your paper copy. The manufacturer's label may be on CDMS, below.", warning: true));
            _body.Add(EditButton("Enter the EPA Reg. No."));
            return;
        }

        _body.Add(new Label { Text = $"EPA Reg. No. {product.EpaRegNo}", FontSize = 18 });
        if (!product.Confirmed)
        {
            var origin = SeedProducts.OriginOfNumber(product) switch
            {
                SeedProducts.NumberOrigin.CountyList => "This number is from the county chemical list. Nobody has compared it with the container on this device yet.",
                SeedProducts.NumberOrigin.NameMatch => "This number was matched by product name only, and other products have similar names.",
                _ => "This number was entered on this device without ticking that it was compared with the container.",
            };
            _body.Add(Notice("Not yet checked against the container",
                origin + " Compare it with the EPA Reg. No. printed on the container before relying on this label.",
                warning: true));
        }
        _body.Add(EditButton(product.Confirmed ? "Change the EPA Reg. No." : "Check or change the EPA Reg. No."));

        if (working is not null)
            _body.Add(new Label { Text = working, TextColor = Palette.Muted });

        if (lookup?.Error is { } error)
        {
            var text = lookup.Product is null
                ? $"{error} {PaperCopy.OnFailure}"
                : $"{error} Showing the copy saved on this device on {lookup.FetchedAt:MMMM d, yyyy}; a newer label may exist. {PaperCopy.OnFailure}";
            _body.Add(Notice("Could not get this product from EPA", text, warning: false));
        }

        if (lookup?.Product is not { } ppls)
            return;

        if (ppls.IsRestrictedUse)
            _body.Add(Notice("Restricted Use Pesticide", "EPA lists this product as restricted use.", warning: false));
        if (ppls.IsNotActive)
        {
            var status = string.IsNullOrWhiteSpace(ppls.ProductStatus) ? "cancelled" : ppls.ProductStatus.Trim();
            var since = string.IsNullOrWhiteSpace(ppls.ProductStatusDate) ? "" : $" (status date {ppls.ProductStatusDate.Trim()})";
            _body.Add(Notice("Not an active EPA registration",
                $"EPA lists this registration as {status}{since}. Check that the number matches the container, " +
                "and find out whether the product may still be used before applying it.", warning: false));
        }

        var details = new VerticalStackLayout { Spacing = 4 };
        details.Add(Fact("EPA product name", ppls.ProductName));
        details.Add(Fact("Registrant", ppls.Companies.FirstOrDefault()?.Name));
        details.Add(Fact("Status", ppls.ProductStatus));
        details.Add(Fact("Signal word", ppls.SignalWord));
        details.Add(Fact("Formulation", string.Join(", ", ppls.Formulations.Select(f => f.Formulation).Where(f => !string.IsNullOrWhiteSpace(f)))));
        foreach (var ingredient in ppls.ActiveIngredients)
            details.Add(Fact("Active ingredient", ingredient.Percent is { } pct ? $"{ingredient.Name} ({pct:0.##}%)" : ingredient.Name));
        if (!string.Equals(ppls.EpaRegNo, product.EpaRegNo, StringComparison.Ordinal))
            details.Add(Fact("Label filed under", $"{ppls.EpaRegNo} (parent registration of this distributor product)"));
        _body.Add(details);

        _body.Add(new Label { Text = "Labels accepted by EPA", FontSize = 20, FontFamily = "OpenSansSemibold", Margin = new Thickness(0, 10, 0, 0) });
        _body.Add(new Label
        {
            Text = "These are the labels EPA accepted for this registration. The label on your container may be a different version, and it is the one to follow.",
            TextColor = Palette.Muted,
            FontSize = 14,
        });
        _body.Add(_busy);

        var labels = ppls.LabelsNewestFirst;
        if (labels.Count == 0)
        {
            _body.Add(Notice("No label PDF on file",
                $"EPA lists no label PDF for this registration. The manufacturer's label may be on CDMS, below. {PaperCopy.OnFailure}", warning: true));
            return;
        }

        var shown = _showAllLabels ? labels : [.. labels.Take(LabelsShownAtFirst)];
        for (var i = 0; i < shown.Count; i++)
            _body.Add(LabelButton(shown[i], newest: i == 0, labels[0], lookup));

        if (!_showAllLabels && labels.Count > LabelsShownAtFirst)
        {
            var more = new Button { Text = $"Show {labels.Count - LabelsShownAtFirst} older labels", BackgroundColor = Colors.Transparent, TextColor = Palette.Green };
            more.Clicked += (_, _) =>
            {
                _showAllLabels = true;
                Render(lookup, working);
            };
            _body.Add(more);
        }
    }

    private Button LabelButton(PplsLabelFile file, bool newest, PplsLabelFile newestFile, ProductLookup lookup)
    {
        var date = file.AcceptedDate is { } d ? d.ToString("MMMM d, yyyy") : file.FileName;
        var saved = AppServices.Library.IsLabelSaved(file.FileName);
        var button = new Button
        {
            Text = (newest ? "Newest label — accepted " : "Accepted ") + date + (saved ? "   ✓ saved on this device" : "   (needs internet)"),
            BackgroundColor = newest ? Palette.Green : Colors.Transparent,
            TextColor = newest ? Colors.White : Palette.Green,
            BorderColor = Palette.Green,
            BorderWidth = 1,
            FontSize = 16,
            Padding = new Thickness(14, 12),
            LineBreakMode = LineBreakMode.WordWrap,
        };
        // The viewer says so when the label is not the newest, or may not be.
        string? caution = null;
        if (!newest)
        {
            var newestDate = newestFile.AcceptedDate is { } n ? n.ToString("MMMM d, yyyy") : newestFile.FileName;
            caution = $"OLDER LABEL. EPA accepted a newer label for this registration ({newestDate}). The label on the container is the one to follow.";
        }
        else if (lookup.Error is not null || lookup.FromSavedCopy)
        {
            // From the copy saved on the device: EPA could not be reached, or has not answered yet.
            caution = $"Not checked with EPA just now. This was the newest label when this device last checked, on {lookup.FetchedAt:MMMM d, yyyy}; a newer one may exist.";
        }
        var title = $"{_product!.Name} — {(newest ? "" : "older label, ")}{date}";
        button.Clicked += async (_, _) => await OpenLabelAsync(file, title, caution);
        return button;
    }

    private async Task OpenLabelAsync(PplsLabelFile file, string title, string? caution)
    {
        if (_opening)
            return;
        _opening = true;
        _busy.IsVisible = _busy.IsRunning = true;
        try
        {
            var path = await AppServices.Library.EnsureLabelAsync(file.FileName);
            await Navigation.PushAsync(new LabelViewerPage(path, title, caution));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException)
        {
            await DisplayAlertAsync("Could not open this label", $"{LabelLibrary.Describe(ex)}\n\n{PaperCopy.OnFailure}", "OK");
        }
        finally
        {
            _busy.IsVisible = _busy.IsRunning = false;
            _opening = false;
        }
    }

    // ---- Labels and Safety Data Sheets from CDMS -----------------------------------------

    private const string PaperSds = "Use the paper label and SDS from the supplier.";
    private const int CandidatesShown = 12;
    private const int CdmsDocumentsShownAtFirst = 25;

    /// <summary>The groups of CDMS documents staff asked to see in full, by the name on the button that shows the rest.</summary>
    private readonly HashSet<string> _cdmsGroupsShownInFull = [];

    private async Task LoadSdsAsync(int version)
    {
        var product = _product!;
        // A lookup started before staff chose another CDMS product must not draw over, or undo, that choice.
        var load = ++_sdsLoad;
        bool Stale() => version != _loadVersion || load != _sdsLoad;
        var matchedAtStart = product.CdmsProductId;
        try
        {
            var saved = await AppServices.Library.GetSavedSdsAsync(product);
            if (Stale())
                return;
            RenderSds(saved, "Checking CDMS for the label and Safety Data Sheet…");
            var live = await AppServices.Library.FindSdsAsync(product);
            if (Stale())
                return;
            // A match made by EPA Reg. No. is remembered so the document list is there without a connection.
            if (matchedAtStart is null && product.CdmsProductId is null && live is { Match: { } match, Error: null })
                await SaveSdsMatchAsync(match.Id);
            if (Stale())
                return;
            RenderSds(live, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!Stale())
                RenderSds(new SdsLookup(null, [], [], false, null, ex.Message), null);
        }
    }

    private async Task SaveSdsMatchAsync(int? cdmsProductId)
    {
        if (await AppServices.Library.UpdateProductAsync(_productId, saved => saved.CdmsProductId = cdmsProductId))
            _product!.CdmsProductId = cdmsProductId;
    }

    private void RenderSds(SdsLookup? lookup, string? working)
    {
        _sds.Children.Clear();
        _sds.Add(new Label { Text = "Label and Safety Data Sheet from CDMS", FontSize = 20, FontFamily = "OpenSansSemibold" });
        _sds.Add(new Label
        {
            Text = "From the CDMS Label Database (cdms.net), where manufacturers post their own labels and sheets. " +
                   "Check that the product name and manufacturer match your container. The label on the container is the one to follow.",
            TextColor = Palette.Muted,
            FontSize = 14,
        });
        if (working is not null)
            _sds.Add(new Label { Text = working, TextColor = Palette.Muted });
        if (lookup is null)
            return;

        if (lookup.Error is { } error)
        {
            var text = lookup.Match is null
                ? $"{error} {PaperSds}"
                : lookup.DocumentsNotFetched
                    ? $"{error} {PaperSds}"
                    : $"{error} Showing the list saved on this device on {lookup.FetchedAt:MMMM d, yyyy}; newer documents may exist. {PaperSds}";
            _sds.Add(Notice("Could not get this product from CDMS", text, warning: false));
        }

        if (lookup.Match is { } match)
        {
            var details = new VerticalStackLayout { Spacing = 4 };
            details.Add(Fact("CDMS product", match.Name.Trim()));
            details.Add(Fact("Manufacturer", match.Manufacturer));
            details.Add(Fact("EPA Reg. No. on CDMS", match.EpaRegNo));
            _sds.Add(details);

            var product = _product!;
            if (product.HasRegNo && !CdmsClient.HasRegNo(match, product.EpaRegNo))
            {
                _sds.Add(Notice("Different EPA Reg. No. on CDMS",
                    $"This product's EPA Reg. No. is {product.EpaRegNo}, but CDMS shows " +
                    (string.IsNullOrWhiteSpace(match.EpaRegNo) ? "no number" : match.EpaRegNo.Trim()) +
                    " for the product chosen here. These documents may be for a different product. Check them against the container, or choose another product below.",
                    warning: false));
            }
            // A product with no name is one whose details are not known on this device, not one from outside the US.
            if (!match.IsUs && !string.IsNullOrWhiteSpace(match.Name))
            {
                _sds.Add(Notice("Not a US product on CDMS",
                    "CDMS does not list the product chosen here as sold in the United States. Its label may not apply here.", warning: false));
            }
            _sds.Add(_sdsBusy);

            if (lookup.DocumentsNotFetched)
            {
                // Chosen, but the list of its documents has never been read: empty does not mean CDMS has none.
                if (lookup.Error is null)
                {
                    _sds.Add(Notice("Documents not downloaded yet",
                        $"No list of this product's labels and Safety Data Sheets is saved on this device. It is read from CDMS when there is a connection. {PaperSds}", warning: true));
                }
            }
            else
            {
                // The product's own label first; 24(c), 2(ee) and other supplemental documents on request.
                var main = lookup.Labels.Where(l => l.IsMainLabel).ToList();
                var supplemental = lookup.Labels.Where(l => !l.IsMainLabel).ToList();

                _sds.Add(SubHeading("Manufacturer's label"));
                if (main.Count == 0 && supplemental.Count > 0)
                {
                    _sds.Add(Notice("No main label on CDMS",
                        $"CDMS has only supplemental documents for this product, not its main label. A supplemental document does not replace the label. {PaperCopy.OnFailure}", warning: true));
                }
                else if (main.Count == 0 && lookup.Error is null)
                {
                    _sds.Add(Notice("No label on CDMS", $"CDMS lists this product but has no label for it. {PaperCopy.OnFailure}", warning: true));
                }
                AddCdmsButtons(main, "label(s)",
                    (label, i) => CdmsButton(label, "Label", filled: i == 0 && !_product!.HasRegNo),
                    () => RenderSds(lookup, working));
                if (supplemental.Count > 0 && !_showSupplemental)
                {
                    var more = new Button
                    {
                        Text = $"Show {supplemental.Count} supplemental label document(s)",
                        HorizontalOptions = LayoutOptions.Start,
                        BackgroundColor = Colors.Transparent,
                        TextColor = Palette.Green,
                    };
                    more.Clicked += (_, _) =>
                    {
                        _showSupplemental = true;
                        RenderSds(lookup, working);
                    };
                    _sds.Add(more);
                }
                else
                {
                    AddCdmsButtons(supplemental, "supplemental label document(s)",
                        (document, _) => CdmsButton(document, string.IsNullOrWhiteSpace(document.DocType) ? "Supplemental label document" : document.DocType.Trim(), filled: false),
                        () => RenderSds(lookup, working));
                }

                _sds.Add(SubHeading("Safety Data Sheet"));
                if (lookup.Sheets.Count == 0 && lookup.Error is null)
                    _sds.Add(Notice("No Safety Data Sheet on CDMS", $"CDMS lists this product but has no Safety Data Sheet for it. {PaperSds}", warning: true));
                AddCdmsButtons(lookup.Sheets, "Safety Data Sheet(s)",
                    (sheet, _) => CdmsButton(sheet, "Safety Data Sheet", filled: false),
                    () => RenderSds(lookup, working));
            }

            var other = new Button { Text = "Not the product on your container? Choose another", HorizontalOptions = LayoutOptions.Start, BackgroundColor = Colors.Transparent, TextColor = Palette.Green };
            other.Clicked += async (_, _) => await ChooseAnotherSdsProductAsync();
            _sds.Add(other);
            return;
        }

        if (lookup.Error is not null)
            return;

        if (lookup.Candidates.Count == 0)
        {
            _sds.Add(Notice("Not found on CDMS",
                $"CDMS has no product with this name. Not every manufacturer posts its products there. {PaperSds}", warning: true));
            return;
        }

        _sds.Add(new Label { Text = "CDMS lists these products with a similar name. Choose the one that matches your container.", FontSize = 16 });
        _sds.Add(_sdsBusy);
        var shown = _showAllCandidates ? lookup.Candidates.Count : Math.Min(lookup.Candidates.Count, CandidatesShown);
        foreach (var candidate in lookup.Candidates.Take(shown))
            _sds.Add(CandidateButton(candidate));
        if (shown < lookup.Candidates.Count)
        {
            var more = new Button
            {
                Text = $"Show {lookup.Candidates.Count - shown} more",
                HorizontalOptions = LayoutOptions.Start,
                BackgroundColor = Colors.Transparent,
                TextColor = Palette.Green,
            };
            more.Clicked += (_, _) =>
            {
                _showAllCandidates = true;
                RenderSds(lookup, working);
            };
            _sds.Add(more);
        }
    }

    private Button CandidateButton(CdmsProduct candidate)
    {
        var regNo = string.IsNullOrWhiteSpace(candidate.EpaRegNo) ? "" : $"   EPA {candidate.EpaRegNo}";
        var button = new Button
        {
            Text = $"{candidate.Name.Trim()} — {candidate.Manufacturer}{regNo}" + (candidate.IsUs ? "" : "   (not a US product)"),
            BackgroundColor = Colors.Transparent,
            TextColor = candidate.IsUs ? Palette.Green : Palette.Muted,
            BorderColor = candidate.IsUs ? Palette.Green : Palette.Muted,
            BorderWidth = 1,
            HorizontalOptions = LayoutOptions.Fill,
            LineBreakMode = LineBreakMode.WordWrap,
        };
        button.Clicked += async (_, _) => await ChooseCandidateAsync(candidate);
        return button;
    }

    private async Task ChooseCandidateAsync(CdmsProduct candidate)
    {
        if (_opening)
            return;
        _opening = true;
        try
        {
            // The automatic match needs a US product with the same EPA number; a choice made by hand gets the same questions.
            var product = _product!;
            var doubts = new List<string>();
            if (!candidate.IsUs)
                doubts.Add("CDMS does not list it as a product sold in the United States.");
            if (product.HasRegNo && !CdmsClient.HasRegNo(candidate, product.EpaRegNo))
            {
                doubts.Add($"This product's EPA Reg. No. is {product.EpaRegNo}, but CDMS shows " +
                           (string.IsNullOrWhiteSpace(candidate.EpaRegNo) ? "no number" : candidate.EpaRegNo.Trim()) + " for it.");
            }
            if (doubts.Count > 0
                && !await DisplayAlertAsync("Is this the product on your container?",
                    $"{candidate.Name.Trim()} — {candidate.Manufacturer}\n\n{string.Join("\n", doubts)}\n\nIts label may not be the one for your container.",
                    "Choose it anyway", "Cancel"))
            {
                return;
            }

            // Anything still being looked up for the earlier choice is out of date from here on.
            _sdsLoad++;
            try
            {
                await AppServices.Library.RememberSdsMatchAsync(candidate);
                await SaveSdsMatchAsync(candidate.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await DisplayAlertAsync("Could not save the choice", $"{ex.Message}\n\n{PaperSds}", "OK");
                return;
            }
        }
        finally
        {
            _opening = false;
        }
        await LoadSdsAsync(_loadVersion);
    }

    private async Task ChooseAnotherSdsProductAsync()
    {
        if (_opening)
            return;
        _opening = true;
        _sdsBusy.IsVisible = _sdsBusy.IsRunning = true;
        var version = _loadVersion;
        // The list to choose from replaces whatever an earlier lookup is still fetching.
        var load = ++_sdsLoad;
        var searchFailed = false;
        try
        {
            // Searching by name alone lists every product with a similar name instead of settling on one.
            var byName = new CountyProduct { Name = _product!.Name, SearchHint = _product.SearchHint };
            var lookup = await AppServices.Library.FindSdsAsync(byName);
            if (version != _loadVersion || load != _sdsLoad)
                return;
            if (lookup.Error is { } error)
            {
                await DisplayAlertAsync("Could not search CDMS", $"{error}\n\n{PaperSds}", "OK");
                searchFailed = true;
            }
            else
            {
                _showAllCandidates = false;
                RenderSds(lookup, null);
            }
        }
        finally
        {
            _sdsBusy.IsVisible = _sdsBusy.IsRunning = false;
            _opening = false;
        }
        // The lookup this search replaced was dropped, so show the saved choice again. The buttons work meanwhile.
        if (searchFailed && version == _loadVersion && load == _sdsLoad)
            await LoadSdsAsync(version);
    }

    private static Label SubHeading(string text) =>
        new() { Text = text, FontSize = 17, FontFamily = "OpenSansSemibold", Margin = new Thickness(0, 6, 0, 0) };

    /// <summary>
    /// Adds the buttons of one group of CDMS documents: the first <see cref="CdmsDocumentsShownAtFirst"/>,
    /// and the rest once staff ask for them, so that a long list does not fill the page with buttons.
    /// <paramref name="what"/> names the group on the button that shows the rest.
    /// </summary>
    private void AddCdmsButtons(IReadOnlyList<CdmsDocument> documents, string what, Func<CdmsDocument, int, Button> button, Action renderAgain)
    {
        var shown = _cdmsGroupsShownInFull.Contains(what) ? documents.Count : Math.Min(documents.Count, CdmsDocumentsShownAtFirst);
        for (var i = 0; i < shown; i++)
            _sds.Add(button(documents[i], i));
        if (shown == documents.Count)
            return;

        var more = new Button
        {
            Text = $"Show {documents.Count - shown} more {what}",
            HorizontalOptions = LayoutOptions.Start,
            BackgroundColor = Colors.Transparent,
            TextColor = Palette.Green,
        };
        more.Clicked += (_, _) =>
        {
            _cdmsGroupsShownInFull.Add(what);
            renderAgain();
        };
        _sds.Add(more);
    }

    /// <summary>A button that opens one CDMS document; <paramref name="kind"/> says what it is.</summary>
    private Button CdmsButton(CdmsDocument sheet, string kind, bool filled)
    {
        var languages = sheet.LanguageCodes.Count > 0 ? $" ({string.Join(", ", sheet.LanguageCodes)})" : "";
        var description = string.IsNullOrWhiteSpace(sheet.Description) ? sheet.FileName : sheet.Description.Trim();
        var saved = AppServices.Library.IsSdsSaved(sheet.FileName);
        var button = new Button
        {
            Text = $"{kind}{languages} — {description}" + (saved ? "   ✓ saved on this device" : "   (needs internet)"),
            BackgroundColor = filled ? Palette.Green : Colors.Transparent,
            TextColor = filled ? Colors.White : Palette.Green,
            BorderColor = Palette.Green,
            BorderWidth = 1,
            FontSize = 16,
            Padding = new Thickness(14, 12),
            LineBreakMode = LineBreakMode.WordWrap,
        };
        button.Clicked += async (_, _) => await OpenCdmsDocumentAsync(sheet, kind);
        return button;
    }

    private async Task OpenCdmsDocumentAsync(CdmsDocument sheet, string kind)
    {
        if (_opening)
            return;
        _opening = true;
        _sdsBusy.IsVisible = _sdsBusy.IsRunning = true;
        try
        {
            var path = await AppServices.Library.EnsureSdsAsync(sheet.FileName);
            var description = string.IsNullOrWhiteSpace(sheet.Description) ? sheet.FileName : sheet.Description.Trim();
            await Navigation.PushAsync(new LabelViewerPage(path, $"{_product!.Name} — {kind} (CDMS)",
                $"From CDMS: {kind} — {description}. Check that the product name and manufacturer match your container."));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException)
        {
            await DisplayAlertAsync("Could not open this document", $"{LabelLibrary.Describe(ex, LabelLibrary.Cdms)}\n\n{PaperSds}", "OK");
        }
        finally
        {
            _sdsBusy.IsVisible = _sdsBusy.IsRunning = false;
            _opening = false;
        }
    }

    private Button EditButton(string text)
    {
        var button = new Button { Text = text, HorizontalOptions = LayoutOptions.Start, BackgroundColor = Colors.Transparent, TextColor = Palette.Green, BorderColor = Palette.Green, BorderWidth = 1 };
        button.Clicked += async (_, _) => await Navigation.PushAsync(new EditProductPage(_productId));
        return button;
    }

    private static View Fact(string name, string? value) => new Label
    {
        FontSize = 16,
        IsVisible = !string.IsNullOrWhiteSpace(value),
        FormattedText = new FormattedString
        {
            Spans =
            {
                new Span { Text = name + ": ", FontFamily = "OpenSansSemibold" },
                new Span { Text = value ?? "" },
            },
        },
    };

    private static Border Notice(string title, string text, bool warning) => new()
    {
        BackgroundColor = warning ? Palette.WarningBackground : Palette.ErrorBackground,
        StrokeThickness = 0,
        Padding = 12,
        Content = new VerticalStackLayout
        {
            Spacing = 4,
            Children =
            {
                new Label { Text = title, FontFamily = "OpenSansSemibold", FontSize = 16, TextColor = warning ? Palette.WarningText : Palette.ErrorText },
                new Label { Text = text, FontSize = 15, TextColor = warning ? Palette.WarningText : Palette.ErrorText },
            },
        },
    };
}
