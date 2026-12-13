using System.Globalization;

namespace CheckCar.Core.Live;

/// <summary>
/// Une mesure du mode 01 (PID) : nom, unité, nombre d'octets et formule de conversion (SAE J1979).
/// </summary>
/// <param name="Min">Bas de l'échelle physique, pour borner les graphiques.</param>
/// <param name="Max">Haut de l'échelle physique.</param>
/// <param name="MinSpan">Écart minimal affiché sur un graphique, pour ne pas grossir le bruit.</param>
public sealed record PidDefinition(
    byte Pid,
    string Name,
    string Unit,
    int ByteCount,
    Func<byte[], double> Decode,
    double Min,
    double Max,
    int Decimals,
    string Group,
    double MinSpan)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public string Format(double value) => value.ToString("N" + Decimals, Fr);

    public string FormatWithUnit(double value) => Unit.Length == 0 ? Format(value) : $"{Format(value)} {Unit}";

    public override string ToString() => Name;
}

/// <summary>Catalogue des mesures en temps réel les plus utiles en atelier.</summary>
public static class PidRegistry
{
    public const string GroupEngine = "Moteur";
    public const string GroupAirFuel = "Air et carburant";
    public const string GroupTemperatures = "Températures";
    public const string GroupEmissions = "Antipollution";
    public const string GroupDiesel = "Diesel (FAP, turbo, EGR)";
    public const string GroupElectrical = "Électrique";
    public const string GroupCounters = "Compteurs";

    private static double A(byte[] d) => d[0];
    private static double Ab(byte[] d) => d[0] * 256 + d[1];
    private static double Percent(byte[] d) => d[0] * 100.0 / 255;
    private static double Trim(byte[] d) => (d[0] - 128) * 100.0 / 128;
    private static double Temp(byte[] d) => d[0] - 40;

    private static int Word(byte[] d, int i) => d[i] * 256 + d[i + 1];

    private static bool Has(byte[] d, int bit) => (d[0] & (1 << bit)) != 0;

    // Mesures diesel (SAE J1979) : plusieurs valeurs par PID, l'octet A dit lesquelles existent.
    // On garde la valeur la plus utile ; NaN = la voiture ne la donne pas, la mesure est alors ignorée.
    // Les valeurs impossibles (formule mal appliquée par un calculateur) sont écartées de la même façon.

    /// <summary>PID 70 : pression réelle du turbo A (D-E) moins la pression demandée (B-C), 1/32 kPa.</summary>
    private static double BoostDeviation(byte[] d)
    {
        if (!Has(d, 0) || !Has(d, 1))
            return double.NaN;
        var commanded = Word(d, 1) / 32.0;
        var actual = Word(d, 3) / 32.0;
        return commanded is > 0 and < 600 && actual is > 0 and < 600 ? actual - commanded : double.NaN;
    }

    /// <summary>PID 7A : pression différentielle du filtre à particules (B-C, signée, 0,01 kPa), affichée en mbar.</summary>
    private static double DpfDelta(byte[] d)
    {
        if (!Has(d, 0))
            return double.NaN;
        var mbar = (short)Word(d, 1) * 0.1;
        return mbar is > -100 and < 2000 ? mbar : double.NaN;
    }

    /// <summary>PID 7C : température d'entrée du filtre à particules (B-C), ou de sortie (D-E) à défaut, 0,1 °C − 40.</summary>
    private static double DpfTemperature(byte[] d)
    {
        var index = Has(d, 0) ? 1 : Has(d, 1) ? 3 : -1;
        if (index < 0)
            return double.NaN;
        var celsius = Word(d, index) / 10.0 - 40;
        return celsius < 1200 ? celsius : double.NaN;
    }

