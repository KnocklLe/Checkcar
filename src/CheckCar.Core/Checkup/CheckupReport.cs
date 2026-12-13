using System.Globalization;
using System.Text.Json.Serialization;
using CheckCar.Core.Dtc;
using CheckCar.Core.Obd;

namespace CheckCar.Core.Checkup;

/// <summary>Importance d'un point relevé pendant le check-up.</summary>
public enum FindingLevel
{
    Ok,
    Info,
    Warning,
    Danger,
}

/// <summary>Conclusion du check-up.</summary>
public enum CheckupVerdict
{
    /// <summary>Aucun défaut relevé.</summary>
    Good,

    /// <summary>Pas de panne grave, mais des points à surveiller.</summary>
    Watch,

    /// <summary>Au moins un défaut demande un diagnostic ou une réparation.</summary>
    Repair,
}

/// <summary>Un point du bilan, en langage simple (« Batterie correcte », « 2 codes défaut confirmés »…).</summary>
public sealed record CheckupFinding(FindingLevel Level, string Title, string Detail)
{
    [JsonIgnore]
    public string LevelText => Level switch
    {
        FindingLevel.Danger => "À traiter",
        FindingLevel.Warning => "À surveiller",
        FindingLevel.Info => "Info",
        _ => "OK",
    };
}

/// <summary>Informations saisies par l'utilisateur avant le check-up (toutes facultatives).</summary>
public sealed record CheckupInput(string? Plate = null, int? OdometerKm = null, string? Notes = null)
{
    /// <summary>
    /// Lit un kilométrage saisi à la main : vide (non renseigné) ou un nombre entier,
    /// avec espaces, points de milliers ou « km » tolérés (« 84 250 km », « 84.250 »).
    /// </summary>
    public static bool TryParseOdometer(string? text, out int? km)
    {
        km = null;
        var digits = new string((text ?? "")
            .Replace("km", "", StringComparison.OrdinalIgnoreCase)
            .Where(c => !char.IsWhiteSpace(c) && c != '.')
            .ToArray());
        if (digits.Length == 0)
            return true;
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value > 2_000_000)
            return false;
        km = value;
        return true;
    }
}

public sealed record ReportVehicle
{
    public string? Vin { get; init; }
    public string? Manufacturer { get; init; }
    public string? Country { get; init; }
    public int? ModelYear { get; init; }
    public string? Protocol { get; init; }
    public string? Adapter { get; init; }
    public IReadOnlyList<string> Ecus { get; init; } = [];
}

public sealed record ReportCode(
    string Code,
    string Description,
    string Category,
    string Ecu,
    bool Stored,
    bool Pending,
    bool Permanent,
    DtcSeverity Severity,
    bool ManufacturerSpecific)
{
    [JsonIgnore]
    public string StatusText => string.Join(", ", new[]
    {
        Stored ? "confirmé" : null,
        Pending ? "en attente" : null,
        Permanent ? "permanent" : null,
    }.Where(s => s is not null));

    [JsonIgnore]
    public string SeverityText => DtcDatabase.SeverityLabel(Severity);

    /// <summary>Fiche d'aide : causes probables, vérifications, ordre de prix.</summary>
    [JsonIgnore]
    public DtcHelp Help => DtcHelpDatabase.Find(Code);
}

public sealed record ReportMonitor(string Name, bool Complete, bool Continuous);

public sealed record ReportReadiness
{
    public IReadOnlyList<ReportMonitor> Monitors { get; init; } = [];
    public bool Diesel { get; init; }
    public int? DistanceSinceClearedKm { get; init; }
    public int? WarmUpsSinceCleared { get; init; }
    public int? MinutesSinceCleared { get; init; }
    public int? DistanceWithMilKm { get; init; }

    [JsonIgnore]
    public int IncompleteCount => Monitors.Count(m => !m.Complete);
}

public sealed record ReportValue(string Name, string Text)
{
    /// <summary>PID de la mesure (absent des rapports d'avant la version 0.10).</summary>
    public byte? Pid { get; init; }

    /// <summary>Valeur chiffrée, pour le diagnostic croisé (absente des anciens rapports).</summary>
    public double? Value { get; init; }
}

public sealed record ReportFreezeFrame(string Dtc, string Description, string Ecu, IReadOnlyList<ReportValue> Values);

