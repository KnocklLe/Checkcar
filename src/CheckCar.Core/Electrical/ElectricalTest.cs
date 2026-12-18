using System.Diagnostics;
using System.Globalization;
using System.Text;
using CheckCar.Core.Checkup;

namespace CheckCar.Core.Electrical;

/// <summary>Une mesure de tension (secondes depuis le début de l'étape, volts).</summary>
public readonly record struct VoltageSample(double Seconds, double Volts);

/// <summary>Mesure à tension stable (batterie au repos, ralenti, consommateurs allumés).</summary>
public sealed record SteadyMeasurement(IReadOnlyList<VoltageSample> Samples)
{
    public double Average => Samples.Average(s => s.Volts);

    public double Min => Samples.Min(s => s.Volts);

    public double Max => Samples.Max(s => s.Volts);
}

/// <summary>Ce qui s'est passé pendant l'étape « démarrage ».</summary>
public enum CrankOutcome
{
    /// <summary>La tension a chuté (démarreur) puis est montée au-dessus de 13 V (moteur lancé, alternateur qui charge).</summary>
    Started,

    /// <summary>La tension a chuté puis est remontée, mais jamais au-dessus de 13 V : moteur pas parti, ou alternateur qui ne charge pas.</summary>
    DippedNoCharge,

    /// <summary>Tension de charge dès le début : le moteur tournait déjà.</summary>
    AlreadyRunning,

    /// <summary>Aucune chute de tension pendant le temps d'attente.</summary>
    NoStart,

    /// <summary>L'adaptateur a cessé de répondre (souvent pendant une forte chute de tension).</summary>
    Interrupted,
}

/// <summary>Mesure pendant le démarrage : tension la plus basse et durée de rotation du démarreur.</summary>
public sealed record CrankMeasurement(CrankOutcome Outcome, IReadOnlyList<VoltageSample> Samples, double? MinVolts, double? CrankSeconds)
{
    /// <summary>Mesures par seconde : peu de mesures = la vraie chute a pu passer entre deux.</summary>
    public double SamplesPerSecond => Samples.Count < 2 || Samples[^1].Seconds <= Samples[0].Seconds
        ? 0
        : (Samples.Count - 1) / (Samples[^1].Seconds - Samples[0].Seconds);

    public bool HasMinimum => MinVolts is not null && Outcome is CrankOutcome.Started or CrankOutcome.DippedNoCharge;
}

/// <summary>Les quatre mesures du test (null = étape passée).</summary>
public sealed record ElectricalMeasurements
{
    public SteadyMeasurement? Rest { get; init; }

    public CrankMeasurement? Crank { get; init; }

    public SteadyMeasurement? Idle { get; init; }

    public SteadyMeasurement? Loaded { get; init; }
}

/// <summary>
/// Mesures du test batterie / démarrage / alternateur. La tension est lue par l'adaptateur
/// (« AT RV », broche 16 de la prise OBD, reliée en direct à la batterie), même contact coupé.
/// </summary>
public sealed class ElectricalTestRunner(Func<CancellationToken, Task<double?>> readVoltage)
{
    /// <summary>Au-dessus : l'alternateur charge, le moteur tourne.</summary>
    public const double ChargingVolts = 13.0;

    /// <summary>Pause entre deux mesures stables.</summary>
    public TimeSpan SteadyInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Nombre minimal de mesures d'une étape stable, quelle que soit sa durée.</summary>
    public int MinSteadySamples { get; init; } = 3;

