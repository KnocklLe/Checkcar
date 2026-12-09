namespace CheckCar.Core.Obd;

/// <summary>Informations déduites d'un numéro de châssis (VIN, 17 caractères).</summary>
/// <param name="ModelYear">
/// Année-modèle probable (10e caractère). Fiable en Amérique du Nord ; beaucoup de constructeurs
/// européens ne la renseignent pas de façon normalisée, d'où « probable ».
/// </param>
public sealed record VinInfo(string Vin, bool IsValidFormat, string? Manufacturer, string? Country, int? ModelYear);

public static class VinDecoder
{
    private const string YearCodes = "ABCDEFGHJKLMNPRSTVWXY123456789"; // 1980 → 2009, puis cycle de 30 ans

    private static readonly Dictionary<string, string> Wmi = new(StringComparer.Ordinal)
    {
        // France
        ["VF1"] = "Renault", ["VF3"] = "Peugeot", ["VF7"] = "Citroën", ["VR1"] = "DS Automobiles",
        ["VR3"] = "Peugeot", ["VR7"] = "Citroën", ["VF6"] = "Renault Trucks", ["VNK"] = "Toyota",
        ["VNV"] = "Nissan", ["VXK"] = "Opel", ["VF8"] = "Matra",
        // Espagne
        ["VSS"] = "Seat", ["VS6"] = "Ford", ["VSK"] = "Nissan", ["VWV"] = "Volkswagen", ["VS7"] = "Citroën",
        ["VSX"] = "Opel",
        // Allemagne
        ["WVW"] = "Volkswagen", ["WV1"] = "Volkswagen Utilitaires", ["WV2"] = "Volkswagen Utilitaires",
        ["WV3"] = "Volkswagen Utilitaires", ["WAU"] = "Audi", ["WUA"] = "Audi Sport", ["WBA"] = "BMW",
        ["WBS"] = "BMW M", ["WBY"] = "BMW i", ["WMW"] = "Mini", ["WDB"] = "Mercedes-Benz",
        ["WDD"] = "Mercedes-Benz", ["WDC"] = "Mercedes-Benz", ["W1K"] = "Mercedes-Benz",
        ["W1N"] = "Mercedes-Benz", ["W1V"] = "Mercedes-Benz Utilitaires", ["WDF"] = "Mercedes-Benz Utilitaires",
        ["WME"] = "Smart", ["WP0"] = "Porsche", ["WP1"] = "Porsche", ["W0L"] = "Opel", ["W0V"] = "Opel",
        ["WF0"] = "Ford", ["WMA"] = "MAN",
        // Italie
        ["ZFA"] = "Fiat", ["ZFC"] = "Fiat Utilitaires", ["ZAR"] = "Alfa Romeo", ["ZLA"] = "Lancia",
        ["ZFF"] = "Ferrari", ["ZAM"] = "Maserati", ["ZHW"] = "Lamborghini", ["ZCF"] = "Iveco",
        // Europe de l'Est / autres
        ["TMB"] = "Škoda", ["TMA"] = "Hyundai", ["TSM"] = "Suzuki", ["UU1"] = "Dacia", ["UU3"] = "Dacia",
        ["U5Y"] = "Kia", ["U6Y"] = "Kia", ["TRU"] = "Audi", ["VSE"] = "Suzuki",
        ["YV1"] = "Volvo", ["YV4"] = "Volvo", ["YS3"] = "Saab", ["XLR"] = "DAF",
        ["SAL"] = "Land Rover", ["SAJ"] = "Jaguar", ["SCC"] = "Lotus", ["SJN"] = "Nissan", ["SB1"] = "Toyota",
        ["SHH"] = "Honda", ["SHS"] = "Honda", ["NMT"] = "Toyota", ["NM0"] = "Ford", ["NLH"] = "Hyundai",
        // Asie
        ["JTD"] = "Toyota", ["JTE"] = "Toyota", ["JTN"] = "Toyota", ["JHM"] = "Honda", ["JN1"] = "Nissan",
        ["JMZ"] = "Mazda", ["JMB"] = "Mitsubishi", ["JF1"] = "Subaru", ["JS2"] = "Suzuki", ["JSA"] = "Suzuki",
        ["KMH"] = "Hyundai", ["KNA"] = "Kia", ["KNE"] = "Kia", ["KMF"] = "Hyundai", ["KPT"] = "SsangYong",
        ["MA3"] = "Suzuki", ["MAL"] = "Hyundai",["LRW"] = "Tesla", ["LVS"] = "Ford", ["LSJ"] = "MG",
        // Amérique
        ["5YJ"] = "Tesla", ["7SA"] = "Tesla", ["1FA"] = "Ford", ["1G1"] = "Chevrolet", ["1C4"] = "Jeep",
        ["2T1"] = "Toyota", ["3VW"] = "Volkswagen",
    };

    public static VinInfo Decode(string? vin)
    {
        var v = (vin ?? string.Empty).Trim().ToUpperInvariant();
        var valid = v.Length == 17
                    && v.All(char.IsAsciiLetterOrDigit)
                    && !v.Contains('I') && !v.Contains('O') && !v.Contains('Q');

        if (v.Length < 3)
            return new VinInfo(v, false, null, null, null);

        var manufacturer = Wmi.TryGetValue(v[..3], out var m) ? m : null;
        var country = DecodeCountry(v);
        int? year = v.Length >= 10 ? DecodeModelYear(v[9], DateTime.Today.Year) : null;

        return new VinInfo(v, valid, manufacturer, country, year);
    }

    /// <summary>
    /// Le code année se répète tous les 30 ans : on retient l'année la plus récente
    /// qui ne dépasse pas l'année en cours + 1.
    /// </summary>
    internal static int? DecodeModelYear(char code, int currentYear)
    {
        var index = YearCodes.IndexOf(char.ToUpperInvariant(code));
        if (index < 0)
            return null;

        var year = 1980 + index;
        while (year + 30 <= currentYear + 1)
            year += 30;
        return year;
    }

    private static string? DecodeCountry(string v)
    {
        var a = v[0];
        var b = v[1];
        return a switch
        {
            'W' => "Allemagne",
            'Z' => "Italie",
            'V' when b is >= 'F' and <= 'R' => "France",
            'V' when b is >= 'S' and <= 'W' => "Espagne",
            'S' when b is >= 'A' and <= 'M' => "Royaume-Uni",
            'S' when b is >= 'U' and <= 'Z' => "Pologne",
            'T' when b is 'M' or 'N' => "Tchéquie",
            'T' when b is >= 'R' and <= 'V' => "Hongrie",
            'T' when b is (>= 'W' and <= 'Z') or '1' => "Portugal",
            'U' when b is 'U' => "Roumanie",
            'U' when b is >= '5' and <= '7' => "Slovaquie",
            'Y' when b is >= 'A' and <= 'E' => "Belgique",
            'Y' when b is >= 'F' and <= 'K' => "Finlande",
            'Y' when b is >= 'S' and <= 'W' => "Suède",
            'X' when b is >= 'L' and <= 'R' => "Pays-Bas",
            'N' when b is >= 'L' and <= 'R' => "Turquie",
            'J' => "Japon",
            'K' when b is >= 'L' and <= 'R' => "Corée du Sud",
            'L' => "Chine",
            'M' when b is >= 'A' and <= 'E' => "Inde",
            '1' or '4' or '5' or '7' => "États-Unis",
            '2' => "Canada",
            '3' => "Mexique",
            '9' => "Brésil",
            _ => null,
        };
    }
}
