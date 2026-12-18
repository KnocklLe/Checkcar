using System.Globalization;
using CheckCar.Core.Dtc;
using CheckCar.Core.Obd;

namespace CheckCar.Core.Checkup;

/// <summary>
/// Transforme les lectures du check-up en points simples (« Batterie faible », « Codes effacés récemment »…)
/// et en conclusion globale. Les seuils sont volontairement prudents : c'est une aide, pas un diagnostic.
/// </summary>
public static class CheckupAnalyzer
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Distance en dessous de laquelle un effacement des codes est jugé « récent ».</summary>
    public const int RecentClearKm = 100;

    /// <summary>Nombre de démarrages à chaud en dessous duquel un effacement est jugé « récent ».</summary>
    public const int RecentClearWarmUps = 5;

    /// <summary>Complète le rapport avec les appréciations des mesures, les points relevés et la conclusion.</summary>
    public static CheckupReport Analyze(CheckupReport report)
    {
        var measures = report.Measures.Select(m => Assess(m, report.EngineRunning)).ToList();
        report = report with { Measures = measures };

        var findings = new List<CheckupFinding>();
        foreach (var error in report.Errors)
            findings.Add(new(FindingLevel.Warning, "Lecture incomplète", error));

        AddCodeFindings(report, findings);
        AddEcuFindings(report, findings);
        AddReadinessFindings(report, findings);
        AddMode06Findings(report, findings);
        AddBatteryFinding(report, findings);
        AddMeasureFindings(report, measures, findings);

        var ordered = findings.OrderByDescending(f => f.Level).ToList();
        var verdict = ordered.Any(f => f.Level == FindingLevel.Danger) ? CheckupVerdict.Repair
            : ordered.Any(f => f.Level == FindingLevel.Warning) ? CheckupVerdict.Watch
            : CheckupVerdict.Good;

        return report with { Findings = ordered, Verdict = verdict };
    }

    // ------------------------------------------------------------------ codes défaut

    private static void AddCodeFindings(CheckupReport r, List<CheckupFinding> findings)
    {
        if (!r.CodesRead)
            return;

        var stored = r.Codes.Where(c => c.Stored).ToList();
        var pendingOnly = r.Codes.Where(c => c.Pending && !c.Stored).ToList();
        var permanentOnly = r.Codes.Where(c => c.Permanent && !c.Stored && !c.Pending).ToList();

        if (stored.Count > 0)
        {
            var severe = r.MilOn || stored.Any(c => c.Severity == DtcSeverity.High);
            var title = Plural(stored.Count, "code défaut confirmé", "codes défaut confirmés");
            if (r.MilOn)
                title = "Voyant moteur allumé · " + title;
            findings.Add(new(severe ? FindingLevel.Danger : FindingLevel.Warning, title, ListCodes(stored)));
        }
        else if (r.MilOn)
        {
            findings.Add(new(FindingLevel.Danger, "Voyant moteur allumé",
                "Le calculateur signale le voyant allumé sans code confirmé lisible : diagnostic à approfondir."));
        }

        if (pendingOnly.Count > 0)
        {
            findings.Add(new(FindingLevel.Warning, Plural(pendingOnly.Count, "code en attente", "codes en attente"),
                ListCodes(pendingOnly) + ". Défaut vu récemment mais pas encore confirmé : à revérifier après quelques trajets."));
        }

        if (permanentOnly.Count > 0)
        {
            findings.Add(new(FindingLevel.Warning, Plural(permanentOnly.Count, "code permanent", "codes permanents"),
                ListCodes(permanentOnly) + ". Ne s'efface pas avec un outil : le véhicule doit refaire le test avec succès."));
        }

        if (r.Codes.Count == 0 && !r.MilOn)
            findings.Add(new(FindingLevel.Ok, "Aucun code défaut", "Aucun code confirmé, en attente ou permanent."));
    }

    private static string ListCodes(IEnumerable<ReportCode> codes) =>
        string.Join(" ; ", codes.Select(c => $"{c.Code} : {c.Description}"));

    // ------------------------------------------------------------------ autres calculateurs

    /// <summary>
    /// Un point par calculateur qui a des codes (ABS, airbag…). Le moteur et la boîte sont déjà
    /// traités par les codes OBD. Un défaut présent ou confirmé dans un calculateur de sécurité est « à traiter ».
    /// </summary>
    /// <summary>Titre du point ajouté quand aucun calculateur hors moteur et boîte n'a répondu.</summary>
    public const string UnreadSafetyTitle = "ABS, airbags et autres calculateurs non lus";

    private static void AddEcuFindings(CheckupReport r, List<CheckupFinding> findings)
    {
        if (r.AllEcus is not { Available: true } scan)
            return;

        var others = scan.Others;

        // Aucun autre calculateur n'a répondu : ce n'est PAS « sans défaut ». Sur beaucoup de voitures
        // (Volkswagen, Audi, Seat, Skoda d'avant 2013 environ…), l'ABS, les airbags ou le tableau de bord
        // parlent un protocole propre au constructeur (VW TP 2.0, KWP) que ce scan ne sait pas lire.
        if (others.Count == 0)
        {
            findings.Add(new(FindingLevel.Info, UnreadSafetyTitle,
                "Seuls le moteur et la boîte ont répondu au scan. Les autres calculateurs (freinage, airbags, tableau de bord, confort) "
                + "utilisent sans doute un protocole propre au constructeur que CheckCar ne sait pas lire : l'absence de défaut ici ne prouve rien. "
                + "Un voyant ABS ou airbag allumé au tableau de bord reste à faire lire par un outil constructeur."));
            return;
        }

        if (!others.Any(e => e.IsSafety))
            findings.Add(new(FindingLevel.Info, "ABS et airbags non lus",
                "Aucun calculateur de freinage ou d'airbags n'a répondu au scan (protocole propre au constructeur probable) : "
                + "leurs défauts éventuels ne sont pas dans ce rapport."));

        foreach (var ecu in others.Where(e => e.Codes.Count > 0))
        {
            var level = ecu.Level;

            var detail = string.Join(" ; ", ecu.Codes.Select(c => $"{c.Code} : {c.Description} · {c.Status}"));
            detail += level switch
            {
                FindingLevel.Danger when ecu.IsSafety => ". Système de sécurité : à faire contrôler rapidement.",
                FindingLevel.Info => ". Défaut ancien ou pas encore confirmé : à revérifier plus tard.",
                _ => ".",
            };
            findings.Add(new(level, $"{ecu.Name} : {Plural(ecu.Codes.Count, "code défaut", "codes défaut")}", detail));
        }

        var unread = others.Where(e => !e.CodesRead).ToList();
        if (unread.Count > 0)
            findings.Add(new(FindingLevel.Info, Plural(unread.Count, "calculateur non lu", "calculateurs non lus"),
                string.Join(", ", unread.Select(e => e.Name)) + " : a répondu mais n'a pas donné ses codes défaut."));

        var clean = others.Where(e => e.CodesRead && e.Codes.Count == 0).ToList();
        if (clean.Count > 0)
            findings.Add(new(FindingLevel.Ok,
                others.Count == clean.Count ? "Autres calculateurs sans défaut" : Plural(clean.Count, "autre calculateur sans défaut", "autres calculateurs sans défaut"),
                string.Join(", ", clean.Select(e => e.Name)) + "."));
    }

    // ------------------------------------------------------------------ autotests

    private static void AddReadinessFindings(CheckupReport r, List<CheckupFinding> findings)
    {
        if (r.Readiness is not { } rd || rd.Monitors.Count == 0)
            return;

        var incomplete = rd.Monitors.Where(m => !m.Complete).ToList();

        var recentKm = rd.DistanceSinceClearedKm is < RecentClearKm;
        var recentWarmUps = rd.WarmUpsSinceCleared is < RecentClearWarmUps;
        if (incomplete.Count > 0 && (recentKm || recentWarmUps))
        {
            var since = new List<string>();
            if (rd.DistanceSinceClearedKm is { } km) since.Add($"{km.ToString("N0", Fr)} km");
            if (rd.WarmUpsSinceCleared is { } w) since.Add(Plural(w, "démarrage", "démarrages"));
            findings.Add(new(FindingLevel.Warning, "Codes effacés récemment",
                $"Les codes ont été effacés il y a {string.Join(" et ", since)} : un défaut peut être masqué. " +
                "À revérifier après quelques jours de roulage."));
        }

        if (incomplete.Count == 0)
        {
            findings.Add(new(FindingLevel.Ok, "Tous les autotests sont faits",
                $"Les {rd.Monitors.Count} systèmes antipollution surveillés ont été vérifiés par le véhicule."));
        }
        else
        {
            // Un seul test manquant est courant (souvent l'EVAP, qui demande un démarrage à froid).
            findings.Add(new(incomplete.Count == 1 ? FindingLevel.Info : FindingLevel.Warning,
                incomplete.Count == 1 ? "1 autotest pas encore fait" : $"{incomplete.Count} autotests pas encore faits",
                string.Join(", ", incomplete.Select(m => m.Name)) + ". Ils se font en roulant (ville et route)."));
        }
    }

    private static void AddMode06Findings(CheckupReport r, List<CheckupFinding> findings)
    {
        if (r.Mode06 is not { Available: true } m || m.Tests.Count == 0)
            return;

        var failed = m.Tests.Where(t => !t.Passed).ToList();
        if (failed.Count == 0)
        {
            findings.Add(new(FindingLevel.Ok, "Résultats détaillés dans les limites",
                $"{Plural(m.Tests.Count, "résultat contrôlé", "résultats contrôlés")} (mode 06)."));
            return;
        }

        findings.Add(new(FindingLevel.Warning,
            Plural(failed.Count, "résultat hors limites", "résultats hors limites"),
            string.Join(" ; ", failed.Select(t => $"{t.Monitor} : {t.Value} (plage {t.Limits})"))));
    }

    // ------------------------------------------------------------------ batterie et mesures

    private static void AddBatteryFinding(CheckupReport r, List<CheckupFinding> findings)
    {
        if (r.BatteryVoltage is not { } v)
            return;

        // État du moteur connu seulement si le régime a été lu pendant le check-up.
        bool? engineRunning = r.Measures.Any(m => m.Pid == 0x0C) ? r.EngineRunning : null;
        var (level, text) = BatteryAssessment.Assess(v, engineRunning);
        var findingLevel = level switch
        {
            BatteryLevel.Low or BatteryLevel.Overcharge => FindingLevel.Danger,
            BatteryLevel.Weak => FindingLevel.Warning,
            _ => FindingLevel.Ok,
        };
        findings.Add(new(findingLevel, $"Batterie : {v.ToString("0.0", Fr)} V", text + "."));
    }

    /// <summary>Appréciation d'une mesure moteur (température, corrections de richesse).</summary>
    public static ReportMeasure Assess(ReportMeasure m, bool engineRunning)
    {
        if (!engineRunning)
            return m;

        return m.Pid switch
        {
            0x05 => m.Average switch
            {
                > 110 => m with { Level = FindingLevel.Danger, Comment = "Surchauffe" },
                > 104 => m with { Level = FindingLevel.Warning, Comment = "Élevée" },
                < 70 => m with { Level = FindingLevel.Info, Comment = "Moteur pas encore chaud" },
                _ => m with { Level = FindingLevel.Ok, Comment = "Normale" },
            },
            0x07 or 0x09 => Math.Abs(m.Average) switch
            {
                > 20 => m with { Level = FindingLevel.Danger, Comment = TrimComment(m.Average) },
                > 10 => m with { Level = FindingLevel.Warning, Comment = TrimComment(m.Average) },
                _ => m with { Level = FindingLevel.Ok, Comment = "Normale" },
            },
            // Pression différentielle du filtre à particules (diesel), relevée au ralenti pendant le check-up.
            0x7A => m.Average switch
            {
                > 40 => m with { Level = FindingLevel.Warning, Comment = "Élevée au ralenti : filtre chargé ou colmaté" },
                > 20 => m with { Level = FindingLevel.Info, Comment = "Un peu élevée (normal avant une régénération)" },
                < -5 => m with { Level = FindingLevel.Info, Comment = "Négative : capteur ou durites à contrôler" },
                _ => m with { Level = FindingLevel.Ok, Comment = "Normale" },
            },
            _ => m,
        };
    }

    private static string TrimComment(double trim) => trim > 0
        ? "Mélange trop pauvre corrigé"
        : "Mélange trop riche corrigé";

    private static void AddMeasureFindings(CheckupReport r, List<ReportMeasure> measures, List<CheckupFinding> findings)
    {
        if (measures.Count == 0)
            return;

        if (!r.EngineRunning)
        {
            findings.Add(new(FindingLevel.Info, "Moteur arrêté",
                "Démarrez le moteur et relancez le check-up pour contrôler la température et la richesse."));
            return;
        }

        var coolant = measures.FirstOrDefault(m => m.Pid == 0x05);
        if (coolant?.Level is { } cl)
        {
            var (title, detail) = cl switch
            {
                FindingLevel.Danger => ("Surchauffe moteur", "Arrêtez le moteur : vérifiez le liquide de refroidissement, le ventilateur et le thermostat."),
                FindingLevel.Warning => ("Température moteur élevée", "À surveiller : niveau de liquide, ventilateur, radiateur."),
                FindingLevel.Info => ("Moteur pas encore chaud", "Certaines mesures sont plus fiables moteur chaud (après 10 à 15 minutes de route)."),
                _ => ("Température moteur normale", "Le moteur chauffe correctement."),
            };
            findings.Add(new(cl, $"{title} ({coolant.AverageText})", detail));
        }

        var trims = measures.Where(m => m.Pid is 0x07 or 0x09 && m.Level is FindingLevel.Warning or FindingLevel.Danger).ToList();
        foreach (var t in trims)
        {
            var bank = t.Pid == 0x07 ? 1 : 2;
            var detail = t.Average > 0
                ? "Le calculateur ajoute de l'essence en permanence : prise d'air, injecteurs encrassés, pression d'essence faible ou débitmètre à contrôler."
                : "Le calculateur retire de l'essence en permanence : injecteur qui fuit, pression d'essence trop forte ou sonde lambda à contrôler.";
            findings.Add(new(t.Level!.Value, $"Richesse corrigée de {t.AverageText} (rangée {bank})", detail));
        }

        if (trims.Count == 0 && measures.Any(m => m.Pid is 0x07 or 0x09))
            findings.Add(new(FindingLevel.Ok, "Richesse correcte", "Les corrections de mélange restent dans la normale (±10 %)."));

        AddDieselFindings(r, measures, coolant, findings);
    }

    /// <summary>
    /// Filtre à particules : jugé au ralenti moteur chaud s'il est lisible ; sinon, on dit clairement que la voiture
    /// ne donne pas cette mesure par l'OBD standard.
    /// </summary>
    private static void AddDieselFindings(CheckupReport r, List<ReportMeasure> measures, ReportMeasure? coolant, List<CheckupFinding> findings)
    {
        if (r.Readiness is not { Diesel: true })
            return;

        var dpf = measures.FirstOrDefault(m => m.Pid == 0x7A);
        if (dpf is null)
        {
            findings.Add(new(FindingLevel.Info, "Filtre à particules non lisible par l'OBD standard",
                "Cette voiture ne donne pas la pression de son filtre à particules par l'OBD standard. Pour connaître sa charge en suie, " +
                "il faut un outil de la marque (VCDS ou OBDeleven pour VW, Diagbox pour PSA…)."));
            return;
        }

        var idle = measures.FirstOrDefault(m => m.Pid == 0x0C) is { Average: < 1000 };
        if (coolant is not { Average: >= 70 } || !idle || dpf.Level is null)
        {
            findings.Add(new(FindingLevel.Info, $"Filtre à particules : {dpf.AverageText}",
                "À juger moteur chaud (70 °C ou plus) et au ralenti : refaites le check-up dans ces conditions."));
            return;
        }

        findings.Add(dpf.Level switch
        {
            FindingLevel.Warning => new(FindingLevel.Warning, $"Filtre à particules chargé ({dpf.AverageText} au ralenti)",
                "Normal : 3 à 15 mbar au ralenti moteur chaud. Faites un trajet de 20 minutes à plus de 60 km/h pour lancer une régénération, " +
                "puis refaites le check-up ; si la valeur reste haute, faites lire la charge en suie avec un outil de la marque."),
            FindingLevel.Info => new(FindingLevel.Info, $"Filtre à particules un peu chargé ({dpf.AverageText} au ralenti)",
                "Normal juste avant une régénération ; à recontrôler après un long trajet."),
            _ => new(FindingLevel.Ok, $"Filtre à particules normal ({dpf.AverageText} au ralenti)", "Pression différentielle normale au ralenti moteur chaud."),
        });
    }

    private static string Plural(int n, string singular, string plural) =>
        $"{n} {(n > 1 ? plural : singular)}";
}