public sealed record ReportTest(string Monitor, string Test, string Value, string Limits, bool HasLimits, bool Passed)
{
    /// <summary>Valeur chiffrée et limites, pour suivre l'évolution d'un check-up à l'autre (absentes des anciens rapports).</summary>
    public double? Number { get; init; }

    public double? Min { get; init; }

    public double? Max { get; init; }

    [JsonIgnore]
    public string StatusText => !HasLimits ? "Info" : Passed ? "Réussi" : "Hors limites";
}

public sealed record ReportMode06(bool Available, string? Message, IReadOnlyList<ReportTest> Tests)
{
    [JsonIgnore]
    public int FailedCount => Tests.Count(t => !t.Passed);
}

/// <summary>Une mesure moteur relevée pendant quelques secondes (moyenne, mini, maxi).</summary>
public sealed record ReportMeasure(
    byte Pid,
    string Name,
    double Average,
    double Min,
    double Max,
    string AverageText,
    string RangeText)
{
    /// <summary>Appréciation de la valeur (null = mesure donnée pour information).</summary>
    public FindingLevel? Level { get; init; }

    public string? Comment { get; init; }
}

/// <summary>Un code défaut lu dans un autre calculateur (ABS, airbag, habitacle…).</summary>
public sealed record ReportEcuCode(
    string Code,
    string Description,
    string? FaultType,
    string Status,
    bool Active,
    bool Confirmed,
    DtcSeverity Severity)
{
    [JsonIgnore]
    public string SeverityText => DtcDatabase.SeverityLabel(Severity);

    /// <summary>« Circuit intermittent · mémorisé, plus présent ».</summary>
    [JsonIgnore]
    public string DetailText => FaultType is null ? Status : $"{FaultType} · {Status}";

    /// <summary>Fiche d'aide (le code sans son type de défaut : « C0035-1F » → C0035).</summary>
    [JsonIgnore]
    public DtcHelp Help => DtcHelpDatabase.Find(Code.Split('-')[0]);
}

/// <summary>Un calculateur trouvé pendant le scan de tous les calculateurs.</summary>
public sealed record ReportEcu
{
    public string Name { get; init; } = "";

    /// <summary>Rôle en clair (« Freinage (ABS / ESP) »).</summary>
    public string Kind { get; init; } = "";

    /// <summary>Adresse de diagnostic (« 740 → 760 »).</summary>
    public string Address { get; init; } = "";

    /// <summary>Nom déduit de l'adresse habituelle de la marque : probable, pas certain.</summary>
    public bool NameProbable { get; init; }

    public string? PartNumber { get; init; }
    public string? Software { get; init; }

    /// <summary>Numéro de châssis enregistré dans le calculateur, s'il le donne.</summary>
    public string? Vin { get; init; }

    public bool CodesRead { get; init; }
    public string? Error { get; init; }

    /// <summary>Moteur ou boîte : déjà lus par l'OBD (section « Codes défaut »).</summary>
    public bool IsObd { get; init; }

    /// <summary>Freinage, airbags ou direction.</summary>
    public bool IsSafety { get; init; }

    public IReadOnlyList<ReportEcuCode> Codes { get; init; } = [];

    /// <summary>
    /// Importance : « à traiter » si un défaut grave est présent ou confirmé (toujours le cas en freinage,
    /// airbags ou direction), « à surveiller » pour un autre défaut actuel, « info » pour un défaut ancien.
    /// </summary>
    [JsonIgnore]
    public FindingLevel Level
    {
        get
        {
            if (!CodesRead)
                return FindingLevel.Info;
            var current = Codes.Where(c => c.Active || c.Confirmed).ToList();
            return current.Any(c => c.Severity == DtcSeverity.High) ? FindingLevel.Danger
                : current.Count > 0 ? FindingLevel.Warning
                : Codes.Count > 0 ? FindingLevel.Info
                : FindingLevel.Ok;
        }
    }

    [JsonIgnore]
    public string StateText => !CodesRead ? "codes non lus"
        : Codes.Count == 0 ? "aucun code"
        : Codes.Count == 1 ? "1 code" : $"{Codes.Count} codes";

    /// <summary>« 740 → 760 · réf. 476600123R · logiciel MK100 2.1 ».</summary>
    [JsonIgnore]
    public string IdentityText => string.Join(" · ", new[]
    {
        Address,
        PartNumber is null ? null : "réf. " + PartNumber,
        Software is null ? null : "logiciel " + Software,
        NameProbable ? "nom probable" : null,
    }.Where(s => s is not null));
}

