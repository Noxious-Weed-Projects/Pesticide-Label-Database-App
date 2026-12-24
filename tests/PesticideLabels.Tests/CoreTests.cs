using System.Net;
using System.Text;
using PesticideLabels.Core;

namespace PesticideLabels.Tests;

/// <summary>Answers requests from a table of URL → response, and records what was asked.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = [];
    public List<string> Requests { get; } = [];
    public bool Offline { get; set; }

    public void Json(string url, string body) =>
        Routes[url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public void Bytes(string url, byte[] body) =>
        Routes[url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        Requests.Add(url);
        if (Offline)
            throw new HttpRequestException("No connection");
        return Task.FromResult(Routes.TryGetValue(url, out var make) ? make() : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

/// <summary>
/// A response body with no stated length, as a hostile or broken server might send it:
/// it never ends, or (<paramref name="stalls"/>) nothing of it arrives.
/// </summary>
internal sealed class FakeBody(bool stalls, bool stopsWhenCancelled = true) : Stream
{
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long BytesRead { get; private set; }

    /// <summary>Ends a stalled read with the end of the body, as the connection closing would.</summary>
    public void Release() => _released.TrySetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (stalls)
        {
            await (stopsWhenCancelled ? _released.Task.WaitAsync(cancellationToken) : _released.Task).ConfigureAwait(false);
            return 0;
        }
        cancellationToken.ThrowIfCancellationRequested();
        buffer.Span.Clear();
        BytesRead += buffer.Length;
        return buffer.Length;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// The body of an answer that is never complete: a document list that goes on for ever, or one of which
/// nothing arrives. It counts what is read from it, and fails a read that goes on or waits far longer
/// than the limits allow, so that a missing limit fails a test instead of hanging it.
/// </summary>
internal sealed class UnendingBody(bool stalls) : Stream
{
    private const long FarTooMuch = 8 * 1024 * 1024;
    private static readonly TimeSpan FarTooLong = TimeSpan.FromSeconds(30);
    private static readonly byte[] Start = Encoding.ASCII.GetBytes("{\"Lst\":[");
    private static readonly byte[] Entry = Encoding.ASCII.GetBytes("{},");

    public long Served { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        stalls ? throw new NotSupportedException() : Fill(buffer.AsSpan(offset, count));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        stalls ? StallAsync(cancellationToken) : new ValueTask<int>(Fill(buffer.Span));

    private int Fill(Span<byte> buffer)
    {
        if (Served > FarTooMuch)
            throw new InvalidOperationException("The list was read far past the size limit.");
        for (var i = 0; i < buffer.Length; i++, Served++)
            buffer[i] = Served < Start.Length ? Start[Served] : Entry[(Served - Start.Length) % Entry.Length];
        return buffer.Length;
    }

    private static async ValueTask<int> StallAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(FarTooLong, cancellationToken);
        }
        catch (TaskCanceledException)
        {
            // A transport may report a read that was cut off with the base type, which the lookup does not catch.
            throw new OperationCanceledException(cancellationToken);
        }
        throw new InvalidOperationException("The read was not cut off at the deadline.");
    }
}

public sealed class CoreTests : IDisposable
{
    private const string Empty = """{"items":[]}""";
    private static readonly string Milestone = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "milestone.json"));
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\nfake label\n%%EOF");

    private readonly string _dir = Directory.CreateTempSubdirectory("labels-test").FullName;
    private readonly FakeHandler _handler = new();
    private readonly LabelLibrary _library;
    private readonly PplsClient _client;

    public CoreTests()
    {
        var http = new HttpClient(_handler);
        _client = new PplsClient(http);
        _library = new LabelLibrary(_dir, _client, http);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Seed_list_has_the_34_county_products_with_unique_ids()
    {
        var products = SeedProducts.Create();
        Assert.Equal(34, products.Count);
        Assert.Equal(34, products.Select(p => p.Id).Distinct().Count());
        Assert.All(products.Where(p => p.EpaRegNo is not null), p => Assert.True(PplsClient.TryNormalizeRegNo(p.EpaRegNo, out _), p.Name));
        Assert.All(products, p => Assert.False(p.Confirmed));
        Assert.Equal(9, products.Count(p => p.Source == LabelSource.NoEpaLabel));
    }

    [Theory]
    [InlineData("Alligare 2,4-D", "81927-38")]
    [InlineData("AquaNeat", "228-365")]
    [InlineData("Diablo", "228-379")]
    [InlineData("Drexel Diuron 4L", "19713-36")]
    [InlineData("Loveland MAD DOG", "34704-889")]
    [InlineData("Loveland Rifle", "34704-861")]
    [InlineData("Cornbelt 4 Lb. Amine", "11773-2")]
    public void Seed_list_has_the_numbers_from_the_county_list(string name, string? regNo) =>
        Assert.Equal(regNo, SeedProducts.Create().Single(p => p.Name == name).EpaRegNo);

    [Fact]
    public async Task A_list_saved_by_an_earlier_version_gains_the_new_product_and_numbers()
    {
        // What v0.2.0 would have saved: no Cornbelt, and no numbers for these products.
        var old = SeedProducts.Create();
        old.RemoveAll(p => p.Name == "Cornbelt 4 Lb. Amine");
        // A list saved before v0.2.3 does not say which numbers came with the app.
        old.ForEach(p => p.ListedRegNo = null);
        foreach (var name in new[] { "Alligare 2,4-D", "AquaNeat", "Drexel Diuron 4L", "Loveland MAD DOG", "Loveland Rifle" })
            old.Single(p => p.Name == name).EpaRegNo = null;
        // Staff edits made on the device must survive.
        old.Single(p => p.Name == "Loveland MAD DOG").EpaRegNo = "34704-890";
        old.Single(p => p.Name == "Corteva Milestone").Confirmed = true;
        await _library.SaveProductsAsync(old);

        var loaded = await _library.LoadProductsAsync();

        Assert.Equal(34, loaded.Count);
        Assert.Equal("11773-2", loaded.Single(p => p.Name == "Cornbelt 4 Lb. Amine").EpaRegNo);
        Assert.Equal("81927-38", loaded.Single(p => p.Name == "Alligare 2,4-D").EpaRegNo);
        Assert.Equal("19713-36", loaded.Single(p => p.Name == "Drexel Diuron 4L").EpaRegNo);
        Assert.Equal("34704-861", loaded.Single(p => p.Name == "Loveland Rifle").EpaRegNo);
        Assert.Equal("34704-890", loaded.Single(p => p.Name == "Loveland MAD DOG").EpaRegNo);
        Assert.True(loaded.Single(p => p.Name == "Corteva Milestone").Confirmed);
        Assert.False(SeedProducts.ApplyListUpdates(loaded));
    }

    [Fact]
    public async Task A_list_saved_by_v0_2_1_gains_the_Cornbelt_number()
    {
        // v0.2.1 had Cornbelt on the list with no number.
        var old = SeedProducts.Create();
        old.ForEach(p => p.ListedRegNo = null);
        old.Single(p => p.Name == "Cornbelt 4 Lb. Amine").EpaRegNo = null;
        await _library.SaveProductsAsync(old);

        var loaded = await _library.LoadProductsAsync();

        Assert.Equal(34, loaded.Count);
        var cornbelt = loaded.Single(p => p.Name == "Cornbelt 4 Lb. Amine");
        Assert.Equal("11773-2", cornbelt.EpaRegNo);
        Assert.False(cornbelt.Confirmed);
    }

    [Theory]
    [InlineData("62719-519", true)]
    [InlineData(" 66222-141-81927 ", true)]
    [InlineData("KS120001", false)]
    [InlineData("62719", false)]
    [InlineData("../62719-519", false)]
    [InlineData("", false)]
    [InlineData("062719-00519", true)]
    public void Registration_numbers_are_validated(string text, bool valid) =>
        Assert.Equal(valid, PplsClient.TryNormalizeRegNo(text, out _));

    [Theory]
    [InlineData("062719-00519-20210204.pdf", true)]
    [InlineData("../secret.pdf", false)]
    [InlineData("a/b.pdf", false)]
    [InlineData("label.exe", false)]
    public void Label_file_names_are_validated(string name, bool valid) =>
        Assert.Equal(valid, PplsClient.IsValidLabelFileName(name));

    [Fact]
    public void Search_url_escapes_the_product_name() =>
        Assert.Equal(
            PplsClient.ApiBase + "ProductSearch/partialprodsearch/v2/riname/2%2C4-D%20LV%206",
            PplsClient.SearchUri(" 2,4-D LV 6 ").AbsoluteUri);

    [Fact]
    public async Task Product_details_are_read_from_a_real_ppls_answer()
    {
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);

        var product = await _client.GetProductAsync("62719-519");

        Assert.NotNull(product);
        Assert.Equal("MILESTONE", product.ProductName);
        Assert.Equal("Caution", product.SignalWord);
        Assert.False(product.IsRestrictedUse);
        Assert.Equal("CORTEVA AGRISCIENCE, LLC", product.Companies[0].Name);
        Assert.Equal(40.6, product.ActiveIngredients[0].Percent);
        var labels = product.LabelsNewestFirst;
        Assert.Equal("062719-00519-20210204.pdf", labels[0].FileName);
        Assert.Equal(new DateTime(2021, 2, 4), labels[0].AcceptedDate);
        Assert.Equal(labels.OrderByDescending(l => l.AcceptedDate).Select(l => l.FileName), labels.Select(l => l.FileName));
    }

    [Fact]
    public async Task Distributor_number_falls_back_to_the_parent_registration()
    {
        _handler.Json(PplsClient.ProductUri("62719-519-81927").AbsoluteUri, Empty);
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);

        var product = await _client.GetProductAsync("62719-519-81927");

        Assert.Equal("62719-519", product?.EpaRegNo);
    }

    [Fact]
    public async Task Search_puts_active_federal_products_first_and_drops_duplicates()
    {
        _handler.Json(PplsClient.SearchUri("milestone").AbsoluteUri, """
            {"items":[
              {"eparegno":"GA090005","productname":"MILESTONE VM","product_status":"Inactive"},
              {"eparegno":"AS190001","productname":"MILESTONE","product_status":"Active"},
              {"eparegno":"62719-519","productname":"MILESTONE","product_status":"Active"},
              {"eparegno":"62719-519","productname":"Milestone ","product_status":"Active"}
            ]}
            """);

        var hits = await _client.SearchByNameAsync("milestone");

        Assert.Equal(["62719-519", "AS190001", "GA090005"], hits.Select(h => h.EpaRegNo));
    }

    [Fact]
    public async Task Details_are_saved_and_reused_when_epa_cannot_be_reached()
    {
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);
        var live = await _library.GetProductAsync("62719-519");
        Assert.False(live.FromSavedCopy);
        Assert.Null(live.Error);

        _handler.Offline = true;
        var offline = await _library.GetProductAsync("62719-519");

        Assert.True(offline.FromSavedCopy);
        Assert.Equal("MILESTONE", offline.Product?.ProductName);
        Assert.NotNull(offline.Error);
        Assert.NotNull(offline.FetchedAt);
    }

    [Fact]
    public async Task Offline_with_nothing_saved_reports_an_error_and_no_product()
    {
        _handler.Offline = true;
        var lookup = await _library.GetProductAsync("62719-519");
        Assert.Null(lookup.Product);
        Assert.False(lookup.FromSavedCopy);
        Assert.NotNull(lookup.Error);
    }

    [Fact]
    public async Task Label_is_downloaded_once_and_then_opened_from_the_device()
    {
        const string file = "062719-00519-20210204.pdf";
        _handler.Bytes(PplsClient.LabelPdfUri(file).AbsoluteUri, Pdf);

        var path = await _library.EnsureLabelAsync(file);
        _handler.Offline = true;
        var again = await _library.EnsureLabelAsync(file);

        Assert.Equal(path, again);
        Assert.Equal(Pdf, await File.ReadAllBytesAsync(path));
        Assert.True(_library.IsLabelSaved(file));
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task A_download_that_is_not_a_pdf_is_rejected_and_not_kept()
    {
        const string file = "062719-00519-20210204.pdf";
        _handler.Bytes(PplsClient.LabelPdfUri(file).AbsoluteUri, Encoding.ASCII.GetBytes("<html>Sorry</html>"));

        await Assert.ThrowsAsync<InvalidDataException>(() => _library.EnsureLabelAsync(file));

        Assert.False(_library.IsLabelSaved(file));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "labels")));
    }

    [Fact]
    public async Task A_download_that_says_it_is_too_large_is_refused_before_any_of_it_is_read()
    {
        const string file = "062719-00519-20210204.pdf";
        var body = new FakeBody(stalls: false);
        _handler.Routes[PplsClient.LabelPdfUri(file).AbsoluteUri] = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(body) { Headers = { ContentLength = _library.MaxDocumentBytes + 1 } },
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => _library.EnsureLabelAsync(file));

        Assert.Equal(0, body.BytesRead);
        Assert.False(_library.IsLabelSaved(file));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "labels")));
    }

    [Fact]
    public async Task A_download_that_never_ends_is_cut_off_at_the_size_limit_and_not_kept()
    {
        const int limit = 1024 * 1024;
        const string file = "mp77N004.pdf";
        var body = new FakeBody(stalls: false);
        _handler.Routes[CdmsClient.DocumentUri(file).AbsoluteUri] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        var library = new LabelLibrary(_dir, _client, new HttpClient(_handler)) { MaxDocumentBytes = limit };

        await Assert.ThrowsAsync<InvalidDataException>(() => library.EnsureSdsAsync(file));

        Assert.InRange(body.BytesRead, limit + 1, 2 * limit);
        Assert.False(library.IsSdsSaved(file));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "sds")));
    }

    [Fact]
    public async Task A_document_exactly_at_the_size_limit_is_saved()
    {
        const string file = "062719-00519-20210204.pdf";
        _handler.Bytes(PplsClient.LabelPdfUri(file).AbsoluteUri, Pdf);
        var library = new LabelLibrary(_dir, _client, new HttpClient(_handler)) { MaxDocumentBytes = Pdf.Length };

        var path = await library.EnsureLabelAsync(file);

        Assert.Equal(Pdf, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_download_that_stalls_is_given_up_and_download_all_moves_on()
    {
        const string file = "062719-00519-20210204.pdf";
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);
        _handler.Json(PplsClient.ProductUri("1-1").AbsoluteUri, Milestone);
        // The first answer for the label stops arriving; the one after it is complete.
        var answers = 0;
        _handler.Routes[PplsClient.LabelPdfUri(file).AbsoluteUri] = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = answers++ == 0 ? new StreamContent(new FakeBody(stalls: true)) : new ByteArrayContent(Pdf),
        };
        var library = new LabelLibrary(_dir, _client, new HttpClient(_handler)) { DownloadStallTimeout = TimeSpan.FromMilliseconds(500) };
        List<CountyProduct> products =
        [
            new() { Name = "Stalled", EpaRegNo = "62719-519" },
            new() { Name = "Answered", EpaRegNo = "1-1" },
        ];

        var summary = await library.DownloadAllLatestAsync(products);

        Assert.Equal(1, summary.Saved);
        Assert.Equal("Stalled: The download stopped arriving or took too long. Try again where the connection is better.", Assert.Single(summary.Failed));
        Assert.Equal(library.LabelPath(file), Assert.Single(Directory.GetFiles(Path.Combine(_dir, "labels"))));
    }

    [Fact]
    public async Task A_stalled_download_is_given_up_even_when_its_read_cannot_be_cancelled()
    {
        const string file = "mp77N004.pdf";
        var folder = Path.Combine(_dir, "sds");
        var body = new FakeBody(stalls: true, stopsWhenCancelled: false);
        _handler.Routes[CdmsClient.DocumentUri(file).AbsoluteUri] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        var library = new LabelLibrary(_dir, _client, new HttpClient(_handler)) { DownloadStallTimeout = TimeSpan.FromMilliseconds(100) };

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => library.EnsureSdsAsync(file));

        Assert.Equal("The download stopped arriving or took too long. Try again where the connection is better.", LabelLibrary.Describe(ex, LabelLibrary.Cdms));
        Assert.False(library.IsSdsSaved(file));

        // When the read does end, the download that was left behind removes its partial file.
        body.Release();
        for (var tries = 0; tries < 100 && Directory.GetFiles(folder).Length > 0; tries++)
            await Task.Delay(50);
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task Partial_downloads_left_when_the_app_was_closed_are_removed_at_the_next_start()
    {
        _handler.Bytes(PplsClient.LabelPdfUri("kept-label.pdf").AbsoluteUri, Pdf);
        var kept = await _library.EnsureLabelAsync("kept-label.pdf");
        var cutOffLabel = Path.Combine(_dir, "labels", "cut-off.pdf.part");
        var cutOffSds = Path.Combine(_dir, "sds", "cut-off.pdf.part");
        await File.WriteAllBytesAsync(cutOffLabel, Pdf);
        await File.WriteAllBytesAsync(cutOffSds, Pdf);

        _ = new LabelLibrary(_dir, _client, new HttpClient(_handler));

        Assert.False(File.Exists(cutOffLabel));
        Assert.False(File.Exists(cutOffSds));
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public async Task Download_all_saves_the_newest_label_and_reports_failures()
    {
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);
        _handler.Json(PplsClient.ProductUri("1-1").AbsoluteUri, Empty);
        _handler.Bytes(PplsClient.LabelPdfUri("062719-00519-20210204.pdf").AbsoluteUri, Pdf);
        List<CountyProduct> products =
        [
            new() { Name = "Milestone", EpaRegNo = "62719-519" },
            new() { Name = "Unknown", EpaRegNo = "1-1" },
            new() { Name = "No number yet" },
            new() { Name = "Dye", Source = LabelSource.NoEpaLabel },
        ];

        var first = await _library.DownloadAllLatestAsync(products);
        var second = await _library.DownloadAllLatestAsync(products);

        Assert.Equal(1, first.Saved);
        Assert.Single(first.Failed);
        Assert.StartsWith("Unknown:", first.Failed[0]);
        Assert.Equal(0, second.Saved);
        Assert.Equal(1, second.AlreadySaved);
    }

    // ---- Safety Data Sheets (CDMS) ----

    private const string CdmsMilestoneSearch = """
        {"SiteUrl":"http://www.cdms.net/","LabelFolder":"ldat/","Lst":[
        {"Id":8113,"Name":"Milestone® VM Specialty Herbicide ","ManId":525,"EPA":"62719-537","Manufacturer":"Corteva Agriscience United States","CommonName":"AMINOPYRALID","IsUs":true,"IsCanada":false},
        {"Id":7885,"Name":"Milestone® Specialty Herbicide","ManId":525,"EPA":"62719-519","Manufacturer":"Corteva Agriscience United States","CommonName":"AMINOPYRALID","IsUs":true,"IsCanada":false}]}
        """;

    private const string CdmsMilestoneDocuments = """
        {"ProductId":7885,"SiteUrl":"https://www.cdms.net/","LabelFolder":"ldat/","Lst":[
        {"FileName":"ld77N057.pdf","Description":"CD02-879-023","DocType":"Specimen Label","DocId":138511,"LanguageCodes":["en"]},
        {"FileName":"mp77N004.pdf","Description":"CD03-879-020 (issue date 6-29-22 version 1.0)","DocType":"SDS","DocId":140001,"LanguageCodes":["en"]},
        {"FileName":"../evil.pdf","Description":"bad name","DocType":"SDS","DocId":1,"LanguageCodes":[]}]}
        """;

    [Fact]
    public void Cdms_search_tries_the_name_without_the_manufacturer() =>
        Assert.Equal(["Corteva Agriscience Piper EZ", "Agriscience Piper EZ", "Piper EZ", "PIPER"],
            CdmsClient.SearchTerms(new CountyProduct { Name = "Corteva Agriscience Piper EZ", SearchHint = "PIPER" }));

    [Fact]
    public async Task Sds_is_matched_by_epa_number_and_only_safety_data_sheets_are_listed()
    {
        _handler.Json(CdmsClient.SearchUri("Milestone").AbsoluteUri, CdmsMilestoneSearch);
        _handler.Json(CdmsClient.DocumentListUri(7885).AbsoluteUri, CdmsMilestoneDocuments);

        var lookup = await _library.FindSdsAsync(new CountyProduct { Name = "Milestone", EpaRegNo = "62719-519" });

        Assert.Null(lookup.Error);
        Assert.Equal(7885, lookup.Match?.Id);
        Assert.Equal("mp77N004.pdf", Assert.Single(lookup.Sheets).FileName);
    }

    [Fact]
    public async Task Sds_without_a_matching_epa_number_offers_the_products_to_choose_from()
    {
        _handler.Json(CdmsClient.SearchUri("Milestone").AbsoluteUri, CdmsMilestoneSearch);

        var lookup = await _library.FindSdsAsync(new CountyProduct { Name = "Milestone", EpaRegNo = "1-1" });

        Assert.Null(lookup.Match);
        Assert.Equal([8113, 7885], lookup.Candidates.Select(c => c.Id));
        Assert.Empty(lookup.Sheets);
    }

    [Fact]
    public async Task Sds_search_falls_back_to_the_name_without_the_manufacturer()
    {
        _handler.Json(CdmsClient.SearchUri("Corteva Milestone").AbsoluteUri, """{"Lst":[]}""");
        _handler.Json(CdmsClient.SearchUri("Milestone").AbsoluteUri, CdmsMilestoneSearch);
        _handler.Json(CdmsClient.DocumentListUri(7885).AbsoluteUri, CdmsMilestoneDocuments);

        var lookup = await _library.FindSdsAsync(new CountyProduct { Name = "Corteva Milestone", EpaRegNo = "62719-519" });

        Assert.Equal(7885, lookup.Match?.Id);
    }

    [Fact]
    public async Task Sds_list_of_a_matched_product_is_reused_when_cdms_cannot_be_reached()
    {
        _handler.Json(CdmsClient.SearchUri("Milestone").AbsoluteUri, CdmsMilestoneSearch);
        _handler.Json(CdmsClient.DocumentListUri(7885).AbsoluteUri, CdmsMilestoneDocuments);
        var product = new CountyProduct { Name = "Milestone", EpaRegNo = "62719-519" };
        product.CdmsProductId = (await _library.FindSdsAsync(product)).Match!.Id;

        _handler.Offline = true;
        var offline = await _library.FindSdsAsync(product);
        var saved = await _library.GetSavedSdsAsync(product);

        Assert.True(offline.FromSavedCopy);
        Assert.Contains("CDMS", offline.Error);
        Assert.Equal("Milestone® Specialty Herbicide", offline.Match?.Name);
        Assert.Single(offline.Sheets);
        Assert.Single(saved!.Sheets);
    }

    [Fact]
    public async Task Sds_offline_with_no_match_reports_an_error()
    {
        _handler.Offline = true;
        var lookup = await _library.FindSdsAsync(new CountyProduct { Name = "Milestone", EpaRegNo = "62719-519" });
        Assert.Null(lookup.Match);
        Assert.False(lookup.FromSavedCopy);
        Assert.NotNull(lookup.Error);
    }

    [Fact]
    public async Task A_product_chosen_by_hand_keeps_its_name_after_the_sheets_are_fetched()
    {
        _handler.Json(CdmsClient.DocumentListUri(7885).AbsoluteUri, CdmsMilestoneDocuments);
        await _library.RememberSdsMatchAsync(new CdmsProduct { Id = 7885, Name = "Milestone® Specialty Herbicide", Manufacturer = "Corteva" });

        var lookup = await _library.FindSdsAsync(new CountyProduct { Name = "Milestone", CdmsProductId = 7885 });

        Assert.Equal("Milestone® Specialty Herbicide", lookup.Match?.Name);
        Assert.Single(lookup.Sheets);
        Assert.DoesNotContain(_handler.Requests, r => r.Contains("ProductList"));
    }

    [Fact]
    public async Task Sds_pdf_is_downloaded_once_and_a_non_pdf_is_rejected()
    {
        _handler.Bytes(CdmsClient.DocumentUri("mp77N004.pdf").AbsoluteUri, Pdf);
        _handler.Bytes(CdmsClient.DocumentUri("mpBAD.pdf").AbsoluteUri, Encoding.ASCII.GetBytes("<html>Sorry</html>"));

        var path = await _library.EnsureSdsAsync("mp77N004.pdf");
        await _library.EnsureSdsAsync("mp77N004.pdf");
        await Assert.ThrowsAsync<InvalidDataException>(() => _library.EnsureSdsAsync("mpBAD.pdf"));

        Assert.Equal(Pdf, await File.ReadAllBytesAsync(path));
        Assert.True(_library.IsSdsSaved("mp77N004.pdf"));
        Assert.False(_library.IsSdsSaved("mpBAD.pdf"));
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Throws<ArgumentException>(() => _library.SdsPath("../evil.pdf"));
    }

    [Fact]
    public async Task Cdms_labels_are_listed_apart_from_safety_data_sheets_and_kept_for_offline()
    {
        const string documents = """
            {"ProductId":7885,"Lst":[
            {"FileName":"ld77N057.pdf","Description":"CD02-879-023","DocType":"Specimen Label","DocId":1,"LanguageCodes":["en"]},
            {"FileName":"ld77N011.pdf","Description":"R879-008","DocType":"2(ee) Recommendation","DocId":2,"LanguageCodes":["en"]},
            {"FileName":"mp77N004.pdf","Description":"SDS","DocType":"SDS","DocId":3,"LanguageCodes":["en"]},
            {"FileName":"../evil.pdf","Description":"bad name","DocType":"Specimen Label","DocId":4,"LanguageCodes":[]}]}
            """;
        _handler.Json(CdmsClient.SearchUri("Milestone").AbsoluteUri, CdmsMilestoneSearch);
        _handler.Json(CdmsClient.DocumentListUri(7885).AbsoluteUri, documents);
        var product = new CountyProduct { Name = "Milestone", EpaRegNo = "62719-519" };

        var live = await _library.FindSdsAsync(product);
        product.CdmsProductId = live.Match!.Id;
        _handler.Offline = true;
        var offline = await _library.FindSdsAsync(product);

        Assert.Equal(["ld77N057.pdf", "ld77N011.pdf"], live.Labels.Select(l => l.FileName));
        Assert.Equal([true, false], live.Labels.Select(l => l.IsMainLabel));
        Assert.Single(live.Sheets);
        Assert.Equal(2, offline.Labels.Count);
        Assert.Equal(2, (await _library.GetSavedSdsAsync(product))!.Labels.Count);
    }

    // ---- Limits on the CDMS document list ----

    private static readonly string DocumentListUrl = CdmsClient.DocumentListUri(7885).AbsoluteUri;

    /// <summary>A county product already matched to CDMS product 7885, so only the document list is asked for.</summary>
    private static CountyProduct Matched => new() { Name = "Milestone", CdmsProductId = 7885 };

    private string SavedList => Path.Combine(_dir, "cdms", "7885.json");

    private static string DocumentList(IEnumerable<string> entries) =>
        "{\"ProductId\":7885,\"Lst\":[" + string.Join(",", entries) + "]}";

    private void AnswerWith(Stream body) =>
        _handler.Routes[DocumentListUrl] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };

    [Fact]
    public async Task A_cdms_document_list_that_never_ends_is_a_failed_lookup_and_is_not_read_past_the_limit()
    {
        var body = new UnendingBody(stalls: false);
        AnswerWith(body);

        var lookup = await _library.FindSdsAsync(Matched);

        Assert.Equal("CDMS's document list is too large to read.", lookup.Error);
        Assert.Null(lookup.Match);
        Assert.Empty(lookup.Sheets);
        Assert.Empty(lookup.Labels);
        Assert.InRange(body.Served, 1, CdmsClient.MaxAnswerBytes + 1);
        Assert.False(File.Exists(SavedList));
    }

    [Fact]
    public async Task A_cdms_document_list_over_the_size_limit_is_not_saved_and_the_saved_list_is_used_instead()
    {
        _handler.Json(DocumentListUrl, CdmsMilestoneDocuments);
        await _library.FindSdsAsync(Matched);
        var savedBefore = await File.ReadAllTextAsync(SavedList);
        var oversized = DocumentList(Enumerable.Range(0, 20_000).Select(i => $$"""{"FileName":"mp{{i}}.pdf","DocType":"SDS"}"""));
        Assert.True(Encoding.UTF8.GetByteCount(oversized) > CdmsClient.MaxAnswerBytes);
        _handler.Json(DocumentListUrl, oversized);

        var lookup = await _library.FindSdsAsync(Matched);

        Assert.Equal("CDMS's document list is too large to read.", lookup.Error);
        Assert.True(lookup.FromSavedCopy);
        Assert.Equal("mp77N004.pdf", Assert.Single(lookup.Sheets).FileName);
        Assert.Equal(savedBefore, await File.ReadAllTextAsync(SavedList));
    }

    [Fact]
    public async Task A_cdms_document_list_of_exactly_the_size_limit_is_read_and_one_byte_more_is_refused()
    {
        var cdms = new CdmsClient(new HttpClient(_handler));
        // JSON allows spaces after the list, and they count towards the size of the answer.
        var atTheLimit = CdmsMilestoneDocuments.PadRight(CdmsClient.MaxAnswerBytes);
        Assert.Equal(CdmsClient.MaxAnswerBytes, Encoding.UTF8.GetByteCount(atTheLimit));

        _handler.Json(DocumentListUrl, atTheLimit);
        var documents = await cdms.GetDocumentsAsync(7885);
        _handler.Json(DocumentListUrl, atTheLimit + " ");

        Assert.Equal(["ld77N057.pdf", "mp77N004.pdf", "../evil.pdf"], documents.Select(d => d.FileName));
        await Assert.ThrowsAsync<IOException>(() => cdms.GetDocumentsAsync(7885));
    }

    [Fact]
    public async Task A_cdms_document_list_that_does_not_arrive_in_time_is_a_failed_lookup()
    {
        var http = new HttpClient(_handler) { Timeout = TimeSpan.FromMilliseconds(250) };
        var library = new LabelLibrary(_dir, new PplsClient(http), http);
        AnswerWith(new UnendingBody(stalls: true));

        var lookup = await library.FindSdsAsync(Matched);

        Assert.Equal("CDMS's server took too long to answer.", lookup.Error);
        Assert.Empty(lookup.Sheets);
        Assert.Empty(lookup.Labels);
        Assert.False(File.Exists(SavedList));
    }

    [Fact]
    public async Task A_caller_that_cancels_the_cdms_document_list_still_gets_the_cancellation()
    {
        var cdms = new CdmsClient(new HttpClient(_handler));
        AnswerWith(new UnendingBody(stalls: true));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cdms.GetDocumentsAsync(7885, cancel.Token));

        Assert.IsNotType<TimeoutException>(thrown.InnerException);
    }

    [Fact]
    public async Task Only_the_first_documents_of_a_long_cdms_list_are_kept_and_saved()
    {
        // Within the size limit, but far more documents than a product has.
        var list = DocumentList(Enumerable.Range(0, 3000).Select(i => i % 2 == 0
            ? $$"""{"FileName":"mp{{i}}.pdf","DocType":"SDS"}"""
            : $$"""{"FileName":"ld{{i}}.pdf","DocType":"Specimen Label"}"""));
        Assert.True(Encoding.UTF8.GetByteCount(list) <= CdmsClient.MaxAnswerBytes);
        _handler.Json(DocumentListUrl, list);

        var live = await _library.FindSdsAsync(Matched);
        _handler.Offline = true;
        var saved = await _library.GetSavedSdsAsync(Matched);

        Assert.Null(live.Error);
        // The first MaxDocuments entries of the answer: every other one a sheet, the rest labels.
        const int half = CdmsClient.MaxDocuments / 2;
        foreach (var lookup in (SdsLookup[])[live, saved!])
        {
            Assert.Equal(Enumerable.Range(0, half).Select(i => $"mp{2 * i}.pdf"), lookup.Sheets.Select(s => s.FileName));
            Assert.Equal(Enumerable.Range(0, half).Select(i => $"ld{2 * i + 1}.pdf"), lookup.Labels.Select(l => l.FileName));
        }
    }

    [Fact]
    public async Task Overlong_texts_of_a_cdms_document_are_cut_and_a_document_with_an_overlong_file_name_is_left_out()
    {
        const int max = CdmsClient.MaxTextLength;
        // One character that takes two places in a .NET string, across the place where the text is cut.
        const string twoPlaces = "😀";
        var longName = new string('a', max) + ".pdf";
        Assert.True(CdmsClient.IsValidFileName(longName));
        var codes = string.Join(",", Enumerable.Range(0, 20).Select(i => i == 1 ? $"\"{new string('e', 1000)}\"" : $"\"l{i}\""));
        _handler.Json(DocumentListUrl, DocumentList(
        [
            $$"""{"FileName":"mp1.pdf","Description":"{{new string('d', 5000)}}","DocType":"SDS","LanguageCodes":[{{codes}}]}""",
            $$"""{"FileName":"ld2.pdf","Description":"{{new string('d', max - 1)}}{{twoPlaces}} more","DocType":"{{new string('t', 400)}}"}""",
            $$"""{"FileName":"{{longName}}","Description":"name too long","DocType":"SDS"}""",
            """{"FileName":"mp4.pdf","Description":"CD03-879-020","DocType":"SDS","DocId":4,"LanguageCodes":["en","es"]}""",
        ]));

        var live = await _library.FindSdsAsync(Matched);
        _handler.Offline = true;
        var saved = await _library.GetSavedSdsAsync(Matched);

        Assert.Null(live.Error);
        foreach (var lookup in (SdsLookup[])[live, saved!])
        {
            Assert.Equal(["mp1.pdf", "mp4.pdf"], lookup.Sheets.Select(s => s.FileName));
            Assert.Equal(new string('d', max), lookup.Sheets[0].Description);
            Assert.Equal(CdmsClient.MaxLanguageCodes, lookup.Sheets[0].LanguageCodes.Count);
            Assert.Equal("l0", lookup.Sheets[0].LanguageCodes[0]);
            Assert.Equal(new string('e', max), lookup.Sheets[0].LanguageCodes[1]);
            Assert.Equal("l7", lookup.Sheets[0].LanguageCodes[^1]);

            var label = Assert.Single(lookup.Labels);
            Assert.Equal("ld2.pdf", label.FileName);
            Assert.Equal(new string('d', max - 1), label.Description);
            Assert.Equal(new string('t', max), label.DocType);

            // Within every limit, so as CDMS sent it.
            Assert.Equal("CD03-879-020", lookup.Sheets[1].Description);
            Assert.Equal(4, lookup.Sheets[1].DocId);
            Assert.Equal(["en", "es"], lookup.Sheets[1].LanguageCodes);
        }
    }

    [Fact]
    public async Task A_long_list_saved_before_there_were_limits_is_cut_when_it_is_read_without_a_connection()
    {
        static string Entries(string prefix, string type) => string.Join(",", Enumerable.Range(0, 1000).Select(i =>
            $$"""{"FileName":"{{prefix}}{{i}}.pdf","Description":"{{new string('d', 1000)}}","DocType":"{{type}}","DocId":{{i}},"LanguageCodes":["en"]}"""));
        await File.WriteAllTextAsync(SavedList,
            "{\"FetchedAt\":\"2026-01-05T08:00:00-06:00\",\"Product\":{\"Id\":7885,\"Name\":\"Milestone\"},"
            + "\"Sheets\":[" + Entries("mp", "SDS") + "],\"Labels\":[" + Entries("ld", "Specimen Label") + "]}");
        _handler.Offline = true;

        var saved = await _library.GetSavedSdsAsync(Matched);
        Assert.Empty(_handler.Requests);
        var offline = await _library.FindSdsAsync(Matched);

        Assert.True(offline.FromSavedCopy);
        foreach (var lookup in (SdsLookup[])[saved!, offline])
        {
            Assert.Equal("Milestone", lookup.Match?.Name);
            Assert.Equal(Enumerable.Range(0, CdmsClient.MaxDocuments).Select(i => $"mp{i}.pdf"), lookup.Sheets.Select(s => s.FileName));
            Assert.Equal(Enumerable.Range(0, CdmsClient.MaxDocuments).Select(i => $"ld{i}.pdf"), lookup.Labels.Select(l => l.FileName));
            Assert.All(lookup.Sheets.Concat(lookup.Labels), d => Assert.Equal(new string('d', CdmsClient.MaxTextLength), d.Description));
        }
    }

    [Fact]
    public async Task A_null_language_list_on_an_entry_with_an_unusable_file_name_does_not_fail_the_lookup()
    {
        _handler.Json(DocumentListUrl, DocumentList(
        [
            """{"FileName":"ld77N057.pdf","Description":"CD02-879-023","DocType":"Specimen Label","DocId":138511,"LanguageCodes":["en"]}""",
            """{"FileName":"mp77N004.pdf","Description":"CD03-879-020","DocType":"SDS","DocId":140001,"LanguageCodes":["en"]}""",
            """{"FileName":"","Description":"no file","DocType":"SDS","DocId":1,"LanguageCodes":null}""",
            """{"FileName":null,"Description":null,"DocType":null,"DocId":2,"LanguageCodes":null}""",
        ]));

        var lookup = await _library.FindSdsAsync(Matched);

        Assert.Null(lookup.Error);
        Assert.False(lookup.FromSavedCopy);
        Assert.Equal("mp77N004.pdf", Assert.Single(lookup.Sheets).FileName);
        Assert.Equal("ld77N057.pdf", Assert.Single(lookup.Labels).FileName);
    }

    [Fact]
    public async Task A_supplemental_document_with_a_null_language_list_is_listed_live_and_from_the_saved_list()
    {
        _handler.Json(DocumentListUrl, DocumentList(
        [
            """{"FileName":"ld77N057.pdf","Description":"CD02-879-023","DocType":"Specimen Label","DocId":1,"LanguageCodes":["en"]}""",
            """{"FileName":"ld77N011.pdf","Description":"R879-008","DocType":"2(ee) Recommendation","DocId":2,"LanguageCodes":null}""",
            """{"FileName":"mp77N004.pdf","Description":"SDS","DocType":"SDS","DocId":3,"LanguageCodes":["en"]}""",
        ]));

        var live = await _library.FindSdsAsync(Matched);
        _handler.Offline = true;
        var offline = await _library.FindSdsAsync(Matched);

        Assert.Null(live.Error);
        Assert.False(live.FromSavedCopy);
        Assert.True(offline.FromSavedCopy);
        foreach (var lookup in (SdsLookup[])[live, offline])
        {
            Assert.Equal(["ld77N057.pdf", "ld77N011.pdf"], lookup.Labels.Select(l => l.FileName));
            Assert.False(lookup.Labels[1].IsMainLabel);
            // No language codes: the list is as it was read, null or empty.
            Assert.Empty(lookup.Labels[1].LanguageCodes ?? []);
            Assert.Equal("R879-008", lookup.Labels[1].Description);
            Assert.Equal("mp77N004.pdf", Assert.Single(lookup.Sheets).FileName);
        }
    }

    [Fact]
    public async Task A_saved_list_with_a_null_language_list_is_read_without_a_connection()
    {
        await File.WriteAllTextAsync(SavedList, """
            {"FetchedAt":"2026-01-05T08:00:00-06:00","Product":{"Id":7885,"Name":"Milestone","EPA":"62719-519","IsUs":true},
            "Sheets":[{"FileName":"mp77N004.pdf","Description":"SDS","DocType":"SDS","DocId":3,"LanguageCodes":["en"]}],
            "Labels":[
            {"FileName":"ld77N057.pdf","Description":"CD02-879-023","DocType":"Specimen Label","DocId":1,"LanguageCodes":["en"]},
            {"FileName":"ld77N011.pdf","Description":"R879-008","DocType":"2(ee) Recommendation","DocId":2,"LanguageCodes":null}]}
            """);
        _handler.Offline = true;

        var saved = await _library.GetSavedSdsAsync(Matched);

        Assert.Empty(_handler.Requests);
        Assert.NotNull(saved);
        Assert.Equal("Milestone", saved.Match?.Name);
        Assert.Equal(["ld77N057.pdf", "ld77N011.pdf"], saved.Labels.Select(l => l.FileName));
        Assert.False(saved.Labels[1].IsMainLabel);
        // No language codes: the list is as it was read, null or empty.
        Assert.Empty(saved.Labels[1].LanguageCodes ?? []);
        Assert.Equal("mp77N004.pdf", Assert.Single(saved.Sheets).FileName);
    }

    [Fact]
    public async Task Nulls_elsewhere_in_a_document_list_do_not_fail_the_lookup_or_the_reading_of_the_saved_list()
    {
        // A list CDMS gives as null is an empty list.
        _handler.Json(DocumentListUrl, """{"ProductId":7885,"Lst":null}""");
        var live = await _library.FindSdsAsync(Matched);
        Assert.Null(live.Error);
        Assert.Empty(live.Sheets);
        Assert.Empty(live.Labels);

        // A saved file that gives a list, an entry, a text and a language code as null.
        await File.WriteAllTextAsync(SavedList, """
            {"FetchedAt":"2026-01-05T08:00:00-06:00","Product":null,"Sheets":null,
            "Labels":[null,{"FileName":null,"Description":null,"DocType":null,"DocId":1,"LanguageCodes":["en",null]}]}
            """);
        _handler.Offline = true;
        var saved = await _library.GetSavedSdsAsync(Matched);

        Assert.NotNull(saved);
        Assert.Null(saved.Match);
        Assert.Empty(saved.Sheets ?? []);
        Assert.DoesNotContain(saved.Labels, l => l is { IsLabel: true } or { IsSafetyDataSheet: true });
    }

    [Fact]
    public void A_null_list_entry_text_or_language_code_is_over_no_limit_and_is_kept_as_it_is()
    {
        var nothingSet = new CdmsDocument { FileName = null!, Description = null, DocType = null, LanguageCodes = ["en", null!] };
        var noLanguageList = new CdmsDocument { FileName = "ld77N011.pdf", DocType = "2(ee) Recommendation", LanguageCodes = null! };

        var kept = CdmsClient.Kept(new List<CdmsDocument> { null!, nothingSet, noLanguageList });

        Assert.Equal(3, kept.Count);
        Assert.Null(kept[0]);
        Assert.Same(nothingSet, kept[1]);
        Assert.Null(nothingSet.FileName);
        Assert.Null(nothingSet.Description);
        Assert.Null(nothingSet.DocType);
        Assert.Equal<string?>(["en", null], nothingSet.LanguageCodes);
        Assert.Same(noLanguageList, kept[2]);
        Assert.Null(noLanguageList.LanguageCodes);
        Assert.Null(CdmsClient.Kept(null));
    }

    [Fact]
    public async Task Answers_within_the_limits_are_read_and_reported_as_before()
    {
        // A byte order mark before the list.
        _handler.Bytes(DocumentListUrl, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(CdmsMilestoneDocuments)]);
        var marked = await _library.FindSdsAsync(Matched);
        Assert.Null(marked.Error);
        Assert.Equal("mp77N004.pdf", Assert.Single(marked.Sheets).FileName);
        Assert.Equal("ld77N057.pdf", Assert.Single(marked.Labels).FileName);

        _handler.Routes[DocumentListUrl] = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        Assert.Equal("CDMS's server answered with an error (500).", (await _library.FindSdsAsync(Matched)).Error);

        _handler.Json(DocumentListUrl, "<html>Sorry</html>");
        Assert.Equal("CDMS's answer could not be read.", (await _library.FindSdsAsync(Matched)).Error);

        _handler.Json(DocumentListUrl, "");
        Assert.Equal("CDMS's answer could not be read.", (await _library.FindSdsAsync(Matched)).Error);

        // A client with no timeout has no deadline to keep.
        _handler.Json(DocumentListUrl, CdmsMilestoneDocuments);
        var unhurried = new CdmsClient(new HttpClient(_handler) { Timeout = Timeout.InfiniteTimeSpan });
        Assert.Equal(3, (await unhurried.GetDocumentsAsync(7885)).Count);
    }

    [Fact]
    public async Task Documents_not_opened_for_a_week_are_removed_and_the_rest_are_kept()
    {
        _handler.Bytes(PplsClient.LabelPdfUri("old-label.pdf").AbsoluteUri, Pdf);
        _handler.Bytes(PplsClient.LabelPdfUri("used-label.pdf").AbsoluteUri, Pdf);
        _handler.Bytes(CdmsClient.DocumentUri("old-sds.pdf").AbsoluteUri, Pdf);
        var oldLabel = await _library.EnsureLabelAsync("old-label.pdf");
        var usedLabel = await _library.EnsureLabelAsync("used-label.pdf");
        var oldSds = await _library.EnsureSdsAsync("old-sds.pdf");
        var cutOff = oldLabel + ".part";
        await File.WriteAllBytesAsync(cutOff, Pdf);
        await _library.SaveProductsAsync(await _library.LoadProductsAsync());
        var longAgo = DateTime.UtcNow.AddDays(-8);
        foreach (var file in (string[])[oldLabel, usedLabel, oldSds, cutOff, Path.Combine(_dir, "products.json")])
            File.SetLastWriteTimeUtc(file, longAgo);

        // Opening a saved document counts as use.
        await _library.EnsureLabelAsync("used-label.pdf");
        var summary = _library.RemoveUnusedDocuments(LabelLibrary.UnusedDocumentLifetime);

        Assert.Equal(new CleanupSummary(2, Pdf.Length * 2), summary);
        Assert.False(_library.IsLabelSaved("old-label.pdf"));
        Assert.False(_library.IsSdsSaved("old-sds.pdf"));
        Assert.False(File.Exists(cutOff));
        Assert.True(_library.IsLabelSaved("used-label.pdf"));
        Assert.True(File.Exists(Path.Combine(_dir, "products.json")));
        Assert.Equal(0, _library.RemoveUnusedDocuments(LabelLibrary.UnusedDocumentLifetime).Removed);
    }

    [Fact]
    public async Task Download_all_keeps_an_already_saved_label_for_another_week()
    {
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);
        _handler.Bytes(PplsClient.LabelPdfUri("062719-00519-20210204.pdf").AbsoluteUri, Pdf);
        List<CountyProduct> products = [new() { Name = "Milestone", EpaRegNo = "62719-519" }];
        await _library.DownloadAllLatestAsync(products);
        File.SetLastWriteTimeUtc(_library.LabelPath("062719-00519-20210204.pdf"), DateTime.UtcNow.AddDays(-8));

        await _library.DownloadAllLatestAsync(products);

        Assert.Equal(0, _library.RemoveUnusedDocuments(LabelLibrary.UnusedDocumentLifetime).Removed);
    }

    [Fact]
    public async Task Edits_to_the_product_list_survive_a_restart()
    {
        var products = await _library.LoadProductsAsync();
        var rifle = products.Single(p => p.Name == "Loveland Rifle");
        rifle.EpaRegNo = "34704-861";
        rifle.Confirmed = true;
        await _library.SaveProductsAsync(products);

        var reloaded = await new LabelLibrary(_dir, _client, new HttpClient(_handler)).LoadProductsAsync();

        var saved = reloaded.Single(p => p.Name == "Loveland Rifle");
        Assert.Equal("34704-861", saved.EpaRegNo);
        Assert.True(saved.Confirmed);
        Assert.Equal(34, reloaded.Count);
    }

    [Fact]
    public async Task A_damaged_product_file_falls_back_to_the_built_in_list()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "products.json"), "{ not json");
        Assert.Equal(34, (await _library.LoadProductsAsync()).Count);
    }

    // ---- Null where EPA or CDMS should have sent a list or a text ----

    private const string PplsProductWithNulls = """
        {"eparegno":null,"productname":null,"companyinfo":null,"formulations":[null],
        "active_ingredients":null,"pdffiles":[null,{"pdffile":null}],"altbrandnames":null}
        """;

    private static void AssertHasNoNulls(PplsProduct? product)
    {
        Assert.NotNull(product);
        Assert.Equal("", product.EpaRegNo);
        Assert.Equal("", product.ProductName);
        Assert.Empty(product.Companies);
        Assert.Empty(product.Formulations);
        Assert.Empty(product.ActiveIngredients);
        Assert.Empty(product.AltBrandNames);
        Assert.Equal("", Assert.Single(product.PdfFiles).FileName);
        Assert.Empty(product.LabelsNewestFirst);
    }

    [Fact]
    public async Task Nulls_in_a_ppls_product_answer_are_read_as_empty_live_and_from_the_saved_copy()
    {
        _handler.Json(PplsClient.ProductUri("1-1").AbsoluteUri, $$"""{"items":[null,{{PplsProductWithNulls}}]}""");

        var live = await _library.GetProductAsync("1-1");
        _handler.Offline = true;
        var offline = await _library.GetProductAsync("1-1");
        var saved = await _library.GetSavedProductAsync("1-1");

        Assert.Null(live.Error);
        AssertHasNoNulls(live.Product);
        Assert.True(offline.FromSavedCopy);
        AssertHasNoNulls(offline.Product);
        AssertHasNoNulls(saved.Product);
    }

    [Fact]
    public async Task A_ppls_answer_whose_item_list_is_null_means_no_such_product()
    {
        _handler.Json(PplsClient.ProductUri("1-1").AbsoluteUri, """{"items":null}""");

        var lookup = await _library.GetProductAsync("1-1");

        Assert.Null(lookup.Product);
        Assert.Contains("no product registered", lookup.Error);
    }

    [Fact]
    public async Task Ppls_details_saved_with_nulls_by_an_earlier_version_can_still_be_read()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "ppls", "1-1.json"),
            $$"""{"FetchedAt":"2026-01-05T08:00:00-06:00","Product":{{PplsProductWithNulls}}}""");

        var saved = await _library.GetSavedProductAsync("1-1");

        Assert.True(saved.FromSavedCopy);
        AssertHasNoNulls(saved.Product);
    }

    [Fact]
    public async Task Download_all_reports_a_product_whose_label_list_is_null_and_carries_on()
    {
        _handler.Json(PplsClient.ProductUri("1-1").AbsoluteUri, """{"items":[{"eparegno":"1-1","productname":"BAD","pdffiles":null}]}""");
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);
        _handler.Bytes(PplsClient.LabelPdfUri("062719-00519-20210204.pdf").AbsoluteUri, Pdf);
        List<CountyProduct> products = [new() { Name = "Bad", EpaRegNo = "1-1" }, new() { Name = "Milestone", EpaRegNo = "62719-519" }];

        var summary = await _library.DownloadAllLatestAsync(products);

        Assert.Equal(1, summary.Saved);
        Assert.StartsWith("Bad:", Assert.Single(summary.Failed));
    }

    [Fact]
    public async Task Search_skips_null_rows_and_rows_with_a_null_number_and_reads_a_null_name_as_empty()
    {
        _handler.Json(PplsClient.SearchUri("milestone").AbsoluteUri, """
            {"items":[
              null,
              {"eparegno":null,"productname":"NO NUMBER","product_status":"Active"},
              {"eparegno":"62719-519","productname":null,"product_status":"Active"}
            ]}
            """);
        _handler.Json(PplsClient.SearchUri("nothing").AbsoluteUri, """{"items":null}""");

        var hit = Assert.Single(await _client.SearchByNameAsync("milestone"));

        Assert.Equal("62719-519", hit.EpaRegNo);
        Assert.Equal("", hit.ProductName);
        Assert.Empty(await _client.SearchByNameAsync("nothing"));
    }

    [Fact]
    public async Task Nulls_in_cdms_answers_are_read_as_empty_live_and_from_the_saved_list()
    {
        _handler.Json(CdmsClient.SearchUri("Milestone").AbsoluteUri, """
            {"Lst":[null,{"Id":7885,"Name":null,"EPA":"62719-519","Manufacturer":null,"IsUs":true,"IsCanada":false}]}
            """);
        _handler.Json(CdmsClient.DocumentListUri(7885).AbsoluteUri, """
            {"ProductId":7885,"Lst":[
            null,
            {"FileName":"ld77N057.pdf","Description":null,"DocType":"Specimen Label","DocId":1,"LanguageCodes":[null,"en"]},
            {"FileName":"mp77N004.pdf","Description":"SDS","DocType":"SDS","DocId":2,"LanguageCodes":null},
            {"FileName":null,"Description":"no file","DocType":"SDS","DocId":3,"LanguageCodes":null}]}
            """);
        var product = new CountyProduct { Name = "Milestone", EpaRegNo = "62719-519" };

        var live = await _library.FindSdsAsync(product);
        product.CdmsProductId = live.Match!.Id;
        _handler.Offline = true;
        var offline = await _library.FindSdsAsync(product);
        var saved = await _library.GetSavedSdsAsync(product);

        Assert.Null(live.Error);
        Assert.True(offline.FromSavedCopy);
        Assert.NotNull(saved);
        foreach (var lookup in new[] { live, offline, saved })
        {
            Assert.Equal("", lookup.Match?.Name);
            Assert.Equal("en", Assert.Single(Assert.Single(lookup.Labels).LanguageCodes));
            Assert.Empty(Assert.Single(lookup.Sheets).LanguageCodes);
        }
    }

    [Fact]
    public async Task Cdms_products_to_choose_from_are_listed_without_null_rows_or_null_names()
    {
        _handler.Json(CdmsClient.SearchUri("Milestone").AbsoluteUri, """
            {"Lst":[null,{"Id":7885,"Name":null,"EPA":null,"IsUs":true,"IsCanada":false}]}
            """);
        _handler.Json(CdmsClient.SearchUri("Nothing").AbsoluteUri, """{"Lst":null}""");

        var some = await _library.FindSdsAsync(new CountyProduct { Name = "Milestone" });
        var none = await _library.FindSdsAsync(new CountyProduct { Name = "Nothing" });

        Assert.Equal("", Assert.Single(some.Candidates).Name);
        Assert.Null(none.Error);
        Assert.Empty(none.Candidates);
    }

    [Fact]
    public async Task A_cdms_list_saved_with_nulls_by_an_earlier_version_can_still_be_read()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "cdms", "7885.json"), """
            {"FetchedAt":"2026-01-05T08:00:00-06:00","Product":{"Id":7885,"Name":null,"IsUs":true,"IsCanada":false},
            "Sheets":[null,{"FileName":"mp77N004.pdf","DocType":"SDS","DocId":2,"LanguageCodes":null}],"Labels":null}
            """);

        var saved = await _library.GetSavedSdsAsync(new CountyProduct { Name = "Milestone", CdmsProductId = 7885 });

        Assert.NotNull(saved);
        Assert.Equal("", saved.Match?.Name);
        Assert.Empty(Assert.Single(saved.Sheets).LanguageCodes);
        Assert.Empty(saved.Labels);
    }

    // ---- Fixes from the December 2026 reviews ----

    [Theory]
    [InlineData("062719-00519", "62719-519")]
    [InlineData("066222-00141-081927", "66222-141-81927")]
    [InlineData("62719\u2013519", "62719-519")]
    [InlineData("62719\u2011519", "62719-519")]
    [InlineData("62719\u2212519", "62719-519")]
    [InlineData(" 62719 - 519 ", "62719-519")]
    public void Registration_numbers_are_written_the_way_epa_looks_them_up(string text, string expected)
    {
        Assert.True(PplsClient.TryNormalizeRegNo(text, out var regNo));
        Assert.Equal(expected, regNo);
    }

    [Theory]
    [InlineData("abc.pdf\n")]
    [InlineData("abc.PDF\n")]
    public void A_file_name_that_ends_in_a_line_feed_is_not_valid(string name)
    {
        Assert.False(PplsClient.IsValidLabelFileName(name));
        Assert.False(CdmsClient.IsValidFileName(name));
    }

    [Fact]
    public async Task The_restricted_use_and_not_active_warnings_follow_epas_answer()
    {
        Assert.Contains("\"rup_yn\":\"No\"", Milestone);
        Assert.Contains("\"product_status\":\"Active\"", Milestone);
        Assert.Contains("\"cancel_flag\":\"No\"", Milestone);
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);
        _handler.Json(PplsClient.ProductUri("1-1").AbsoluteUri, Milestone.Replace("\"rup_yn\":\"No\"", "\"rup_yn\":\"Yes\""));
        _handler.Json(PplsClient.ProductUri("2-2").AbsoluteUri, Milestone.Replace("\"product_status\":\"Active\"", "\"product_status\":\"Cancelled\""));
        _handler.Json(PplsClient.ProductUri("3-3").AbsoluteUri, Milestone.Replace("\"cancel_flag\":\"No\"", "\"cancel_flag\":\"Yes\""));

        var asSent = await _client.GetProductAsync("62719-519");
        var restricted = await _client.GetProductAsync("1-1");
        var cancelled = await _client.GetProductAsync("2-2");
        var flagged = await _client.GetProductAsync("3-3");

        Assert.False(asSent!.IsRestrictedUse);
        Assert.False(asSent.IsNotActive);
        Assert.True(restricted!.IsRestrictedUse);
        Assert.False(restricted.IsNotActive);
        Assert.True(cancelled!.IsNotActive);
        Assert.True(flagged!.IsNotActive);
        Assert.False(new PplsProduct().IsNotActive);
    }

    [Fact]
    public async Task Download_all_says_which_labels_could_not_be_checked_with_epa()
    {
        const string file = "062719-00519-20210204.pdf";
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);
        _handler.Bytes(PplsClient.LabelPdfUri(file).AbsoluteUri, Pdf);
        List<CountyProduct> products = [new() { Name = "Milestone", EpaRegNo = "62719-519" }];
        var online = await _library.DownloadAllLatestAsync(products);
        File.SetLastWriteTimeUtc(_library.LabelPath(file), DateTime.UtcNow.AddDays(-6));
        _handler.Offline = true;

        var offline = await _library.DownloadAllLatestAsync(products);

        Assert.Empty(online.NotChecked);
        Assert.Equal(0, offline.Saved);
        Assert.Equal(1, offline.AlreadySaved);
        Assert.Empty(offline.Failed);
        Assert.Equal("Milestone: Could not reach EPA. Check the internet connection.", Assert.Single(offline.NotChecked));
        // The saved label is still kept: it is the best there is without a connection.
        Assert.Equal(0, _library.RemoveUnusedDocuments(LabelLibrary.UnusedDocumentLifetime).Removed);
    }

    [Fact]
    public async Task Download_all_keeps_every_saved_document_for_another_week_and_counts_a_shared_label_once()
    {
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);
        _handler.Bytes(PplsClient.LabelPdfUri("062719-00519-20210204.pdf").AbsoluteUri, Pdf);
        _handler.Bytes(PplsClient.LabelPdfUri("older-label.pdf").AbsoluteUri, Pdf);
        _handler.Bytes(CdmsClient.DocumentUri("mp77N004.pdf").AbsoluteUri, Pdf);
        var olderLabel = await _library.EnsureLabelAsync("older-label.pdf");
        var sheet = await _library.EnsureSdsAsync("mp77N004.pdf");
        var longAgo = DateTime.UtcNow.AddDays(-8);
        File.SetLastWriteTimeUtc(olderLabel, longAgo);
        File.SetLastWriteTimeUtc(sheet, longAgo);
        // Two county products sold under one registration share its label.
        List<CountyProduct> products =
        [
            new() { Name = "Picloram 22K", EpaRegNo = "62719-519" },
            new() { Name = "Triumph 22K", EpaRegNo = "62719-519" },
        ];

        var first = await _library.DownloadAllLatestAsync(products);
        var second = await _library.DownloadAllLatestAsync(products);

        Assert.Equal(1, first.Saved);
        Assert.Equal(0, first.AlreadySaved);
        Assert.Equal(2, first.OtherDocumentsKept);
        Assert.Equal(1, second.AlreadySaved);
        Assert.Equal(0, _library.RemoveUnusedDocuments(LabelLibrary.UnusedDocumentLifetime).Removed);
        Assert.True(_library.IsSdsSaved("mp77N004.pdf"));
    }

    [Fact]
    public async Task Download_all_that_is_stopped_has_still_kept_what_was_saved()
    {
        _handler.Bytes(CdmsClient.DocumentUri("mp77N004.pdf").AbsoluteUri, Pdf);
        var sheet = await _library.EnsureSdsAsync("mp77N004.pdf");
        File.SetLastWriteTimeUtc(sheet, DateTime.UtcNow.AddDays(-8));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        List<CountyProduct> products = [new() { Name = "First", EpaRegNo = "62719-519" }];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _library.DownloadAllLatestAsync(products, null, stop.Token));

        Assert.Equal(0, _library.RemoveUnusedDocuments(LabelLibrary.UnusedDocumentLifetime).Removed);
    }

    [Fact]
    public async Task A_cdms_choice_saved_by_an_earlier_version_with_no_documents_is_not_shown_as_having_none()
    {
        // v0.2.2 put a time on the entry it saved when a product was chosen, before its list was read.
        await File.WriteAllTextAsync(SavedList, """{"FetchedAt":"2026-11-25T08:00:00-06:00","Product":{"Id":7885,"Name":"Milestone","IsUs":true},"Sheets":[],"Labels":[]}""");
        _handler.Offline = true;

        Assert.True((await _library.GetSavedSdsAsync(Matched))!.DocumentsNotFetched);
        Assert.True((await _library.FindSdsAsync(Matched)).DocumentsNotFetched);
    }

    [Fact]
    public async Task Download_all_can_be_stopped()
    {
        using var stop = new CancellationTokenSource();
        _handler.Routes[PplsClient.ProductUri("62719-519").AbsoluteUri] = () =>
        {
            stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Empty, Encoding.UTF8, "application/json") };
        };
        List<CountyProduct> products =
        [
            new() { Name = "First", EpaRegNo = "62719-519" },
            new() { Name = "Second", EpaRegNo = "1-1" },
        ];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _library.DownloadAllLatestAsync(products, null, stop.Token));

        Assert.DoesNotContain(PplsClient.ProductUri("1-1").AbsoluteUri, _handler.Requests);
    }

    [Fact]
    public async Task A_slow_download_that_keeps_arriving_is_not_given_up()
    {
        const string file = "slow-label.pdf";
        // 60 pieces with a pause before each: in all, several times as long as a download may go without anything arriving.
        var body = new byte[240];
        Pdf.CopyTo(body, 0);
        _handler.Routes[PplsClient.LabelPdfUri(file).AbsoluteUri] = () =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TrickleBody(body, TimeSpan.FromMilliseconds(40))) };
        var library = new LabelLibrary(_dir, _client, new HttpClient(_handler)) { DownloadStallTimeout = TimeSpan.FromMilliseconds(600) };
        var started = System.Diagnostics.Stopwatch.StartNew();

        var path = await library.EnsureLabelAsync(file);

        Assert.True(started.Elapsed > TimeSpan.FromMilliseconds(1800), "The body arrived too fast to test the stall limit.");
        Assert.Equal(body, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_download_that_keeps_arriving_past_the_overall_limit_is_given_up()
    {
        const string file = "endless-label.pdf";
        var body = new byte[4000];
        Pdf.CopyTo(body, 0);
        _handler.Routes[PplsClient.LabelPdfUri(file).AbsoluteUri] = () =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TrickleBody(body, TimeSpan.FromMilliseconds(20))) };
        var library = new LabelLibrary(_dir, _client, new HttpClient(_handler))
        {
            DownloadStallTimeout = TimeSpan.FromMilliseconds(400),
            MaxDownloadTime = TimeSpan.FromMilliseconds(600),
        };

        await Assert.ThrowsAsync<TaskCanceledException>(() => library.EnsureLabelAsync(file));

        Assert.False(library.IsLabelSaved(file));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "labels")));
    }

    [Fact]
    public async Task Two_downloads_of_the_same_document_at_once_both_succeed()
    {
        const string file = "shared-label.pdf";
        _handler.Routes[PplsClient.LabelPdfUri(file).AbsoluteUri] = () =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TrickleBody(Pdf, TimeSpan.FromMilliseconds(10))) };

        var paths = await Task.WhenAll(_library.EnsureLabelAsync(file), _library.EnsureLabelAsync(file));

        Assert.Equal(paths[0], paths[1]);
        Assert.Equal(Pdf, await File.ReadAllBytesAsync(paths[0]));
        Assert.Equal(paths[0], Assert.Single(Directory.GetFiles(Path.Combine(_dir, "labels"))));
    }

    [Fact]
    public async Task An_epa_product_answer_that_never_ends_or_never_arrives_is_a_failed_lookup()
    {
        var http = new HttpClient(_handler) { Timeout = TimeSpan.FromMilliseconds(250) };
        var library = new LabelLibrary(_dir, new PplsClient(http), http);
        var unending = new UnendingBody(stalls: false);
        _handler.Routes[PplsClient.ProductUri("1-1").AbsoluteUri] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(unending) };
        _handler.Routes[PplsClient.ProductUri("2-2").AbsoluteUri] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new UnendingBody(stalls: true)) };

        var tooLarge = await library.GetProductAsync("1-1");
        var stalled = await library.GetProductAsync("2-2");

        Assert.Null(tooLarge.Product);
        Assert.Equal("EPA's answer for this product is too large to read.", tooLarge.Error);
        Assert.InRange(unending.Served, 1, PplsClient.MaxProductBytes + 1);
        Assert.Null(stalled.Product);
        Assert.Equal("EPA's server took too long to answer.", stalled.Error);
    }

    [Fact]
    public async Task Searches_that_never_arrive_are_given_up_at_the_timeout()
    {
        var http = new HttpClient(_handler) { Timeout = TimeSpan.FromMilliseconds(250) };
        _handler.Routes[PplsClient.SearchUri("milestone").AbsoluteUri] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new UnendingBody(stalls: true)) };
        _handler.Routes[CdmsClient.SearchUri("milestone").AbsoluteUri] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new UnendingBody(stalls: true)) };

        await Assert.ThrowsAsync<TaskCanceledException>(() => new PplsClient(http).SearchByNameAsync("milestone"));
        await Assert.ThrowsAsync<TaskCanceledException>(() => new CdmsClient(http).SearchAsync("milestone"));
    }

    [Fact]
    public async Task Epas_answer_is_still_shown_when_it_cannot_be_saved_on_the_device()
    {
        _handler.Json(PplsClient.ProductUri("62719-519").AbsoluteUri, Milestone);
        // A folder where the saved copy would go makes the save fail.
        Directory.CreateDirectory(Path.Combine(_dir, "ppls", "62719-519.json"));

        var lookup = await _library.GetProductAsync("62719-519");

        Assert.Null(lookup.Error);
        Assert.False(lookup.FromSavedCopy);
        Assert.Equal("62719-519", lookup.Product!.EpaRegNo);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "ppls")));
    }

    [Fact]
    public async Task A_number_corrected_in_a_later_version_replaces_the_old_built_in_number_only_where_staff_left_it_alone()
    {
        // What an earlier v0.2.3+ would have saved if its list had different numbers for these four.
        var old = SeedProducts.Create();
        foreach (var name in new[] { "Loveland Makaze", "GLY Star Plus", "Diablo", "Valent Outrider" })
        {
            var product = old.Single(p => p.Name == name);
            product.EpaRegNo = product.ListedRegNo = "1-1";
        }
        old.Single(p => p.Name == "Loveland Makaze").CdmsProductId = 42;
        // Staff confirmed one, typed another number for one, and cleared one.
        old.Single(p => p.Name == "GLY Star Plus").Confirmed = true;
        old.Single(p => p.Name == "Diablo").EpaRegNo = "2-2";
        old.Single(p => p.Name == "Valent Outrider").EpaRegNo = null;
        await _library.SaveProductsAsync(old);

        var loaded = await _library.LoadProductsAsync();
        var reloaded = await new LabelLibrary(_dir, _client, new HttpClient(_handler)).LoadProductsAsync();

        foreach (var list in new[] { loaded, reloaded })
        {
            var makaze = list.Single(p => p.Name == "Loveland Makaze");
            Assert.Equal("34704-890", makaze.EpaRegNo);
            Assert.Null(makaze.CdmsProductId);
            Assert.Equal("1-1", list.Single(p => p.Name == "GLY Star Plus").EpaRegNo);
            Assert.Equal("2-2", list.Single(p => p.Name == "Diablo").EpaRegNo);
            Assert.Null(list.Single(p => p.Name == "Valent Outrider").EpaRegNo);
            Assert.False(SeedProducts.ApplyListUpdates(list));
        }
    }

    [Fact]
    public async Task A_number_staff_cleared_stays_cleared()
    {
        var products = await _library.LoadProductsAsync();
        products.Single(p => p.Name == "Loveland Rifle").EpaRegNo = null;
        await _library.SaveProductsAsync(products);

        var reloaded = await _library.LoadProductsAsync();

        Assert.Null(reloaded.Single(p => p.Name == "Loveland Rifle").EpaRegNo);
    }

    [Fact]
    public void The_unconfirmed_warning_can_tell_where_a_number_came_from()
    {
        var products = SeedProducts.Create();
        var rifle = products.Single(p => p.Name == "Loveland Rifle");
        var makaze = products.Single(p => p.Name == "Loveland Makaze");

        Assert.Equal(SeedProducts.NumberOrigin.CountyList, SeedProducts.OriginOfNumber(rifle));
        Assert.Equal(SeedProducts.NumberOrigin.NameMatch, SeedProducts.OriginOfNumber(makaze));
        Assert.Equal(6, products.Count(p => SeedProducts.OriginOfNumber(p) == SeedProducts.NumberOrigin.CountyList));
        Assert.Equal(19, products.Count(p => SeedProducts.OriginOfNumber(p) == SeedProducts.NumberOrigin.NameMatch));
        makaze.EpaRegNo = "34704-889";
        Assert.Equal(SeedProducts.NumberOrigin.EnteredOnDevice, SeedProducts.OriginOfNumber(makaze));
    }

    [Fact]
    public async Task A_damaged_product_file_is_kept_aside_and_staff_are_told_once()
    {
        var file = Path.Combine(_dir, "products.json");
        await File.WriteAllTextAsync(file, "{ not json");

        var first = await _library.LoadProductsAsync();
        var second = await _library.LoadProductsAsync();

        Assert.Equal(34, first.Count);
        Assert.Equal(34, second.Count);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(Path.Combine(_dir, "products.damaged.json")));
        Assert.True(_library.TakeProductListWasDamaged());
        Assert.False(_library.TakeProductListWasDamaged());
        Assert.StartsWith("[", (await File.ReadAllTextAsync(file)).TrimStart());
    }

    [Fact]
    public async Task Changes_to_two_products_at_the_same_moment_are_both_kept()
    {
        await _library.SaveProductsAsync(await _library.LoadProductsAsync());
        var ids = (await _library.LoadProductsAsync()).Select(p => p.Id).ToList();

        var results = await Task.WhenAll(ids.Select((id, i) => _library.UpdateProductAsync(id, p => p.CdmsProductId = i + 1)));

        Assert.All(results, Assert.True);
        var saved = await _library.LoadProductsAsync();
        Assert.Equal(Enumerable.Range(1, ids.Count), ids.Select(id => saved.Single(p => p.Id == id).CdmsProductId!.Value));
        Assert.False(await _library.UpdateProductAsync("no-such-product", _ => { }));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public async Task A_cdms_product_chosen_without_a_connection_is_not_shown_as_having_no_documents()
    {
        var product = new CountyProduct { Name = "Milestone", CdmsProductId = 7885 };
        await _library.RememberSdsMatchAsync(new CdmsProduct { Id = 7885, Name = "Milestone", IsUs = true });
        _handler.Offline = true;

        var saved = await _library.GetSavedSdsAsync(product);
        var offline = await _library.FindSdsAsync(product);
        _handler.Offline = false;
        _handler.Json(DocumentListUrl, CdmsMilestoneDocuments);
        var online = await _library.FindSdsAsync(product);
        var savedAfterwards = await _library.GetSavedSdsAsync(product);

        Assert.True(saved!.DocumentsNotFetched);
        Assert.True(offline.DocumentsNotFetched);
        Assert.NotNull(offline.Error);
        Assert.False(online.DocumentsNotFetched);
        Assert.Single(online.Sheets);
        Assert.False(savedAfterwards!.DocumentsNotFetched);
    }

    [Fact]
    public async Task Cdms_search_goes_on_to_the_next_text_when_the_first_finds_only_products_from_outside_the_us()
    {
        _handler.Json(CdmsClient.SearchUri("Corteva Milestone").AbsoluteUri,
            """{"Lst":[{"Id":1,"Name":"Milestone CA","EPA":"","Manufacturer":"Corteva Canada","IsUs":false,"IsCanada":true}]}""");
        _handler.Json(CdmsClient.SearchUri("Milestone").AbsoluteUri, CdmsMilestoneSearch);
        _handler.Json(DocumentListUrl, CdmsMilestoneDocuments);

        var matched = await _library.FindSdsAsync(new CountyProduct { Name = "Corteva Milestone", EpaRegNo = "62719-519" });
        // With no US product under any of the texts, the first products found are still offered.
        _handler.Json(CdmsClient.SearchUri("Milestone").AbsoluteUri, """{"Lst":[]}""");
        var offered = await _library.FindSdsAsync(new CountyProduct { Name = "Corteva Milestone", EpaRegNo = "62719-519" });

        Assert.Equal(7885, matched.Match!.Id);
        Assert.Null(offered.Match);
        Assert.Equal(1, Assert.Single(offered.Candidates).Id);
    }

    [Fact]
    public void A_cdms_product_is_compared_with_the_county_products_number_or_its_parent()
    {
        var cdms = new CdmsProduct { Id = 1, EpaRegNo = "66222-141" };

        Assert.True(CdmsClient.HasRegNo(cdms, "66222-141"));
        Assert.True(CdmsClient.HasRegNo(cdms, "66222-141-81927"));
        Assert.True(CdmsClient.HasRegNo(new CdmsProduct { EpaRegNo = "066222-00141" }, "66222-141"));
        Assert.False(CdmsClient.HasRegNo(cdms, "66222-142"));
        Assert.False(CdmsClient.HasRegNo(new CdmsProduct { EpaRegNo = "EXEMPT" }, "66222-141"));
        Assert.False(CdmsClient.HasRegNo(cdms, null));
    }

    [Theory]
    [InlineData("SDS", true)]
    [InlineData("MSDS", true)]
    [InlineData(" Safety Data Sheet ", true)]
    [InlineData("Specimen Label", false)]
    [InlineData(null, false)]
    public void An_msds_is_a_safety_data_sheet_and_not_a_label(string? docType, bool isSheet)
    {
        var document = new CdmsDocument { FileName = "mp77N004.pdf", DocType = docType };

        Assert.Equal(isSheet, document.IsSafetyDataSheet);
        Assert.Equal(!isSheet, document.IsLabel);
    }

    [Fact]
    public async Task A_saved_document_can_be_kept_and_can_be_removed_to_download_it_again()
    {
        _handler.Bytes(PplsClient.LabelPdfUri("open-label.pdf").AbsoluteUri, Pdf);
        var path = await _library.EnsureLabelAsync("open-label.pdf");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-8));
        var outside = Path.Combine(_dir, "products.json");
        await _library.SaveProductsAsync(await _library.LoadProductsAsync());

        // Open in the viewer: in use, however long ago it was opened.
        _library.KeepDocument(path);
        var removed = _library.RemoveUnusedDocuments(LabelLibrary.UnusedDocumentLifetime).Removed;

        Assert.Equal(0, removed);
        Assert.False(_library.ForgetDocument(outside));
        Assert.True(File.Exists(outside));
        Assert.True(_library.ForgetDocument(path));
        Assert.False(_library.IsLabelSaved("open-label.pdf"));
        await _library.EnsureLabelAsync("open-label.pdf");
        Assert.Equal(2, _handler.Requests.Count(r => r == PplsClient.LabelPdfUri("open-label.pdf").AbsoluteUri));
    }
}

/// <summary>A response body that arrives a few bytes at a time with a pause before each piece.</summary>
internal sealed class TrickleBody(byte[] content, TimeSpan pause) : Stream
{
    private int _sent;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_sent == content.Length)
            return 0;
        await Task.Delay(pause, cancellationToken);
        var count = Math.Min(Math.Min(4, buffer.Length), content.Length - _sent);
        content.AsMemory(_sent, count).CopyTo(buffer);
        _sent += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
