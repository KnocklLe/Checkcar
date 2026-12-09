using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CheckCar.Core.Elm327;

/// <summary>Importance d'un point de la vérification de l'adaptateur.</summary>
public enum AdapterVerdict
{
    /// <summary>Toutes les fonctions de CheckCar sont utilisables.</summary>
    Good,

    /// <summary>L'OBD de base marche, mais certaines fonctions sont impossibles ou lentes.</summary>
    Limited,

    /// <summary>L'adaptateur ne permet qu'un diagnostic très partiel.</summary>
    Poor,
}

/// <summary>Une commande essayée pendant la vérification.</summary>
/// <param name="Name">Ce que la commande permet, en clair.</param>
/// <param name="Command">Commande AT envoyée (pour le journal et les curieux).</param>
/// <param name="Supported">null = pas testé (sans objet pour ce véhicule).</param>
/// <param name="Explanation">Conséquence pour l'utilisateur si la commande est refusée.</param>
public sealed record AdapterCheckItem(string Name, string Command, bool? Supported, string Explanation)
{
    /// <summary>Commande refusée : l'explication est affichée.</summary>
    public bool IsProblem => Supported == false;

    public string StateText => Supported switch
    {
        true => "OK",
        false => "Refusé",
        null => "Non testé",
    };
}

/// <summary>Résultat de la vérification de l'adaptateur ELM327.</summary>
public sealed record AdapterReport
{
    /// <summary>Version annoncée (« ELM327 v1.5 »).</summary>
    public string? Version { get; init; }

    /// <summary>Puce STN (OBDLink et compatibles) : nettement plus fiable qu'un ELM327.</summary>
    public string? StnVersion { get; init; }

    /// <summary>Copie (« clone ») probable de l'ELM327 d'origine.</summary>
    public bool LikelyClone { get; init; }

    public string? CloneReason { get; init; }

    /// <summary>Temps moyen d'une question au véhicule (aller-retour complet), en millisecondes.</summary>
    public double? AverageResponseMs { get; init; }

    public IReadOnlyList<AdapterCheckItem> Items { get; init; } = [];

    /// <summary>Le scan de tous les calculateurs (ABS, airbags…) est possible avec cet adaptateur.</summary>
    public bool CanScanAllEcus { get; init; }

    /// <summary>Commandes refusées qui empêchent le scan des calculateurs.</summary>
    public string? ScanBlockedBy { get; init; }

    public AdapterVerdict Verdict { get; init; }

    public string Title => Verdict switch
    {
        AdapterVerdict.Good => "Adaptateur compatible",
        AdapterVerdict.Limited => "Adaptateur limité",
        _ => "Adaptateur très limité",
    };

    /// <summary>Phrases à afficher sous le titre (ce qui marche, ce qui ne marche pas).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>
/// Vérifie ce que l'adaptateur sait vraiment faire, en essayant les commandes dont CheckCar a besoin.
/// Beaucoup d'adaptateurs bon marché sont des copies qui annoncent « v1.5 » ou « v2.1 »
/// mais refusent certaines commandes : mieux vaut le savoir avant de chercher une panne.
/// À lancer une fois connecté au véhicule. L'adressage OBD normal est remis en place à la fin.
/// </summary>
public static class AdapterCheck
{
    /// <summary>Au-delà, les données en direct sont saccadées (moins de 3 mesures par seconde).</summary>
    public const double SlowResponseMs = 300;

