using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CheckCar.Core.Checkup;

/// <summary>But de la comparaison de deux check-ups.</summary>
public enum ComparisonKind
{
    /// <summary>Suivi après réparation : les défauts d'avant ont-ils disparu, et pour de bon ?</summary>
    Repair,

    /// <summary>Comparaison avec la référence « bon état » du véhicule : les mesures dérivent-elles ?</summary>
    Reference,
}

public enum CodeChangeKind
{
    /// <summary>Présent avant, absent maintenant.</summary>
    Gone,

    /// <summary>Présent avant et maintenant.</summary>
    Still,

    /// <summary>Absent avant, présent maintenant.</summary>
    New,
}

/// <summary>Un code défaut d'un check-up à l'autre.</summary>
public sealed record CodeChange(string Code, string Description, string Ecu, CodeChangeKind Kind, string Before, string After)
{
    /// <summary>Encore là, mais seulement « permanent » : il s'effacera tout seul quand l'autotest sera revalidé.</summary>
    public bool PermanentOnly { get; init; }

    public FindingLevel Level => Kind switch
    {
        CodeChangeKind.Gone => FindingLevel.Ok,
        CodeChangeKind.Still when PermanentOnly => FindingLevel.Info,
        _ => FindingLevel.Warning,
    };

    public string KindText => Kind switch
    {
        CodeChangeKind.Gone => "disparu",
        CodeChangeKind.Still when PermanentOnly => "en attente de revalidation",
        CodeChangeKind.Still => "toujours là",
        _ => "nouveau",
    };
}

/// <summary>Une mesure moteur comparée d'un check-up à l'autre.</summary>
public sealed record MeasureChange(string Name, string Before, string After, string Change, FindingLevel Level, string Comment);

/// <summary>Résultat de la comparaison de deux check-ups du même véhicule.</summary>
public sealed record CheckupComparison
{
    public required ComparisonKind Kind { get; init; }
    public required CheckupReport Before { get; init; }
    public required CheckupReport After { get; init; }

    /// <summary>False si les deux check-ups ne concernent visiblement pas le même véhicule.</summary>
    public bool SameVehicle { get; init; } = true;

    public FindingLevel Level { get; init; }
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";

    /// <summary>Points principaux (voyant, autotests, codes nouveaux, dérives).</summary>
    public IReadOnlyList<CheckupFinding> Findings { get; init; } = [];

    public IReadOnlyList<CodeChange> Codes { get; init; } = [];
    public IReadOnlyList<MeasureChange> Measures { get; init; } = [];

    /// <summary>Ce qui n'a pas pu être comparé, et pourquoi.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>
/// Compare deux check-ups : codes disparus, restés ou nouveaux, voyant, autotests, mesures au ralenti
/// et résultats détaillés (mode 06). Les mesures ne sont comparées que moteur chaud au ralenti dans les deux cas.
/// </summary>
public static class CheckupComparer
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Distance depuis l'effacement des codes en dessous de laquelle la validation n'est pas finie.</summary>
    public const int ValidationKm = 50;

    public static CheckupComparison Compare(CheckupReport before, CheckupReport after, ComparisonKind kind)
    {
        if (after.Date < before.Date)
            (before, after) = (after, before);

        if (SameVehicle(before, after) == false)
        {
            return new CheckupComparison
            {
                Kind = kind,
                Before = before,
                After = after,
                SameVehicle = false,
                Level = FindingLevel.Info,
                Title = "Pas le même véhicule",
                Summary = "Les deux check-ups n'ont pas le même numéro de châssis ou la même immatriculation : la comparaison n'a pas de sens.",
            };
        }

        var codes = CompareCodes(before, after);
        var notes = new List<string>();
        var measures = CompareMeasures(before, after, notes);
        var findings = new List<CheckupFinding>();

        AddMilFinding(before, after, findings);
        AddReadinessFinding(before, after, findings);
        var newCodes = codes.Where(c => c.Kind == CodeChangeKind.New).ToList();
        if (newCodes.Count > 0)
        {
            findings.Add(new(FindingLevel.Warning,
                newCodes.Count == 1 ? "1 nouveau code défaut" : $"{newCodes.Count} nouveaux codes défaut",
                string.Join(", ", newCodes.Select(c => c.Code)) + " : absents du check-up précédent."));
        }

        AddMode06Findings(before, after, findings, notes);
        foreach (var m in measures.Where(m => m.Level >= FindingLevel.Warning))
            findings.Add(new(m.Level, $"{m.Name} : {m.Change}", m.Comment));

        var (level, title, summary) = kind == ComparisonKind.Repair
            ? RepairVerdict(before, after, codes, findings)
            : ReferenceVerdict(codes, measures, findings);

        return new CheckupComparison
        {
            Kind = kind,
            Before = before,
            After = after,
            Level = level,
            Title = title,
            Summary = summary,
            Findings = findings.OrderByDescending(f => f.Level).ToList(),
            Codes = codes,
            Measures = measures,
            Notes = notes,
        };
    }