    /// <summary>Temps laissé pour démarrer.</summary>
    public TimeSpan CrankTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Pause entre deux mesures pendant le démarrage (zéro = aussi vite que l'adaptateur répond).</summary>
    public TimeSpan CrankInterval { get; init; } = TimeSpan.Zero;

    /// <summary>Après le démarreur, temps laissé à la tension pour monter au-dessus de 13 V.</summary>
    public TimeSpan ChargeWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Chute minimale (sous la tension de départ) pour reconnaître le démarreur. Les bougies de préchauffage
    /// d'un diesel (40 à 60 A), le ventilateur ou les phares font baisser la tension de quelques dixièmes seulement ;
    /// le démarreur (150 à 400 A) la fait tomber de plus d'un volt.
    /// </summary>
    public const double CrankDropVolts = 1.2;

    /// <summary>En dessous, c'est forcément le démarreur (ou une batterie à bout).</summary>
    public const double CrankFloorVolts = 10.8;

    /// <summary>Mesure moyenne pendant <paramref name="duration"/>. Null si l'adaptateur ne donne aucune tension.</summary>
    public async Task<SteadyMeasurement?> MeasureSteadyAsync(TimeSpan duration, Action<VoltageSample>? onSample = null,
        CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        var samples = new List<VoltageSample>();
        var misses = 0;
        while (clock.Elapsed < duration || samples.Count < MinSteadySamples)
        {
            var volts = await TryReadAsync(ct).ConfigureAwait(false);
            if (volts is { } v)
            {
                var sample = new VoltageSample(clock.Elapsed.TotalSeconds, v);
                samples.Add(sample);
                onSample?.Invoke(sample);
            }
            else if ((++misses >= 5 && samples.Count == 0) || misses >= 10)
            {
                break;
            }

            if (SteadyInterval > TimeSpan.Zero)
                await Task.Delay(SteadyInterval, ct).ConfigureAwait(false);
        }

        return samples.Count == 0 ? null : new SteadyMeasurement(samples);
    }

    /// <summary>
    /// Écoute la tension pendant que l'utilisateur démarre : repère la chute due au démarreur,
    /// sa fin, puis la montée de la tension de charge.
    /// </summary>
    /// <param name="restVolts">Tension au repos mesurée juste avant (sinon : la première mesure).</param>
    public async Task<CrankMeasurement> MeasureCrankingAsync(double? restVolts, Action<VoltageSample>? onSample = null,
        CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        var samples = new List<VoltageSample>();
        var baseline = restVolts;
        double? dipAt = null, recoveredAt = null, dipMin = null;
        int misses = 0, charging = 0;

        while (clock.Elapsed < CrankTimeout)
        {
            var volts = await TryReadAsync(ct).ConfigureAwait(false);
            var t = clock.Elapsed.TotalSeconds;

            if (volts is not { } v)
            {
                // Pas de réponse pendant ou juste avant le démarrage : l'adaptateur s'est sans doute éteint.
                if (++misses >= 3)
                    return Result(CrankOutcome.Interrupted);
                continue;
            }

            misses = 0;
            var sample = new VoltageSample(t, v);
            samples.Add(sample);
            onSample?.Invoke(sample);
            baseline ??= v;

            if (dipAt is null)
            {
                if (v < baseline - 0.6 || v < 11.0)
                {
                    dipAt = t;
                    dipMin = v;
                }
                else if (v >= ChargingVolts + 0.2 && samples.Count >= 3 && samples.All(s => s.Volts >= ChargingVolts))
                {
                    return Result(CrankOutcome.AlreadyRunning);
                }
            }
            else
            {
                dipMin = Math.Min(dipMin ?? v, v);
                if (recoveredAt is null && (v >= baseline - 0.3 || v >= ChargingVolts))
                    recoveredAt = t;

                charging = v >= ChargingVolts ? charging + 1 : 0;
                if (charging >= 2)
                    return Result(CrankOutcome.Started);

                if (recoveredAt is { } r && t - r >= ChargeWait.TotalSeconds)
                {
                    if (dipMin < baseline - CrankDropVolts || dipMin < CrankFloorVolts)
                        return Result(CrankOutcome.DippedNoCharge);

                    // Petite baisse puis remontée, sans charge : préchauffage du diesel (voyant spirale),
                    // ventilateur ou phares, pas le démarreur. On continue d'attendre le vrai démarrage.
                    dipAt = recoveredAt = dipMin = null;
                    charging = 0;
                }
            }

            if (CrankInterval > TimeSpan.Zero)
                await Task.Delay(CrankInterval, ct).ConfigureAwait(false);
        }

        return Result(dipAt is null ? CrankOutcome.NoStart : CrankOutcome.DippedNoCharge);

        CrankMeasurement Result(CrankOutcome outcome)
        {
            double? min = samples.Count == 0 ? null : samples.Min(s => s.Volts);
            double? crank = dipAt is { } d && recoveredAt is { } r ? r - d : null;
            return new CrankMeasurement(outcome, samples, min, crank);
        }
    }

    private async Task<double?> TryReadAsync(CancellationToken ct)
    {
        try
        {
            var volts = await readVoltage(ct).ConfigureAwait(false);
            return volts is >= 4 and <= 20 ? volts : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}

/// <summary>Résultat du test : un point par mesure, en langage simple, et un verdict.</summary>
public sealed record ElectricalReport(IReadOnlyList<CheckupFinding> Findings, ElectricalMeasurements Measurements)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Verdict : le point le plus grave ; une simple remarque (Info) ne l'assombrit pas.</summary>
    public FindingLevel Level => Findings.Count == 0
        ? FindingLevel.Info
        : Findings.Max(f => f.Level) is var worst and >= FindingLevel.Warning ? worst : FindingLevel.Ok;

    public bool IsEmpty => Measurements.Rest is null && Measurements.Crank is null
                           && Measurements.Idle is null && Measurements.Loaded is null;

    public string Title => IsEmpty
        ? "Aucune mesure"
        : Level switch
        {
            FindingLevel.Danger => "À faire contrôler",
            FindingLevel.Warning => "Points à surveiller",
            _ when Missing.Count > 0 => "Rien d'anormal sur ce qui a été mesuré",
            _ => "Batterie et charge en bon état",
        };

    /// <summary>Étapes passées ou sans résultat (« ralenti », « consommateurs »…).</summary>
    public IReadOnlyList<string> Missing
    {
        get
        {
            var m = Measurements;
            var missing = new List<string>();
            if (m.Rest is null)
                missing.Add("batterie au repos");
            if (m.Crank is not { HasMinimum: true })
                missing.Add("démarrage");
            if (m.Idle is null)
                missing.Add("ralenti");
            if (m.Loaded is null)
                missing.Add("consommateurs");
            return missing;
        }
    }

    /// <summary>« Batterie 12,5 V · démarrage 10,2 V mini · ralenti 14,1 V · consommateurs 13,8 V ».</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            var m = Measurements;
            if (m.Rest is { } rest)
                parts.Add("batterie " + Volts(rest.Average));
            if (m.Crank is { HasMinimum: true, MinVolts: { } min })
                parts.Add("démarrage " + Volts(min) + " mini");
            if (m.Idle is { } idle)
                parts.Add("ralenti " + Volts(idle.Average));
            if (m.Loaded is { } loaded)
                parts.Add("consommateurs " + Volts(loaded.Average));
            if (parts.Count == 0)
                return "Aucune mesure.";
            if (Missing.Count > 0)
                parts.Add("non mesuré : " + string.Join(", ", Missing));
            var text = string.Join(" · ", parts);
            return char.ToUpper(text[0], Fr) + text[1..];
        }
    }

