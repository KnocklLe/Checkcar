using System.Globalization;
using CheckCar.Core.Checkup;

namespace CheckCar.Core.Live;

/// <summary>Un point relevé par l'analyse d'un trajet.</summary>
/// <param name="Topic">Système concerné (« Refroidissement », « Charge »…).</param>
public sealed record TripFinding(FindingLevel Level, string Topic, string Title, string Detail)
{
    public string LevelText => Level switch
    {
        FindingLevel.Danger => "À traiter",
        FindingLevel.Warning => "À surveiller",
        FindingLevel.Info => "Info",
        _ => "OK",
    };
}

/// <summary>Résultat de l'analyse automatique d'un trajet enregistré.</summary>
public sealed record TripDiagnosis
{
    public IReadOnlyList<TripFinding> Findings { get; init; } = [];

    /// <summary>Contrôles non faits, avec la raison (mesure absente, trajet trop court…).</summary>
    public IReadOnlyList<string> NotChecked { get; init; } = [];

    /// <summary>Moteur diesel (d'après le calculateur ou les mesures du trajet) ; null si inconnu.</summary>
    public bool? Diesel { get; init; }

    /// <summary>Le point le plus grave ; null si rien n'a pu être contrôlé.</summary>
    public FindingLevel? Level => Findings.Count == 0 ? null : Findings.Max(f => f.Level);

    public string Title => Level switch
    {
        FindingLevel.Danger => "Problème détecté pendant le trajet",
        FindingLevel.Warning => "Points à vérifier",
        FindingLevel.Info => "Rien de grave, quelques remarques",
        FindingLevel.Ok => "Rien d'anormal sur ce trajet",
        _ => "Analyse impossible",
    };
}

