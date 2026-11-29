using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PesticideLabels.Core;

/// <summary>One product in the CDMS Label Database.</summary>
public sealed class CdmsProduct : IJsonOnDeserialized
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Manufacturer { get; set; }

    /// <summary>EPA Reg. No. as CDMS shows it; "EXEMPT" or similar for unregistered products.</summary>
    [JsonPropertyName("EPA")] public string? EpaRegNo { get; set; }

    public string? CommonName { get; set; }
    public bool IsUs { get; set; }
    public bool IsCanada { get; set; }

    void IJsonOnDeserialized.OnDeserialized() => Name ??= "";
}

/// <summary>One document CDMS holds for a product: a label, a supplemental label or a Safety Data Sheet.</summary>
public sealed class CdmsDocument : IJsonOnDeserialized
{
    public string FileName { get; set; } = "";
    public string? Description { get; set; }
    public string? DocType { get; set; }
    public int DocId { get; set; }
    public List<string> LanguageCodes { get; set; } = [];

    [JsonIgnore]
    public bool IsSafetyDataSheet =>
        string.Equals(DocType?.Trim(), "SDS", StringComparison.OrdinalIgnoreCase) && CdmsClient.IsValidFileName(FileName);

    /// <summary>
    /// Anything that is not a Safety Data Sheet is label material: the specimen label, or a
    /// supplemental document such as a 24(c) registration or a 2(ee) recommendation.
    /// </summary>
    [JsonIgnore]
    public bool IsLabel =>
        !string.Equals(DocType?.Trim(), "SDS", StringComparison.OrdinalIgnoreCase) && CdmsClient.IsValidFileName(FileName);

    /// <summary>The product's own label, as opposed to a supplemental document.</summary>
    [JsonIgnore]
    public bool IsMainLabel =>
        IsLabel && DocType?.Trim() is { } type
        && (type.StartsWith("Specimen", StringComparison.OrdinalIgnoreCase) || type.Equals("Label", StringComparison.OrdinalIgnoreCase));

    void IJsonOnDeserialized.OnDeserialized()
    {
        FileName ??= "";
        LanguageCodes = JsonNulls.Clean(LanguageCodes);
    }
}

public sealed class CdmsList<T> : IJsonOnDeserialized
{
    public List<T> Lst { get; set; } = [];

    void IJsonOnDeserialized.OnDeserialized() => Lst = JsonNulls.Clean(Lst);
}