    public static async Task<AdapterReport> RunAsync(Elm327Client elm, CancellationToken ct = default)
    {
        var items = new List<AdapterCheckItem>();
        var notes = new List<string>();

        // 1. Identité : version annoncée, puce STN
        var version = elm.AdapterVersion;
        var sti = await TryCommandAsync(elm, "STI", ct).ConfigureAwait(false);
        var stn = sti?.FirstOrDefault(l => l.Contains("STN", StringComparison.OrdinalIgnoreCase));
        var (clone, cloneReason) = stn is not null ? (false, null) : DetectClone(version);

        // 2. Fonctions de base
        items.Add(new("Savoir quel calculateur répond", "ATH1", elm.HeadersOn,
            "Sans cela, les réponses de plusieurs calculateurs se mélangent et le scan de l'ABS, des airbags… est impossible."));

        var voltage = await TryCommandAsync(elm, "ATRV", ct).ConfigureAwait(false);
        var voltageOk = voltage?.Any(l => Regex.IsMatch(l, @"\d+[.,]\d\s*V", RegexOptions.IgnoreCase)) == true;
        items.Add(new("Tension de la batterie", "ATRV", voltageOk,
            "La tension batterie ne pourra pas être affichée ni contrôlée."));

        // 3. Diagnostic des autres calculateurs (CAN uniquement)
        var isCan = elm.Protocol.IsCan();
        var is29 = elm.Protocol.IsCan29Bit();
        bool? header = null, filter = null, flow = null, priority = null, timeout = null;
        if (isCan)
        {
            try
            {
                header = await elm.SendAtAsync(is29 ? "ATSHDA10F1" : "ATSH7E0", ct).ConfigureAwait(false);
                filter = await elm.SendAtAsync(is29 ? "ATCRA18DAF110" : "ATCRA7E8", ct).ConfigureAwait(false);
                flow = await elm.SendAtAsync(is29 ? "ATFCSH18DA10F1" : "ATFCSH7E0", ct).ConfigureAwait(false)
                       && await elm.SendAtAsync("ATFCSD300000", ct).ConfigureAwait(false)
                       && await elm.SendAtAsync("ATFCSM1", ct).ConfigureAwait(false);
                if (is29)
                    priority = await elm.SendAtAsync("ATCP18", ct).ConfigureAwait(false);
                timeout = await elm.SendAtAsync("ATST19", ct).ConfigureAwait(false);
            }
            finally
            {
                await elm.RestoreObdAddressingAsync().ConfigureAwait(false);
            }
        }

        const string notCan = "Sans objet : ce véhicule n'est pas en CAN.";
        items.Add(new("S'adresser à un seul calculateur", "ATSH", header,
            isCan ? "Le scan de l'ABS, des airbags et des autres calculateurs est impossible." : notCan));
        items.Add(new("Filtrer les réponses d'un calculateur", "ATCRA", filter,
            isCan ? "Le scan des autres calculateurs est impossible." : notCan));
        items.Add(new("Recevoir les réponses longues", "ATFCSH", flow,
            isCan ? "Les codes des autres calculateurs ne peuvent être lus que s'ils sont très peu nombreux." : notCan));
        if (is29)
            items.Add(new("Adressage CAN 29 bits", "ATCP", priority, "Le scan des autres calculateurs est impossible sur ce véhicule."));
        items.Add(new("Réglage du temps d'attente", "ATST", timeout,
            isCan ? "La recherche des calculateurs sera beaucoup plus lente." : notCan));

        // 4. Réactivité : trois questions simples au véhicule
        double? average = null;
        var times = new List<double>();
        for (var i = 0; i < 3; i++)
        {
            var clock = Stopwatch.StartNew();
            var response = await elm.QueryAsync("0100", ct: ct).ConfigureAwait(false);
            if (response.IsSuccess)
                times.Add(clock.Elapsed.TotalMilliseconds);
        }

        if (times.Count > 0)
            average = times.Average();

        // Conclusion
        var blocked = new List<string>();
        if (!elm.HeadersOn) blocked.Add("ATH1");
        if (header == false) blocked.Add("ATSH");
        if (filter == false) blocked.Add("ATCRA");
        if (priority == false) blocked.Add("ATCP");
        var canScan = isCan && blocked.Count == 0;

        if (stn is not null)
            notes.Add($"Puce STN ({stn.Trim()}) : adaptateur de qualité (type OBDLink).");
        else if (clone)
            notes.Add(cloneReason!);

        if (!isCan)
            notes.Add("Ce véhicule n'est pas en CAN : seul le moteur est lisible, quel que soit l'adaptateur.");
        else if (canScan)
            notes.Add(flow == false
                ? "Le scan des autres calculateurs est possible, mais les longues listes de codes peuvent être incomplètes."
                : "Le scan des autres calculateurs (ABS, airbags…) est possible.");
        else
            notes.Add($"Le scan des autres calculateurs est impossible avec cet adaptateur (commande {string.Join(", ", blocked)} refusée). " +
                      "Un adaptateur de meilleure qualité (puce STN ou ELM327 d'origine) est conseillé.");

        if (average is { } ms)
        {
            var perSecond = 1000 / Math.Max(ms, 1);
            notes.Add(ms > SlowResponseMs
                ? $"Adaptateur lent ({ms:0} ms par question) : les données en direct seront saccadées. Un adaptateur USB ou WiFi est souvent plus rapide qu'un Bluetooth."
                : $"Réactivité correcte : {ms.ToString("0", CultureInfo.InvariantCulture)} ms par question (environ {Math.Min(perSecond, 50):0} mesures par seconde).");
        }

        var verdict = !elm.HeadersOn ? AdapterVerdict.Poor
            : (isCan && !canScan) || !voltageOk || average > SlowResponseMs || flow == false ? AdapterVerdict.Limited
            : AdapterVerdict.Good;

        return new AdapterReport
        {
            Version = version,
            StnVersion = stn?.Trim(),
            LikelyClone = clone,
            CloneReason = cloneReason,
            AverageResponseMs = average,
            Items = items,
            CanScanAllEcus = canScan,
            ScanBlockedBy = blocked.Count == 0 ? null : string.Join(", ", blocked),
            Verdict = verdict,
            Notes = notes,
        };
    }

    /// <summary>
    /// Copie probable : le fabricant d'origine (ELM Electronics) n'a jamais sorti de version 1.5,
    /// et les copies annoncent presque toutes « v1.5 » ou « v2.1 ».
    /// </summary>
    public static (bool Clone, string? Reason) DetectClone(string? version)
    {
        if (version is null)
            return (false, null);
        if (version.Contains("v1.5", StringComparison.OrdinalIgnoreCase))
            return (true, "Copie de l'ELM327 (« v1.5 » n'existe pas chez le fabricant d'origine). Les bonnes copies marchent bien pour l'OBD ; les autres refusent certaines commandes, vérifiées ci-dessous.");
        if (version.Contains("v2.1", StringComparison.OrdinalIgnoreCase))
            return (true, "Probablement une copie de l'ELM327 (la plupart des « v2.1 » vendues sont des copies). Les commandes réellement acceptées sont vérifiées ci-dessous.");
        return (false, null);
    }

    /// <summary>Envoie une commande et renvoie les lignes, ou null si l'adaptateur la refuse (« ? ») ou ne répond pas.</summary>
    private static async Task<List<string>?> TryCommandAsync(Elm327Client elm, string command, CancellationToken ct)
    {
        try
        {
            var lines = await elm.SendCommandAsync(command, ct: ct).ConfigureAwait(false);
            return lines.Count == 0 || lines.Any(l => l.Trim() == "?") ? null : lines;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }
}
