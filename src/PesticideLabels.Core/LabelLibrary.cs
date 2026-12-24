using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace PesticideLabels.Core;

/// <summary>Result of looking up a product: live from EPA, or the copy saved on this device.</summary>
public sealed record ProductLookup(PplsProduct? Product, bool FromSavedCopy, DateTimeOffset? FetchedAt, string? Error);

/// <summary>
/// Result of looking for a product on CDMS. <see cref="Match"/> is the CDMS product the
/// <see cref="Sheets"/> (Safety Data Sheets) and <see cref="Labels"/> belong to. When it is null, <see cref="Candidates"/> lists the CDMS products
/// with a similar name for staff to choose from.
/// </summary>
public sealed record SdsLookup(
    CdmsProduct? Match,
    IReadOnlyList<CdmsDocument> Sheets,
    IReadOnlyList<CdmsProduct> Candidates,
    bool FromSavedCopy,
    DateTimeOffset? FetchedAt,
    string? Error)
{
    /// <summary>The manufacturer's labels and supplemental label documents, in CDMS's order.</summary>
    public IReadOnlyList<CdmsDocument> Labels { get; init; } = [];

    /// <summary>
    /// True when the product was chosen but its document list has never been read from CDMS, so
    /// the empty <see cref="Sheets"/> and <see cref="Labels"/> do not mean CDMS has no documents.
    /// </summary>
    public bool DocumentsNotFetched { get; init; }
}

/// <summary>What <see cref="LabelLibrary.RemoveUnusedDocuments"/> deleted.</summary>
public sealed record CleanupSummary(int Removed, long BytesFreed);

public sealed record DownloadProgress(int Done, int Total, string Current);

public sealed record DownloadSummary(int Saved, int AlreadySaved, IReadOnlyList<string> Failed)
{
    /// <summary>
    /// Products whose label is on the device but EPA could not be asked whether it is still the
    /// newest, each with the reason.
    /// </summary>
    public IReadOnlyList<string> NotChecked { get; init; } = [];

    /// <summary>
    /// The other documents already saved on the device (older labels, and labels and Safety Data
    /// Sheets from CDMS) that were kept for another week.
    /// </summary>
    public int OtherDocumentsKept { get; init; }
}

/// <summary>
/// The county product list plus everything saved on the device for offline use:
/// product details from PPLS, document lists from CDMS, and the PDFs that have been opened or downloaded.
/// </summary>
public sealed class LabelLibrary
{
    private readonly string _root;
    private readonly PplsClient _ppls;
    private readonly CdmsClient _cdms;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _productsLock = new(1, 1);

    public LabelLibrary(string rootDirectory, PplsClient ppls, HttpClient http)
    {
        _root = rootDirectory;
        _ppls = ppls;
        _cdms = new CdmsClient(http);
        _http = http;
        Directory.CreateDirectory(DetailsDir);
        Directory.CreateDirectory(LabelsDir);
        Directory.CreateDirectory(CdmsDir);
        Directory.CreateDirectory(SdsDir);
        RemoveCutOffDownloads();
    }

    private string ProductsFile => Path.Combine(_root, "products.json");
    private string DetailsDir => Path.Combine(_root, "ppls");
    private string LabelsDir => Path.Combine(_root, "labels");
    private string CdmsDir => Path.Combine(_root, "cdms");
    private string SdsDir => Path.Combine(_root, "sds");

    // ---- County product list -------------------------------------------------------------

    /// <summary>
    /// True once the saved product list was found unreadable and replaced by the built-in one.
    /// The unreadable file is kept beside it as products.damaged.json.
    /// </summary>
    public bool ProductListWasDamaged { get; private set; }

    /// <summary>Reads <see cref="ProductListWasDamaged"/> and clears it, so staff are told once.</summary>
    public bool TakeProductListWasDamaged()
    {
        var was = ProductListWasDamaged;
        ProductListWasDamaged = false;
        return was;
    }