/// <summary>
/// Analyse un trajet enregistré : montée en température, charge, richesse, catalyseur, turbo,
/// filtre à particules, vanne EGR et ralenti. Chaque contrôle n'est fait que si les mesures
/// nécessaires ont été enregistrées ; sinon il est listé dans <see cref="TripDiagnosis.NotChecked"/>.
/// Les seuils sont des ordres de grandeur prudents (ils varient d'un moteur à l'autre) : une aide, pas un verdict.
/// </summary>
public static class TripAnalyzer
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public const string TopicCooling = "Refroidissement";
    public const string TopicCharging = "Charge";
    public const string TopicMixture = "Richesse";
    public const string TopicCatalyst = "Catalyseur";
    public const string TopicBoost = "Turbo";
    public const string TopicDpf = "Filtre à particules";
    public const string TopicEgr = "Vanne EGR";
    public const string TopicIdle = "Ralenti";

    /// <summary>Durée minimale d'un trajet analysable.</summary>
    public const double MinDurationSeconds = 120;

    /// <summary>Cadence minimale des sondes lambda pour juger le catalyseur (relevés par seconde).</summary>
    public const double MinCatalystRate = 3;

    /// <summary>Mesures conseillées pour l'analyse d'un trajet (celles que la voiture donne seront cochées).</summary>
    public static IReadOnlyList<byte> RecommendedPids { get; } =
        [0x0C, 0x0D, 0x05, 0x46, 0x42, 0x04, 0x49, 0x0B, 0x33, 0x10, 0x06, 0x07, 0x08, 0x09, 0x2C, 0x2D, 0x7A, 0x7C, 0x70];

    /// <summary>
    /// Mesures du test du catalyseur : peu nombreuses pour être lues assez vite
    /// (la sonde amont bascule une à deux fois par seconde).
    /// </summary>
    public static IReadOnlyList<byte> CatalystPids { get; } = [0x0C, 0x0D, 0x05, 0x14, 0x15];

    public static TripDiagnosis Analyze(TripRecording trip)
    {
        // Durée calculée sur tous les relevés (ils peuvent être dans le désordre dans un fichier modifié à la main).
        var span = trip.Samples.Count < 2 ? 0 : trip.Samples.Max(s => s.Seconds) - trip.Samples.Min(s => s.Seconds);
        if (trip.Samples.Count < 10 || span < MinDurationSeconds)
        {
            return new TripDiagnosis
            {
                Diesel = trip.Diesel,
                NotChecked = ["Trajet trop court : il faut au moins 2 minutes d'enregistrement pour l'analyser."],
            };
        }

        var d = new TripData(trip);
        var diesel = trip.Diesel ?? (PidRegistry.DieselPids.Any(d.Has) ? true : null);
        var findings = new List<TripFinding>();
        var notChecked = new List<string>();
        if (!d.Has(0x0C))
            notChecked.Add("Régime moteur non enregistré : la plupart des contrôles en ont besoin, enregistrez-le aussi.");

        Cooling(d, diesel, findings, notChecked);
        Charging(d, findings, notChecked);
        Mixture(d, diesel, findings, notChecked);
        Catalyst(d, diesel, findings, notChecked);
        Boost(d, diesel, findings, notChecked);
        Dpf(d, diesel, findings, notChecked);
        Egr(d, diesel, findings, notChecked);
        Idle(d, diesel, findings, notChecked);

        return new TripDiagnosis
        {
            Diesel = diesel,
            Findings = findings.OrderByDescending(f => f.Level).ToList(),
            NotChecked = notChecked,
        };
    }

    // ----- Refroidissement -----

    private static void Cooling(TripData d, bool? diesel, List<TripFinding> f, List<string> nc)
    {
        if (!d.Has(0x05))
        {
            nc.Add("Refroidissement : enregistrez la température du liquide de refroidissement.");
            return;
        }

        var peak = d.Max(0x05, d.Running) ?? d.Max(0x05, _ => true)!.Value;
        var warnLimit = diesel == true ? 105 : 108;
        if (d.LongestRun(k => d[0x05, k] >= 112) >= 10 || peak >= 115)
        {
            f.Add(new(FindingLevel.Danger, TopicCooling, $"Surchauffe moteur (jusqu'à {Deg(peak)})",
                "Arrêtez-vous dès que possible et laissez refroidir. Vérifiez moteur froid le niveau de liquide, " +
                "puis le ventilateur, la pompe à eau et le radiateur."));
        }
        else if (d.LongestRun(k => d[0x05, k] >= warnLimit) >= 20)
        {
            f.Add(new(FindingLevel.Warning, TopicCooling, $"Température moteur élevée (jusqu'à {Deg(peak)})",
                diesel == true
                    ? "Sur un diesel, plus de 105 °C pendant un moment est suspect : niveau de liquide, ventilateur, radiateur."
                    : "Au-delà de 108 °C : vérifiez le niveau de liquide, le ventilateur et le radiateur. " +
                      "Certains moteurs essence à thermostat piloté tournent volontairement vers 105 °C."));
        }

        var start = d.First(0x05);
        var runMinutes = d.Duration(d.Running) / 60;
        var ambient = d.Median(0x46, _ => true);
        var limit = (diesel == false ? 12 : 16) + (ambient < 5 ? 5 : 0);
        var stuckOpen = false;

        if (start is null or >= 50)
        {
            nc.Add("Montée en température : le moteur était déjà chaud au départ " +
                   "(enregistrez un trajet moteur froid, après plusieurs heures d'arrêt).");
        }
        else if (d.FirstIndex(k => d[0x05, k] >= 75) is { } reached)
        {
            var minutes = d.Duration(k => k <= reached && d.Running(k)) / 60;
            f.Add(minutes <= limit
                ? new(FindingLevel.Ok, TopicCooling, "Montée en température normale",
                    $"75 °C atteints en {Minutes(minutes)} moteur tournant.")
                : new(FindingLevel.Info, TopicCooling, "Montée en température lente",
                    $"75 °C atteints en {Minutes(minutes)} (attendu : moins de {limit} min). " +
                    "Normal par grand froid ou avec beaucoup de ralenti ; si c'est fréquent, faites contrôler le thermostat."));
        }
        else
        {
            var enoughDriving = d.Has(0x0D)
                ? d.Duration(k => d.Running(k) && d[0x0D, k] > 40) >= 5 * 60
                : runMinutes >= limit + 5;
            if (runMinutes >= limit && enoughDriving)
            {
                stuckOpen = true;
                f.Add(new(FindingLevel.Warning, TopicCooling, "Le moteur ne chauffe pas assez",
                    $"Seulement {Deg(peak)} après {Minutes(runMinutes)} de route. Thermostat probablement bloqué ouvert " +
                    "(ou sonde de température à contrôler). Un moteur trop froid consomme et s'use davantage" +
                    (diesel == true ? ", et il empêche la régénération du filtre à particules." : ".")));
            }
            else
            {
                nc.Add($"Montée en température : trajet trop court ({Minutes(runMinutes)} moteur tournant) pour conclure, " +
                       "le moteur n'avait pas encore atteint 75 °C.");
            }
        }

        // Température qui retombe en roulant : thermostat resté ouvert (marche même sans départ à froid).
        if (!stuckOpen && d.FirstIndex(k => d[0x05, k] >= 82) is { } hot)
        {
            bool Cruising(int k) => d.Has(0x0D) ? d[0x0D, k] > 50 && d[0x0C, k] is not < 1200 : d[0x0C, k] > 1500;
            var cold = d.LongestRun(k => k > hot && d[0x05, k] < 73 && Cruising(k));
            if (cold >= 60)
            {
                var low = d.Min(0x05, k => k > hot) ?? 0;
                f.Add(new(FindingLevel.Warning, TopicCooling, "La température redescend en roulant",
                    $"Le moteur avait atteint {Deg(d.Max(0x05, k => k <= hot) ?? 82)} puis est retombé à {Deg(low)} en roulant : " +
                    "thermostat qui reste ouvert, très probable."));
            }
        }
    }

    // ----- Charge -----

    private static void Charging(TripData d, List<TripFinding> f, List<string> nc)
    {
        if (!d.Has(0x42))
        {
            nc.Add("Charge : enregistrez la tension du calculateur.");
            return;
        }

        if (!d.Has(0x0C))
        {
            nc.Add("Charge : enregistrez aussi le régime moteur, pour ne garder que les moments où le moteur tourne.");
            return;
        }

        // Moteur tournant depuis au moins 5 s : la chute au démarreur est normale.
        bool On(int k) => d.RunningFor(k) >= 5 && d[0x42, k] is not null;
        if (d.Duration(On) < 60)
        {
            nc.Add("Charge : pas assez de temps moteur tournant pour juger la charge.");
            return;
        }

        var median = d.Median(0x42, On)!.Value;
        var max = d.Max(0x42, On)!.Value;
        var runMinutes = d.Duration(On) / 60;
        var high = d.LongestRun(k => On(k) && d[0x42, k] > 15.4) >= 10 || d.LongestRun(k => On(k) && d[0x42, k] > 15.2) >= 45;
        var noCharge = d.LongestRun(k => On(k) && d[0x42, k] < 12.0);

        if (high)
        {
            f.Add(new(FindingLevel.Danger, TopicCharging, $"Tension trop haute (jusqu'à {Volt(max)})",
                "Le régulateur de l'alternateur laisse passer trop de tension : risque pour la batterie et l'électronique. " +
                "À faire contrôler."));
        }

        if (noCharge >= 15)
        {
            f.Add(new(FindingLevel.Danger, TopicCharging, "La batterie ne se recharge pas",
                $"Tension sous 12 V pendant {Seconds(noCharge)} moteur tournant : alternateur, courroie ou fusible de charge " +
                "à contrôler rapidement (la voiture risque de ne plus redémarrer)."));
        }
        else if (d.LongestRun(k => On(k) && d[0x0C, k] > 1000 && d[0x42, k] < 12.4) >= 60 ||
                 (runMinutes >= 5 && max < 13.2 && median < 12.8))
        {
            f.Add(new(FindingLevel.Warning, TopicCharging, "Charge faible en roulant",
                $"Tension médiane {Volt(median)}, maximum {Volt(max)}. Même un alternateur piloté remonte au-dessus de 13,5 V " +
                "par moments ; ici ce n'est pas le cas : faites tester l'alternateur et la batterie."));
        }
        else if (!high && median < 13.2 && max >= 13.5)
        {
            f.Add(new(FindingLevel.Info, TopicCharging, "Charge pilotée",
                $"Tension basse en croisière ({Volt(median)}) et plus haute par moments (jusqu'à {Volt(max)}) : " +
                "c'est le fonctionnement normal d'un alternateur piloté (voitures récentes), qui recharge surtout au freinage."));
        }
        else if (!high)
        {
            f.Add(new(FindingLevel.Ok, TopicCharging, "Charge normale en roulant",
                $"Tension médiane {Volt(median)} (maximum {Volt(max)}), mesurée au calculateur, un peu sous celle de la batterie."));
        }
    }

    // ----- Richesse (essence) -----

    private static void Mixture(TripData d, bool? diesel, List<TripFinding> f, List<string> nc)
    {
        // Les corrections de richesse d'un diesel (rares) ne se lisent pas comme celles d'un essence.
        if (diesel == true)
            return;

        if (!d.Has(0x06) && !d.Has(0x07) && !d.Has(0x08) && !d.Has(0x09))
        {
            nc.Add("Richesse : enregistrez les corrections de richesse court et long terme (moteur essence).");
            return;
        }

        var twoBanks = (d.Has(0x08) || d.Has(0x09)) && (d.Has(0x06) || d.Has(0x07));
        var leanBanks = 0;
        foreach (var (stPid, ltPid, bank) in new[] { ((byte)0x06, (byte)0x07, 1), ((byte)0x08, (byte)0x09, 2) })
        {
            if (!d.Has(stPid) && !d.Has(ltPid))
                continue;

            double? Total(int k) => d[stPid, k] is null && d[ltPid, k] is null ? null : (d[stPid, k] ?? 0) + (d[ltPid, k] ?? 0);
            var label = twoBanks ? $" (rangée {bank})" : "";

            var all = Enumerable.Range(0, d.Count).Select(Total).OfType<double>().ToList();
            if (all.Count > 0 && all.Max() - all.Min() < 0.5)
            {
                nc.Add($"Richesse{label} : corrections figées, sans doute non gérées (normal sur un diesel).");
                continue;
            }

            bool Valid(int k) => d.Running(k) && Total(k) is not null && d.IsWarm(k, 75) &&
                                 !(d[0x04, k] < 10 && d[0x0C, k] > 1500) && d[0x04, k] is not > 80;
            bool AtIdle(int k) => Valid(k) && d[0x0C, k] < 1000 && d[0x0D, k] is not >= 5;
            bool UnderLoad(int k) => Valid(k) && d[0x0C, k] > 2200 && d[0x04, k] is not < 35;

            double? idle = d.Duration(AtIdle) >= 20 ? Median(Enumerable.Range(0, d.Count).Where(AtIdle).Select(k => Total(k)!.Value)) : null;
            double? load = d.Duration(UnderLoad) >= 20 ? Median(Enumerable.Range(0, d.Count).Where(UnderLoad).Select(k => Total(k)!.Value)) : null;
            if (idle is null && load is null)
            {
                nc.Add($"Richesse{label} : pas assez de ralenti ni de conduite en charge moteur chaud (75 °C ou plus).");
                continue;
            }

            var values = string.Join(", ", new[]
            {
                idle is { } i ? $"{Pct(i)} au ralenti" : null,
                load is { } l ? $"{Pct(l)} en charge" : null,
            }.Where(s => s is not null));

            if (idle > 10 && (load is null || load <= idle - 7))
            {
                leanBanks++;
                f.Add(new(idle > 15 ? FindingLevel.Danger : FindingLevel.Warning, TopicMixture,
                    load is null ? $"Mélange pauvre au ralenti{label}" : $"Prise d'air probable{label}",
                    $"Le calculateur ajoute de l'essence en permanence ({values}). " +
                    (load is null
                        ? "Typique d'une prise d'air ; enregistrez aussi un moment en charge (2500 tr/min) pour confirmer."
                        : "L'écart disparaît en charge : typique d'une prise d'air après le débitmètre (durite, joint d'admission, recyclage des vapeurs d'huile).")));
            }
            else if (load > 10 && idle is >= -5 and <= 6 && load >= idle + 7)
            {
                leanBanks++;
                f.Add(new(FindingLevel.Warning, TopicMixture, $"Mélange pauvre en charge seulement{label}",
                    $"Corrections : {values}. Débitmètre qui sous-estime l'air, ou débit d'essence insuffisant (filtre, pompe)."));
            }
            else if (idle > 10 && load > 10)
            {
                leanBanks++;
                f.Add(new(idle > 15 && load > 15 ? FindingLevel.Danger : FindingLevel.Warning, TopicMixture,
                    $"Mélange pauvre partout{label}",
                    $"Corrections : {values}. Débitmètre encrassé, pression d'essence faible ou injecteurs encrassés."));
            }
            else if (idle < -10 || load < -10)
            {
                f.Add(new(FindingLevel.Warning, TopicMixture, $"Mélange trop riche{label}",
                    $"Le calculateur retire de l'essence en permanence ({values}) : injecteur qui fuit, pression d'essence trop forte, " +
                    "purge du canister bloquée ouverte ou sonde lambda à contrôler."));
            }
            else
            {
                f.Add(new(FindingLevel.Ok, TopicMixture, $"Richesse correcte{label}", $"Corrections totales : {values} (normal : ±10 %)."));
            }
        }

        if (leanBanks == 2)
        {
            f.Add(new(FindingLevel.Info, TopicMixture, "Les deux rangées sont pauvres",
                "Cause commune probable (prise d'air commune, débitmètre, pression d'essence) plutôt qu'un injecteur."));
        }

        // Débitmètre figé : la mesure ne bouge pas alors que le régime varie beaucoup.
        if (d.Has(0x10) && d.Has(0x0C) &&
            d.Max(0x10, d.Running) - d.Min(0x10, d.Running) < 0.5 &&
            d.Max(0x0C, d.Running) - d.Min(0x0C, d.Running) > 1500)
        {
            f.Add(new(FindingLevel.Warning, TopicMixture, "Débitmètre figé",
                "La mesure du débit d'air ne bouge pas alors que le régime varie : débitmètre ou son branchement à contrôler."));
        }
    }

    // ----- Catalyseur (essence) -----

    private static void Catalyst(TripData d, bool? diesel, List<TripFinding> f, List<string> nc)
    {
        // Diesel : catalyseur d'oxydation et sondes larges bande, ce test ne s'applique pas.
        if (diesel == true)
            return;

        if (!d.Has(0x14) || !d.Has(0x15))
        {
            nc.Add("Catalyseur : enregistrez les sondes lambda amont et aval (bouton « Test catalyseur » de la page « Données en direct »).");
            return;
        }

        var rate = 1 / Math.Max(d.Interval(0x14), d.Interval(0x15));
        if (rate < MinCatalystRate)
        {
            nc.Add($"Catalyseur : seulement {rate.ToString("0.#", Fr)} relevé par seconde pour les sondes lambda, il en faut au moins 3. " +
                   "Utilisez le bouton « Test catalyseur » de la page « Données en direct », qui ne coche que 5 mesures.");
            return;
        }

        bool Steady(int k) => d.Running(k) && d.IsWarm(k, 80) && d[0x0C, k] is not (< 1500 or > 3200) &&
                              d[0x0D, k] is not (< 40 or > 130) && d[0x04, k] is not (< 15 or > 70) &&
                              d[0x14, k] is not null && d[0x15, k] is not null;
        if (d.Duration(Steady) < 45)
        {
            nc.Add("Catalyseur : il faut au moins 45 secondes de conduite régulière moteur chaud (50 à 110 km/h, 1500 à 3000 tr/min).");
            return;
        }

        var steady = Enumerable.Range(0, d.Count).Where(Steady).ToList();
        var up = steady.Select(k => d[0x14, k]!.Value).ToList();
        var down = steady.Select(k => d[0x15, k]!.Value).ToList();
        if (up.Min() > 0.25 || up.Max() < 0.70)
        {
            var mean = up.Average();
            if (mean is < 0.15 or > 0.85)
            {
                f.Add(new(FindingLevel.Info, TopicCatalyst, "La sonde lambda amont ne bascule pas",
                    $"Elle reste à {mean.ToString("0.00", Fr)} V : sonde paresseuse ou bloquée, ou mélange toujours " +
                    (mean < 0.15 ? "pauvre" : "riche") + ". Le catalyseur ne peut pas être jugé par cette méthode."));
            }
            else
            {
                nc.Add("Catalyseur : la sonde amont n'oscille pas (sonde « large bande » ou régulation inactive) : contrôle impossible par cette méthode.");
            }

            return;
        }

        var ratio = StdDev(down) / Math.Max(StdDev(up), 1e-6);
        var swing = Percentile(down, 0.95) - Percentile(down, 0.05);
        if (ratio > 0.6 && swing > 0.45)
        {
            f.Add(new(FindingLevel.Warning, TopicCatalyst, "Catalyseur probablement usé",
                $"La sonde aval suit la sonde amont (rapport d'oscillation {ratio.ToString("0.00", Fr)}) : le catalyseur ne stocke plus " +
                "l'oxygène. À confirmer par l'autotest du catalyseur (check-up, résultats détaillés)."));
        }
        else if (ratio >= 0.35 && swing > 0.35)
        {
            f.Add(new(FindingLevel.Info, TopicCatalyst, "Catalyseur à surveiller",
                $"La sonde aval commence à osciller (rapport {ratio.ToString("0.00", Fr)}) : catalyseur qui vieillit."));
        }
        else
        {
            f.Add(new(FindingLevel.Ok, TopicCatalyst, "Catalyseur efficace",
                $"La sonde aval reste stable (vers {down.Average().ToString("0.00", Fr)} V) pendant que la sonde amont oscille."));
        }
    }

    // ----- Turbo -----

    private static void Boost(TripData d, bool? diesel, List<TripFinding> f, List<string> nc)
    {
        double? Demand(int k) => d[0x49, k] ?? d[0x5A, k] ?? d[0x04, k];
        var hasDemand = d.Has(0x49) || d.Has(0x5A) || d.Has(0x04);

        // Écart entre pression réelle et consigne (PID 70) : le contrôle le plus direct.
        if (d.Has(0x70))
        {
            var over = d.LongestRun(k => d.Running(k) && d[0x70, k] > 25);
            var under = d.LongestRun(k => d.Running(k) && d[0x70, k] < -25 && d[0x0C, k] is not < 1800 && Demand(k) is not < 60);
            if (over >= 3)
            {
                f.Add(new(FindingLevel.Warning, TopicBoost, "Surpression du turbo",
                    $"La pression dépasse la consigne de plus de 25 kPa pendant {Seconds(over)} : géométrie variable grippée (fermée) " +
                    "ou électrovanne de commande. Le moteur peut passer en mode dégradé."));
            }

            if (under >= 5)
            {
                f.Add(new(FindingLevel.Warning, TopicBoost, "Le turbo n'atteint pas sa consigne",
                    $"Pression inférieure de plus de 25 kPa à la consigne pendant {Seconds(under)} en charge : durite ou échangeur qui fuit, " +
                    "géométrie variable grippée (ouverte), électrovanne ou capsule de commande."));
            }

            if (over < 3 && under < 5)
            {
                f.Add(new(FindingLevel.Ok, TopicBoost, "Le turbo suit sa consigne",
                    "Écart entre pression réelle et demandée resté sous 25 kPa (hors accélérations brèves)."));
            }
        }

        if (!d.Has(0x0B))
        {
            if (diesel == true && !d.Has(0x70))
                nc.Add("Turbo : enregistrez la pression d'admission (et la pression atmosphérique).");
            return;
        }

        var baro = d.Median(0x33, _ => true);
        var baroValue = baro ?? 101.3;
        double? Boost(int k) => d[0x0B, k] - baroValue;
        var maxBoost = d.Max(0x0B, d.Running) - baroValue ?? 0;
        var turbo = diesel == true || d.Has(0x70) || maxBoost > 20;
        if (!hasDemand)
        {
            nc.Add("Turbo : enregistrez la charge moteur ou la position de la pédale, pour repérer les accélérations franches.");
            return;
        }

        bool Heavy(int k) => d.Running(k) && Demand(k) >= 80 && d[0x0C, k] is >= 1800 and <= 3800 && d[0x0B, k] is not null;
        if (d.LongestRun(Heavy) < 4)
        {
            nc.Add("Turbo : aucune accélération franche d'au moins 4 secondes (pied au plancher entre 2000 et 3500 tr/min) pendant le trajet.");
            return;
        }

        var heavy = Enumerable.Range(0, d.Count).Where(Heavy).Select(k => Boost(k)!.Value).ToList();
        var note = baro is null ? " (pression atmosphérique non enregistrée : 101 kPa supposés)" : "";
        if (!turbo)
        {
            var median = Median(heavy)!.Value;
            f.Add(median < -15
                ? new(FindingLevel.Info, TopicBoost, "Admission un peu étouffée en pleine charge",
                    $"La pression d'admission reste {Kpa(-median)} sous la pression atmosphérique pied au plancher{note} : " +
                    "filtre à air encrassé ou papillon qui s'ouvre mal ?")
                : new(FindingLevel.Info, TopicBoost, "Pas de pression de turbo mesurée",
                    "Normal pour un moteur sans turbo (atmosphérique). Si votre moteur a un turbo, il ne fonctionne pas : faites-le contrôler."));
            return;
        }

        var p90 = Percentile(heavy, 0.9);
        var capped = d.Max(0x0B, _ => true) >= 254 ? " (mesure plafonnée à 255 kPa par l'OBD)" : "";
        if (p90 < 40)
        {
            f.Add(new(FindingLevel.Danger, TopicBoost, "Le turbo ne monte pas en pression",
                $"Seulement +{Kpa(p90)} en pleine charge{note} (un diesel sain monte vers +100 kPa ou plus) : mode dégradé probable. " +
                "Causes fréquentes : durite de turbo percée ou déboîtée, géométrie variable grippée, électrovanne de commande, vanne EGR bloquée ouverte."));
        }
        else if (diesel == true && p90 < 80)
        {
            f.Add(new(FindingLevel.Warning, TopicBoost, "Pression de turbo faible",
                $"+{Kpa(p90)} en pleine charge{note} (un diesel turbo récent en bon état dépasse en général +100 kPa) : fuite d'air, " +
                "géométrie variable encrassée ou débitmètre à contrôler."));
        }
        else
        {
            f.Add(new(FindingLevel.Ok, TopicBoost, "Suralimentation correcte", $"+{Kpa(p90)} en pleine charge{note}{capped}."));
        }
    }

    // ----- Filtre à particules (diesel) -----

    private static void Dpf(TripData d, bool? diesel, List<TripFinding> f, List<string> nc)
    {
        if (diesel == true && !d.Has(0x7A) && !d.Has(0x7C))
        {
            nc.Add("Filtre à particules : mesures non enregistrées. Si la famille « Diesel » n'apparaît pas dans les données en direct, " +
                   "votre voiture ne donne pas ces valeurs par l'OBD standard : seul un outil de la marque (VCDS ou OBDeleven pour VW) lit la charge en suie.");
        }

        if (d.Has(0x7A))
            DpfPressure(d, f, nc);

        if (d.Has(0x7C))
        {
            var max = d.Max(0x7C, _ => true)!.Value;
            var regen = d.Duration(k => d[0x7C, k] >= 520);
            if (max > 750)
            {
                f.Add(new(FindingLevel.Warning, TopicDpf, $"Température du filtre à particules très élevée ({Deg(max)})",
                    "Au-delà de 750 °C le filtre risque de s'abîmer : régénération mal contrôlée (injecteur qui fuit, huile brûlée) à faire vérifier."));
            }
            else if (regen >= 60)
            {
                var stoppedDuring = d.Count > 0 && d[0x7C, d.Count - 1] >= 500;
                f.Add(new(FindingLevel.Info, TopicDpf, "Régénération du filtre à particules pendant le trajet",
                    $"Filtre jusqu'à {Deg(max)} pendant {Minutes(regen / 60)} : le moteur brûlait les suies du filtre, c'est normal de temps en temps." +
                    (stoppedDuring
                        ? " Le trajet s'est arrêté pendant la régénération : elle reprendra au prochain trajet. Évitez d'enchaîner les petits trajets dans ce cas."
                        : "")));
            }
        }

        if (diesel == true && d.Duration(_ => true) < 15 * 60)
        {
            f.Add(new(FindingLevel.Info, TopicDpf, "Trajet court pour un diesel",
                "Un filtre à particules a besoin régulièrement de trajets de 20 minutes à plus de 60 km/h pour brûler ses suies. " +
                "Des trajets courts répétés finissent par le colmater."));
        }
    }

    private static void DpfPressure(TripData d, List<TripFinding> f, List<string> nc)
    {
        bool Warm(int k) => d.Running(k) && d.IsWarm(k, 70) && d[0x7A, k] is not null;
        bool AtIdle(int k) => Warm(k) && d[0x0C, k] < 1000 && d[0x0D, k] is not >= 3;
        bool Revving(int k) => Warm(k) && d[0x0C, k] is >= 2400 and <= 3200 && d.Has(0x0D) && d[0x0D, k] < 3;
        bool HighLoad(int k) => Warm(k) && d[0x0C, k] >= 2500 && (d[0x49, k] ?? d[0x5A, k] ?? d[0x04, k]) >= 80;
        bool HighFlow(int k) => Warm(k) && d[0x0C, k] >= 2500;

        double? MedianWhen(Func<int, bool> when, double seconds) =>
            d.Duration(when) >= seconds ? d.Median(0x7A, when) : null;

        var flow = MedianWhen(HighFlow, 10);
        if (flow is < 3)
        {
            f.Add(new(FindingLevel.Warning, TopicDpf, "Pression du filtre à particules nulle sous charge",
                $"Le capteur ne voit presque aucune pression ({Mbar(flow.Value)}) même à haut régime : durite du capteur débranchée ou percée, " +
                "capteur hors service, ou filtre percé ou vidé (refus au contrôle technique)."));
            return;
        }

        var idle = MedianWhen(AtIdle, 10);
        var rev = MedianWhen(Revving, 5);
        var load = d.Duration(HighLoad) >= 5
            ? Percentile(Enumerable.Range(0, d.Count).Where(HighLoad).Select(k => d[0x7A, k]!.Value).ToList(), 0.9)
            : (double?)null;
        if (idle is null && rev is null && load is null)
        {
            nc.Add("Filtre à particules : pas de ralenti moteur chaud ni de montée en régime à l'arrêt pour juger la pression du filtre.");
            return;
        }

        var level = FindingLevel.Ok;
        var parts = new List<string>();
        if (idle is { } i)
        {
            level = Worst(level, i > 40 ? FindingLevel.Warning : i > 20 ? FindingLevel.Info : FindingLevel.Ok);
            parts.Add($"au ralenti {Mbar(i)} (normal : 3 à 15 mbar)");
        }

        if (rev is { } r)
        {
            level = Worst(level, r > 100 ? FindingLevel.Warning : r > 60 ? FindingLevel.Info : FindingLevel.Ok);
            parts.Add($"à 2500–3000 tr/min à l'arrêt {Mbar(r)} (normal : 20 à 60 mbar)");
        }

        if (load is { } l)
        {
            level = Worst(level, l > 350 ? FindingLevel.Warning : FindingLevel.Ok);
            parts.Add($"en pleine charge {Mbar(l)}");
        }

        var values = "Pression différentielle " + string.Join(", ", parts) + ".";
        f.Add(level switch
        {
            FindingLevel.Warning => new(level, TopicDpf, "Filtre à particules chargé ou colmaté",
                values + " Faites un trajet de 20 minutes à plus de 60 km/h (vers 2500 tr/min) pour lancer une régénération, puis refaites la mesure. " +
                "Si la valeur reste haute, faites lire la charge en suie avec un outil de la marque."),
            FindingLevel.Info => new(level, TopicDpf, "Filtre à particules un peu chargé",
                values + " Normal juste avant une régénération ; à recontrôler après un long trajet."),
            _ => new(level, TopicDpf, "Filtre à particules normal", values),
        });
    }

    // ----- Vanne EGR -----

    private static void Egr(TripData d, bool? diesel, List<TripFinding> f, List<string> nc)
    {
        if (!d.Has(0x2D))
        {
            if (diesel == true)
                nc.Add("Vanne EGR : enregistrez la recirculation des gaz commandée et son écart (s'ils sont proposés).");
            return;
        }

        bool Active(int k) => d.Running(k) && d.IsWarm(k, 50) && d[0x2D, k] is not null && d[0x2C, k] is not (< 10 or > 90);
        if (d.Duration(Active) < 30)
        {
            nc.Add("Vanne EGR : pas assez de moments moteur chaud où la vanne était commandée.");
            return;
        }

        var median = d.Median(0x2D, Active)!.Value;
        var bad = d.LongestRun(k => Active(k) && Math.Abs(d[0x2D, k]!.Value) > 15);
        if (bad >= 10)
        {
            f.Add(new(FindingLevel.Warning, TopicEgr, "La vanne EGR ne suit pas sa consigne",
                $"Écart de plus de 15 % pendant {Seconds(bad)} (écart médian {Pct(median)}) : " +
                (median < 0 ? "elle s'ouvre moins que demandé (encrassement, très fréquent sur les diesels)."
                    : "elle reste plus ouverte que demandé (vanne grippée ou encrassée).") +
                " Un nettoyage ou un remplacement de la vanne est souvent nécessaire."));
        }
        else if (d.LongestRun(k => Active(k) && Math.Abs(d[0x2D, k]!.Value) > 10) >= 10)
        {
            f.Add(new(FindingLevel.Info, TopicEgr, "Vanne EGR un peu lente",
                $"Écart de 10 à 15 % par moments (écart médian {Pct(median)}) : début d'encrassement possible."));
        }
        else
        {
            f.Add(new(FindingLevel.Ok, TopicEgr, "La vanne EGR suit sa consigne", $"Écart médian {Pct(median)}."));
        }
    }

    // ----- Ralenti -----

    private static void Idle(TripData d, bool? diesel, List<TripFinding> f, List<string> nc)
    {
        if (!d.Has(0x0C))
            return;

        bool AtIdle(int k) => d.Running(k) && d.RunningFor(k) >= 10 && d[0x0C, k] < 1200 &&
                              d[0x0D, k] is not >= 2 && d.IsWarm(k, 70);
        if (d.Duration(AtIdle) < 20)
        {
            nc.Add("Ralenti : pas assez de ralenti moteur chaud (arrêtez-vous 30 secondes moteur tournant pendant l'enregistrement).");
            return;
        }

        // Écart au régime moyen de chaque arrêt : un ralenti un peu plus haut à un arrêt n'est pas une instabilité.
        var deviations = new List<double>();
        var all = new List<double>();
        foreach (var segment in d.Segments(AtIdle).Where(s => s.Count >= 5))
        {
            var rpm = segment.Select(k => d[0x0C, k]!.Value).ToList();
            var mean = rpm.Average();
            deviations.AddRange(rpm.Select(v => v - mean));
            all.AddRange(rpm);
        }

        if (all.Count < 10)
        {
            nc.Add("Ralenti : pas assez de relevés au ralenti moteur chaud.");
            return;
        }

        var amplitude = Percentile(deviations, 0.95) - Percentile(deviations, 0.05);
        var average = all.Average();
        var causes = diesel == true
            ? "injecteur encrassé ou qui fuit, vanne EGR, prise d'air"
            : "prise d'air, bougies ou bobines, boîtier papillon encrassé";
        f.Add(amplitude switch
        {
            > 150 => new(FindingLevel.Warning, TopicIdle, "Ralenti instable",
                $"Le régime varie de {Rpm(amplitude)} au ralenti (vers {Rpm(average)}) : {causes}. " +
                "La climatisation ou le ventilateur font aussi varier le régime : refaites le test sans eux."),
            > 90 => new(FindingLevel.Info, TopicIdle, "Ralenti un peu irrégulier",
                $"Le régime varie de {Rpm(amplitude)} au ralenti (vers {Rpm(average)}). À surveiller ; la climatisation peut en être la cause."),
            _ => new(FindingLevel.Ok, TopicIdle, "Ralenti stable", $"Vers {Rpm(average)}, variations de {Rpm(amplitude)}."),
        });
    }

    // ----- Outils -----

    private static FindingLevel Worst(FindingLevel a, FindingLevel b) => a > b ? a : b;

    private static double? Median(IEnumerable<double> values)
    {
        var list = values.ToList();
        return list.Count == 0 ? null : Percentile(list, 0.5);
    }

    private static double Percentile(List<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var pos = p * (sorted.Count - 1);
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    private static double StdDev(List<double> values)
    {
        var mean = values.Average();
        return Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / values.Count);
    }

    private static string Deg(double v) => $"{v.ToString("0", Fr)} °C";

    private static string Volt(double v) => $"{v.ToString("0.0", Fr)} V";

    private static string Pct(double v) => Math.Round(v) is var r && r == 0 ? "0 %" : $"{(r > 0 ? "+" : "")}{r.ToString("0", Fr)} %";

    private static string Kpa(double v) => $"{v.ToString("0", Fr)} kPa";

    private static string Mbar(double v) => $"{v.ToString("0", Fr)} mbar";

    private static string Rpm(double v) => $"{v.ToString("N0", Fr)} tr/min";

    private static string Seconds(double s) => $"{s.ToString("0", Fr)} s";

    private static string Minutes(double minutes) => minutes < 1 ? "moins d'une minute" : $"{minutes.ToString("0", Fr)} min";

    /// <summary>
    /// Les relevés du trajet, mesure par mesure. Une mesure absente d'un relevé reprend sa dernière valeur
    /// si elle a moins de 3 s (lecture une mesure après l'autre) ; au-delà, elle est inconnue.
    /// </summary>
    private sealed class TripData
    {
        private const double MaxAge = 3;
        private readonly Dictionary<byte, double?[]> _values = [];
        private readonly Dictionary<byte, double> _intervals = [];
        private readonly double[] _time;
        private readonly double[] _runningFor;

        public TripData(TripRecording trip)
        {
            // Relevés remis dans l'ordre du temps (un fichier modifié à la main peut être dans le désordre).
            var samples = trip.Samples.OrderBy(s => s.Seconds).ToList();
            _time = samples.Select(s => s.Seconds).ToArray();
            for (var c = 0; c < trip.Channels.Count; c++)
            {
                var values = new double?[samples.Count];
                double? last = null;
                var lastTime = double.NegativeInfinity;
                var times = new List<double>();
                for (var k = 0; k < samples.Count; k++)
                {
                    if (c < samples[k].Values.Length && samples[k].Values[c] is { } v && double.IsFinite(v))
                    {
                        last = v;
                        lastTime = samples[k].Seconds;
                        times.Add(lastTime);
                    }

                    values[k] = samples[k].Seconds - lastTime <= MaxAge ? last : null;
                }

                if (times.Count > 0)
                {
                    _values[trip.Channels[c].Pid] = values;
                    // Écart médian entre deux relevés (les relevés au même instant ne comptent pas).
                    var gaps = times.Zip(times.Skip(1), (a, b) => b - a).Where(g => g > 0).ToList();
                    _intervals[trip.Channels[c].Pid] = gaps.Count == 0 ? double.PositiveInfinity : Percentile(gaps, 0.5);
                }
            }

            _runningFor = new double[samples.Count];
            for (var k = 0; k < samples.Count; k++)
            {
                _runningFor[k] = !Running(k) ? 0
                    : k > 0 && Running(k - 1) && _time[k] - _time[k - 1] <= MaxAge ? _runningFor[k - 1] + _time[k] - _time[k - 1]
                    : 0;
            }
        }

        public int Count => _time.Length;

        public bool Has(byte pid) => _values.ContainsKey(pid);

        public double? this[byte pid, int k] => _values.TryGetValue(pid, out var a) ? a[k] : null;

        /// <summary>Temps médian entre deux relevés d'une mesure (s).</summary>
        public double Interval(byte pid) => _intervals.GetValueOrDefault(pid, double.PositiveInfinity);

        /// <summary>Moteur tournant : plus de 400 tr/min (toujours vrai si le régime n'a pas été enregistré).</summary>
        public bool Running(int k) => !Has(0x0C) || this[0x0C, k] > 400;

        /// <summary>Depuis combien de secondes le moteur tourne sans interruption.</summary>
        public double RunningFor(int k) => _runningFor[k];

        /// <summary>Moteur chaud (si la température a été enregistrée ; sinon, après 5 min de fonctionnement).</summary>
        public bool IsWarm(int k, double celsius) => Has(0x05) ? this[0x05, k] >= celsius : RunningFor(k) >= 300;

        public double? First(byte pid) => Enumerable.Range(0, Count).Select(k => this[pid, k]).FirstOrDefault(v => v is not null);

        public int? FirstIndex(Func<int, bool> when)
        {
            for (var k = 0; k < Count; k++)
            {
                if (when(k))
                    return k;
            }

            return null;
        }

        private IEnumerable<double> Values(byte pid, Func<int, bool> when) =>
            Enumerable.Range(0, Count).Where(when).Select(k => this[pid, k]).OfType<double>();

        public double? Max(byte pid, Func<int, bool> when) => Values(pid, when).Select(v => (double?)v).Max();

        public double? Min(byte pid, Func<int, bool> when) => Values(pid, when).Select(v => (double?)v).Min();

        public double? Median(byte pid, Func<int, bool> when) => TripAnalyzer.Median(Values(pid, when));

        /// <summary>Durée totale (s) pendant laquelle la condition est vraie.</summary>
        public double Duration(Func<int, bool> when)
        {
            double total = 0;
            for (var k = 1; k < Count; k++)
            {
                if (when(k))
                    total += Math.Min(_time[k] - _time[k - 1], MaxAge);
            }

            return total;
        }

        /// <summary>Plus longue durée continue (s) pendant laquelle la condition est vraie.</summary>
        public double LongestRun(Func<int, bool> when) =>
            Segments(when).Select(s => s.Count < 2 ? 0 : _time[s[^1]] - _time[s[0]]).DefaultIfEmpty(0).Max();

        /// <summary>Suites de relevés consécutifs où la condition est vraie.</summary>
        public IEnumerable<List<int>> Segments(Func<int, bool> when)
        {
            var current = new List<int>();
            for (var k = 0; k < Count; k++)
            {
                var gap = current.Count > 0 && _time[k] - _time[current[^1]] > MaxAge;
                if (!when(k) || gap)
                {
                    if (current.Count > 0)
                        yield return current;
                    current = [];
                    if (!when(k))
                        continue;
                }

                current.Add(k);
            }

            if (current.Count > 0)
                yield return current;
        }
    }
}