    /// <summary>Bilan à copier (message, devis…).</summary>
    public string ToText(string? vehicle = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Test batterie, démarrage et alternateur — CheckCar");
        if (!string.IsNullOrWhiteSpace(vehicle))
            sb.AppendLine(vehicle);
        sb.AppendLine(DateTime.Now.ToString("dddd d MMMM yyyy 'à' HH:mm", Fr));
        sb.AppendLine();
        sb.AppendLine($"Verdict : {Title}");
        sb.AppendLine(Summary);
        sb.AppendLine();
        foreach (var f in Findings)
        {
            sb.AppendLine($"[{f.LevelText}] {f.Title}");
            if (!string.IsNullOrWhiteSpace(f.Detail))
                sb.AppendLine("    " + f.Detail);
        }

        sb.AppendLine();
        sb.AppendLine("Mesures de tension par l'adaptateur OBD : elles ne remplacent pas un test de batterie en atelier.");
        return sb.ToString();
    }

    internal static string Volts(double v) => v.ToString("0.0#", Fr) + " V";
}

/// <summary>Interprétation des mesures (seuils usuels pour une batterie 12 V au plomb, vers 20 °C).</summary>
public static class ElectricalAnalyzer
{
    public static ElectricalReport Analyze(ElectricalMeasurements m)
    {
        var findings = new List<CheckupFinding>();
        if (m.Rest is { } rest)
            findings.Add(RestFinding(rest.Average));
        if (m.Crank is { } crank)
            findings.AddRange(CrankFindings(crank));
        if (m.Idle is { } idle)
            findings.Add(IdleFinding(idle.Average, m.Loaded?.Average));
        if (m.Loaded is { } loaded)
            findings.Add(LoadedFinding(loaded.Average));
        return new ElectricalReport(findings, m);
    }