    /// <summary>The county list with any edits made on this device. Falls back to the built-in list.</summary>
    public async Task<List<CountyProduct>> LoadProductsAsync(CancellationToken ct = default)
    {
        await _productsLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadProductsCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _productsLock.Release();
        }
    }

    public async Task SaveProductsAsync(List<CountyProduct> products, CancellationToken ct = default)
    {
        await _productsLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteJsonAsync(ProductsFile, products, CoreJson.Default.ListCountyProduct, ct).ConfigureAwait(false);
        }
        finally
        {
            _productsLock.Release();
        }
    }

    /// <summary>
    /// Changes one product and saves the list, as one step: nothing else can load or save the
    /// list in between, so two changes made at the same moment cannot undo each other.
    /// Returns false when the list has no such product.
    /// </summary>
    public async Task<bool> UpdateProductAsync(string productId, Action<CountyProduct> change, CancellationToken ct = default)
    {
        await _productsLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var products = await LoadProductsCoreAsync(ct).ConfigureAwait(false);
            if (products.FirstOrDefault(p => p.Id == productId) is not { } product)
                return false;
            change(product);
            await WriteJsonAsync(ProductsFile, products, CoreJson.Default.ListCountyProduct, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _productsLock.Release();
        }
    }

    /// <summary>Only called while <see cref="_productsLock"/> is held.</summary>
    private async Task<List<CountyProduct>> LoadProductsCoreAsync(CancellationToken ct)
    {
        if (File.Exists(ProductsFile))
        {
            List<CountyProduct>? saved = null;
            try
            {
                await using var stream = File.OpenRead(ProductsFile);
                saved = await JsonSerializer.DeserializeAsync(stream, CoreJson.Default.ListCountyProduct, ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                // A damaged file must not lock staff out of the list; start again from the built-in one.
                await SetDamagedListAsideAsync(ct).ConfigureAwait(false);
            }
            saved?.RemoveAll(p => p is null);
            if (saved is { Count: > 0 })
            {
                // Saved by an earlier version, perhaps: bring it up to the current county list.
                if (SeedProducts.ApplyListUpdates(saved))
                {
                    try
                    {
                        await WriteJsonAsync(ProductsFile, saved, CoreJson.Default.ListCountyProduct, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // The same updates are made again at the next load.
                    }
                }
                return saved;
            }
        }
        return SeedProducts.Create();
    }

    /// <summary>
    /// Keeps the unreadable list as products.damaged.json, so the edits in it are not lost for
    /// good, and puts the built-in list in its place.
    /// </summary>
    private async Task SetDamagedListAsideAsync(CancellationToken ct)
    {
        ProductListWasDamaged = true;
        try
        {
            File.Copy(ProductsFile, Path.Combine(_root, "products.damaged.json"), overwrite: true);
            await WriteJsonAsync(ProductsFile, SeedProducts.Create(), CoreJson.Default.ListCountyProduct, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The damaged file stays where it is and is looked at again at the next load.
        }
    }

    /// <summary>
    /// Writes to a file of its own and then moves it into place, so a write that is cut off or
    /// two writes at the same moment never leave half a file behind.
    /// </summary>
    private static async Task WriteJsonAsync<T>(string file, T value, JsonTypeInfo<T> type, CancellationToken ct)
    {
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temp))
                await JsonSerializer.SerializeAsync(stream, value, type, ct).ConfigureAwait(false);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    // ---- Product details -----------------------------------------------------------------

    /// <summary>
    /// Gets product details from EPA and saves them. If EPA cannot be reached, returns the
    /// copy saved on this device (if any) together with the error.
    /// </summary>
    public async Task<ProductLookup> GetProductAsync(string regNo, CancellationToken ct = default)
    {
        if (!PplsClient.TryNormalizeRegNo(regNo, out var normalized))
            return new ProductLookup(null, false, null, $"\"{regNo}\" is not an EPA registration number.");

        var file = Path.Combine(DetailsDir, normalized + ".json");
        PplsProduct? product;
        try
        {
            product = await _ppls.GetProductAsync(normalized, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException && !ct.IsCancellationRequested)
        {
            var saved = await ReadSavedAsync(file).ConfigureAwait(false);
            return new ProductLookup(saved?.Product, saved?.Product is not null, saved?.FetchedAt, Describe(ex));
        }
        if (product is null)
            return new ProductLookup(null, false, DateTimeOffset.Now, $"EPA has no product registered as {normalized}.");

        var cached = new CachedProduct { FetchedAt = DateTimeOffset.Now, Product = product };
        try
        {
            await WriteJsonAsync(file, cached, CoreJson.Default.CachedProduct, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // EPA's answer is still shown; it just could not be kept for when there is no connection.
        }
        return new ProductLookup(product, false, cached.FetchedAt, null);
    }

    /// <summary>The details saved on this device for a registration number, without contacting EPA.</summary>
    public async Task<ProductLookup> GetSavedProductAsync(string regNo)
    {
        if (!PplsClient.TryNormalizeRegNo(regNo, out var normalized))
            return new ProductLookup(null, false, null, null);
        var saved = await ReadSavedAsync(Path.Combine(DetailsDir, normalized + ".json")).ConfigureAwait(false);
        return new ProductLookup(saved?.Product, saved?.Product is not null, saved?.FetchedAt, null);
    }

    private static async Task<CachedProduct?> ReadSavedAsync(string file)
    {
        if (!File.Exists(file))
            return null;
        try
        {
            await using var stream = File.OpenRead(file);
            return await JsonSerializer.DeserializeAsync(stream, CoreJson.Default.CachedProduct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    // ---- Label PDFs ----------------------------------------------------------------------

    public string LabelPath(string fileName)
    {
        if (!PplsClient.IsValidLabelFileName(fileName))
            throw new ArgumentException("Not a PPLS label file name.", nameof(fileName));
        return Path.Combine(LabelsDir, fileName);
    }

    public bool IsLabelSaved(string fileName) =>
        PplsClient.IsValidLabelFileName(fileName) && File.Exists(LabelPath(fileName));

    /// <summary>Returns the path of the saved PDF, downloading it from EPA first if needed.</summary>
    public Task<string> EnsureLabelAsync(string fileName, CancellationToken ct = default) =>
        EnsurePdfAsync(LabelPath(fileName), PplsClient.LabelPdfUri(fileName), "EPA returned something that is not a PDF for this label.", ct);

    /// <summary>The largest label or Safety Data Sheet that is downloaded. A larger answer is refused.</summary>
    public long MaxDocumentBytes { get; init; } = 50 * 1024 * 1024;

    /// <summary>
    /// How long a download may go without anything arriving before it is given up. A large label
    /// on a slow connection is fine as long as it keeps arriving.
    /// </summary>
    public TimeSpan DownloadStallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long one document may take to download in all, however steadily it arrives.</summary>
    public TimeSpan MaxDownloadTime { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long a download that has run out of time is given to stop. An HTTP stack that reads with
    /// blocking calls does not end a read that is already waiting when the download is cancelled.
    /// </summary>
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(5);

    private const string TooLarge = "This document is too large to download.";
    private const string TookTooLong = "The download stopped arriving or took too long.";

    /// <summary>When a download started and when something of it last arrived.</summary>
    private sealed class DownloadClock
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _progress = Stopwatch.GetTimestamp();

        public void Progress() => Volatile.Write(ref _progress, Stopwatch.GetTimestamp());
        public TimeSpan SinceStart => Stopwatch.GetElapsedTime(_started);
        public TimeSpan SinceProgress => Stopwatch.GetElapsedTime(Volatile.Read(ref _progress));
    }

    private async Task<string> EnsurePdfAsync(string path, Uri uri, string notPdfMessage, CancellationToken ct)
    {
        if (File.Exists(path))
        {
            MarkUsed(path);
            return path;
        }

        // HttpClient.Timeout stops at the response headers here, so the body is watched separately.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new DownloadClock();
        var download = DownloadPdfAsync(path, uri, notPdfMessage, clock, stop.Token);
        var check = TimeSpan.FromMilliseconds(Math.Clamp(DownloadStallTimeout.TotalMilliseconds / 4, 10, 1000));
        while (true)
        {
            var first = await Task.WhenAny(download, Task.Delay(check, ct)).ConfigureAwait(false);
            if (first == download)
                return await download.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (clock.SinceProgress < DownloadStallTimeout && clock.SinceStart < MaxDownloadTime)
                continue;

            stop.Cancel();
            try
            {
                return await download.WaitAsync(StopGrace).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                // Still waiting in a read that cancelling did not end. Staff are not kept waiting for it;
                // it removes its partial file when the read does end.
                _ = download.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                throw new TaskCanceledException(TookTooLong, ex);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new TaskCanceledException(TookTooLong, ex);
            }
        }
    }

    private async Task<string> DownloadPdfAsync(string path, Uri uri, string notPdfMessage, DownloadClock clock, CancellationToken ct)
    {
        // A name of its own, so two downloads of the same document cannot touch each other's file.
        var temp = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            using (var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxDocumentBytes)
                    throw new InvalidDataException(TooLarge);
                clock.Progress();

                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = File.Create(temp);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    clock.Progress();
                    // The length the server gave may be wrong or missing, so the bytes are counted as well.
                    total += read;
                    if (total > MaxDocumentBytes)
                        throw new InvalidDataException(TooLarge);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }

            if (!await LooksLikePdfAsync(temp, ct).ConfigureAwait(false))
                throw new InvalidDataException(notPdfMessage);

            try
            {
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(path))
            {
                // Another download of the same document finished first and has just put its copy there.
            }
            return path;
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    /// <summary>
    /// Closing the app in the middle of a download or a save leaves a partial file behind. Nothing is
    /// being downloaded or saved yet when the library is created, so every partial file found then
    /// is such a leftover.
    /// </summary>
    private void RemoveCutOffDownloads()
    {
        foreach (var (folder, pattern) in ((string, string)[])[(LabelsDir, "*.part"), (SdsDir, "*.part"), (_root, "*.tmp"), (DetailsDir, "*.tmp"), (CdmsDir, "*.tmp")])
        {
            try
            {
                foreach (var file in Directory.GetFiles(folder, pattern))
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use, or the folder cannot be read. What is left is looked at again at the next start.
            }
        }
    }

    private static async Task<bool> LooksLikePdfAsync(string path, CancellationToken ct)
    {
        var header = new byte[5];
        await using var stream = File.OpenRead(path);
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        return read == 5 && header.AsSpan().SequenceEqual("%PDF-"u8);
    }

    /// <summary>
    /// Saves the newest EPA label of every product that has a registration number, so the labels
    /// open without a connection, and keeps every document already saved on the device for another
    /// week. Documents from CDMS are not downloaded here; they are saved when staff open them.
    /// </summary>
    public async Task<DownloadSummary> DownloadAllLatestAsync(
        IReadOnlyList<CountyProduct> products, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        var targets = products.Where(p => p.HasRegNo).ToList();
        int saved = 0, already = 0, done = 0;
        var failed = new List<string>();
        var notChecked = new List<string>();
        var newestLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // First of all, so that what is already saved is kept even if the download is stopped or
        // takes so long that the removal of unused documents runs in the middle of it.
        KeepSavedDocuments(newestLabels);

        foreach (var product in targets)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new DownloadProgress(done, targets.Count, product.Name));
            try
            {
                var lookup = await GetProductAsync(product.EpaRegNo!, ct).ConfigureAwait(false);
                var newest = lookup.Product?.LabelsNewestFirst.FirstOrDefault();
                if (newest is null)
                {
                    failed.Add($"{product.Name}: {lookup.Error ?? "EPA lists no label PDF"}");
                }
                else
                {
                    if (IsLabelSaved(newest.FileName))
                    {
                        // Asking for the download counts as use, so the label is kept for another week.
                        MarkUsed(LabelPath(newest.FileName));
                        if (newestLabels.Add(newest.FileName))
                            already++;
                    }
                    else
                    {
                        await EnsureLabelAsync(newest.FileName, ct).ConfigureAwait(false);
                        newestLabels.Add(newest.FileName);
                        saved++;
                    }
                    // The label list came from the copy saved on the device, so EPA may have a newer label.
                    if (lookup.Error is { } error)
                        notChecked.Add($"{product.Name}: {error}");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                failed.Add($"{product.Name}: {Describe(ex)}");
            }
            done++;
        }

        progress?.Report(new DownloadProgress(done, targets.Count, ""));
        return new DownloadSummary(saved, already, failed)
        {
            NotChecked = notChecked,
            OtherDocumentsKept = KeepSavedDocuments(newestLabels),
        };
    }

    /// <summary>
    /// Marks every saved label and Safety Data Sheet as used now. Returns how many there are
    /// apart from the labels named in <paramref name="notCounted"/>.
    /// </summary>
    private int KeepSavedDocuments(HashSet<string> notCounted)
    {
        var kept = 0;
        foreach (var folder in (string[])[LabelsDir, SdsDir])
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    if (!Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                        continue;
                    MarkUsed(file);
                    if (folder != LabelsDir || !notCounted.Contains(Path.GetFileName(file)))
                        kept++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The folder cannot be read; the documents in it keep the time they had.
            }
        }
        return kept;
    }

    /// <summary>
    /// Marks a saved document as used now, so it is not removed while it is open in the viewer.
    /// Does nothing for a file outside the library's label and Safety Data Sheet folders.
    /// </summary>
    public void KeepDocument(string path)
    {
        if (IsSavedDocument(path) && File.Exists(path))
            MarkUsed(path);
    }

    /// <summary>
    /// Deletes a saved label or Safety Data Sheet, so that opening it again downloads a fresh copy.
    /// Returns false for a file outside the library's label and Safety Data Sheet folders.
    /// </summary>
    public bool ForgetDocument(string path)
    {
        if (!IsSavedDocument(path))
            return false;
        File.Delete(path);
        return true;
    }

    private bool IsSavedDocument(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        return string.Equals(folder, Path.GetFullPath(LabelsDir), StringComparison.OrdinalIgnoreCase)
               || string.Equals(folder, Path.GetFullPath(SdsDir), StringComparison.OrdinalIgnoreCase);
    }

    // ---- Removing documents nobody has opened ---------------------------------------------

    /// <summary>How long a saved document is kept on a tablet or phone after it was last opened.</summary>
    public static readonly TimeSpan UnusedDocumentLifetime = TimeSpan.FromDays(7);

    /// <summary>A saved PDF's modified time is the last time it was downloaded or opened.</summary>
    private static void MarkUsed(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The document still opens; at worst it is removed early and downloaded again.
        }
    }

    /// <summary>
    /// Deletes the saved labels and Safety Data Sheets that were last downloaded or opened more
    /// than <paramref name="unusedFor"/> ago. The product list, the EPA details and the CDMS
    /// document lists are kept, so a removed document only needs a connection to come back.
    /// </summary>
    public CleanupSummary RemoveUnusedDocuments(TimeSpan unusedFor, DateTime? nowUtc = null)
    {
        var cutoff = (nowUtc ?? DateTime.UtcNow) - unusedFor;
        var removed = 0;
        long freed = 0;
        foreach (var folder in (string[])[LabelsDir, SdsDir])
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.LastWriteTimeUtc >= cutoff)
                        continue;
                    var size = info.Length;
                    info.Delete();
                    // Anything else this old is a download that was cut off.
                    if (info.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        removed++;
                        freed += size;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use or already gone; it is looked at again next time.
                }
            }
        }
        return new CleanupSummary(removed, freed);
    }

    // ---- Labels and Safety Data Sheets from CDMS -----------------------------------------

    public const string Cdms = "CDMS";

    /// <summary>
    /// Finds the product's labels and Safety Data Sheets on CDMS and saves the list. A product already
    /// matched (<see cref="CountyProduct.CdmsProductId"/>) is looked up directly. Otherwise CDMS is
    /// searched by name: one US product with the same EPA Reg. No. is taken as the match, and
    /// anything less certain is returned as candidates for staff to choose from.
    /// If CDMS cannot be reached, the saved list (if any) is returned together with the error.
    /// </summary>
    public async Task<SdsLookup> FindSdsAsync(CountyProduct product, CancellationToken ct = default)
    {
        try
        {
            CdmsProduct? match = null;
            if (product.CdmsProductId is null)
            {
                IReadOnlyList<CdmsProduct> hits = [];
                foreach (var term in CdmsClient.SearchTerms(product))
                {
                    var found = await _cdms.SearchAsync(term, ct).ConfigureAwait(false);
                    // A text that only finds products sold outside the US is not the end of the search.
                    if (found.Any(h => h.IsUs))
                    {
                        hits = found;
                        break;
                    }
                    if (hits.Count == 0)
                        hits = found;
                }
                match = CdmsClient.MatchByRegNo(hits, product.HasRegNo ? product.EpaRegNo : null);
                if (match is null)
                    return new SdsLookup(null, [], hits, false, DateTimeOffset.Now, null);
            }

            var id = match?.Id ?? product.CdmsProductId!.Value;
            var file = SdsListFile(id);
            // The document list does not repeat the product's name, so keep the one saved when it was matched.
            match ??= (await ReadSavedSdsAsync(file).ConfigureAwait(false))?.Product;
            var documents = await _cdms.GetDocumentsAsync(id, ct).ConfigureAwait(false);
            var cached = new CachedSds
            {
                FetchedAt = DateTimeOffset.Now,
                Product = match ?? new CdmsProduct { Id = id },
                Sheets = [.. documents.Where(d => d.IsSafetyDataSheet)],
                Labels = [.. documents.Where(d => d.IsLabel)],
            };
            await WriteSdsAsync(file, cached, ct).ConfigureAwait(false);
            return new SdsLookup(cached.Product, cached.Sheets, [], false, cached.FetchedAt, null) { Labels = cached.Labels };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException && !ct.IsCancellationRequested)
        {
            var saved = product.CdmsProductId is { } id ? await ReadSavedSdsAsync(SdsListFile(id)).ConfigureAwait(false) : null;
            return new SdsLookup(saved?.Product, saved?.Sheets ?? [], [], saved is not null, saved?.FetchedAt, Describe(ex, Cdms))
            {
                Labels = saved?.Labels ?? [],
                DocumentsNotFetched = saved is not null && NeverFetched(saved),
            };
        }
    }

    /// <summary>The label and Safety Data Sheet list saved on this device for a matched product, without contacting CDMS.</summary>
    public async Task<SdsLookup?> GetSavedSdsAsync(CountyProduct product)
    {
        if (product.CdmsProductId is not { } id || await ReadSavedSdsAsync(SdsListFile(id)).ConfigureAwait(false) is not { } saved)
            return null;
        return new SdsLookup(saved.Product, saved.Sheets, [], true, saved.FetchedAt, null)
        {
            Labels = saved.Labels,
            DocumentsNotFetched = NeverFetched(saved),
        };
    }

    /// <summary>
    /// True for a saved entry whose document list was never read from CDMS. Versions before v0.2.3
    /// put a time on such an entry as well, so an entry with a time and no documents at all is
    /// taken the same way: without a connection, "not read yet" is the safer thing to say.
    /// </summary>
    private static bool NeverFetched(CachedSds saved) =>
        saved.FetchedAt is null || (saved.Sheets.Count == 0 && saved.Labels.Count == 0);

    /// <summary>
    /// Saves the name and maker of the CDMS product staff chose, so they can be shown again
    /// when CDMS cannot be reached.
    /// </summary>
    public async Task RememberSdsMatchAsync(CdmsProduct match, CancellationToken ct = default)
    {
        var file = SdsListFile(match.Id);
        // No time on a new entry: its document list has not been read from CDMS yet.
        var cached = await ReadSavedSdsAsync(file).ConfigureAwait(false) ?? new CachedSds();
        cached.Product = match;
        await WriteSdsAsync(file, cached, ct).ConfigureAwait(false);
    }

    private string SdsListFile(int cdmsProductId) => Path.Combine(CdmsDir, cdmsProductId + ".json");

    private static Task WriteSdsAsync(string file, CachedSds cached, CancellationToken ct) =>
        WriteJsonAsync(file, cached, CoreJson.Default.CachedSds, ct);

    private static async Task<CachedSds?> ReadSavedSdsAsync(string file)
    {
        if (!File.Exists(file))
            return null;
        try
        {
            await using var stream = File.OpenRead(file);
            var saved = await JsonSerializer.DeserializeAsync(stream, CoreJson.Default.CachedSds).ConfigureAwait(false);
            if (saved is not null)
            {
                // A list saved before the limits existed can be of any length.
                saved.Sheets = CdmsClient.Kept(saved.Sheets);
                saved.Labels = CdmsClient.Kept(saved.Labels);
            }
            return saved;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    public string SdsPath(string fileName)
    {
        if (!CdmsClient.IsValidFileName(fileName))
            throw new ArgumentException("Not a CDMS document file name.", nameof(fileName));
        return Path.Combine(SdsDir, fileName);
    }

    public bool IsSdsSaved(string fileName) => CdmsClient.IsValidFileName(fileName) && File.Exists(SdsPath(fileName));

    /// <summary>
    /// Returns the path of the saved CDMS document (a Safety Data Sheet or a label),
    /// downloading it from CDMS first if needed.
    /// </summary>
    public Task<string> EnsureSdsAsync(string fileName, CancellationToken ct = default) =>
        EnsurePdfAsync(SdsPath(fileName), CdmsClient.DocumentUri(fileName), "CDMS returned something that is not a PDF for this document.", ct);

    /// <summary>A plain-language reason for a failed request to <paramref name="source"/> (EPA or CDMS).</summary>
    public static string Describe(Exception ex, string source = "EPA") => ex switch
    {
        TaskCanceledException { Message: TookTooLong } => $"{TookTooLong} Try again where the connection is better.",
        TaskCanceledException => $"{source}'s server took too long to answer.",
        HttpRequestException { StatusCode: { } code } => $"{source}'s server answered with an error ({(int)code}).",
        HttpRequestException => $"Could not reach {source}. Check the internet connection.",
        JsonException => $"{source}'s answer could not be read.",
        _ => ex.Message,
    };
}
