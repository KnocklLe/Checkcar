namespace CheckCar.Core.Emissions;

/// <summary>État d'un autotest pendant le trajet en cours (PID 01 41).</summary>
public enum DriveCycleState
{
    /// <summary>Le véhicule ne fournit pas l'information.</summary>
    Unknown,

    /// <summary>Test désactivé pendant ce trajet (conditions non réunies : niveau de carburant, température…).</summary>
    Disabled,

    /// <summary>Test fait pendant ce trajet.</summary>
    Complete,

    /// <summary>Test prévu mais pas encore fait pendant ce trajet.</summary>
    Incomplete,
}

/// <summary>
/// Un autotest antipollution (« moniteur ») : le calculateur vérifie lui-même un système
/// (catalyseur, sondes lambda…) quand les conditions de roulage le permettent.
/// </summary>
/// <param name="Key">Identifiant stable, ex. « catalyst ».</param>
/// <param name="IsContinuous">Tests faits en permanence moteur tournant (ratés, alimentation, composants).</param>
/// <param name="Supported">Le véhicule est équipé de ce système et le teste.</param>
/// <param name="Complete">Test fait depuis le dernier effacement des codes (sans préjuger du résultat).</param>
public sealed record ReadinessMonitor(
    string Key,
    string Name,
    string Description,
    bool IsContinuous,
    bool Supported,
    bool Complete);

/// <summary>Contenu décodé du PID 01 01 (ou 01 41 pour le trajet en cours).</summary>
public sealed record ReadinessStatus(
    bool MilOn,
    int DtcCount,
    bool IsCompressionIgnition,
    IReadOnlyList<ReadinessMonitor> Monitors)
{
    /// <summary>Autotests dont le véhicule est équipé.</summary>
    public IEnumerable<ReadinessMonitor> Supported => Monitors.Where(m => m.Supported);

    public int SupportedCount => Supported.Count();

    public int IncompleteCount => Supported.Count(m => !m.Complete);

    public bool AllComplete => IncompleteCount == 0;

    public ReadinessMonitor? Find(string key) => Monitors.FirstOrDefault(m => m.Key == key);
}

/// <summary>
/// Décodage des autotests antipollution (SAE J1979, PID 01 et 41).
/// Octet B : tests continus (bits 0-2 = équipé, bits 4-6 = pas encore fait), bit 3 = diesel.
/// Octet C : tests non continus équipés ; octet D : tests non continus pas encore faits.
/// La signification des bits de C et D dépend du type de moteur (essence ou diesel).
/// </summary>
public static class ReadinessDecoder
{
    private sealed record Definition(string Key, string Name, string Description);

    private static readonly Definition[] Continuous =
    [
        new("misfire", "Ratés d'allumage", "Détecte les ratés de combustion qui abîment le catalyseur."),
        new("fuel", "Système d'alimentation", "Surveille la richesse du mélange et les corrections d'injection."),
        new("components", "Capteurs et actionneurs", "Vérifie le branchement et la cohérence des capteurs et actionneurs."),
    ];

    /// <summary>Tests non continus d'un moteur essence, du bit 0 au bit 7 (null = bit réservé).</summary>
    private static readonly Definition?[] Spark =
    [
        new("catalyst", "Catalyseur", "Vérifie que le pot catalytique dépollue encore assez."),
        new("heated-catalyst", "Catalyseur chauffé", "Vérifie le réchauffage rapide du catalyseur."),
        new("evap", "Évaporation (EVAP)", "Recherche des fuites de vapeurs d'essence (réservoir, canister)."),
        new("secondary-air", "Air secondaire", "Vérifie l'injection d'air dans l'échappement au démarrage à froid."),
        new("ac", "Fluide de climatisation", "Recherche des fuites du circuit de climatisation."),
        new("o2-sensor", "Sondes lambda", "Vérifie la vitesse de réponse des sondes à oxygène."),
        new("o2-heater", "Chauffage des sondes lambda", "Vérifie le réchauffage électrique des sondes à oxygène."),
        new("egr", "Recirculation des gaz (EGR) / distribution variable", "Vérifie la vanne EGR et la distribution variable."),
    ];

    /// <summary>Tests non continus d'un moteur diesel, du bit 0 au bit 7 (null = bit réservé).</summary>
    private static readonly Definition?[] Compression =
    [
        new("nmhc-catalyst", "Catalyseur d'oxydation", "Vérifie le catalyseur qui traite les hydrocarbures."),
        new("nox", "Réduction des NOx (SCR, AdBlue, piège à NOx)", "Vérifie le système qui réduit les oxydes d'azote."),
        null,
        new("boost", "Pression de suralimentation", "Vérifie le turbo et la régulation de la pression d'admission."),
        null,
        new("exhaust-sensor", "Capteurs de gaz d'échappement", "Vérifie les sondes lambda et NOx de l'échappement."),
        new("pm-filter", "Filtre à particules (FAP)", "Vérifie le filtre à particules et sa régénération."),
        new("egr", "Recirculation des gaz (EGR) / distribution variable", "Vérifie la vanne EGR et la distribution variable."),
    ];

