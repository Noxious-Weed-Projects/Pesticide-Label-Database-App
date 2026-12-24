using PesticideLabels.Core;

namespace PesticideLabels.App;

/// <summary>The few long-lived objects the pages share.</summary>
public static class AppServices
{
    private static readonly Lazy<HttpClient> LazyHttp = new(() =>
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"RushCountyPesticideLabels/{DisplayVersion}");
        return http;
    });

    private static readonly Lazy<PplsClient> LazyPpls = new(() => new PplsClient(LazyHttp.Value));

    private static readonly Lazy<LabelLibrary> LazyLibrary = new(() =>
        new LabelLibrary(Path.Combine(FileSystem.AppDataDirectory, "library"), LazyPpls.Value, LazyHttp.Value));

    public static PplsClient Ppls => LazyPpls.Value;
    public static LabelLibrary Library => LazyLibrary.Value;

    /// <summary>The three-part version, for example "0.2.3". Windows reports it with the build number as a fourth part.</summary>
    public static string DisplayVersion => string.Join('.', AppInfo.Current.VersionString.Split('.').Take(3));

    /// <summary>The version and build number of this install, for example "Version 0.2.3 (build 7)".</summary>
    public static string VersionText => $"Version {DisplayVersion} (build {AppInfo.Current.BuildString})";

    /// <summary>The saved PDF the viewer is showing, if any. It is not removed as unused while it is open.</summary>
    public static volatile string? DocumentInViewer;

    /// <summary>
    /// True when the device reports a connection to the internet. When it cannot tell, the answer
    /// is false, so nothing that needs a connection to come back is removed.
    /// </summary>
    public static bool IsOnline()
    {
        try
        {
            return Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
        }
        catch (Exception)
        {
            // The platform would not say (a missing permission, or no connectivity service).
            return false;
        }
    }

    /// <summary>
    /// The cache folder for the page images the viewer draws from a saved PDF. An EPA label and a
    /// CDMS document can have the same file name, so the folder the PDF is saved in ("labels" or
    /// "sds") is part of the path, and the pages drawn from one are never shown for the other.
    /// </summary>
    public static string PagesFolder(string pdfPath)
    {
        var savedIn = Path.GetFileName(Path.GetDirectoryName(pdfPath));
        if (string.IsNullOrEmpty(savedIn))
            throw new ArgumentException("The PDF is not in one of the library's folders.", nameof(pdfPath));
        // The whole file name, extension included: on a tablet "X.pdf" and "X.PDF" are two files.
        return Path.Combine(FileSystem.CacheDirectory, "pages", savedIn, Path.GetFileName(pdfPath));
    }

    /// <summary>
    /// Frees storage on a tablet or phone: deletes the saved labels and Safety Data Sheets nobody
    /// has opened for a week, and the page images drawn for the viewer from them. Nothing is
    /// deleted while the device has no connection, because a removed document needs one to come back.
    /// </summary>
    public static Task RemoveUnusedDocumentsAsync() => Task.Run(() =>
    {
        try
        {
            if (!IsOnline())
                return;
            if (DocumentInViewer is { } open)
                Library.KeepDocument(open);
            Library.RemoveUnusedDocuments(LabelLibrary.UnusedDocumentLifetime);

            // The page images are larger than the PDF they were drawn from.
            var pages = Path.Combine(FileSystem.CacheDirectory, "pages");
            if (!Directory.Exists(pages))
                return;
            foreach (var savedIn in Directory.EnumerateDirectories(pages))
            {
                // One folder for each folder PDFs are saved in; see PagesFolder.
                Func<string, bool>? isSaved = Path.GetFileName(savedIn) switch
                {
                    "labels" => Library.IsLabelSaved,
                    "sds" => Library.IsSdsSaved,
                    _ => null,
                };
                if (isSaved is null)
                {
                    // Drawn by an earlier version, which kept the pages of EPA labels and CDMS
                    // documents together, so nothing says which of the two these pages show.
                    Directory.Delete(savedIn, recursive: true);
                    continue;
                }
                foreach (var folder in Directory.EnumerateDirectories(savedIn))
                {
                    // The folder has the PDF's file name. Pages drawn by an earlier version are in a
                    // folder without the ".pdf", which matches no saved file, so they are drawn again.
                    if (!isSaved(Path.GetFileName(folder)))
                        Directory.Delete(folder, recursive: true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing staff can act on; the next launch tries again.
        }
    });
}

public static class Features
{
    /// <summary>
    /// Tablets and phones have little storage, so documents nobody has opened for a week are
    /// removed there. A PC keeps everything.
    /// </summary>
    public static readonly bool RemovesUnusedDocuments =
#if ANDROID
        true;
#else
        false;
#endif
}

public static class Palette
{
    public static readonly Color Green = Color.FromArgb("#2E6B34");
    public static readonly Color WarningBackground = Color.FromArgb("#FFE08A");
    public static readonly Color WarningText = Color.FromArgb("#3D2E00");
    public static readonly Color ErrorBackground = Color.FromArgb("#F8D7DA");
    public static readonly Color ErrorText = Color.FromArgb("#58151C");
    public static readonly Color Muted = Color.FromArgb("#6B7280");
}

public static class PaperCopy
{
    public const string Short = "Keep paper copies of every label with you. This app may not work in the field.";

    public const string OnFailure = "Use your paper copy of the label.";

    public const string Removal = "To save storage, a label or Safety Data Sheet that has not been opened for 7 days is removed from this device the next time the app is used with an internet connection, and needs the internet to open again.";

    public const string NotInDownloadAll = "Safety Data Sheets and manufacturers' labels from CDMS are not part of this download. Open each one you need once while connected, and it is saved on this device.";
}
