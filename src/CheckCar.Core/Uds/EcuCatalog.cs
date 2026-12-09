namespace CheckCar.Core.Uds;

/// <summary>Adresse habituelle d'un calculateur chez une marque.</summary>
public sealed record KnownEcu(uint Request, uint Response, EcuKind Kind, string Name);

/// <summary>
/// Adresses de diagnostic habituelles par groupe de marques (CAN 11 bits), pour nommer les calculateurs
/// trouvés et accélérer le scan. Les noms obtenus ainsi sont probables, pas garantis : les marques
/// changent parfois d'adresses selon les modèles. La recherche approfondie, elle, essaie toutes les adresses.
/// </summary>
public static class EcuCatalog
{
    private static readonly Dictionary<string, KnownEcu[]> Families = new()
    {
        // Renault, Dacia, Nissan (alliance) : réponse = demande + 0x20
        ["Renault"] =
        [
            new(0x7E0, 0x7E8, EcuKind.Engine, "Injection (moteur)"),
            new(0x7E1, 0x7E9, EcuKind.Transmission, "Boîte automatique"),
            new(0x740, 0x760, EcuKind.Brakes, "ABS / ESP"),
            new(0x742, 0x762, EcuKind.Steering, "Direction assistée électrique"),
            new(0x743, 0x763, EcuKind.Instruments, "Tableau de bord"),
            new(0x744, 0x764, EcuKind.Climate, "Climatisation"),
            new(0x745, 0x765, EcuKind.Body, "Boîtier de servitude (UCH)"),
            new(0x752, 0x772, EcuKind.Airbag, "Airbags et prétensionneurs"),
        ],

        // Volkswagen, Audi, Seat, Skoda, Cupra : réponse = demande + 0x6A
        ["VAG"] =
        [
            new(0x7E0, 0x7E8, EcuKind.Engine, "Électronique moteur"),
            new(0x7E1, 0x7E9, EcuKind.Transmission, "Électronique de boîte"),
            new(0x70E, 0x778, EcuKind.Body, "Électronique centrale (carrosserie)"),
            new(0x710, 0x77A, EcuKind.Gateway, "Passerelle (gateway)"),
            new(0x712, 0x77C, EcuKind.Steering, "Direction assistée"),
            new(0x713, 0x77D, EcuKind.Brakes, "Freins (ABS / ESP)"),
            new(0x714, 0x77E, EcuKind.Instruments, "Combiné d'instruments"),
            new(0x715, 0x77F, EcuKind.Airbag, "Airbags"),
            new(0x746, 0x7B0, EcuKind.Climate, "Climatisation"),
        ],

        // Ford : réponse = demande + 8
        ["Ford"] =
        [
            new(0x7E0, 0x7E8, EcuKind.Engine, "Moteur (PCM)"),
            new(0x7E1, 0x7E9, EcuKind.Transmission, "Boîte de vitesses (TCM)"),
            new(0x716, 0x71E, EcuKind.Gateway, "Passerelle (GWM)"),
            new(0x720, 0x728, EcuKind.Instruments, "Combiné d'instruments (IPC)"),
            new(0x726, 0x72E, EcuKind.Body, "Boîtier de carrosserie (BCM)"),
            new(0x730, 0x738, EcuKind.Steering, "Direction assistée (PSCM)"),
            new(0x733, 0x73B, EcuKind.Climate, "Climatisation (HVAC)"),
            new(0x737, 0x73F, EcuKind.Airbag, "Airbags (RCM)"),
            new(0x760, 0x768, EcuKind.Brakes, "ABS / ESP"),
            new(0x7D0, 0x7D8, EcuKind.Infotainment, "Multimédia (SYNC)"),
        ],

        // Toyota, Lexus : réponse = demande + 8
        ["Toyota"] =
        [
            new(0x7E0, 0x7E8, EcuKind.Engine, "Moteur"),
            new(0x7E1, 0x7E9, EcuKind.Transmission, "Boîte de vitesses"),
            new(0x780, 0x788, EcuKind.Airbag, "Airbags"),
            new(0x7A1, 0x7A9, EcuKind.Steering, "Direction assistée"),
            new(0x7B0, 0x7B8, EcuKind.Brakes, "ABS / VSC"),
            new(0x7C0, 0x7C8, EcuKind.Instruments, "Combiné d'instruments"),
            new(0x7C4, 0x7CC, EcuKind.Climate, "Climatisation"),
        ],

        // Hyundai, Kia : réponse = demande + 8
        ["Hyundai-Kia"] =
        [
            new(0x7E0, 0x7E8, EcuKind.Engine, "Moteur"),
            new(0x7E1, 0x7E9, EcuKind.Transmission, "Boîte de vitesses"),
            new(0x770, 0x778, EcuKind.Body, "Boîtier de carrosserie (BCM)"),
            new(0x7B3, 0x7BB, EcuKind.Climate, "Climatisation"),
            new(0x7C6, 0x7CE, EcuKind.Instruments, "Combiné d'instruments"),
            new(0x7D1, 0x7D9, EcuKind.Brakes, "ABS / ESC"),
            new(0x7D2, 0x7DA, EcuKind.Airbag, "Airbags"),
            new(0x7D4, 0x7DC, EcuKind.Steering, "Direction assistée (MDPS)"),
        ],
    };

    /// <summary>Adresses CAN 29 bits souvent utilisées (10 = moteur, 18 = boîte ; les autres varient selon les marques).</summary>
    private static readonly byte[] Common29BitTargets =
        [0x10, 0x11, 0x17, 0x18, 0x1E, 0x28, 0x29, 0x2A, 0x30, 0x40, 0x41, 0x43, 0x58, 0x60, 0x61, 0x80, 0x98, 0xA0];