    public static IReadOnlyList<PidDefinition> All { get; } =
    [
        // Moteur
        new(0x0C, "Régime moteur", "tr/min", 2, d => Ab(d) / 4, 0, 8000, 0, GroupEngine, 200),
        new(0x0D, "Vitesse du véhicule", "km/h", 1, A, 0, 255, 0, GroupEngine, 10),
        new(0x04, "Charge moteur calculée", "%", 1, Percent, 0, 100, 1, GroupEngine, 10),
        new(0x43, "Charge moteur absolue", "%", 2, d => Ab(d) * 100 / 255, 0, 25700, 1, GroupEngine, 10),
        new(0x11, "Position du papillon", "%", 1, Percent, 0, 100, 1, GroupEngine, 10),
        new(0x45, "Position relative du papillon", "%", 1, Percent, 0, 100, 1, GroupEngine, 10),
        new(0x4C, "Commande du papillon motorisé", "%", 1, Percent, 0, 100, 1, GroupEngine, 10),
        new(0x49, "Position de la pédale D", "%", 1, Percent, 0, 100, 1, GroupEngine, 10),
        new(0x4A, "Position de la pédale E", "%", 1, Percent, 0, 100, 1, GroupEngine, 10),
        new(0x5A, "Position relative de la pédale", "%", 1, Percent, 0, 100, 1, GroupEngine, 10),
        new(0x0E, "Avance à l'allumage", "°", 1, d => d[0] / 2.0 - 64, -64, 64, 1, GroupEngine, 5),
        new(0x61, "Couple demandé par le conducteur", "%", 1, d => d[0] - 125, -125, 130, 0, GroupEngine, 10),
        new(0x62, "Couple moteur réel", "%", 1, d => d[0] - 125, -125, 130, 0, GroupEngine, 10),
        new(0x63, "Couple de référence", "N·m", 2, Ab, 0, 65535, 0, GroupEngine, 10),
        new(0x1F, "Temps depuis le démarrage", "s", 2, Ab, 0, 65535, 0, GroupEngine, 10),

        // Air et carburant
        new(0x10, "Débit d'air (débitmètre)", "g/s", 2, d => Ab(d) / 100, 0, 655, 2, GroupAirFuel, 2),
        new(0x0B, "Pression du collecteur d'admission", "kPa", 1, A, 0, 255, 0, GroupAirFuel, 10),
        new(0x33, "Pression atmosphérique", "kPa", 1, A, 0, 255, 0, GroupAirFuel, 5),
        new(0x06, "Correction de richesse court terme (rangée 1)", "%", 1, Trim, -100, 100, 1, GroupAirFuel, 10),
        new(0x07, "Correction de richesse long terme (rangée 1)", "%", 1, Trim, -100, 100, 1, GroupAirFuel, 10),
        new(0x08, "Correction de richesse court terme (rangée 2)", "%", 1, Trim, -100, 100, 1, GroupAirFuel, 10),
        new(0x09, "Correction de richesse long terme (rangée 2)", "%", 1, Trim, -100, 100, 1, GroupAirFuel, 10),
        new(0x0A, "Pression de carburant", "kPa", 1, d => d[0] * 3.0, 0, 765, 0, GroupAirFuel, 20),
        new(0x22, "Pression de rampe (relative)", "kPa", 2, d => Ab(d) * 0.079, 0, 5178, 1, GroupAirFuel, 20),
        new(0x23, "Pression de rampe d'injection", "bar", 2, d => Ab(d) / 10, 0, 6553, 0, GroupAirFuel, 50),
        new(0x2F, "Niveau de carburant", "%", 1, Percent, 0, 100, 0, GroupAirFuel, 10),
        new(0x44, "Richesse commandée (lambda)", "λ", 2, d => Ab(d) * 2 / 65536, 0, 2, 3, GroupAirFuel, 0.1),
        new(0x5E, "Consommation instantanée", "L/h", 2, d => Ab(d) / 20, 0, 3277, 1, GroupAirFuel, 2),

        // Températures
        new(0x05, "Température du liquide de refroidissement", "°C", 1, Temp, -40, 215, 0, GroupTemperatures, 10),
        new(0x0F, "Température de l'air d'admission", "°C", 1, Temp, -40, 215, 0, GroupTemperatures, 10),
        new(0x46, "Température extérieure", "°C", 1, Temp, -40, 215, 0, GroupTemperatures, 10),
        new(0x5C, "Température de l'huile moteur", "°C", 1, Temp, -40, 215, 0, GroupTemperatures, 10),
        new(0x3C, "Température du catalyseur (rangée 1, sonde 1)", "°C", 2, d => Ab(d) / 10 - 40, -40, 6514, 0, GroupTemperatures, 50),

        // Antipollution
        new(0x14, "Sonde lambda rangée 1, sonde 1 (tension)", "V", 2, d => d[0] / 200.0, 0, 1.275, 3, GroupEmissions, 0.2),
        new(0x15, "Sonde lambda rangée 1, sonde 2 (tension)", "V", 2, d => d[0] / 200.0, 0, 1.275, 3, GroupEmissions, 0.2),
        new(0x18, "Sonde lambda rangée 2, sonde 1 (tension)", "V", 2, d => d[0] / 200.0, 0, 1.275, 3, GroupEmissions, 0.2),
        new(0x19, "Sonde lambda rangée 2, sonde 2 (tension)", "V", 2, d => d[0] / 200.0, 0, 1.275, 3, GroupEmissions, 0.2),
        new(0x2C, "Recirculation des gaz (EGR) commandée", "%", 1, Percent, 0, 100, 1, GroupEmissions, 10),
        new(0x2D, "Écart de recirculation des gaz (EGR)", "%", 1, Trim, -100, 100, 1, GroupEmissions, 10),

        // Diesel
        new(0x7A, "Pression différentielle du FAP", "mbar", 7, DpfDelta, -100, 2000, 0, GroupDiesel, 50),
        new(0x7C, "Température du FAP", "°C", 9, DpfTemperature, -40, 1000, 0, GroupDiesel, 50),
        new(0x70, "Écart de suralimentation (réelle − demandée)", "kPa", 10, BoostDeviation, -200, 200, 0, GroupDiesel, 20),

        // Électrique
        new(0x42, "Tension du calculateur (batterie)", "V", 2, d => Ab(d) / 1000, 0, 65.5, 2, GroupElectrical, 1),
        new(0x5B, "Charge de la batterie hybride", "%", 1, Percent, 0, 100, 0, GroupElectrical, 10),

        // Compteurs
        new(0x21, "Distance parcourue voyant allumé", "km", 2, Ab, 0, 65535, 0, GroupCounters, 10),
        new(0x31, "Distance depuis l'effacement des codes", "km", 2, Ab, 0, 65535, 0, GroupCounters, 10),
        new(0x30, "Démarrages à chaud depuis l'effacement", "", 1, A, 0, 255, 0, GroupCounters, 5),
        new(0x4D, "Temps de roulage voyant allumé", "min", 2, Ab, 0, 65535, 0, GroupCounters, 10),
        new(0x4E, "Temps depuis l'effacement des codes", "min", 2, Ab, 0, 65535, 0, GroupCounters, 10),
        new(0xA6, "Kilométrage enregistré par le calculateur", "km", 4,
            d => ((uint)d[0] << 24 | (uint)d[1] << 16 | (uint)d[2] << 8 | d[3]) / 10.0, 0, 2_000_000, 0, GroupCounters, 10),
    ];

    private static readonly Dictionary<byte, PidDefinition> ByPid = All.ToDictionary(p => p.Pid);

    /// <summary>Mesures affichées par défaut si le véhicule les gère.</summary>
    public static IReadOnlyList<byte> DefaultSelection { get; } =
        [0x0C, 0x0D, 0x05, 0x04, 0x11, 0x10, 0x0B, 0x0F, 0x06, 0x07, 0x42, 0x23];

    public static PidDefinition? Get(byte pid) => ByPid.GetValueOrDefault(pid);

    /// <summary>Ordre d'affichage des groupes.</summary>
    public static IReadOnlyList<string> Groups { get; } =
        [GroupEngine, GroupAirFuel, GroupTemperatures, GroupEmissions, GroupDiesel, GroupElectrical, GroupCounters];

    /// <summary>Mesures du filtre à particules et du turbo que l'OBD standard peut donner sur un diesel.</summary>
    public static IReadOnlyList<byte> DieselPids { get; } = [0x7A, 0x7C, 0x70];
}