    /// <summary>Au-dessus, le moteur tourne sans doute : la mesure « au repos » n'a pas de sens.</summary>
    public const double EngineRunningVolts = 13.2;

    private static string V(double v) => ElectricalReport.Volts(v);

    internal static CheckupFinding RestFinding(double v) => v switch
    {
        >= EngineRunningVolts => new(FindingLevel.Info, $"Batterie au repos : tension trop élevée ({V(v)})",
            "Le moteur tournait sans doute encore, ou la voiture vient de rouler. Coupez le moteur, allumez les phares 30 secondes, éteignez-les, puis refaites la mesure."),
        >= 12.6 => new(FindingLevel.Ok, $"Batterie bien chargée ({V(v)}, environ 100 %)",
            v >= 12.8
                ? "Si la voiture vient de rouler, la batterie peut paraître plus chargée qu'en réalité pendant quelques heures."
                : "Tension normale d'une batterie pleine, moteur arrêté."),
        >= 12.4 => new(FindingLevel.Ok, $"Batterie correctement chargée ({V(v)}, environ 75 %)",
            "Un trajet d'une demi-heure ou une nuit sur un chargeur la complétera."),
        >= 12.2 => new(FindingLevel.Warning, $"Batterie à moitié chargée ({V(v)}, environ 50 %)",
            "À recharger (long trajet ou chargeur). Si elle redescend vite après la recharge, faites-la tester : elle s'use."),
        >= 12.0 => new(FindingLevel.Warning, $"Batterie faible ({V(v)}, environ 25 %)",
            "Rechargez-la avec un chargeur, puis faites-la tester. Une batterie souvent déchargée s'abîme vite."),
        _ => new(FindingLevel.Danger, $"Batterie déchargée ou défaillante ({V(v)})",
            "Risque de panne au démarrage. Rechargez-la puis faites-la tester (souvent gratuit en centre auto). Si elle se vide sans raison, une consommation à l'arrêt est possible."),
    };

    internal static IEnumerable<CheckupFinding> CrankFindings(CrankMeasurement c)
    {
        switch (c.Outcome)
        {
            case CrankOutcome.AlreadyRunning:
                yield return new(FindingLevel.Info, "Démarrage non mesuré : le moteur tournait déjà",
                    "Coupez le moteur, puis refaites l'étape avant de démarrer.");
                yield break;
            case CrankOutcome.NoStart:
                yield return new(FindingLevel.Info, "Démarrage non mesuré : aucun démarrage détecté",
                    "La tension n'a pas chuté pendant l'attente. Refaites l'étape et démarrez dès que CheckCar vous le demande.");
                yield break;
            case CrankOutcome.Interrupted:
                yield return new(FindingLevel.Warning, "Démarrage : l'adaptateur a cessé de répondre",
                    "Cela arrive quand la tension chute beaucoup au démarrage, ou avec certains adaptateurs sensibles. Reconnectez-vous et refaites l'étape ; si ça se reproduit, faites tester la batterie.");
                yield break;
        }

        if (c.MinVolts is not { } min)
            yield break;

        var fewSamples = c.SamplesPerSecond is > 0 and < 4
            ? " Mesures peu nombreuses (adaptateur lent) : la vraie chute a pu être un peu plus forte."
            : "";
        yield return min switch
        {
            >= 10.0 => new(FindingLevel.Ok, $"Démarrage : tension correcte ({V(min)} au plus bas)",
                "La batterie fournit assez de courant au démarreur." + fewSamples),
            >= 9.6 => new(FindingLevel.Warning, $"Démarrage : tension juste ({V(min)} au plus bas)",
                "La batterie commence à fatiguer, surtout si le moteur était chaud et qu'il fait doux. Faites-la tester avant l'hiver." + fewSamples),
            _ => new(FindingLevel.Danger, $"Démarrage : forte chute de tension ({V(min)} au plus bas)",
                "Batterie usée ou mal chargée, cosses oxydées ou desserrées, ou démarreur qui force. Rechargez la batterie et refaites le test ; si le résultat reste mauvais, faites tester batterie et démarreur." + fewSamples),
        };

        if (c.Outcome == CrankOutcome.Started && c.CrankSeconds is > 3)
        {
            yield return new(FindingLevel.Info, $"Démarrage long ({c.CrankSeconds.Value.ToString("0.0", CultureInfo.GetCultureInfo("fr-FR"))} s)",
                "Le démarreur a tourné longtemps avant que le moteur parte. Pas forcément électrique : préchauffage (diesel), injection, capteurs. À surveiller si ça s'aggrave.");
        }
        else if (c.Outcome == CrankOutcome.DippedNoCharge)
        {
            yield return new(FindingLevel.Warning, "Après le démarrage, la tension n'est pas montée",
                "Soit le moteur n'a pas démarré, soit l'alternateur ne charge pas. Si le moteur tourne, regardez l'étape « alternateur ».");
        }
    }