/// <summary>
/// Client for the CDMS Label Database (https://www.cdms.net/labelssds/home/), used for
/// Safety Data Sheets and for the manufacturers' labels. It calls the same addresses the CDMS web page calls.
/// </summary>
public sealed partial class CdmsClient(HttpClient http)
{
    public const string SiteBase = "https://www.cdms.net/LabelsSDS/Home/";
    public const string DocumentBase = "https://www.cdms.net/ldat/";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-]*\.pdf$", RegexOptions.IgnoreCase)]
    private static partial Regex FilePattern();

    public static bool IsValidFileName(string? fileName) =>
        !string.IsNullOrEmpty(fileName) && FilePattern().IsMatch(fileName);

    public static Uri SearchUri(string nameFragment) =>
        new($"{SiteBase}ProductList?namePat={Uri.EscapeDataString(nameFragment.Trim())}");

    public static Uri DocumentListUri(int productId) => new($"{SiteBase}DocumentList?productId={productId}");

    public static Uri DocumentUri(string fileName)
    {
        if (!IsValidFileName(fileName))
            throw new ArgumentException("Not a CDMS document file name.", nameof(fileName));
        return new Uri(DocumentBase + fileName);
    }

    /// <summary>
    /// Search texts to try for a county product, most specific first. CDMS matches on the
    /// brand name alone, so "Corteva High Noon" must also be tried as "High Noon". Later texts
    /// are only used when the earlier ones find nothing.
    /// </summary>
    public static IReadOnlyList<string> SearchTerms(CountyProduct product)
    {
        var terms = new List<string>();
        void Add(string? text)
        {
            text = text?.Trim();
            if (text is { Length: >= 3 } && !terms.Contains(text, StringComparer.OrdinalIgnoreCase))
                terms.Add(text);
        }

        var name = product.Name.Trim();
        Add(name);
        // The maker's name can be one or two words ("Corteva Agriscience Piper EZ").
        for (var dropped = 0; dropped < 2 && name.IndexOf(' ') is > 0 and var space; dropped++)
        {
            name = name[(space + 1)..].TrimStart();
            Add(name);
        }
        Add(product.SearchHint);
        return terms;
    }

    /// <summary>
    /// The one US product whose EPA Reg. No. equals the county product's number (or its parent
    /// registration), or null when there is no such product or more than one.
    /// </summary>
    public static CdmsProduct? MatchByRegNo(IEnumerable<CdmsProduct> hits, string? regNo)
    {
        if (!PplsClient.TryNormalizeRegNo(regNo, out var wanted))
            return null;
        var us = hits.Where(h => h.IsUs).ToList();
        var exact = us.Where(h => SameRegNo(h.EpaRegNo, wanted)).ToList();
        if (exact.Count == 0 && PplsClient.ParentRegNo(wanted) is { } parent)
            exact = [.. us.Where(h => SameRegNo(h.EpaRegNo, parent))];
        return exact.Count == 1 ? exact[0] : null;
    }

    private static bool SameRegNo(string? cdms, string wanted) =>
        PplsClient.TryNormalizeRegNo(cdms, out var normalized) && normalized == wanted;

    /// <summary>Products whose brand name contains the text. US products come first.</summary>
    public async Task<IReadOnlyList<CdmsProduct>> SearchAsync(string nameFragment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(nameFragment))
            return [];
        await using var stream = await http.GetStreamAsync(SearchUri(nameFragment), ct).ConfigureAwait(false);
        var result = await JsonSerializer.DeserializeAsync(stream, CoreJson.Default.CdmsListCdmsProduct, ct).ConfigureAwait(false);
        return [.. (result?.Lst ?? []).Where(p => p.Id > 0).OrderByDescending(p => p.IsUs)];
    }

    /// <summary>The largest document list read from CDMS, in bytes. A product's real list is a few kilobytes.</summary>
    public const int MaxAnswerBytes = 256 * 1024;

    /// <summary>The most documents kept from one list.</summary>
    public const int MaxDocuments = 200;

    /// <summary>The longest file name, description, document type or language code kept, in characters.</summary>
    public const int MaxTextLength = 300;

    /// <summary>The most language codes kept for one document.</summary>
    public const int MaxLanguageCodes = 8;

    /// <summary>
    /// The documents CDMS holds for a product, within the limits of <see cref="Kept"/>. The whole answer,
    /// headers and body, has to arrive within the client's timeout and be no larger than
    /// <see cref="MaxAnswerBytes"/>. An answer that does not is a failed request, like one that cannot be read.
    /// </summary>
    /// <exception cref="TaskCanceledException">The answer did not arrive in time.</exception>
    /// <exception cref="IOException">The answer is larger than <see cref="MaxAnswerBytes"/>.</exception>
    public async Task<IReadOnlyList<CdmsDocument>> GetDocumentsAsync(int productId, CancellationToken ct = default)
    {
        // One byte more than is accepted, to tell an answer of exactly the limit from a longer one.
        var answer = new byte[MaxAnswerBytes + 1];
        int length;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(http.Timeout);
        try
        {
            using var response = await http.GetAsync(DocumentListUri(productId), HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            length = await stream.ReadAtLeastAsync(answer, answer.Length, throwOnEndOfStream: false, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Reported the way HttpClient reports its own timeout, which callers already treat as a failed request.
            throw new TaskCanceledException("CDMS took too long to send its document list.", new TimeoutException(ex.Message, ex));
        }
        if (length > MaxAnswerBytes)
            throw new IOException("CDMS's document list is too large to read.");

        using var json = new MemoryStream(answer, 0, length, writable: false);
        var result = await JsonSerializer.DeserializeAsync(json, CoreJson.Default.CdmsListCdmsDocument, ct).ConfigureAwait(false);
        return Kept(result?.Lst ?? []);
    }

    /// <summary>
    /// What is kept of a document list, from CDMS or from a saved file, so that a list of any length or
    /// with texts of any length cannot fill the device's storage or the product page: the first
    /// <see cref="MaxDocuments"/> entries, each with at most <see cref="MaxLanguageCodes"/> language codes
    /// and with its description, document type and language codes cut to <see cref="MaxTextLength"/>
    /// characters. An entry whose file name is longer than that is left out, since a shortened name would
    /// be another document's. The entries are changed in place; a list within the limits keeps every
    /// entry as it was.
    /// </summary>
    [return: NotNullIfNotNull(nameof(documents))]
    public static List<CdmsDocument>? Kept(IEnumerable<CdmsDocument>? documents)
    {
        // System.Text.Json stores a JSON null whatever the declared type, so the list, an entry, a text
        // and a language list can each be null. A null is over no limit and is passed on as it came.
        if (documents is null)
            return null;
        var kept = new List<CdmsDocument>();
        foreach (var document in documents.Take(MaxDocuments))
        {
            if (Limit(document))
                kept.Add(document);
        }
        return kept;
    }

    /// <summary>Applies the limits to one entry. False when the entry is to be left out.</summary>
    private static bool Limit(CdmsDocument? document)
    {
        if (document is null)
            return true;
        if (document.FileName is { Length: > MaxTextLength })
            return false;
        document.Description = Cut(document.Description);
        document.DocType = Cut(document.DocType);
        if (document.LanguageCodes is { } codes)
        {
            if (codes.Count > MaxLanguageCodes)
                codes.RemoveRange(MaxLanguageCodes, codes.Count - MaxLanguageCodes);
            for (var i = 0; i < codes.Count; i++)
                codes[i] = Cut(codes[i]);
        }
        return true;
    }

    [return: NotNullIfNotNull(nameof(text))]
    private static string? Cut(string? text)
    {
        if (text is null || text.Length <= MaxTextLength)
            return text;
        // Not between the two halves of a character that takes two.
        var length = char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
        return text[..length];
    }
}
