using System.Text.Json;
using System.Text.RegularExpressions;

namespace PesticideLabels.Core;

/// <summary>
/// Client for the EPA Pesticide Product Label System (PPLS) API.
/// https://www.epa.gov/pesticide-labels/pesticide-product-label-system-ppls-application-program-interface-api
/// </summary>
public sealed partial class PplsClient(HttpClient http)
{
    public const string ApiBase = "https://ordspub.epa.gov/ords/pesticides/cswu/";
    public const string LabelPdfBase = "https://www3.epa.gov/pesticides/chem_search/ppls/";

    [GeneratedRegex(@"^\d{1,6}-\d{1,5}(-\d{1,6})?\z")]
    private static partial Regex RegNoPattern();

    // \z, not $: $ also matches before a line feed at the end of the name.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-]*\.pdf\z", RegexOptions.IgnoreCase)]
    private static partial Regex LabelFilePattern();

    /// <summary>
    /// Checks an EPA registration number (company-product or company-product-distributor) and
    /// writes it the way EPA's lookup expects: no spaces, plain hyphens and no leading zeros.
    /// EPA's own label file names pad the parts with zeros (062719-00519), and its lookup finds
    /// nothing under a padded number.
    /// </summary>
    public static bool TryNormalizeRegNo(string? text, out string regNo)
    {
        regNo = (text ?? "").Trim().Replace(" ", "");
        // The dashes a phone keyboard, a spreadsheet or a web page may put in place of a hyphen.
        foreach (var dash in (char[])['\u2010', '\u2011', '\u2012', '\u2013', '\u2014', '\u2212'])
            regNo = regNo.Replace(dash, '-');
        if (!RegNoPattern().IsMatch(regNo))
            return false;
        regNo = string.Join('-', regNo.Split('-').Select(part => part.TrimStart('0') is { Length: > 0 } trimmed ? trimmed : "0"));
        return true;
    }

    /// <summary>
    /// A distributor product (three-part number) is sold under the parent registration's label,
    /// so PPLS files it under the first two parts. Returns null for a two-part number.
    /// </summary>
    public static string? ParentRegNo(string regNo)
    {
        var parts = regNo.Split('-');
        return parts.Length == 3 ? $"{parts[0]}-{parts[1]}" : null;
    }

    public static bool IsValidLabelFileName(string? fileName) =>
        !string.IsNullOrEmpty(fileName) && LabelFilePattern().IsMatch(fileName);

    public static Uri LabelPdfUri(string fileName)
    {
        if (!IsValidLabelFileName(fileName))
            throw new ArgumentException("Not a PPLS label file name.", nameof(fileName));
        return new Uri(LabelPdfBase + fileName);
    }

    public static Uri SearchUri(string nameFragment)
    {
        // The name is a path segment, so a slash would change the route.
        var term = nameFragment.Trim().Replace('/', ' ').Replace('\\', ' ');
        return new Uri($"{ApiBase}ProductSearch/partialprodsearch/v2/riname/{Uri.EscapeDataString(term)}");
    }

    /// <summary>The largest product answer read from EPA, in bytes. A real one is a few kilobytes.</summary>
    public const int MaxProductBytes = 4 * 1024 * 1024;

    /// <summary>The largest name-search answer read from EPA, in bytes.</summary>
    public const int MaxSearchBytes = 8 * 1024 * 1024;

    public static Uri ProductUri(string regNo) => new($"{ApiBase}ppls/{Uri.EscapeDataString(regNo)}");

    /// <summary>Finds products whose name contains the text. Active federal registrations come first.</summary>
    public async Task<IReadOnlyList<PplsSearchHit>> SearchByNameAsync(string nameFragment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(nameFragment))
            return [];
        await using var stream = await BoundedAnswer.ReadAsync(http, SearchUri(nameFragment), MaxSearchBytes,
            "EPA took too long to send its search results.", "EPA's search results are too large to read. Search for a longer part of the name.", ct).ConfigureAwait(false);
        var result = await JsonSerializer.DeserializeAsync(stream, CoreJson.Default.PplsItemsPplsSearchHit, ct).ConfigureAwait(false);
        var hits = result?.Items ?? [];
        return [.. hits
            .Where(h => h.EpaRegNo.Length > 0)
            .GroupBy(h => (h.EpaRegNo, h.ProductName.Trim().ToUpperInvariant()))
            .Select(g => g.First())
            .OrderByDescending(h => h.IsActive)
            .ThenByDescending(h => char.IsDigit(h.EpaRegNo[0]))
            .ThenBy(h => h.ProductName, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Gets product details and the label list. A three-part distributor number that PPLS
    /// does not list directly is looked up under its parent registration.
    /// </summary>
    public async Task<PplsProduct?> GetProductAsync(string regNo, CancellationToken ct = default)
    {
        if (!TryNormalizeRegNo(regNo, out var normalized))
            throw new ArgumentException("Not an EPA registration number.", nameof(regNo));

        var product = await FetchAsync(normalized, ct).ConfigureAwait(false);
        if (product is null && ParentRegNo(normalized) is { } parent)
            product = await FetchAsync(parent, ct).ConfigureAwait(false);
        return product;
    }

    private async Task<PplsProduct?> FetchAsync(string regNo, CancellationToken ct)
    {
        await using var stream = await BoundedAnswer.ReadAsync(http, ProductUri(regNo), MaxProductBytes,
            "EPA took too long to send the product details.", "EPA's answer for this product is too large to read.", ct).ConfigureAwait(false);
        var result = await JsonSerializer.DeserializeAsync(stream, CoreJson.Default.PplsItemsPplsProduct, ct).ConfigureAwait(false);
        return result?.Items.FirstOrDefault();
    }
}
