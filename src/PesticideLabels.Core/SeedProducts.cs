namespace PesticideLabels.Core;

/// <summary>
/// The department's chemical list (from "Pesitcidle List.xlsx", November 2026).
/// The spreadsheet gives an EPA number for a few products; the other registration numbers
/// here are name matches from PPLS. All are unconfirmed until staff check them against the container.
/// </summary>
public static class SeedProducts
{
    private const string NoLabelNote =
        "Not found in EPA's label system. Adjuvants, surfactants and dyes are usually not EPA-registered. " +
        "Use the paper label and SDS from the supplier.";

    public static List<CountyProduct> Create() =>
    [
        Ppls("Drexel De-Amine 4", "19713-650"),
        Ppls("Sharda Picloram 24% SL", "83529-126"),
        Ppls("Alligare 2,4-D LV 6", "81927-39"),
        Ppls("Alligare 2,4-D", "81927-38"),
        Ppls("AquaNeat", "228-365"),
        NoLabel("Bubble Blaster"),
        Ppls("Diablo", "228-379"),
        // The spreadsheet has 19713-36 on the Diablo row above. The department confirmed it is
        // Diuron 4L's number (EPA registers it as Drexel Diuron 4L); Diablo keeps Nufarm's 228-379.
        Ppls("Drexel Diuron 4L", "19713-36"),
        Ppls("Alligare Glyphosate 4 Plus", "81927-9"),
        Ppls("GLY Star Plus", "42750-61"),
        Ppls("Corteva High Noon", "62719-755"),
        NoLabel("Drexel Hot Mes"),
        Ppls("Drexel Imitator Aquatic", "19713-623"),
        NoLabel("Loveland Liberate"),
        Ppls("Loveland Makaze", "34704-890"),
        Ppls("Corteva Milestone", "62719-519"),
        Ppls("Alligare Mojave 70 EG", "81927-25"),
        Ppls("Nufarm Imazuron", "228-654"),
        Ppls("Loveland MAD DOG", "34704-889"),
        Ppls("Alligare MSM 60", "81927-7"),
        Ppls("Alligare Panoramic 2SL", "66222-141-81927"),
        NoLabel("MARC Photo Blue Dye"),
        NoLabel("Blue Wing"),
        Ppls("Alligare Picloram 22K", "81927-18"),
        Ppls("Alligare Triumph 22K", "81927-18"),
        Ppls("Loveland Rifle", "34704-861"),
        NoLabel("Drexel Surf-AC 910"),
        Ppls("Corteva Tordon 22K", "62719-6"),
        Ppls("Corteva Agriscience Piper EZ", "59639-237"),
        Ppls("Valent Outrider", "59639-223"),
        NoLabel("Loveland Choice Weathermaster"),
        NoLabel("Loveland LI 700"),
        NoLabel("Loveland Reign"),
        Ppls("Cornbelt 4 Lb. Amine", "11773-2"),
    ];

    /// <summary>
    /// Products that had no built-in EPA number until the county list supplied one
    /// (v0.2.1, and Cornbelt in v0.2.2).
    /// </summary>
    private static readonly string[] NumbersAddedToList =
        ["alligare-2-4-d", "aquaneat", "drexel-diuron-4l", "loveland-mad-dog", "loveland-rifle", "cornbelt-4-lb--amine"];

    /// <summary>
    /// Brings a list saved on the device up to the current county list. Returns true if anything changed.
    /// <list type="bullet">
    /// <item>Products that are new to the list are added.</item>
    /// <item>A number the list gained is filled in, once, in a list saved before v0.2.3.</item>
    /// <item>A number this version of the app corrects replaces the old built-in number, as long
    /// as staff have neither confirmed nor changed it on the device. The CDMS product matched
    /// to the old number is forgotten with it.</item>
    /// </list>
    /// A number staff entered, cleared or confirmed on the device is never replaced.
    /// </summary>
    public static bool ApplyListUpdates(List<CountyProduct> saved)
    {
        var changed = false;
        var seed = Create();
        foreach (var listed in seed)
        {
            var product = saved.FirstOrDefault(p => p.Id == listed.Id);
            if (product is null)
            {
                saved.Add(listed);
                changed = true;
                continue;
            }

            var listedNow = listed.EpaRegNo ?? "";
            if (product.ListedRegNo == listedNow)
                continue;

            var untouched = product is { Source: LabelSource.Ppls, Confirmed: false };
            if (product.ListedRegNo is null)
            {
                // Saved before the app kept track of the built-in numbers. The only numbers the
                // list had gained by then are these, and they were blank on the device until now.
                if (untouched && string.IsNullOrWhiteSpace(product.EpaRegNo) && NumbersAddedToList.Contains(product.Id))
                    product.EpaRegNo = listed.EpaRegNo;
            }
            else if (untouched && listed.Source == LabelSource.Ppls && (product.EpaRegNo ?? "") == product.ListedRegNo)
            {
                // Still the number that came with the app, and this version of the app corrects it.
                product.EpaRegNo = listed.EpaRegNo;
                product.CdmsProductId = null;
            }
            product.ListedRegNo = listedNow;
            changed = true;
        }
        return changed;
    }

    /// <summary>Where the EPA number shown for a product came from.</summary>
    public enum NumberOrigin
    {
        /// <summary>The department's chemical list gives this number for the product.</summary>
        CountyList,

        /// <summary>The number was found by looking the product's name up in EPA's records.</summary>
        NameMatch,

        /// <summary>Staff entered the number on this device.</summary>
        EnteredOnDevice,
    }

    /// <summary>Where the product's current EPA number came from: the built-in list, or staff.</summary>
    public static NumberOrigin OriginOfNumber(CountyProduct product)
    {
        var listed = Create().FirstOrDefault(p => p.Id == product.Id);
        if (listed?.EpaRegNo is null || listed.EpaRegNo != product.EpaRegNo)
            return NumberOrigin.EnteredOnDevice;
        return NumbersAddedToList.Contains(product.Id) ? NumberOrigin.CountyList : NumberOrigin.NameMatch;
    }

    public static string MakeId(string name) =>
        new string([.. name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')]).Trim('-');

    private static CountyProduct Ppls(string name, string? regNo, string? hint = null) => new()
    {
        Id = MakeId(name),
        Name = name,
        Source = LabelSource.Ppls,
        EpaRegNo = regNo,
        ListedRegNo = regNo ?? "",
        SearchHint = hint ?? name,
    };

    private static CountyProduct NoLabel(string name) => new()
    {
        Id = MakeId(name),
        Name = name,
        Source = LabelSource.NoEpaLabel,
        ListedRegNo = "",
        SearchHint = name,
        Note = NoLabelNote,
    };
}
