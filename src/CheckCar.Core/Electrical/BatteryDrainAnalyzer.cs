using System.Globalization;
using System.Text;
using CheckCar.Core.Checkup;

namespace CheckCar.Core.Electrical;

/// <summary>Niveau de confiance d'une hypothèse (jamais une certitude).</summary>
public enum Confidence
{
    Low,
    Medium,
    High,
}

public enum HypothesisKind
{
    ChargingFault,
    AbnormalDrain,
    AgingBattery,
    Undercharged,
    AccessoryDrain,
    InsufficientData,
}

/// <summary>Une hypothèse : ce qui a été observé, les causes possibles, ce qu'il faut contrôler.</summary>
public sealed record Hypothesis(
    HypothesisKind Kind,
    string Title,
    Confidence Confidence,
    IReadOnlyList<string> Observations,
    IReadOnlyList<string> Causes,
    IReadOnlyList<string> Checks)
{
    public bool HasConfidence => Kind != HypothesisKind.InsufficientData;

    public string ConfidenceText => !HasConfidence
        ? ""
        : Confidence switch
        {
            Confidence.High => "Confiance élevée",
            Confidence.Medium => "Confiance moyenne",
            _ => "Confiance faible",
        };

    /// <summary>Couleur d'alerte : une hypothèse forte sur la recharge ou une fuite est la plus grave.</summary>
    public FindingLevel Level => Kind switch
    {
        HypothesisKind.InsufficientData => FindingLevel.Info,
        HypothesisKind.ChargingFault or HypothesisKind.AbnormalDrain when Confidence == Confidence.High => FindingLevel.Danger,
        HypothesisKind.ChargingFault or HypothesisKind.AbnormalDrain => FindingLevel.Warning,
        _ when Confidence >= Confidence.Medium => FindingLevel.Warning,
        _ => FindingLevel.Info,
    };
}

/// <summary>Vitesse de baisse de la tension pendant une immobilisation.</summary>
public enum DropRate
{
    /// <summary>Pas assez de relevés valides (deux, à 18 h d'écart au moins).</summary>
    Unknown,

    /// <summary>La tension a remonté sans recharge : relevé à vérifier.</summary>
    Rising,

    /// <summary>Baisse plus petite que l'erreur de mesure, et durée trop courte pour conclure.</summary>
    Undetermined,

    /// <summary>Moins de 0,02 V par jour (mesuré ou certain malgré l'erreur de mesure).</summary>
    Slow,

    /// <summary>Pas de baisse mesurable, mais une baisse lente (jusqu'à 0,05 V par jour) reste possible.</summary>
    NotHigh,

    /// <summary>0,02 à 0,05 V par jour : à surveiller.</summary>
    Moderate,

    /// <summary>0,05 V par jour ou plus : forte.</summary>
    High,
}

/// <summary>Une immobilisation : les relevés pris depuis le même dernier trajet (ou la même recharge).</summary>
public sealed record RestPeriod(
    DateTimeOffset? Since,
    IReadOnlyList<VoltageReading> Readings,
    IReadOnlyList<VoltageReading> Valid,
    double? Days,
    double? Drop,
    double Uncertainty,
    DropRate Rate)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Baisse par jour (positive = la tension descend).</summary>
    public double? PerDay => Days is > 0 && Drop is { } d ? d / Days : null;

    public string SinceText => Since is { } s ? BatteryDrainAnalyzer.When(s) : "dernier trajet inconnu";

    public string DaysText => Days is { } d ? BatteryDrainAnalyzer.Duration(d * 24) : "—";

    public string VoltsText => Valid.Count >= 2
        ? $"{BatteryDrainAnalyzer.V(Valid[0].Volts)} → {BatteryDrainAnalyzer.V(Valid[^1].Volts)}"
        : Readings.Count > 0 ? BatteryDrainAnalyzer.V(Readings[^1].Volts) : "—";

    public string PerDayText => Rate switch
    {
        DropRate.Slow or DropRate.Moderate or DropRate.High when PerDay is { } p && Drop > Uncertainty =>
            "−" + p.ToString("0.0##", Fr) + " V/jour",
        DropRate.Slow or DropRate.NotHigh when Days is > 0 =>
            "< " + (Uncertainty / Days.Value).ToString("0.0##", Fr) + " V/jour",
        _ => "—",
    };

    public string RateText => Rate switch
    {
        DropRate.Rising => "Tension remontée : relevé à vérifier",
        DropRate.Undetermined => "Pas de baisse mesurable sur cette durée",
        DropRate.Slow => "Baisse faible (normale)",
        DropRate.NotHigh => "Pas de forte baisse",
        DropRate.Moderate => "Baisse à surveiller",
        DropRate.High => "Forte baisse",
        _ => "Pas assez de relevés",
    };

    public FindingLevel Level => Rate switch
    {
        DropRate.High => FindingLevel.Danger,
        DropRate.Moderate or DropRate.Rising => FindingLevel.Warning,
        DropRate.Slow or DropRate.NotHigh => FindingLevel.Ok,
        _ => FindingLevel.Info,
    };

    /// <summary>Notes des relevés de la période (« dashcam débranchée »…).</summary>
    public string Conditions => string.Join(" · ", Readings
        .Select(r => r.Note?.Trim())
        .Where(n => !string.IsNullOrEmpty(n))
        .Distinct());
}

