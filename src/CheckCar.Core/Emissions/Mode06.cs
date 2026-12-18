using System.Globalization;

namespace CheckCar.Core.Emissions;

/// <summary>Unité et échelle d'un résultat de test (identifiant « UASID » de la norme SAE J1979).</summary>
public sealed record UnitScaling(bool Signed, double Scale, string Unit, double Offset = 0)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public double Convert(ushort raw) => (Signed ? (short)raw : raw) * Scale + Offset;

    /// <summary>Décimales utiles d'après le pas de la mesure (0,01 → 2).</summary>
    public int Decimals => Scale >= 1 ? 0 : Math.Min(4, (int)Math.Ceiling(-Math.Log10(Scale) - 1e-9));

    public string Format(double value)
    {
        var text = value.ToString("N" + Decimals, Fr);
        return Unit.Length == 0 ? text : $"{text} {Unit}";
    }
}

/// <summary>
/// Un résultat de test embarqué (mode 06, CAN) : valeur mesurée par le calculateur
/// et limites mini/maxi qu'elle doit respecter.
/// </summary>
public sealed record MonitorTestResult(string EcuId, byte Mid, byte Tid, byte UnitId, ushort RawValue, ushort RawMin, ushort RawMax)
{
    public string MonitorName => Mode06Catalog.MonitorName(Mid);

    public string TestName => Mode06Catalog.TestName(Mid, Tid);

    public UnitScaling Scaling => Mode06Catalog.Scaling(UnitId);

    public double Value => Scaling.Convert(RawValue);

    public double Min => Scaling.Convert(RawMin);

    public double Max => Scaling.Convert(RawMax);

    /// <summary>
    /// Limites renseignées. Des limites à zéro toutes les deux veulent dire « pas de limite » :
    /// le test n'a pas encore tourné, ou c'est un compteur informatif (ratés d'allumage).
    /// </summary>
    public bool HasLimits => RawMin != 0 || RawMax != 0;

    public bool Passed => !HasLimits || (Value >= Min && Value <= Max);
}

/// <summary>Résultat de la lecture du mode 06.</summary>
public sealed record Mode06Result(bool Available, string? Message, IReadOnlyList<MonitorTestResult> Tests)
{
    public static Mode06Result Unavailable(string message) => new(false, message, []);

    public int FailedCount => Tests.Count(t => !t.Passed);
}

/// <summary>Noms des moniteurs (OBDMID), des tests (TID) et des unités (UASID) du mode 06.</summary>
public static class Mode06Catalog
{
    /// <summary>
    /// Découpe une réponse « 46 [MID TID UASID valeur(2) mini(2) maxi(2)] × n » en résultats.
    /// Chaque test occupe 9 octets ; les octets en trop sont ignorés.
    /// </summary>
    public static IEnumerable<MonitorTestResult> Decode(string ecuId, ReadOnlySpan<byte> data)
    {
        var results = new List<MonitorTestResult>();
        if (data.Length < 10 || data[0] != 0x46)
            return results;

        for (var i = 1; i + 9 <= data.Length; i += 9)
        {
            var block = data.Slice(i, 9);
            results.Add(new MonitorTestResult(
                ecuId,
                Mid: block[0],
                Tid: block[1],
                UnitId: block[2],
                RawValue: (ushort)(block[3] << 8 | block[4]),
                RawMin: (ushort)(block[5] << 8 | block[6]),
                RawMax: (ushort)(block[7] << 8 | block[8])));
        }

        return results;
    }

    /// <summary>Les MIDs 00, 20, 40… ne sont pas des tests : ils annoncent la page suivante.</summary>
    public static bool IsSupportPage(byte mid) => mid % 0x20 == 0;