    /// <summary>
    /// Comparaisons à montrer d'office avec un check-up : avec la référence « bon état » du véhicule (si elle est plus
    /// ancienne), et avec le check-up précédent du même véhicule s'il avait des défauts (suivi après réparation).
    /// </summary>
    /// <param name="reportPath">Fichier du check-up dans l'historique (pour ne pas le comparer à lui-même), ou null.</param>
    public static IReadOnlyList<CheckupComparison> Automatic(CheckupReport report, string? reportPath,
        IReadOnlyList<HistoryEntry> history, CheckupReferenceStore references)
    {
        bool Same(string a, string? b) => b is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        var comparisons = new List<CheckupComparison>();
        var reference = references.Find(report, history);
        if (reference is not null && !Same(reference.Path, reportPath) && reference.Report.Date < report.Date)
            comparisons.Add(Compare(reference.Report, report, ComparisonKind.Reference));

        var previous = history
            .Where(e => !Same(e.Path, reportPath) && e.Report.Date < report.Date && SameVehicle(e.Report, report) == true)
            .MaxBy(e => e.Report.Date);
        if (previous is not null && previous.Path != reference?.Path && HadFaults(previous.Report))
            comparisons.Add(Compare(previous.Report, report, ComparisonKind.Repair));

        return comparisons;
    }

    /// <summary>Le check-up montrait des défauts (voyant, codes du moteur ou d'un autre calculateur).</summary>
    public static bool HadFaults(CheckupReport report) =>
        report.MilOn == true || report.Codes.Count > 0 || report.AllEcus?.Others.Any(e => e.Codes.Count > 0) == true;

    /// <summary>Même véhicule ? true / false, ou null si on ne peut pas le dire (ni châssis ni plaque des deux côtés).</summary>
    public static bool? SameVehicle(CheckupReport a, CheckupReport b)
    {
        if (!string.IsNullOrWhiteSpace(a.Vehicle.Vin) && !string.IsNullOrWhiteSpace(b.Vehicle.Vin))
            return string.Equals(a.Vehicle.Vin.Trim(), b.Vehicle.Vin.Trim(), StringComparison.OrdinalIgnoreCase);

        var plateA = Compact(a.Input.Plate);
        var plateB = Compact(b.Input.Plate);
        return plateA.Length > 0 && plateB.Length > 0 ? plateA == plateB : null;
    }

    /// <summary>Clé d'un véhicule pour la référence : son numéro de châssis, sinon sa plaque ; null si aucun des deux.</summary>
    public static string? VehicleKey(CheckupReport report) =>
        !string.IsNullOrWhiteSpace(report.Vehicle.Vin) ? "VIN:" + report.Vehicle.Vin.Trim().ToUpperInvariant()
        : Compact(report.Input.Plate) is { Length: > 0 } plate ? "PLAQUE:" + plate
        : null;