/// <summary>Résultat de l'analyse du carnet batterie.</summary>
public sealed record DrainAnalysis(
    IReadOnlyList<string> Observations,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<RestPeriod> Periods,
    IReadOnlyList<Hypothesis> Hypotheses,
    IReadOnlyList<string> NextSteps)
{
    public bool IsInsufficient => Hypotheses.Any(h => h.Kind == HypothesisKind.InsufficientData);

    private IEnumerable<Hypothesis> Real => Hypotheses.Where(h => h.Kind != HypothesisKind.InsufficientData);

    public FindingLevel Level => Real.Any()
        ? Real.Max(h => h.Level)
        : IsInsufficient ? FindingLevel.Info : FindingLevel.Ok;

    public string Headline => Real.FirstOrDefault()?.Title
                              ?? (IsInsufficient ? "Données insuffisantes pour conclure" : "Rien d'anormal dans les relevés");

    /// <summary>Bilan à copier (message, garage).</summary>
    public string ToText(string vehicle, DateTimeOffset now)
    {
        var fr = CultureInfo.GetCultureInfo("fr-FR");
        var sb = new StringBuilder();
        sb.AppendLine("Carnet batterie — analyse CheckCar");
        sb.AppendLine(vehicle);
        sb.AppendLine(now.ToLocalTime().ToString("dddd d MMMM yyyy 'à' HH:mm", fr));
        sb.AppendLine();
        sb.AppendLine($"Résumé : {Headline}");
        if (Observations.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Observations (mesures) :");
            foreach (var o in Observations)
                sb.AppendLine("  - " + o);
        }

        foreach (var h in Hypotheses)
        {
            sb.AppendLine();
            sb.AppendLine(h.HasConfidence ? $"Hypothèse : {h.Title} ({h.ConfidenceText.ToLower(fr)})" : h.Title);
            foreach (var o in h.Observations)
                sb.AppendLine("  - " + o);
            if (h.Causes.Count > 0)
                sb.AppendLine("  Causes possibles : " + string.Join(" ; ", h.Causes));
            if (h.Checks.Count > 0)
                sb.AppendLine("  À contrôler : " + string.Join(" ; ", h.Checks));
        }

        if (Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Mesures à prendre avec précaution :");
            foreach (var w in Warnings)
                sb.AppendLine("  - " + w);
        }

        sb.AppendLine();
        sb.AppendLine(BatteryDrainAnalyzer.Limits);
        return sb.ToString();
    }
}