    /// <summary>Gravité d'une tension de charge au ralenti (couleur des listes).</summary>
    public static FindingLevel IdleFindingLevel(double v, double? loaded) => IdleFinding(v, loaded).Level;

    /// <summary>Gravité d'une tension de charge avec les consommateurs allumés.</summary>
    public static FindingLevel LoadedFindingLevel(double v) => LoadedFinding(v).Level;

    internal static CheckupFinding IdleFinding(double v, double? loaded) => v switch
    {
        > 15.2 => new(FindingLevel.Danger, $"Alternateur : surcharge ({V(v)})",
            "Une tension trop élevée abîme la batterie et l'électronique. Faites contrôler le régulateur de l'alternateur."),
        > 14.9 => new(FindingLevel.Warning, $"Alternateur : tension un peu élevée ({V(v)})",
            "Normal un court moment sur certaines voitures récentes (recharge pilotée, batterie AGM). Si ça dure, faites contrôler le régulateur."),
        >= 13.4 => new(FindingLevel.Ok, $"Alternateur : charge correcte ({V(v)})",
            "L'alternateur recharge la batterie au ralenti."),
        >= 12.8 when loaded is >= 13.2 => new(FindingLevel.Info, $"Alternateur : charge réduite au ralenti ({V(v)})",
            "La tension remonte quand on allume des consommateurs : c'est le fonctionnement normal d'un alternateur piloté (voitures récentes, Stop & Start)."),
        >= 12.8 => new(FindingLevel.Warning, $"Alternateur : charge faible ({V(v)})",
            "Sur les voitures récentes (Stop & Start), la charge baisse exprès quand la batterie est pleine : regardez le résultat avec les consommateurs. Sinon : courroie qui patine, alternateur fatigué ou mauvaise connexion."),
        _ => new(FindingLevel.Danger, $"L'alternateur ne charge pas ({V(v)})",
            "Vérifiez que le moteur tourne bien. Si oui, la voiture roule sur sa batterie, qui va se vider : faites contrôler l'alternateur, sa courroie et ses câbles (voyant batterie allumé ?)."),
    };

    internal static CheckupFinding LoadedFinding(double v) => v switch
    {
        > 15.2 => new(FindingLevel.Danger, $"Surcharge avec les consommateurs ({V(v)})",
            "Une tension trop élevée abîme la batterie et l'électronique. Faites contrôler le régulateur de l'alternateur."),
        >= 13.2 => new(FindingLevel.Ok, $"Charge tenue avec les consommateurs ({V(v)})",
            "L'alternateur alimente phares et chauffage tout en rechargeant la batterie."),
        >= 12.8 => new(FindingLevel.Warning, $"Charge juste avec les consommateurs ({V(v)})",
            "L'alternateur peine à tout alimenter au ralenti. Normal si la batterie était très déchargée ; sinon faites contrôler l'alternateur et sa courroie."),
        _ => new(FindingLevel.Danger, $"L'alternateur ne suit pas avec les consommateurs ({V(v)})",
            "La batterie se vide dès qu'on allume phares et chauffage. Faites contrôler l'alternateur, sa courroie et ses connexions."),
    };
}