    private static string Compact(string? s) => s is null ? "" : new string(s.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    // ----- Codes -----

    private sealed record CodeState(string Code, string Description, string Ecu, string Status, bool Active, bool PermanentOnly);

    private static Dictionary<string, CodeState> CodesOf(CheckupReport r)
    {
        var result = new Dictionary<string, CodeState>();
        foreach (var c in r.Codes)
        {
            result.TryAdd("OBD:" + c.Code, new CodeState(c.Code, c.Description, c.Ecu, c.StatusText,
                c.Stored || c.Pending, c.Permanent && !c.Stored && !c.Pending));
        }

        foreach (var ecu in r.AllEcus?.Others ?? [])
        {
            foreach (var c in ecu.Codes)
                result.TryAdd($"{ecu.Name}:{c.Code}", new CodeState(c.Code, c.Description, ecu.Name, c.DetailText, c.Active || c.Confirmed, false));
        }

        return result;
    }

    private static List<CodeChange> CompareCodes(CheckupReport before, CheckupReport after)
    {
        var a = CodesOf(before);
        var b = CodesOf(after);
        var changes = new List<CodeChange>();
        foreach (var (key, old) in a)
        {
            changes.Add(b.TryGetValue(key, out var now)
                ? new CodeChange(old.Code, old.Description, old.Ecu, CodeChangeKind.Still, old.Status, now.Status) { PermanentOnly = now.PermanentOnly }
                : new CodeChange(old.Code, old.Description, old.Ecu, CodeChangeKind.Gone, old.Status, "absent"));
        }

        foreach (var (key, now) in b.Where(kv => !a.ContainsKey(kv.Key)))
            changes.Add(new CodeChange(now.Code, now.Description, now.Ecu, CodeChangeKind.New, "absent", now.Status));

        return changes.OrderBy(c => c.Kind switch { CodeChangeKind.New => 0, CodeChangeKind.Still => 1, _ => 2 })
            .ThenBy(c => c.Code, StringComparer.Ordinal)
            .ToList();
    }

    // ----- Voyant et autotests -----

    private static void AddMilFinding(CheckupReport before, CheckupReport after, List<CheckupFinding> findings)
    {
        if (!before.CodesRead || !after.CodesRead)
            return;
        if (before.MilOn && !after.MilOn)
            findings.Add(new(FindingLevel.Ok, "Voyant moteur éteint", "Il était allumé au check-up précédent."));
        else if (!before.MilOn && after.MilOn)
            findings.Add(new(FindingLevel.Danger, "Voyant moteur allumé", "Il était éteint au check-up précédent."));
        else if (after.MilOn)
            findings.Add(new(FindingLevel.Warning, "Voyant moteur toujours allumé", "Il l'était déjà au check-up précédent."));
    }

    private static void AddReadinessFinding(CheckupReport before, CheckupReport after, List<CheckupFinding> findings)
    {
        if (after.Readiness is not { } now)
            return;

        var todo = now.Monitors.Where(m => !m.Complete).Select(m => m.Name).ToList();
        var was = before.Readiness?.IncompleteCount;
        var since = now.DistanceSinceClearedKm is { } km ? $" ({km.ToString("N0", Fr)} km depuis l'effacement des codes)" : "";
        if (todo.Count == 0)
        {
            findings.Add(new(FindingLevel.Ok, "Tous les autotests sont faits",
                "Le calculateur a revérifié tous ses systèmes" + since + "."));
        }
        else
        {
            findings.Add(new(FindingLevel.Info,
                todo.Count == 1 ? "1 autotest pas encore refait" : $"{todo.Count} autotests pas encore refaits",
                string.Join(", ", todo) + since + (was is { } w ? $". Au check-up précédent : {w} à faire." : ".") +
                " Roulez moteur chaud sur des trajets variés (ville, route, arrêts au ralenti) pour qu'ils se fassent."));
        }
    }

    // ----- Verdicts -----

    private static (FindingLevel, string, string) RepairVerdict(
        CheckupReport before, CheckupReport after, List<CodeChange> codes, List<CheckupFinding> findings)
    {
        var beforeCodes = codes.Where(c => c.Kind != CodeChangeKind.New).ToList();
        if (beforeCodes.Count == 0)
        {
            var anyNew = codes.Any(c => c.Kind == CodeChangeKind.New);
            return anyNew
                ? (FindingLevel.Warning, "Nouveaux défauts", "Le check-up précédent n'avait pas de code défaut ; de nouveaux codes sont apparus depuis.")
                : (FindingLevel.Ok, "Toujours aucun défaut", "Ni le check-up précédent ni celui-ci n'ont de code défaut.");
        }

        var back = beforeCodes.Where(c => c.Kind == CodeChangeKind.Still && !c.PermanentOnly).ToList();
        if (back.Count > 0 || (after.MilOn && after.CodesRead))
        {
            return (FindingLevel.Danger, "Défaut toujours présent",
                (back.Count > 0 ? $"{string.Join(", ", back.Select(c => c.Code))} : " : "") +
                "au moins un défaut d'avant la réparation est toujours là ou revenu. La réparation n'a pas (encore) réglé le problème : " +
                "vérifiez la pièce changée, son branchement, ou cherchez une autre cause.");
        }

        var permanent = beforeCodes.Any(c => c.PermanentOnly);
        var incomplete = after.Readiness is { IncompleteCount: > 0 };
        var recent = after.Readiness?.DistanceSinceClearedKm is < ValidationKm;
        if (permanent || incomplete || recent)
        {
            var why = new List<string>();
            if (incomplete)
                why.Add("des autotests ne sont pas encore refaits");
            if (permanent)
                why.Add("un code « permanent » attend la revalidation de son autotest");
            if (recent && !incomplete)
                why.Add($"moins de {ValidationKm} km depuis l'effacement des codes");
            return (FindingLevel.Info, "Réparation en cours de validation",
                "Les défauts ont disparu, mais " + string.Join(" et ", why) + ". Roulez encore quelques jours, puis refaites un check-up pour confirmer.");
        }

        return findings.Any(f => f.Level >= FindingLevel.Warning)
            ? (FindingLevel.Warning, "Réparation validée, autre point à voir", "Les défauts d'avant ont disparu et les autotests sont faits, mais un autre point demande attention.")
            : (FindingLevel.Ok, "Réparation validée", "Les défauts d'avant ont disparu et le calculateur a refait ses autotests sans les retrouver.");
    }

    private static (FindingLevel, string, string) ReferenceVerdict(
        List<CodeChange> codes, List<MeasureChange> measures, List<CheckupFinding> findings)
    {
        var worst = findings.Concat(measures.Select(m => new CheckupFinding(m.Level, m.Name, m.Comment)))
            .Select(f => f.Level)
            .DefaultIfEmpty(FindingLevel.Ok)
            .Max();
        var drifts = measures.Count(m => m.Level >= FindingLevel.Info);
        return worst switch
        {
            FindingLevel.Danger => (worst, "Problème nouveau depuis la référence",
                "Un point grave est apparu depuis le check-up de référence (voyant, défaut)."),
            FindingLevel.Warning => (worst, "Dérive par rapport à la référence",
                "Certaines valeurs ont nettement changé depuis que la voiture allait bien : à surveiller ou à faire contrôler."),
            FindingLevel.Info when drifts > 0 => (worst, "Légères différences avec la référence",
                "Rien d'inquiétant, mais quelques valeurs commencent à s'éloigner de celles de la référence."),
            _ => (FindingLevel.Ok, "Conforme à la référence",
                codes.Count == 0 ? "Les mesures sont proches de celles relevées quand la voiture allait bien."
                    : "Pas de dérive des mesures par rapport au check-up de référence."),
        };
    }

    // ----- Mesures -----

    private static List<MeasureChange> CompareMeasures(CheckupReport before, CheckupReport after, List<string> notes)
    {
        var changes = new List<MeasureChange>();
        CompareBattery(before, after, changes);

        if (before.Measures.Count == 0 || after.Measures.Count == 0)
        {
            notes.Add("Mesures moteur : absentes de l'un des deux check-ups.");
            return changes;
        }

        ReportMeasure? A(byte pid) => before.Measures.FirstOrDefault(m => m.Pid == pid);
        ReportMeasure? B(byte pid) => after.Measures.FirstOrDefault(m => m.Pid == pid);

        if (!before.EngineRunning || !after.EngineRunning)
        {
            notes.Add("Mesures moteur : il faut le moteur tournant au ralenti dans les deux check-ups pour les comparer.");
            return changes;
        }

        if (A(0x05) is not { Average: >= 75 } ca || B(0x05) is not { Average: >= 75 } cb)
        {
            notes.Add("Mesures moteur : il faut le moteur chaud (75 °C ou plus) dans les deux check-ups pour les comparer.");
            return changes;
        }

        if (A(0x0C) is not { Average: < 1100 } ra || B(0x0C) is not { Average: < 1100 } rb)
        {
            notes.Add("Mesures moteur : il faut le moteur au ralenti (pied levé) dans les deux check-ups pour les comparer.");
            return changes;
        }

        var diesel = after.Readiness?.Diesel ?? before.Readiness?.Diesel ?? false;
        var sameRpm = Math.Abs(ra.Average - rb.Average) < 100;
        if (!sameRpm)
            notes.Add($"Débit d'air, charge et pression : non comparés, le ralenti a changé de {Math.Abs(ra.Average - rb.Average).ToString("N0", Fr)} tr/min (climatisation ou ventilateur en marche ?).");

        // Corrections de richesse long terme (essence) : la meilleure alerte précoce.
        foreach (var (pid, bank) in new[] { ((byte)0x07, ""), ((byte)0x09, " (rangée 2)") })
        {
            if (A(pid) is not { } a || B(pid) is not { } b)
                continue;
            var delta = b.Average - a.Average;
            var level = Math.Abs(delta) >= 8 ? FindingLevel.Warning : Math.Abs(delta) >= 5 ? FindingLevel.Info : FindingLevel.Ok;
            changes.Add(new MeasureChange("Correction de richesse long terme" + bank, a.AverageText, b.AverageText, Points(delta), level,
                level == FindingLevel.Ok ? "Stable."
                    : delta > 0 ? "Le calculateur ajoute plus d'essence qu'avant : prise d'air ou débitmètre qui s'encrasse."
                    : "Le calculateur retire plus d'essence qu'avant : injecteur qui fuit ou pression d'essence trop forte."));
        }

        if (sameRpm && A(0x10) is { Average: > 0.5 } mafA && B(0x10) is { } mafB)
        {
            var rel = (mafB.Average - mafA.Average) / mafA.Average * 100;
            var level = Math.Abs(rel) >= 25 ? FindingLevel.Warning : Math.Abs(rel) >= 15 ? FindingLevel.Info : FindingLevel.Ok;
            var egrMoved = diesel && A(0x2C) is { } ea && B(0x2C) is { } eb && Math.Abs(eb.Average - ea.Average) > 10;
            if (egrMoved && level > FindingLevel.Info)
                level = FindingLevel.Info;
            changes.Add(new MeasureChange("Débit d'air au ralenti", mafA.AverageText, mafB.AverageText, Percent(rel), level,
                level == FindingLevel.Ok ? "Stable."
                    : egrMoved ? "La vanne EGR n'était pas ouverte pareil dans les deux check-ups : la différence vient peut-être d'elle."
                    : rel < 0 ? (diesel ? "Moins d'air qu'avant : débitmètre encrassé, ou vanne EGR qui reste ouverte." : "Moins d'air mesuré qu'avant : débitmètre encrassé ou prise d'air après lui.")
                    : "Plus d'air qu'avant : ralenti plus chargé (accessoires) ou débitmètre qui dérive."));
        }

        if (sameRpm && !diesel && A(0x0B) is { } mapA && B(0x0B) is { } mapB)
        {
            var delta = mapB.Average - mapA.Average;
            var level = delta >= 10 ? FindingLevel.Warning : delta >= 5 ? FindingLevel.Info : FindingLevel.Ok;
            changes.Add(new MeasureChange("Pression d'admission au ralenti", mapA.AverageText, mapB.AverageText, Signed(delta, "kPa"), level,
                level == FindingLevel.Ok ? "Stable." : "Le moteur aspire moins fort qu'avant : prise d'air, compression ou soupapes à contrôler."));
        }

        if (sameRpm && A(0x04) is { } loadA && B(0x04) is { } loadB)
        {
            var delta = loadB.Average - loadA.Average;
            var level = delta >= 10 ? FindingLevel.Warning : delta >= 6 ? FindingLevel.Info : FindingLevel.Ok;
            changes.Add(new MeasureChange("Charge moteur au ralenti", loadA.AverageText, loadB.AverageText, Points(delta), level,
                level == FindingLevel.Ok ? "Stable." : "Le moteur force plus qu'avant au ralenti : accessoires allumés (clim, dégivrage), frottements ou combustion moins bonne."));
        }

        var spreadA = ra.Max - ra.Min;
        var spreadB = rb.Max - rb.Min;
        {
            var level = spreadB > 150 && spreadB > 2 * spreadA ? FindingLevel.Warning
                : spreadB > 90 && spreadB > 2 * spreadA ? FindingLevel.Info
                : FindingLevel.Ok;
            changes.Add(new MeasureChange("Stabilité du ralenti", $"±{(spreadA / 2).ToString("N0", Fr)} tr/min", $"±{(spreadB / 2).ToString("N0", Fr)} tr/min",
                Signed((spreadB - spreadA) / 2, "tr/min"), level,
                level == FindingLevel.Ok ? "Stable."
                    : diesel ? "Ralenti moins régulier qu'avant : injecteur, vanne EGR ou prise d'air." : "Ralenti moins régulier qu'avant : bougies, bobines, prise d'air ou papillon encrassé."));
        }

        {
            var delta = cb.Average - ca.Average;
            var level = delta >= 8 ? FindingLevel.Info : FindingLevel.Ok;
            changes.Add(new MeasureChange("Température moteur", ca.AverageText, cb.AverageText, Signed(delta, "°C"), level,
                level == FindingLevel.Ok ? "Comparable." : "Le moteur chauffe plus qu'avant au ralenti : niveau de liquide, ventilateur, radiateur."));
        }

        if (A(0x7A) is { } dpfA && B(0x7A) is { } dpfB)
        {
            var delta = dpfB.Average - dpfA.Average;
            var level = delta >= 15 ? FindingLevel.Warning : delta >= 8 ? FindingLevel.Info : FindingLevel.Ok;
            changes.Add(new MeasureChange("Pression du filtre à particules au ralenti", dpfA.AverageText, dpfB.AverageText, Signed(delta, "mbar"), level,
                level == FindingLevel.Ok ? "Stable."
                    : "Le filtre résiste plus qu'avant : suies (faites un long trajet puis recontrôlez) ou cendres qui s'accumulent avec les kilomètres."));
        }

        if (A(0x23) is { } railA && B(0x23) is { } railB)
        {
            var spreadRailA = railA.Max - railA.Min;
            var spreadRailB = railB.Max - railB.Min;
            var level = spreadRailB > 60 && spreadRailB > 2 * spreadRailA ? FindingLevel.Warning
                : spreadRailB > 40 && spreadRailB > 2 * spreadRailA ? FindingLevel.Info
                : FindingLevel.Ok;
            changes.Add(new MeasureChange("Variations de la pression de rampe", $"{spreadRailA.ToString("N0", Fr)} bar", $"{spreadRailB.ToString("N0", Fr)} bar",
                Signed(spreadRailB - spreadRailA, "bar"), level,
                level == FindingLevel.Ok ? "Stable." : "La pression de carburant varie plus qu'avant au ralenti : régulateur, air dans le circuit ou injecteur qui fuit."));
        }

        return changes;
    }

    private static void CompareBattery(CheckupReport before, CheckupReport after, List<MeasureChange> changes)
    {
        if (before.BatteryVoltage is not { } a || after.BatteryVoltage is not { } b || before.EngineRunning != after.EngineRunning)
            return;

        var delta = b - a;
        FindingLevel level;
        string comment;
        if (!after.EngineRunning)
        {
            level = b < 12.1 ? FindingLevel.Warning : delta <= -0.3 || b < 12.3 ? FindingLevel.Info : FindingLevel.Ok;
            comment = level == FindingLevel.Ok ? "Comparable." : "La batterie tient moins bien la charge qu'avant (ou la voiture a peu roulé) : à tester.";
        }
        else
        {
            level = b < 12.4 || b > 15.0 ? FindingLevel.Warning : delta <= -0.5 && b < 13.2 ? FindingLevel.Info : FindingLevel.Ok;
            comment = level == FindingLevel.Ok ? "Comparable."
                : b > 15.0 ? "Tension de charge trop haute : régulateur à contrôler."
                : "Tension de charge plus basse qu'avant (normal avec un alternateur piloté, sinon alternateur à tester).";
        }

        changes.Add(new MeasureChange(after.EngineRunning ? "Tension moteur tournant" : "Tension batterie au repos",
            $"{a.ToString("0.00", Fr)} V", $"{b.ToString("0.00", Fr)} V", Signed(delta, "V", "0.00"), level, comment));
    }

    // ----- Résultats détaillés (mode 06) -----

    private static void AddMode06Findings(CheckupReport before, CheckupReport after, List<CheckupFinding> findings, List<string> notes)
    {
        var a = before.Mode06?.Tests ?? [];
        var b = after.Mode06?.Tests ?? [];
        if (a.Count == 0 || b.Count == 0)
            return;

        var compared = 0;
        foreach (var now in b.Where(t => t.HasLimits))
        {
            var old = a.FirstOrDefault(t => t.Monitor == now.Monitor && t.Test == now.Test && t.HasLimits);
            if (old is null)
                continue;

            if (old.Passed && !now.Passed)
            {
                findings.Add(new(FindingLevel.Warning, $"Autotest échoué maintenant : {now.Monitor}",
                    $"{now.Test} : {now.Value} (limites {now.Limits}) ; il était réussi avant ({old.Value})."));
                compared++;
                continue;
            }

            if (Margin(old) is not { } before06 || Margin(now) is not { } after06)
                continue;
            compared++;
            if (!now.Passed)
                continue;

            if (after06 < 0.10 && before06 >= 0.10)
            {
                findings.Add(new(FindingLevel.Warning, $"Autotest proche de sa limite : {now.Monitor}",
                    $"{now.Test} : {now.Value} (limites {now.Limits}), contre {old.Value} avant. Il risque d'échouer bientôt."));
            }
            else if (before06 >= 0.2 && after06 < before06 / 2)
            {
                findings.Add(new(FindingLevel.Info, $"Autotest qui se rapproche de sa limite : {now.Monitor}",
                    $"{now.Test} : {now.Value} (limites {now.Limits}), contre {old.Value} avant."));
            }
        }

        if (compared == 0)
            notes.Add("Résultats détaillés (mode 06) : valeurs chiffrées absentes (check-ups faits avec une version antérieure à 0.10) ou tests différents.");
    }

    /// <summary>Marge par rapport à la limite la plus proche, en part de l'écart entre les limites (0 = sur la limite).</summary>
    private static double? Margin(ReportTest t) =>
        t is { Number: { } v, Min: { } min, Max: { } max } && max > min
            ? Math.Min(v - min, max - v) / (max - min)
            : null;

    private static string Points(double delta) => $"{(delta > 0 ? "+" : "")}{delta.ToString("0.0", Fr)} points";

    private static string Percent(double delta) => $"{(delta > 0 ? "+" : "")}{delta.ToString("0", Fr)} %";

    private static string Signed(double delta, string unit, string format = "0") =>
        $"{(delta > 0 ? "+" : "")}{delta.ToString(format, Fr)} {unit}";
}

/// <summary>
/// Check-up de référence « bon état » de chaque véhicule (par numéro de châssis ou plaque),
/// enregistré dans %LOCALAPPDATA%\CheckCar\references.json (en dehors du dossier de l'historique).
/// </summary>
public sealed class CheckupReferenceStore(string path)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private Dictionary<string, string>? _map;

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CheckCar", "references.json");