    public static string MonitorName(byte mid)
    {
        static string BankSensor(int index) => $"rangée {index / 4 + 1}, sonde {index % 4 + 1}";

        return mid switch
        {
            >= 0x01 and <= 0x10 => "Sonde lambda " + BankSensor(mid - 0x01),
            >= 0x21 and <= 0x24 => $"Catalyseur, rangée {mid - 0x20}",
            >= 0x31 and <= 0x34 => $"Recirculation des gaz (EGR), rangée {mid - 0x30}",
            >= 0x35 and <= 0x38 => $"Distribution variable (VVT), rangée {mid - 0x34}",
            0x39 => "Évaporation : fuite importante (bouchon absent)",
            0x3A => "Évaporation : fuite de 2,3 mm (0,090\")",
            0x3B => "Évaporation : fuite de 1 mm (0,040\")",
            0x3C => "Évaporation : fuite de 0,5 mm (0,020\")",
            0x3D => "Débit de purge du canister",
            >= 0x41 and <= 0x50 => "Chauffage sonde lambda " + BankSensor(mid - 0x41),
            >= 0x61 and <= 0x64 => $"Catalyseur chauffé, rangée {mid - 0x60}",
            >= 0x71 and <= 0x74 => $"Air secondaire n°{mid - 0x70}",
            >= 0x81 and <= 0x84 => $"Système d'alimentation, rangée {mid - 0x80}",
            >= 0x85 and <= 0x86 => $"Pression de suralimentation, rangée {mid - 0x84}",
            >= 0x90 and <= 0x91 => $"Piège à NOx, rangée {mid - 0x8F}",
            >= 0x98 and <= 0x99 => $"Catalyseur de réduction des NOx (SCR), rangée {mid - 0x97}",
            0xA1 => "Ratés d'allumage (tous cylindres)",
            >= 0xA2 and <= 0xAD => $"Ratés d'allumage, cylindre {mid - 0xA1}",
            >= 0xB0 and <= 0xB1 => $"Filtre à particules, rangée {mid - 0xAF}",
            _ => $"Moniteur {mid:X2}",
        };
    }

    public static string TestName(byte mid, byte tid)
    {
        // Tests normalisés des sondes lambda
        if (mid is >= 0x01 and <= 0x10)
        {
            var name = tid switch
            {
                0x01 => "Seuil de tension riche → pauvre",
                0x02 => "Seuil de tension pauvre → riche",
                0x03 => "Tension basse pour le temps de bascule",
                0x04 => "Tension haute pour le temps de bascule",
                0x05 => "Temps de bascule riche → pauvre",
                0x06 => "Temps de bascule pauvre → riche",
                0x07 => "Tension minimale pendant le test",
                0x08 => "Tension maximale pendant le test",
                0x09 => "Temps entre deux bascules",
                0x0A => "Période de la sonde",
                _ => null,
            };
            if (name is not null)
                return name;
        }

        // Compteurs normalisés des ratés d'allumage
        if (mid is >= 0xA1 and <= 0xAD)
        {
            if (tid == 0x0B) return "Ratés : moyenne des 10 derniers trajets";
            if (tid == 0x0C) return "Ratés : dernier trajet terminé ou trajet en cours";
        }

        return tid >= 0x80
            ? $"Test {tid:X2} (défini par le constructeur)"
            : $"Test {tid:X2}";
    }

