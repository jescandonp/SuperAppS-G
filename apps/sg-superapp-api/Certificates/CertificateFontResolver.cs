using PdfSharpCore.Fonts;

namespace Sg.SuperApp.Api.Certificates;

/// <summary>
/// PdfSharpCore no lee fuentes del sistema operativo por si solo; este resolutor
/// mapea la familia "CertificateBody" a Arial (Windows) o a Liberation Sans (Linux), que cubren
/// tildes y ñ. Liberation Sans es metricamente compatible con Arial: el texto ocupa el mismo ancho,
/// asi que el diseño del certificado no cambia. Arial no se puede redistribuir; Liberation si (SIL OFL).
/// Orden de busqueda: SG_CERTIFICATES_FONT_DIR (arial.ttf/arialbd.ttf o LiberationSans-*.ttf), Windows, Linux.
/// </summary>
public sealed class CertificateFontResolver : IFontResolver
{
    public const string FamilyName = "CertificateBody";

    private static readonly string[] RegularCandidates =
    {
        "arial.ttf",
        "LiberationSans-Regular.ttf",
        @"C:\Windows\Fonts\arial.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
        "/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf"
    };

    private static readonly string[] BoldCandidates =
    {
        "arialbd.ttf",
        "LiberationSans-Bold.ttf",
        @"C:\Windows\Fonts\arialbd.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
        "/usr/share/fonts/truetype/liberation2/LiberationSans-Bold.ttf"
    };

    public string DefaultFontName => FamilyName;

    private static readonly object InitLock = new();
    private static bool _registered;

    public static void EnsureRegistered()
    {
        if (_registered)
        {
            return;
        }

        lock (InitLock)
        {
            if (_registered)
            {
                return;
            }

            GlobalFontSettings.FontResolver = new CertificateFontResolver();
            _registered = true;
        }
    }

    public byte[] GetFont(string faceName)
    {
        var bold = faceName == "CertificateBody#Bold";
        return File.ReadAllBytes(FindFont(bold ? BoldCandidates : RegularCandidates));
    }

    public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic)
    {
        var faceName = isBold ? "CertificateBody#Bold" : "CertificateBody";
        return new FontResolverInfo(faceName);
    }

    // Los nombres sueltos se buscan en SG_CERTIFICATES_FONT_DIR; las rutas completas, tal cual.
    public static string FindFont(IEnumerable<string> candidates)
    {
        var fontDirectory = Environment.GetEnvironmentVariable("SG_CERTIFICATES_FONT_DIR");
        var tried = new List<string>();
        foreach (var candidate in candidates)
        {
            var path = Path.IsPathRooted(candidate)
                ? candidate
                : (string.IsNullOrWhiteSpace(fontDirectory) ? null : Path.Combine(fontDirectory, candidate));
            if (path is null)
            {
                continue;
            }

            if (File.Exists(path))
            {
                return path;
            }

            tried.Add(path);
        }

        throw new FileNotFoundException(
            "No se encontro una fuente para los certificados (Arial o Liberation Sans). Instale fonts-liberation o defina SG_CERTIFICATES_FONT_DIR. Rutas probadas: "
            + string.Join(", ", tried));
    }
}