    public CheckupReferenceStore()
        : this(DefaultPath)
    {
    }

    public string FilePath { get; } = path;

    /// <summary>Nom du fichier de check-up choisi comme référence pour ce véhicule, ou null.</summary>
    public string? Get(string vehicleKey) => Map().GetValueOrDefault(vehicleKey);

    public void Set(string vehicleKey, string checkupFile)
    {
        Map()[vehicleKey] = Path.GetFileName(checkupFile);
        Save();
    }

    public void Remove(string vehicleKey)
    {
        if (Map().Remove(vehicleKey))
            Save();
    }

    /// <summary>La référence d'un véhicule parmi les check-ups enregistrés (null si aucune, ou si le fichier a été supprimé).</summary>
    public HistoryEntry? Find(CheckupReport report, IEnumerable<HistoryEntry> entries)
    {
        if (CheckupComparer.VehicleKey(report) is not { } key || Get(key) is not { } file)
            return null;
        return entries.FirstOrDefault(e => string.Equals(Path.GetFileName(e.Path), file, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsReference(HistoryEntry entry) =>
        CheckupComparer.VehicleKey(entry.Report) is { } key &&
        string.Equals(Get(key), Path.GetFileName(entry.Path), StringComparison.OrdinalIgnoreCase);

    private Dictionary<string, string> Map()
    {
        if (_map is not null)
            return _map;

        try
        {
            _map = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath), Json) ?? []
                : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _map = []; // fichier abîmé : on repart de zéro
        }

        return _map;
    }

    private void Save()
    {
        var folder = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(_map ?? [], Json));
    }
}
