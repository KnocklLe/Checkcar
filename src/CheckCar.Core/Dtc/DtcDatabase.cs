using System.Reflection;

namespace CheckCar.Core.Dtc;

/// <summary>
/// Descriptions des codes défaut en français.
/// La base (fichier dtc-fr.tsv, intégré à la DLL) couvre les codes génériques SAE J2012 les plus courants.
/// Pour un code absent, on indique au moins le système concerné grâce à la structure du code.
/// </summary>
public static class DtcDatabase
{
    private const string ResourceSuffix = "dtc-fr.tsv";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Descriptions = new(Load);

    /// <summary>Nombre de codes décrits dans la base.</summary>
    public static int Count => Descriptions.Value.Count;

    public static DtcDescription Lookup(string code)
    {
        var c = code.Trim().ToUpperInvariant();
        var manufacturer = IsManufacturerSpecific(c);
        var category = Category(c);

        if (Descriptions.Value.TryGetValue(c, out var description))
            return new DtcDescription(c, description, category, true, manufacturer, Severity(c));

        var fallback = manufacturer
            ? $"Code spécifique au constructeur : sa signification dépend de la marque ({category.ToLowerInvariant()})."
            : $"Code générique non répertorié dans la base ({category.ToLowerInvariant()}).";
        return new DtcDescription(c, fallback, category, false, manufacturer, Severity(c));
    }

    /// <summary>
    /// 2e caractère : 0, 2 (et 34 à 39 pour P3) = code générique normalisé ; 1, 30 à 33 (P) ou 1-2 (B, C, U) = constructeur.
    /// </summary>
    public static bool IsManufacturerSpecific(string code)
    {
        if (code.Length < 3)
            return false;

        return code[0] switch
        {
            'P' => code[1] == '1' || (code[1] == '3' && code[2] is >= '0' and <= '3'),
            'B' or 'C' or 'U' => code[1] is '1' or '2',
            _ => false,
        };
    }

    /// <summary>Système concerné, d'après la lettre et le 3e caractère du code.</summary>
    public static string Category(string code)
    {
        if (code.Length < 3)
            return "Inconnu";

        return code[0] switch
        {
            'P' => PowertrainCategory(code[1], code[2]),
            'C' => "Châssis (freinage, direction, suspension)",
            'B' => "Carrosserie (airbags, confort, éclairage)",
            'U' => "Réseau de communication entre calculateurs",
            _ => "Inconnu",
        };
    }

    private static string PowertrainCategory(char first, char second)
    {
        if (first == '0' || first == '1' || first == '2' || first == '3')
        {
            return second switch
            {
                '0' => "Dosage air/carburant et antipollution",
                '1' or '2' => "Dosage air/carburant",
                '3' => "Allumage et ratés d'allumage",
                '4' => "Systèmes antipollution",
                '5' => "Vitesse, ralenti et entrées auxiliaires",
                '6' => "Calculateur et sorties auxiliaires",
                '7' or '8' or '9' => "Boîte de vitesses",
                'A' or 'B' or 'C' => first == '0' ? "Propulsion hybride ou électrique" : "Dosage air/carburant et antipollution",
                _ => "Moteur et transmission",
            };
        }

        return "Moteur et transmission";
    }

    /// <summary>Gravité indicative, pour orienter le client (pas un diagnostic).</summary>
    public static DtcSeverity Severity(string code)
    {
        if (code.Length != 5 || !int.TryParse(code.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var n))
            return DtcSeverity.Moderate;

        if (code[0] == 'P')
        {
            // Ratés d'allumage : risque de détruire le catalyseur.
            if (n is >= 0x0300 and <= 0x0316) return DtcSeverity.High;
            // Surchauffe, surrégime, suralimentation excessive, pression d'huile, pression de carburant.
            if (n is 0x0217 or 0x0218 or 0x0219 or 0x0234 or 0x0524 or 0x0087 or 0x0088 or 0x0093) return DtcSeverity.High;
            // Calculateur moteur défaillant.
            if (n is >= 0x0601 and <= 0x0606) return DtcSeverity.High;
            // Filtre à particules saturé.
            if (n is 0x2463 or 0x242F) return DtcSeverity.High;

            // Petites fuites EVAP, jauge à carburant, bouchon de réservoir.
            if (n is 0x0442 or 0x0456 or 0x0457 or (>= 0x0460 and <= 0x0464)) return DtcSeverity.Low;
            // Thermostat, capteur de température extérieure, témoin MIL.
            if (n is 0x0128 or (>= 0x0070 and <= 0x0073) or 0x0650) return DtcSeverity.Low;
        }

        if (code[0] == 'U' && n is 0x0100 or 0x0073 or 0x0001)
            return DtcSeverity.High;

        return DtcSeverity.Moderate;
    }

    public static string SeverityLabel(DtcSeverity severity) => severity switch
    {
        DtcSeverity.High => "Élevée",
        DtcSeverity.Low => "Faible",
        _ => "Moyenne",
    };

    public static string SeverityAdvice(DtcSeverity severity) => severity switch
    {
        DtcSeverity.High => "Limiter l'utilisation du véhicule : risque de dégâts mécaniques.",
        DtcSeverity.Low => "Sans urgence, à surveiller.",
        _ => "À diagnostiquer rapidement.",
    };

    private static IReadOnlyDictionary<string, string> Load()
    {
        var assembly = typeof(DtcDatabase).Assembly;
        var name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(ResourceSuffix, StringComparison.Ordinal))
                   ?? throw new InvalidOperationException("La base des codes défaut (dtc-fr.tsv) est absente de CheckCar.Core.");

        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return Parse(reader);
    }

    /// <summary>Lit le format « CODE&lt;tab&gt;Description », lignes vides et « # commentaires » ignorées.</summary>
    internal static Dictionary<string, string> Parse(TextReader reader)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var tab = line.IndexOf('\t');
            if (tab != 5)
                continue;

            result[line[..5].ToUpperInvariant()] = line[(tab + 1)..].Trim();
        }

        return result;
    }
}