/// <summary>Résultat du scan de tous les calculateurs, tel qu'enregistré dans le rapport.</summary>
public sealed record ReportEcuScan
{
    /// <summary>False si le scan n'a pas pu être fait (véhicule non CAN, adaptateur incompatible).</summary>
    public bool Available { get; init; }

    public string? Message { get; init; }

    public IReadOnlyList<ReportEcu> Ecus { get; init; } = [];

    /// <summary>Calculateurs autres que le moteur et la boîte (ceux-là sont dans « Codes défaut »).</summary>
    [JsonIgnore]
    public IReadOnlyList<ReportEcu> Others => Ecus.Where(e => !e.IsObd).ToList();

    [JsonIgnore]
    public int OtherCodeCount => Ecus.Where(e => !e.IsObd).Sum(e => e.Codes.Count);
}

/// <summary>Conclusion du contrôle avant achat.</summary>
public enum PurchaseVerdict
{
    /// <summary>Aucun signe de triche ni de défaut caché.</summary>
    NoConcern,

    /// <summary>Des points à éclaircir avec le vendeur.</summary>
    Check,

    /// <summary>Signes de triche (kilométrage, pièces d'une autre voiture) ou défaut masqué.</summary>
    Suspicious,
}

/// <summary>Numéro de châssis lu dans un calculateur, comparé à celui du véhicule.</summary>
/// <param name="Matches">null : le calculateur ne donne pas son numéro.</param>
public sealed record ReportEcuVin(string Ecu, string? Vin, bool? Matches)
{
    [JsonIgnore]
    public string StateText => Matches switch
    {
        true => "identique",
        false => "DIFFÉRENT",
        null => "non communiqué",
    };

    [JsonIgnore]
    public FindingLevel Level => Matches switch
    {
        true => FindingLevel.Ok,
        false => FindingLevel.Danger,
        null => FindingLevel.Info,
    };
}

/// <summary>Contrôle avant achat d'une voiture d'occasion : signes de triche et défauts cachés.</summary>
public sealed record ReportPurchase
{
    /// <summary>Kilométrage enregistré par le calculateur moteur (PID A6), s'il le donne.</summary>
    public int? OdometerEcuKm { get; init; }

    public IReadOnlyList<ReportEcuVin> EcuVins { get; init; } = [];

    public IReadOnlyList<CheckupFinding> Checks { get; init; } = [];

    public PurchaseVerdict Verdict { get; init; }

    [JsonIgnore]
    public string VerdictTitle => Verdict switch
    {
        PurchaseVerdict.NoConcern => "Rien de suspect",
        PurchaseVerdict.Check => "Points à vérifier",
        _ => "Méfiance",
    };

    [JsonIgnore]
    public string VerdictSummary => Verdict switch
    {
        PurchaseVerdict.NoConcern => "Aucun signe de kilométrage trafiqué, de pièce venant d'une autre voiture ni de défaut effacé.",
        PurchaseVerdict.Check => "Rien de grave, mais certains points sont à éclaircir avec le vendeur avant d'acheter.",
        _ => "Au moins un signe sérieux : kilométrage douteux, calculateur venant d'une autre voiture ou défaut effacé. Demandez des explications et des factures.",
    };

    /// <summary>Le statut d'affichage pour les couleurs (même échelle que le check-up).</summary>
    [JsonIgnore]
    public CheckupVerdict ColorVerdict => Verdict switch
    {
        PurchaseVerdict.NoConcern => CheckupVerdict.Good,
        PurchaseVerdict.Check => CheckupVerdict.Watch,
        _ => CheckupVerdict.Repair,
    };

    /// <summary>Ce que l'outil ne peut pas vérifier : à faire soi-même.</summary>
    public static IReadOnlyList<string> ManualChecks { get; } =
    [
        "Comparer le numéro de châssis avec la carte grise (case E) et celui gravé sur la voiture (pare-brise, montant de porte).",
        "Consulter le rapport HistoVec du vendeur (historique officiel : propriétaires, sinistres, kilométrages des contrôles techniques).",
        "Vérifier le carnet d'entretien et les factures : les kilométrages doivent augmenter régulièrement.",
        "Contrôle technique de moins de 6 mois obligatoire pour vendre une voiture de plus de 4 ans.",
        "Faire un essai sur route, moteur froid au démarrage, puis relancer un contrôle après l'essai.",
    ];
}

