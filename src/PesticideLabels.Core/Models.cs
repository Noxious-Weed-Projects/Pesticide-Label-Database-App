using System.Globalization;
using System.Text.Json.Serialization;

namespace PesticideLabels.Core;

/// <summary>Where the label for a county product comes from.</summary>
public enum LabelSource
{
    /// <summary>EPA-registered pesticide; label comes from PPLS.</summary>
    Ppls,

    /// <summary>Adjuvant, dye or other product with no EPA label in PPLS.</summary>
    NoEpaLabel,
}

/// <summary>One product the Noxious Weed Department uses or sells.</summary>
public sealed class CountyProduct
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public LabelSource Source { get; set; } = LabelSource.Ppls;

    /// <summary>EPA registration number as printed on the container, e.g. 62719-519.</summary>
    public string? EpaRegNo { get; set; }

    /// <summary>True once staff have checked the number against the actual container.</summary>
    public bool Confirmed { get; set; }

    /// <summary>Text to pre-fill when searching PPLS by name.</summary>
    public string? SearchHint { get; set; }

    public string? Note { get; set; }

    /// <summary>The product in the CDMS Label Database whose labels and Safety Data Sheets are shown, once matched.</summary>
    public int? CdmsProductId { get; set; }

    /// <summary>
    /// The EPA number the built-in county list gave for this product when this device last took
    /// the list (empty when it gave none). Null in a list saved before v0.2.3. It tells a number
    /// that came with the app from one staff entered, so that a number corrected in a later
    /// version of the app reaches the device and a number staff entered is left alone.
    /// </summary>
    public string? ListedRegNo { get; set; }

    [JsonIgnore]
    public bool HasRegNo => Source == LabelSource.Ppls && !string.IsNullOrWhiteSpace(EpaRegNo);
}

/// <summary>
/// EPA and CDMS can answer null where a list or a text is expected, and the JSON reader stores
/// the null as sent. Every model read from their answers, or from the copies of them saved on the
/// device, puts an empty value in its place once it has been read (<see cref="IJsonOnDeserialized"/>),
/// so the rest of the app never meets a null list, a null entry in a list or a null name.
/// </summary>
internal static class JsonNulls
{
    /// <summary>The list without its null entries; an empty list when there is none.</summary>
    public static List<T> Clean<T>(List<T>? list)
    {
        if (list is null)
            return [];
        list.RemoveAll(item => item is null);
        return list;
    }
}

public sealed class PplsItems<T> : IJsonOnDeserialized
{
    [JsonPropertyName("items")] public List<T> Items { get; set; } = [];

    void IJsonOnDeserialized.OnDeserialized() => Items = JsonNulls.Clean(Items);
}

/// <summary>One row from the PPLS product-name search.</summary>
public sealed class PplsSearchHit : IJsonOnDeserialized
{
    [JsonPropertyName("eparegno")] public string EpaRegNo { get; set; } = "";
    [JsonPropertyName("productname")] public string ProductName { get; set; } = "";
    [JsonPropertyName("product_status")] public string? ProductStatus { get; set; }
    [JsonPropertyName("product_status_date")] public string? ProductStatusDate { get; set; }
    [JsonPropertyName("altrntbrndnames")] public string? AlternateBrandNames { get; set; }

    [JsonIgnore] public bool IsActive => string.Equals(ProductStatus, "Active", StringComparison.OrdinalIgnoreCase);

    void IJsonOnDeserialized.OnDeserialized()
    {
        EpaRegNo ??= "";
        ProductName ??= "";
    }
}

/// <summary>Product details from PPLS for one EPA registration number.</summary>
public sealed class PplsProduct : IJsonOnDeserialized
{
    [JsonPropertyName("eparegno")] public string EpaRegNo { get; set; } = "";
    [JsonPropertyName("productname")] public string ProductName { get; set; } = "";
    [JsonPropertyName("product_status")] public string? ProductStatus { get; set; }
    [JsonPropertyName("product_status_date")] public string? ProductStatusDate { get; set; }
    [JsonPropertyName("cancel_flag")] public string? CancelFlag { get; set; }
    [JsonPropertyName("signal_word")] public string? SignalWord { get; set; }
    [JsonPropertyName("rup_yn")] public string? RestrictedUse { get; set; }
    [JsonPropertyName("companyinfo")] public List<PplsCompany> Companies { get; set; } = [];
    [JsonPropertyName("formulations")] public List<PplsFormulation> Formulations { get; set; } = [];
    [JsonPropertyName("active_ingredients")] public List<PplsActiveIngredient> ActiveIngredients { get; set; } = [];
    [JsonPropertyName("pdffiles")] public List<PplsLabelFile> PdfFiles { get; set; } = [];
    [JsonPropertyName("altbrandnames")] public List<PplsAltBrandName> AltBrandNames { get; set; } = [];