    /// <summary>Groupe de marques d'après le constructeur lu dans le VIN (null si inconnu).</summary>
    public static string? FamilyOf(string? manufacturer)
    {
        if (string.IsNullOrWhiteSpace(manufacturer))
            return null;

        var m = manufacturer.ToUpperInvariant();
        bool Has(params string[] names) => names.Any(n => m.Contains(n, StringComparison.Ordinal));

        if (Has("RENAULT", "DACIA", "NISSAN", "ALPINE")) return "Renault";
        if (Has("VOLKSWAGEN", "AUDI", "SEAT", "SKODA", "ŠKODA", "CUPRA")) return "VAG";
        if (Has("FORD")) return "Ford";
        if (Has("TOYOTA", "LEXUS")) return "Toyota";
        if (Has("HYUNDAI", "KIA")) return "Hyundai-Kia";
        return null;
    }

    public static IReadOnlyList<KnownEcu> Known(string? family) =>
        family is not null && Families.TryGetValue(family, out var list) ? list : [];

    /// <summary>
    /// Adresses de demande à essayer pour un scan rapide en CAN 11 bits : celles de la marque si elle est connue,
    /// sinon celles de toutes les marques du tableau (plus les 8 adresses OBD).
    /// </summary>
    public static IReadOnlyList<uint> QuickRequests11(string? family)
    {
        var known = family is not null && Families.TryGetValue(family, out var list)
            ? list
            : Families.Values.SelectMany(l => l);
        return Enumerable.Range(0x7E0, 8).Select(i => (uint)i)
            .Concat(known.Select(k => k.Request))
            .Distinct()
            .Order()
            .ToList();
    }

    /// <summary>Toutes les adresses de diagnostic CAN 11 bits (700 à 7F7), sauf la demande générale OBD (7DF).</summary>
    public static IReadOnlyList<uint> DeepRequests11() =>
        Enumerable.Range(0x700, 0xF8).Select(i => (uint)i)
            .Where(id => id != 0x7DF && id is < 0x7E8 or > 0x7EF)
            .ToList();

    public static IReadOnlyList<byte> QuickTargets29() => Common29BitTargets;

    /// <summary>Toutes les adresses CAN 29 bits, sauf celle de l'outil (F1) et les adresses générales.</summary>
    public static IReadOnlyList<byte> DeepTargets29() =>
        Enumerable.Range(0, 256).Select(i => (byte)i).Where(b => b is not (0xF1 or 0x33 or 0xFF or 0x00)).ToList();

    /// <summary>
    /// Nom et rôle d'un calculateur trouvé : adresses OBD, puis tableau de la marque,
    /// puis nom donné par le calculateur lui-même, sinon « Calculateur 740 ».
    /// </summary>
    public static (string Name, EcuKind Kind, bool FromAddress) Identify(EcuAddress address, string? family, string? systemName)
    {
        if (!address.Is29Bit)
        {
            var known = Known(family).FirstOrDefault(k => k.Request == address.RequestId && k.Response == address.ResponseId);
            if (known is not null)
                return (known.Name, known.Kind, true);
        }

        if (address.Is29Bit ? address.Target == 0x10 : address.RequestId == 0x7E0)
            return ("Moteur", EcuKind.Engine, true);
        if (address.Is29Bit ? address.Target == 0x18 : address.RequestId == 0x7E1)
            return ("Boîte de vitesses", EcuKind.Transmission, true);

        if (!string.IsNullOrWhiteSpace(systemName))
        {
            var kind = GuessKind(systemName);
            return (kind == EcuKind.Other ? systemName : $"{kind.Label()} ({systemName})", kind, false);
        }

        return (address.Is29Bit ? $"Calculateur {address.Target:X2}" : $"Calculateur {address.RequestHex}", EcuKind.Other, false);
    }

    /// <summary>Rôle probable d'après le nom système renvoyé par le calculateur (« ABS ESP », « AIRBAG »…).</summary>
    public static EcuKind GuessKind(string systemName)
    {
        var n = " " + systemName.ToUpperInvariant() + " ";
        bool Has(params string[] words) => words.Any(w => n.Contains(w, StringComparison.Ordinal));

        if (Has("ABS", "ESP", "ESC", "BRAKE", "FREIN", "VSC", "DSC")) return EcuKind.Brakes;
        if (Has("AIRBAG", "SRS", "RCM", "ACU", "RESTRAINT")) return EcuKind.Airbag;
        if (Has("STEER", "EPS", "PSCM", "MDPS", "DAE", "DIRECTION")) return EcuKind.Steering;
        if (Has("CLUSTER", "IPC", "KOMBI", "INSTRUMENT", "TDB", "COMBINE")) return EcuKind.Instruments;
        if (Has("HVAC", "CLIM", "CLIMATE", " AC ", "A/C")) return EcuKind.Climate;
        if (Has("GATEWAY", " GW", "GWM")) return EcuKind.Gateway;
        if (Has("BCM", "BSI", "UCH", "BODY", "CARROSSERIE")) return EcuKind.Body;
        if (Has("RADIO", "NAV", "MEDIA", "SYNC", "APIM", "AUDIO")) return EcuKind.Infotainment;
        if (Has("PARK", "PDC", "RADAR")) return EcuKind.Parking;
        if (Has("ENGINE", "ECM", "PCM", "MOTEUR", "INJECTION")) return EcuKind.Engine;
        if (Has("TCM", "GEARBOX", "TRANSMISSION", "BOITE")) return EcuKind.Transmission;
        return EcuKind.Other;
    }
}