    private static readonly Dictionary<byte, UnitScaling> Units = new()
    {
        // Non signés
        [0x01] = new(false, 1, ""),
        [0x02] = new(false, 0.1, ""),
        [0x03] = new(false, 0.01, ""),
        [0x04] = new(false, 0.001, ""),
        [0x05] = new(false, 0.0000305, ""),
        [0x06] = new(false, 0.000305, ""),
        [0x07] = new(false, 0.25, "tr/min"),
        [0x08] = new(false, 0.01, "km/h"),
        [0x09] = new(false, 1, "km/h"),
        [0x0A] = new(false, 0.122, "mV"),
        [0x0B] = new(false, 0.001, "V"),
        [0x0C] = new(false, 0.01, "V"),
        [0x0D] = new(false, 0.00390625, "mA"),
        [0x0E] = new(false, 0.001, "A"),
        [0x0F] = new(false, 0.01, "A"),
        [0x10] = new(false, 1, "ms"),
        [0x11] = new(false, 100, "ms"),
        [0x12] = new(false, 1, "s"),
        [0x13] = new(false, 1, "mΩ"),
        [0x14] = new(false, 1, "Ω"),
        [0x15] = new(false, 1, "kΩ"),
        [0x16] = new(false, 0.1, "°C", -40),
        [0x17] = new(false, 0.01, "kPa"),
        [0x18] = new(false, 0.0117, "kPa"),
        [0x19] = new(false, 0.079, "kPa"),
        [0x1A] = new(false, 1, "kPa"),
        [0x1B] = new(false, 10, "kPa"),
        [0x1C] = new(false, 0.01, "°"),
        [0x1D] = new(false, 0.5, "°"),
        [0x1E] = new(false, 0.0000305, ""),
        [0x1F] = new(false, 0.05, ""),
        [0x20] = new(false, 0.00390625, ""),
        [0x21] = new(false, 1, "mHz"),
        [0x22] = new(false, 1, "Hz"),
        [0x23] = new(false, 1, "kHz"),
        [0x24] = new(false, 1, ""),
        [0x25] = new(false, 1, "km"),
        [0x26] = new(false, 0.1, "mV/ms"),
        [0x27] = new(false, 0.01, "g/s"),
        [0x28] = new(false, 1, "g/s"),
        [0x29] = new(false, 0.25, "Pa/s"),
        [0x2A] = new(false, 0.001, "kg/h"),
        [0x2B] = new(false, 1, ""),
        [0x2C] = new(false, 0.01, "g"),
        [0x2D] = new(false, 0.01, "mg"),
        [0x2F] = new(false, 0.01, "%"),
        [0x30] = new(false, 0.001526, "%"),
        [0x31] = new(false, 0.001, "L"),
        [0x34] = new(false, 1, "min"),
        [0x35] = new(false, 10, "ms"),
        [0x36] = new(false, 0.01, "g"),
        [0x37] = new(false, 0.1, "g"),
        [0x38] = new(false, 1, "g"),
        [0x39] = new(false, 0.01, "%", -327.68),
        [0x3D] = new(false, 0.01, "mA"),
        [0x40] = new(false, 1, "ppm"),
        [0x41] = new(false, 0.01, "µA"),

        // Signés
        [0x81] = new(true, 1, ""),
        [0x82] = new(true, 0.1, ""),
        [0x83] = new(true, 0.01, ""),
        [0x84] = new(true, 0.001, ""),
        [0x85] = new(true, 0.0000305, ""),
        [0x86] = new(true, 0.000305, ""),
        [0x8A] = new(true, 0.122, "mV"),
        [0x8B] = new(true, 0.001, "V"),
        [0x8C] = new(true, 0.01, "V"),
        [0x8D] = new(true, 0.00390625, "mA"),
        [0x8E] = new(true, 0.001, "A"),
        [0x90] = new(true, 1, "ms"),
        [0x96] = new(true, 0.1, "°C"),
        [0x99] = new(true, 0.1, "kPa"),
        [0x9C] = new(true, 0.01, "°"),
        [0x9D] = new(true, 0.5, "°"),
        [0xA8] = new(true, 1, "g/s"),
        [0xA9] = new(true, 0.25, "Pa/s"),
        [0xAD] = new(true, 0.01, "mg"),
        [0xAE] = new(true, 0.1, "mg"),
        [0xAF] = new(true, 0.01, "%"),
        [0xB0] = new(true, 0.003052, "%"),
        [0xB1] = new(true, 2, "mV/s"),
        [0xFC] = new(true, 0.01, "kPa"),
        [0xFD] = new(true, 0.001, "kPa"),
    };

    /// <summary>
    /// Unité connue, ou valeur brute sans unité. Dans la norme (SAE J1979), les identifiants d'unité
    /// de 0x80 à 0xFF désignent des valeurs signées : une unité inconnue de cette plage est lue signée,
    /// sinon une petite valeur négative deviendrait un très grand nombre (et un faux « hors limites »).
    /// </summary>
    public static UnitScaling Scaling(byte unitId) => Units.GetValueOrDefault(unitId) ?? new UnitScaling(unitId >= 0x80, 1, "");
}