    /// <summary>
    /// Décode les 4 octets A B C D du PID 01 (ou 41). Tous les autotests possibles sont listés ;
    /// <see cref="ReadinessMonitor.Supported"/> indique ceux dont le véhicule est équipé.
    /// </summary>
    /// <param name="compressionIgnition">
    /// Type de moteur à utiliser à la place du bit 3 de B (le PID 41 ne le donne pas toujours).
    /// </param>
    public static ReadinessStatus Decode(ReadOnlySpan<byte> abcd, bool? compressionIgnition = null)
    {
        if (abcd.Length < 4)
            throw new ArgumentException("L'état des autotests doit contenir 4 octets.", nameof(abcd));

        var a = abcd[0];
        var b = abcd[1];
        var c = abcd[2];
        var d = abcd[3];
        var diesel = compressionIgnition ?? (b & 0x08) != 0;

        var monitors = new List<ReadinessMonitor>();
        for (var bit = 0; bit < Continuous.Length; bit++)
        {
            var def = Continuous[bit];
            monitors.Add(new ReadinessMonitor(def.Key, def.Name, def.Description, IsContinuous: true,
                Supported: (b & (1 << bit)) != 0,
                Complete: (b & (0x10 << bit)) == 0));
        }

        var table = diesel ? Compression : Spark;
        for (var bit = 0; bit < 8; bit++)
        {
            if (table[bit] is not { } def)
                continue;
            monitors.Add(new ReadinessMonitor(def.Key, def.Name, def.Description, IsContinuous: false,
                Supported: (c & (1 << bit)) != 0,
                Complete: (d & (1 << bit)) == 0));
        }

        return new ReadinessStatus((a & 0x80) != 0, a & 0x7F, diesel, monitors);
    }

    /// <summary>
    /// Combine les réponses de plusieurs calculateurs, comme le demande la norme : un test est
    /// équipé si un calculateur le déclare, et fait seulement si tous ceux qui le déclarent l'ont fait.
    /// </summary>
    public static ReadinessStatus? Merge(IReadOnlyList<ReadinessStatus> statuses)
    {
        if (statuses.Count == 0)
            return null;
        if (statuses.Count == 1)
            return statuses[0];

        var diesel = statuses.Any(s => s.IsCompressionIgnition);
        var reference = statuses.First(s => s.IsCompressionIgnition == diesel).Monitors;
        var monitors = reference
            .Select(m =>
            {
                var same = statuses
                    .Select(s => s.Find(m.Key))
                    .Where(x => x is { Supported: true })
                    .ToList();
                return m with { Supported = same.Count > 0, Complete = same.All(x => x!.Complete) };
            })
            .ToList();

        return new ReadinessStatus(
            statuses.Any(s => s.MilOn),
            statuses.Sum(s => s.DtcCount),
            diesel,
            monitors);
    }

    /// <summary>État d'un autotest pendant le trajet en cours, à partir du PID 41 décodé.</summary>
    public static DriveCycleState CycleStateOf(ReadinessStatus? thisCycle, string key)
    {
        if (thisCycle?.Find(key) is not { } m)
            return DriveCycleState.Unknown;
        if (!m.Supported)
            return DriveCycleState.Disabled;
        return m.Complete ? DriveCycleState.Complete : DriveCycleState.Incomplete;
    }
}

/// <summary>Bilan des autotests, prêt à afficher.</summary>
public sealed record ReadinessReport
{
    /// <summary>État depuis le dernier effacement des codes (PID 01 01), tous calculateurs confondus.</summary>
    public required ReadinessStatus SinceCleared { get; init; }

    /// <summary>État pendant le trajet en cours (PID 01 41), si le véhicule le fournit.</summary>
    public ReadinessStatus? ThisDriveCycle { get; init; }

    /// <summary>Démarrages à chaud depuis l'effacement des codes (PID 30).</summary>
    public int? WarmUpsSinceCleared { get; init; }

    /// <summary>Kilomètres parcourus depuis l'effacement des codes (PID 31).</summary>
    public int? DistanceSinceClearedKm { get; init; }

    /// <summary>Minutes moteur tournant depuis l'effacement des codes (PID 4E).</summary>
    public int? MinutesSinceCleared { get; init; }

    /// <summary>Kilomètres parcourus voyant moteur allumé (PID 21).</summary>
    public int? DistanceWithMilKm { get; init; }

    public DriveCycleState CycleStateOf(string key) => ReadinessDecoder.CycleStateOf(ThisDriveCycle, key);
}