    [JsonIgnore] public bool IsRestrictedUse => string.Equals(RestrictedUse, "Yes", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when EPA says the registration is cancelled, or gives a status other than Active.
    /// An answer with no status at all says nothing either way.
    /// </summary>
    [JsonIgnore]
    public bool IsNotActive =>
        string.Equals(CancelFlag?.Trim(), "Yes", StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrWhiteSpace(ProductStatus) && !string.Equals(ProductStatus.Trim(), "Active", StringComparison.OrdinalIgnoreCase));

    /// <summary>Accepted label PDFs, newest first.</summary>
    [JsonIgnore]
    public IReadOnlyList<PplsLabelFile> LabelsNewestFirst =>
        [.. PdfFiles.Where(f => PplsClient.IsValidLabelFileName(f.FileName))
            .OrderByDescending(f => f.AcceptedDate ?? DateTime.MinValue)];

    void IJsonOnDeserialized.OnDeserialized()
    {
        EpaRegNo ??= "";
        ProductName ??= "";
        Companies = JsonNulls.Clean(Companies);
        Formulations = JsonNulls.Clean(Formulations);
        ActiveIngredients = JsonNulls.Clean(ActiveIngredients);
        PdfFiles = JsonNulls.Clean(PdfFiles);
        AltBrandNames = JsonNulls.Clean(AltBrandNames);
    }
}

public sealed class PplsCompany
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("city")] public string? City { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
}

public sealed class PplsFormulation
{
    [JsonPropertyName("formulation")] public string? Formulation { get; set; }
}

public sealed class PplsAltBrandName
{
    [JsonPropertyName("altbrandname")] public string? Name { get; set; }
}

public sealed class PplsActiveIngredient
{
    [JsonPropertyName("active_ing")] public string? Name { get; set; }
    [JsonPropertyName("active_ing_percent")] public double? Percent { get; set; }
}

public sealed class PplsLabelFile : IJsonOnDeserialized
{
    [JsonPropertyName("pdffile")] public string FileName { get; set; } = "";
    [JsonPropertyName("pdffile_accepted_date")] public string? AcceptedDateText { get; set; }

    void IJsonOnDeserialized.OnDeserialized() => FileName ??= "";

    /// <summary>Date EPA accepted this label, from the API text or the file name suffix.</summary>
    [JsonIgnore]
    public DateTime? AcceptedDate
    {
        get
        {
            if (DateTime.TryParse(AcceptedDateText, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out var d))
                return d;
            var stem = Path.GetFileNameWithoutExtension(FileName);
            var dash = stem.LastIndexOf('-');
            if (dash >= 0 && DateTime.TryParseExact(stem[(dash + 1)..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                return d;
            return null;
        }
    }
}

/// <summary>A CDMS product with its labels and Safety Data Sheets as saved on the device.</summary>
public sealed class CachedSds : IJsonOnDeserialized
{
    /// <summary>
    /// When the document list was last read from CDMS. Null when staff chose the product but its
    /// list has not been read yet, so the empty lists do not mean that CDMS has no documents.
    /// </summary>
    public DateTimeOffset? FetchedAt { get; set; }
    public CdmsProduct? Product { get; set; }
    public List<CdmsDocument> Sheets { get; set; } = [];

    /// <summary>Empty in lists saved before v0.2.0, until CDMS is next reached.</summary>
    public List<CdmsDocument> Labels { get; set; } = [];

    void IJsonOnDeserialized.OnDeserialized()
    {
        Sheets = JsonNulls.Clean(Sheets);
        Labels = JsonNulls.Clean(Labels);
    }
}

/// <summary>PPLS details as saved on the device, with the time they were fetched.</summary>
public sealed class CachedProduct
{
    public DateTimeOffset FetchedAt { get; set; }
    public PplsProduct? Product { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(PplsItems<PplsSearchHit>))]
[JsonSerializable(typeof(PplsItems<PplsProduct>))]
[JsonSerializable(typeof(CachedProduct))]
[JsonSerializable(typeof(CachedSds))]
[JsonSerializable(typeof(CdmsList<CdmsProduct>))]
[JsonSerializable(typeof(CdmsList<CdmsDocument>))]
[JsonSerializable(typeof(List<CountyProduct>))]
public sealed partial class CoreJson : JsonSerializerContext;