/// <summary>
/// Rapport complet d'un check-up. Ne contient que des valeurs simples (textes déjà formatés en français)
/// pour pouvoir être enregistré dans l'historique et réimprimé à l'identique.
/// </summary>
public sealed record CheckupReport
{
    public int FormatVersion { get; init; } = 1;
    public DateTime Date { get; init; }
    public string AppVersion { get; init; } = "";
    public CheckupInput Input { get; init; } = new();
    public ReportVehicle Vehicle { get; init; } = new();

    public double? BatteryVoltage { get; init; }
    public BatteryLevel BatteryLevel { get; init; }
    public string? BatteryText { get; init; }
    public bool EngineRunning { get; init; }

    /// <summary>False si les codes défaut n'ont pas pu être lus.</summary>
    public bool CodesRead { get; init; }
    public bool MilOn { get; init; }
    public bool PermanentSupported { get; init; }
    public IReadOnlyList<ReportCode> Codes { get; init; } = [];

    public ReportReadiness? Readiness { get; init; }
    public IReadOnlyList<ReportFreezeFrame> FreezeFrames { get; init; } = [];
    public ReportMode06? Mode06 { get; init; }
    public IReadOnlyList<ReportMeasure> Measures { get; init; } = [];

    /// <summary>Autres calculateurs (ABS, airbag…) ; null si le scan n'a pas été demandé.</summary>
    public ReportEcuScan? AllEcus { get; init; }

    /// <summary>Contrôle avant achat d'occasion ; null pour un check-up classique.</summary>
    public ReportPurchase? Purchase { get; init; }

    /// <summary>Étapes qui n'ont pas pu être menées à bien.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    public IReadOnlyList<CheckupFinding> Findings { get; init; } = [];
    public CheckupVerdict Verdict { get; init; }

    [JsonIgnore]
    public string VehicleTitle
    {
        get
        {
            var parts = new List<string>();
            if (Vehicle.Manufacturer is { } m) parts.Add(m);
            if (Vehicle.ModelYear is { } y) parts.Add(y.ToString());
            if (!string.IsNullOrWhiteSpace(Input.Plate)) parts.Add(Input.Plate.Trim().ToUpperInvariant());
            return parts.Count > 0 ? string.Join(" · ", parts) : "Véhicule non identifié";
        }
    }

    [JsonIgnore]
    public string VerdictTitle => Verdict switch
    {
        CheckupVerdict.Good => "Bon état",
        CheckupVerdict.Watch => "À surveiller",
        _ => "Intervention conseillée",
    };

    [JsonIgnore]
    public string VerdictSummary => Verdict switch
    {
        CheckupVerdict.Good => AllEcus is { Available: true }
            ? "Aucun des calculateurs lus n'a relevé de défaut."
            : "Les calculateurs OBD n'ont relevé aucun défaut.",
        CheckupVerdict.Watch => "Pas de panne grave détectée, mais certains points méritent attention.",
        _ => "Au moins un défaut demande un diagnostic ou une réparation.",
    };

    [JsonIgnore]
    public int StoredCount => Codes.Count(c => c.Stored);

    /// <summary>Résumé en une ligne : « 3 codes défaut · voyant moteur allumé · 1 autotest à faire · batterie 14,1 V ».</summary>
    [JsonIgnore]
    public string KeyFacts
    {
        get
        {
            var facts = new List<string>
            {
                !CodesRead ? "codes non lus"
                    : Codes.Count == 0 ? "aucun code défaut"
                    : Plural(Codes.Count, "code défaut", "codes défaut"),
                MilOn ? "voyant moteur allumé" : "voyant moteur éteint",
            };
            if (AllEcus is { Available: true } scan && scan.Others.Count > 0)
                facts.Add(scan.OtherCodeCount == 0
                    ? "autres calculateurs sans défaut"
                    : Plural(scan.OtherCodeCount, "code dans les autres calculateurs", "codes dans les autres calculateurs"));
            if (Readiness is { } rd)
                facts.Add(rd.IncompleteCount == 0 ? "autotests faits" : Plural(rd.IncompleteCount, "autotest à faire", "autotests à faire"));
            if (BatteryVoltage is { } bv)
                facts.Add($"batterie {bv.ToString("0.0", CultureInfo.GetCultureInfo("fr-FR"))} V");
            return string.Join(" · ", facts);
        }
    }

    private static string Plural(int n, string singular, string plural) => $"{n} {(n > 1 ? plural : singular)}";
}