/// <summary>
/// Analyse déterministe du carnet batterie : observations (ce qui est mesuré) puis hypothèses
/// (ce qui est supposé, avec un niveau de confiance). Une tension ne permet jamais de calculer
/// un courant : une fuite n'est « probable » que si l'utilisateur a mesuré le courant lui-même.
/// Seuils usuels d'une batterie 12 V au plomb vers 20 °C, sans valeur propre à un constructeur.
/// </summary>
public static class BatteryDrainAnalyzer
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Repos minimal pour qu'une tension reflète la charge (charge de surface dissipée).</summary>
    public const double MinRestHours = 6;

    /// <summary>Après un chargeur, la charge de surface dure plus longtemps.</summary>
    public const double MinRestAfterChargerHours = 12;

    /// <summary>En dessous : mesure prise juste après avoir roulé, écartée.</summary>
    public const double ShortRestHours = 1;

    /// <summary>Écart minimal entre deux relevés pour calculer une baisse par jour.</summary>
    public const double MinPeriodHours = 18;

    public const double SlowPerDay = 0.02;
    public const double HighPerDay = 0.05;

    /// <summary>Au-dessus : la batterie n'est pas « au repos » (moteur qui tourne ou recharge en cours).</summary>
    public const double EngineRunningVolts = ElectricalAnalyzer.EngineRunningVolts;

    /// <summary>En dessous, au repos : batterie pas pleine (environ 75 %).</summary>
    public const double NotFullVolts = 12.4;

    /// <summary>Repère de batterie très basse (environ 25 %) : démarrage difficile.</summary>
    public const double LowVolts = 12.0;

    /// <summary>Après une recharge complète, une batterie en bon état reste au-dessus.</summary>
    public const double HoldsChargeVolts = 12.5;

    /// <summary>Repère général du courant voiture endormie (à confirmer avec la valeur du constructeur).</summary>
    public const double NormalSleepMilliamps = 50;

    public const double HighSleepMilliamps = 100;

    /// <summary>Temps laissé à la voiture pour s'endormir avant de mesurer le courant.</summary>
    public const double SleepMinutes = 30;

    /// <summary>Décalage d'horloge toléré avant de considérer une date comme « dans le futur ».</summary>
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(10);

    /// <summary>Erreur de mesure sur une différence de tension (même appareil des deux côtés).</summary>
    public static double UncertaintyOf(IEnumerable<VoltageReading> readings)
    {
        var sources = readings.Select(r => r.Source).Distinct().ToList();
        return sources.Count switch
        {
            0 => 0,
            1 when sources[0] == VoltageSource.Multimeter => 0.03,
            1 => 0.15,
            _ => 0.2,
        };
    }

    public const string Limits =
        "Limites : l'adaptateur OBD mesure une tension, jamais un courant ; une tension qui baisse ne prouve pas à elle seule une fuite, " +
        "et une bonne tension ne garantit pas une batterie en bon état. Seuls un test de batterie en atelier et une mesure du courant " +
        "voiture fermée permettent de conclure.";

    public static DrainAnalysis Analyze(BatteryLog log, DateTimeOffset now)
    {
        var observations = new List<string>();
        var warnings = new List<string>();
        var nextSteps = new List<string>();

        // ---------------------------------------------------------- relevés utilisables
        var usable = new List<VoltageReading>();
        foreach (var r in log.Voltages.OrderBy(r => r.Time))
        {
            if (Rejection(r, now) is { } why)
                warnings.Add($"Relevé du {When(r.Time)} ({V(r.Volts)}) écarté : {why}.");
            else
                usable.Add(r);
        }

        foreach (var r in usable.Where(r => r.RestHours < MinRestHours))
        {
            warnings.Add($"Relevé du {When(r.Time)} : seulement {Duration(r.RestHours!.Value)} de repos, la tension peut paraître un peu haute " +
                         "(charge de surface). Il ne sert pas au calcul de la baisse par jour.");
        }

        foreach (var r in usable.Where(r => r.AfterFullCharge && r.RestHours is >= MinRestHours and < MinRestAfterChargerHours))
        {
            warnings.Add($"Relevé du {When(r.Time)} : pris {Duration(r.RestHours!.Value)} après le chargeur. Une batterie qui sort du chargeur " +
                         $"garde une tension un peu haute pendant environ {MinRestAfterChargerHours} heures : ce relevé ne sert pas au calcul de la baisse par jour.");
        }

        var unknownRest = usable.Count(r => r.RestSince is null);
        if (unknownRest > 0)
        {
            warnings.Add(unknownRest == 1
                ? "Un relevé n'indique pas quand la voiture a roulé pour la dernière fois : il ne sert pas au calcul de la baisse par jour."
                : $"{unknownRest} relevés n'indiquent pas quand la voiture a roulé pour la dernière fois : ils ne servent pas au calcul de la baisse par jour.");
        }

        var periods = BuildPeriods(usable);
        var latestCheck = log.ChargingChecks.OrderBy(c => c.Time).LastOrDefault();
        var currents = new List<CurrentReading>();
        foreach (var c in log.Currents.OrderBy(c => c.Time))
        {
            if (!double.IsFinite(c.Milliamps) || c.Milliamps < 0 || c.Milliamps > 50_000)
                warnings.Add($"Courant du {When(c.Time)} écarté : valeur impossible.");
            else if (c.Time > now + FutureTolerance)
                warnings.Add($"Courant du {When(c.Time)} écarté : la date est dans le futur.");
            else
                currents.Add(c);
        }

        var latestCurrent = currents.LastOrDefault();
        var age = log.BatteryAge(now);

        // ---------------------------------------------------------- observations
        var latest = usable.LastOrDefault(IsValidForRate) ?? usable.LastOrDefault(r => r.RestHours >= MinRestHours) ?? usable.LastOrDefault();
        if (latest is not null)
        {
            observations.Add($"Dernier relevé au repos : {V(latest.Volts)} le {When(latest.Time)} ({RestText(latest)}), " +
                             $"soit une batterie {ChargeLevel(latest.Volts)}.");
        }

        if (log.BatteryType == BatteryType.Agm)
        {
            observations.Add("Batterie AGM : sa tension au repos est un peu plus haute (pleine charge vers 12,8 V), " +
                             "les pourcentages indiqués sont donc plutôt optimistes.");
        }

        if (usable.Any(r => r.Source == VoltageSource.Adapter) && log.AdapterOffset == 0)
        {
            nextSteps.Add("Calibrez l'adaptateur avec votre multimètre (onglet « Carnet batterie », carte « Calibrer l'adaptateur ») : sans calibrage, ses tensions peuvent être fausses de 0,1 à 0,2 V.");
        }

        if (age is { } years)
            observations.Add($"Batterie posée vers {log.BatteryYear} : environ {Plural(years, "an")}.");

        if (usable.Any(r => r.TemperatureC <= 0))
        {
            observations.Add("Des relevés ont été pris par temps froid (0 °C ou moins) : la batterie fournit alors moins de courant " +
                             "au démarrage, un démarrage difficile peut venir du froid autant que de la charge.");
        }

        foreach (var p in periods.Where(p => p.Rate != DropRate.Unknown))
            observations.Add(PeriodSentence(p));

        if (Comparison(periods) is { } comparison)
            observations.Add(comparison);

        if (latestCurrent is not null)
            observations.Add(CurrentSentence(latestCurrent));

        if (latestCheck is not null)
            observations.Add(ChargingSentence(latestCheck));

        // ---------------------------------------------------------- hypothèses
        var hypotheses = new List<Hypothesis>();
        var charging = ChargingHypothesis(latestCheck);
        var drain = DrainHypothesis(periods, latestCurrent, log.CapacityAh);
        var under = UnderchargedHypothesis(usable, latestCheck, log.Trips, charging is not null);
        var aging = AgingHypothesis(usable, periods, latestCheck, latestCurrent, latest, age, otherProblem: charging is not null || drain is not null || under is not null);
        var accessory = AccessoryHypothesis(log.Accessories, drain, under);

        foreach (var h in new[] { charging, drain, aging, under, accessory })
        {
            if (h is not null)
                hypotheses.Add(h);
        }

        hypotheses = hypotheses
            .OrderByDescending(h => h.Confidence)
            .ThenBy(h => h.Kind)
            .ToList();

        // ---------------------------------------------------------- données manquantes
        var hasRest = usable.Any(r => r.RestHours >= MinRestHours);
        var hasRate = periods.Any(p => p.Rate is DropRate.Slow or DropRate.NotHigh or DropRate.Moderate or DropRate.High);
        var missing = new List<string>();
        if (!hasRest)
            missing.Add("Un relevé au repos après au moins 6 heures sans rouler (idéalement le matin, voiture fermée).");
        if (!hasRate && latestCurrent is null)
            missing.Add("Au moins deux relevés à 24 heures d'écart ou plus, sans rouler entre les deux : c'est ce qui mesure la baisse par jour.");
        if (latestCheck is null)
            missing.Add("Un contrôle de la charge moteur tournant (test guidé avec l'adaptateur, ou multimètre au ralenti).");
        if (latestCurrent is null)
            missing.Add("Si possible, une mesure du courant voiture fermée au multimètre (onglet « Recherche de fuite »).");

        if (!hasRest || (!hasRate && latestCurrent is null))
        {
            var known = new List<string>();
            if (log.Voltages.Count == 0)
                known.Add("Aucun relevé de tension pour l'instant.");
            else
                known.Add($"{Plural(log.Voltages.Count, "relevé")} de tension, pas encore assez pour mesurer une baisse par jour.");
            hypotheses.Add(new Hypothesis(HypothesisKind.InsufficientData, "Données insuffisantes pour conclure", Confidence.Low,
                known, [], missing));
        }
        else
        {
            nextSteps.AddRange(missing);
        }

        return new DrainAnalysis(observations, warnings, periods, hypotheses, nextSteps);
    }

    // ================================================================== relevés et périodes

    /// <summary>Raison d'écarter un relevé (null = utilisable).</summary>
    public static string? Rejection(VoltageReading r, DateTimeOffset now)
    {
        if (double.IsNaN(r.Volts) || r.Volts < 4 || r.Volts > 20)
            return "valeur impossible pour une batterie 12 V";
        if (r.Time > now + FutureTolerance)
            return "date dans le futur";
        if (r.RestSince is { } since && since > r.Time.AddMinutes(1))
            return "le dernier trajet indiqué est après la mesure";
        if (r.Volts >= EngineRunningVolts)
            return "tension de moteur qui tourne ou de batterie en charge, pas une tension au repos";
        if (r.RestHours < ShortRestHours)
            return "mesure prise moins d'une heure après avoir roulé (tension faussée)";
        return null;
    }

    /// <summary>Regroupe les relevés par immobilisation (même dernier trajet) et calcule la baisse par jour.</summary>
    internal static List<RestPeriod> BuildPeriods(IReadOnlyList<VoltageReading> usable)
    {
        var periods = new List<RestPeriod>();
        var known = usable
            .Where(r => r.RestSince is not null)
            .GroupBy(r => r.RestSince!.Value.UtcTicks / TimeSpan.TicksPerMinute);

        foreach (var group in known)
        {
            var readings = group.OrderBy(r => r.Time).ToList();
            var valid = readings.Where(IsValidForRate).ToList();
            periods.Add(ComputePeriod(readings[0].RestSince, readings, valid));
        }

        // Relevés sans dernier trajet : une ligne chacun, sans calcul.
        foreach (var r in usable.Where(r => r.RestSince is null))
            periods.Add(new RestPeriod(null, [r], [], null, null, UncertaintyOf([r]), DropRate.Unknown));

        return periods.OrderBy(p => p.Readings[0].Time).ToList();
    }

    private static bool IsValidForRate(VoltageReading r) =>
        r.RestHours >= (r.AfterFullCharge ? MinRestAfterChargerHours : MinRestHours);

    internal static RestPeriod ComputePeriod(DateTimeOffset? since, IReadOnlyList<VoltageReading> readings, IReadOnlyList<VoltageReading> valid)
    {
        var uncertainty = UncertaintyOf(valid.Count > 0 ? valid : readings);
        if (valid.Count < 2)
            return new RestPeriod(since, readings, valid, null, null, uncertainty, DropRate.Unknown);

        var t0 = valid[0].Time;
        var xs = valid.Select(r => (r.Time - t0).TotalDays).ToList();
        var span = xs[^1];
        if (span * 24 < MinPeriodHours)
            return new RestPeriod(since, readings, valid, span, null, uncertainty, DropRate.Unknown);

        // Pente par moindres carrés : moins sensible à un relevé un peu à côté.
        var ys = valid.Select(r => r.Volts).ToList();
        var mx = xs.Average();
        var my = ys.Average();
        double num = 0, den = 0;
        for (var i = 0; i < xs.Count; i++)
        {
            num += (xs[i] - mx) * (ys[i] - my);
            den += (xs[i] - mx) * (xs[i] - mx);
        }

        // Arrondis avant de comparer aux seuils : 12,60 → 12,50 V en 2 jours doit donner 0,05 V/jour pile,
        // pas 0,0499999… (l'ordinateur ne représente pas exactement 0,1).
        var slope = den > 0 ? num / den : 0;
        var drop = Math.Round(-slope * span, 4);
        var perDay = Math.Round(drop / span, 6);

        DropRate rate;
        if (drop < -uncertainty)
        {
            rate = DropRate.Rising;
        }
        else if (drop <= uncertainty)
        {
            var bound = uncertainty / span;
            rate = bound < SlowPerDay ? DropRate.Slow : bound < HighPerDay ? DropRate.NotHigh : DropRate.Undetermined;
        }
        else
        {
            rate = perDay < SlowPerDay ? DropRate.Slow : perDay < HighPerDay ? DropRate.Moderate : DropRate.High;
        }

        return new RestPeriod(since, readings, valid, span, drop, uncertainty, rate);
    }

    // ================================================================== hypothèses

    private static Hypothesis? ChargingHypothesis(ChargingCheck? c)
    {
        if (c is null || (c.IdleVolts is null && c.LoadedVolts is null))
            return null;

        var observations = new List<string>();
        int danger = 0, warning = 0;
        if (c.IdleVolts is { } idle)
            Count(ElectricalAnalyzer.IdleFinding(idle, c.LoadedVolts));
        if (c.LoadedVolts is { } loaded)
            Count(ElectricalAnalyzer.LoadedFinding(loaded));

        if (danger + warning == 0)
            return null;

        observations.Insert(0, $"Contrôle de la charge du {When(c.Time)} ({SourceText(c.Source)}).");
        var confidence = danger >= 2 ? Confidence.High : danger == 1 ? Confidence.Medium : Confidence.Low;
        return new Hypothesis(HypothesisKind.ChargingFault, "Recharge potentiellement défectueuse", confidence, observations,
            [
                "Alternateur ou régulateur fatigué",
                "Courroie d'accessoires détendue ou qui patine",
                "Câble, cosse ou masse mal serrés ou oxydés",
                "Sur les voitures récentes, alternateur piloté qui charge peu au ralenti (à confirmer en roulant)",
            ],
            [
                "Mesurer la tension moteur tournant vers 2 000 tr/min : elle doit se tenir entre 13,5 et 14,8 V environ",
                "Vérifier la courroie et le serrage des cosses (batterie, masse moteur, alternateur)",
                "Faire contrôler la charge par un garage (tension et courant de charge)",
            ]);

        void Count(CheckupFinding f)
        {
            if (f.Level == FindingLevel.Danger)
                danger++;
            else if (f.Level == FindingLevel.Warning)
                warning++;
            else
                return;
            observations.Add(f.Title + ".");
        }
    }

    private static Hypothesis? DrainHypothesis(IReadOnlyList<RestPeriod> periods, CurrentReading? current, int? capacityAh)
    {
        var observations = new List<string>();
        Confidence? confidence = null;

        var worst = periods
            .Where(p => p.Rate is DropRate.Moderate or DropRate.High)
            .OrderByDescending(p => p.PerDay)
            .FirstOrDefault();

        var currentNormalAsleep = false;
        if (current is not null)
        {
            var asleep = current.MinutesAfterLocking >= SleepMinutes;
            if (current.Milliamps > HighSleepMilliamps)
            {
                confidence = asleep ? Confidence.High : Confidence.Medium;
                observations.Add(CurrentSentence(current));
            }
            else if (current.Milliamps > NormalSleepMilliamps)
            {
                confidence = asleep ? Confidence.Medium : Confidence.Low;
                observations.Add(CurrentSentence(current));
            }
            else
            {
                currentNormalAsleep = asleep;
            }

            if (current.Milliamps > NormalSleepMilliamps && capacityAh is { } ah && ah > 0)
            {
                var perDayAh = current.Milliamps * 24 / 1000;
                var halfDays = ah * 0.5 / perDayAh;
                observations.Add($"À ce courant, une batterie de {ah} Ah perd environ {perDayAh.ToString("0.0", Fr)} Ah par jour : " +
                                 $"la moitié de sa charge en {halfDays.ToString("0", Fr)} jours environ.");
            }
        }

        if (worst is not null)
        {
            var fromVoltage = worst.Rate == DropRate.High ? Confidence.Medium : Confidence.Low;
            if (currentNormalAsleep)
            {
                fromVoltage = Confidence.Low;
                observations.Add("Le courant mesuré voiture endormie est normal : la baisse vient peut-être de la batterie elle-même " +
                                 "(autodécharge d'une batterie usée) ou d'une fuite qui n'apparaît que par moments.");
            }

            confidence = confidence is { } c && c > fromVoltage ? c : fromVoltage;
            observations.Insert(0, PeriodSentence(worst));
            if (DaysToLow(worst) is { } days)
            {
                observations.Add($"À ce rythme, la batterie descendrait vers {V(LowVolts)} (environ 25 %, démarrage difficile) " +
                                 $"dans {Plural((int)Math.Ceiling(days), "jour")} environ (estimation grossière).");
            }
        }

        if (confidence is not { } level)
            return null;

        var title = level == Confidence.High
            ? "Consommation anormale probable voiture fermée"
            : "Décharge anormale possible pendant l'immobilisation";
        if (current is null)
            observations.Add("Aucun courant mesuré : la baisse de tension seule ne prouve pas une fuite.");

        return new Hypothesis(HypothesisKind.AbnormalDrain, title, level, observations,
            [
                "Un calculateur ou un module qui ne s'endort pas après la fermeture",
                "Un éclairage qui reste allumé (coffre, boîte à gants, plafonnier)",
                "Un équipement ajouté ou laissé branché",
                "Une batterie usée qui se décharge d'elle-même",
                "Un adaptateur OBD laissé dans la prise",
            ],
            DrainChecks(current));
    }

    /// <summary>Vérifications à proposer, selon ce qui a déjà été mesuré.</summary>
    private static List<string> DrainChecks(CurrentReading? current)
    {
        const string scan = "Lancer le scan de tous les calculateurs : des codes « tension trop faible » confirment des décharges profondes";
        if (current is null)
        {
            return
            [
                "Mesurer le courant voiture fermée au multimètre (onglet « Recherche de fuite »)",
                "Si le courant est élevé : retirer les fusibles un par un en surveillant le multimètre pour trouver le circuit",
                scan,
            ];
        }

        var checks = new List<string>();
        if (current.MinutesAfterLocking is not >= SleepMinutes)
            checks.Add($"Refaire la mesure après au moins {SleepMinutes:0} minutes sans ouvrir ni déverrouiller la voiture : avant, elle n'est peut-être pas endormie");
        if (current.Milliamps > NormalSleepMilliamps)
        {
            checks.Add("Chercher le circuit : retirer les fusibles un par un en surveillant le multimètre, et noter celui qui fait chuter le courant");
            checks.Add("Débrancher d'abord les équipements ajoutés (dashcam, alarme, traceur…) et refaire la mesure");
        }
        else
        {
            checks.Add("Refaire la mesure plus tard dans la nuit : certaines consommations n'apparaissent qu'au bout de plusieurs heures");
            checks.Add("Faire tester la batterie (testeur en centre auto) : une batterie usée peut se vider d'elle-même");
        }

        checks.Add(scan);
        return checks;
    }

    private static Hypothesis? UnderchargedHypothesis(IReadOnlyList<VoltageReading> usable, ChargingCheck? check, TripHabit trips, bool chargingSuspect)
    {
        // Le relevé le plus récent pris entre 6 h et 2 jours après un trajet (pas après un chargeur).
        var reading = usable.LastOrDefault(r => !r.AfterFullCharge && r.RestHours is >= MinRestHours and <= 48);
        if (reading is null || reading.Volts >= NotFullVolts)
            return null;

        var observations = new List<string>
        {
            $"Seulement {RestText(reading)} après un trajet, la batterie n'était qu'à {V(reading.Volts)} ({ChargeLevel(reading.Volts)}) : " +
            "elle n'était déjà pas pleine en arrivant.",
        };

        var chargingOk = check?.IdleVolts is >= 13.4 && check.LoadedVolts is null or >= 13.2;
        var confidence = trips == TripHabit.MostlyShort || chargingOk ? Confidence.Medium : Confidence.Low;
        if (trips == TripHabit.MostlyShort)
            observations.Add("Trajets surtout courts : c'est la cause la plus fréquente d'une batterie qui n'est jamais pleine.");
        if (chargingOk)
            observations.Add("La charge moteur tournant a paru correcte : l'alternateur recharge, mais pas assez longtemps ou pas assez.");
        if (chargingSuspect)
            observations.Add("La recharge semble elle-même en défaut : elle peut expliquer cette batterie peu chargée.");

        return new Hypothesis(HypothesisKind.Undercharged, "Batterie insuffisamment chargée", confidence, observations,
            [
                "Petits trajets : l'alternateur n'a pas le temps de rendre ce que le démarrage a pris",
                "Voiture peu utilisée ou souvent garée plusieurs jours",
                "Beaucoup de consommateurs pendant les trajets courts (chauffage, dégivrage, phares)",
                "Recharge défectueuse, ou batterie usée qui accepte mal la charge",
            ],
            [
                "Recharger la batterie une nuit avec un chargeur adapté, puis noter les relevés suivants en cochant « après recharge complète »",
                "Si possible, faire un trajet d'au moins 30 à 45 minutes chaque semaine",
                "Contrôler la charge moteur tournant (test guidé ou multimètre)",
            ]);
    }

    private static Hypothesis? AgingHypothesis(IReadOnlyList<VoltageReading> usable, IReadOnlyList<RestPeriod> periods,
        ChargingCheck? check, CurrentReading? current, VoltageReading? latest, int? age, bool otherProblem)
    {
        var observations = new List<string>();
        var strong = 0;

        var afterCharge = usable.LastOrDefault(r => r.AfterFullCharge && r.RestHours >= MinRestAfterChargerHours);
        if (afterCharge is not null && afterCharge.Volts < HoldsChargeVolts)
        {
            strong++;
            observations.Add($"Même après une recharge complète au chargeur, la batterie n'était qu'à {V(afterCharge.Volts)} " +
                             $"après {RestText(afterCharge)} : une batterie en bon état tient environ 12,6 V.");
        }

        var restBefore = check?.RestVolts ?? latest?.Volts;
        if (check?.CrankMinVolts is { } crank && crank < 9.6 && restBefore >= 12.2)
        {
            strong++;
            observations.Add($"Au démarrage, la tension est tombée à {V(crank)} alors que la batterie était chargée : elle manque de force.");
        }

        var selfDischarge = current is { } c && c.Milliamps <= NormalSleepMilliamps && c.MinutesAfterLocking >= SleepMinutes
                            && periods.Any(p => p.Rate is DropRate.Moderate or DropRate.High);
        if (selfDischarge)
        {
            strong++;
            observations.Add("La tension baisse alors que le courant mesuré voiture endormie est normal : la batterie se décharge peut-être d'elle-même.");
        }

        var old = age >= 5;
        if (old)
            observations.Add($"Batterie d'environ {Plural(age!.Value, "an")} : la durée de vie courante d'une batterie de démarrage est de 4 à 6 ans environ.");

        Confidence confidence;
        if (strong >= 2)
            confidence = Confidence.High;
        else if (strong == 1)
            confidence = Confidence.Medium;
        else if (old && (age >= 6 || otherProblem))
            confidence = Confidence.Low;
        else
            return null;

        return new Hypothesis(HypothesisKind.AgingBattery, "Batterie probablement vieillissante", confidence, observations,
            [
                "Usure normale (perte de capacité avec les années)",
                "Décharges profondes répétées (pannes de batterie, voiture restée longtemps garée)",
                "Batterie mal adaptée (capacité trop faible, type non prévu pour le Stop & Start)",
            ],
            [
                "Faire tester la batterie avec un testeur (conductance ou test de charge), souvent gratuit en centre auto",
                "Lire la date de fabrication sur la batterie",
                "Contrôler le serrage et l'oxydation des cosses",
            ]);
    }

    private static Hypothesis? AccessoryHypothesis(IReadOnlyList<string> accessories, Hypothesis? drain, Hypothesis? under)
    {
        var list = accessories.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).Distinct().ToList();
        if (list.Count == 0 || (drain is null && under is null))
            return null;

        var confidence = drain is { Confidence: >= Confidence.Medium } ? Confidence.Medium : Confidence.Low;
        return new Hypothesis(HypothesisKind.AccessoryDrain, "Équipement ajouté peut-être en cause", confidence,
            [$"Équipements signalés : {string.Join(", ", list)}."],
            [
                "Un équipement branché en permanence (pas coupé avec le contact) consomme même voiture fermée",
                "Un équipement mal installé peut empêcher la voiture de s'endormir",
            ],
            [
                "Débrancher l'équipement (ou retirer son fusible), puis faire une nouvelle série de relevés et comparer la baisse par jour",
                "Avec le multimètre branché en série, débrancher l'équipement et regarder si le courant baisse",
            ]);
    }

    // ================================================================== phrases

    internal static string PeriodSentence(RestPeriod p)
    {
        var head = p.Since is { } s ? $"Repos depuis le {When(s)}" : "Relevé isolé";
        return p.Rate switch
        {
            DropRate.Slow or DropRate.Moderate or DropRate.High when p.Drop > p.Uncertainty =>
                $"{head} : {p.VoltsText} en {p.DaysText}, soit {p.PerDayText} ({p.RateText.ToLower(Fr)}).",
            DropRate.Slow or DropRate.NotHigh =>
                $"{head} : pas de baisse mesurable en {p.DaysText} avec cet appareil ({p.PerDayText}).",
            DropRate.Undetermined =>
                $"{head} : pas de baisse mesurable en {p.DaysText}, mais c'est trop court pour conclure avec cet appareil (précision ±{V(p.Uncertainty)}).",
            DropRate.Rising =>
                $"{head} : la tension a remonté sans recharge ({p.VoltsText}). Vérifiez ces relevés (appareil différent, moteur démarré entre-temps ?).",
            _ => $"{head} : pas assez de relevés pour calculer une baisse.",
        };
    }

    /// <summary>Compare la baisse par jour de deux immobilisations (avant / après un changement).</summary>
    private static string? Comparison(IReadOnlyList<RestPeriod> periods)
    {
        var measured = periods.Where(p => p.PerDay is not null && p.Rate is DropRate.Slow or DropRate.Moderate or DropRate.High or DropRate.NotHigh).ToList();
        if (measured.Count < 2)
            return null;

        var last = measured[^1];
        var worstBefore = measured.Take(measured.Count - 1)
            .Where(p => p.Rate is DropRate.Moderate or DropRate.High)
            .OrderByDescending(p => p.PerDay)
            .FirstOrDefault();
        if (worstBefore is null || last.Rate is DropRate.Moderate or DropRate.High)
            return null;

        var notes = last.Conditions;
        return $"La baisse est passée de {worstBefore.PerDayText} (repos du {worstBefore.SinceText}) à {last.PerDayText} " +
               $"(repos du {last.SinceText}) : un changement entre les deux a peut-être réglé le problème" +
               (string.IsNullOrEmpty(notes) ? "." : $" (notes : {notes}).");
    }

    private static string CurrentSentence(CurrentReading c)
    {
        var when = c.MinutesAfterLocking is { } m ? $", {m.ToString("0", Fr)} min après la fermeture" : "";
        var head = $"Courant mesuré voiture fermée : {c.Milliamps.ToString("0", Fr)} mA ({MethodText(c.Method)}{when})";
        var asleep = c.MinutesAfterLocking >= SleepMinutes;
        var verdict = c.Milliamps switch
        {
            > HighSleepMilliamps => "nettement au-dessus du repère courant (environ 50 mA une fois la voiture endormie)",
            > NormalSleepMilliamps => "un peu au-dessus du repère courant (environ 50 mA) : à comparer avec la valeur du constructeur",
            _ => "dans le repère courant (environ 50 mA ou moins)",
        };
        var sleepNote = asleep ? "" : " La voiture n'était peut-être pas encore endormie : refaites la mesure après 30 minutes à une heure.";
        return $"{head} : {verdict}.{sleepNote}";
    }

    private static string ChargingSentence(ChargingCheck c)
    {
        var parts = new List<string>();
        if (c.IdleVolts is { } idle)
            parts.Add("ralenti " + V(idle));
        if (c.LoadedVolts is { } loaded)
            parts.Add("avec consommateurs " + V(loaded));
        if (c.CrankMinVolts is { } crank)
            parts.Add("démarrage " + V(crank) + " mini");
        return parts.Count == 0
            ? $"Contrôle de la charge du {When(c.Time)} sans mesure moteur tournant."
            : $"Contrôle de la charge du {When(c.Time)} ({SourceText(c.Source)}) : {string.Join(", ", parts)}.";
    }

    private static double? DaysToLow(RestPeriod p)
    {
        if (p.PerDay is not { } perDay || perDay < SlowPerDay || p.Valid.Count == 0)
            return null;
        var last = p.Valid[^1].Volts;
        return last > LowVolts ? (last - LowVolts) / perDay : null;
    }

    /// <summary>« environ 75 % » d'après la tension au repos (état de charge, pas l'état de santé).</summary>
    public static string ChargeLevel(double v) => v switch
    {
        >= 12.6 => "pleine (environ 100 %)",
        >= 12.4 => "chargée à environ 75 %",
        >= 12.2 => "chargée à environ 50 %",
        >= 12.0 => "chargée à environ 25 %",
        _ => "très déchargée",
    };

    private static string RestText(VoltageReading r) => r.RestHours is { } h ? Duration(h) + " de repos" : "repos inconnu";

    private static string SourceText(VoltageSource s) => s == VoltageSource.Multimeter ? "multimètre" : "adaptateur";

    private static string MethodText(CurrentMethod m) => m switch
    {
        CurrentMethod.ClampMeter => "pince ampèremétrique",
        CurrentMethod.ExternalDevice => "appareil de mesure",
        _ => "multimètre",
    };

    public static string V(double v) => v.ToString("0.0#", Fr) + " V";

    public static string When(DateTimeOffset t) => t.ToLocalTime().ToString("ddd d MMM 'à' HH:mm", Fr);

    /// <summary>« 14 h », « 2 jours et 3 h ».</summary>
    public static string Duration(double hours)
    {
        if (hours < 1)
            return $"{Math.Max(0, Math.Round(hours * 60)).ToString("0", Fr)} min";
        if (hours < 36)
            return $"{Math.Round(hours).ToString("0", Fr)} h";
        var days = (int)(hours / 24);
        var rest = (int)Math.Round(hours - days * 24);
        if (rest == 24)
        {
            days++;
            rest = 0;
        }

        return rest == 0 ? Plural(days, "jour") : $"{Plural(days, "jour")} et {rest} h";
    }

    private static string Plural(int n, string word) => n > 1 ? $"{n} {word}s" : $"{n} {word}";
}
