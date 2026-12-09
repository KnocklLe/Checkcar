using System.Globalization;
using CheckCar.Core.Uds;

namespace CheckCar.Core.Checkup;

/// <summary>
/// Contrôle avant achat d'une voiture d'occasion : cherche les signes de triche
/// (kilométrage, calculateur venant d'une autre voiture) et les défauts masqués (codes effacés juste avant la vente).
/// S'appuie sur un rapport de check-up déjà analysé (avec le scan des calculateurs si possible).
/// </summary>
public static class PurchaseAnalyzer
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Écart toléré entre le compteur et le calculateur : le plus grand des deux.</summary>
    public const int OdometerToleranceKm = 1000;

    public const double OdometerTolerancePercent = 3;

    public static CheckupReport Analyze(CheckupReport report, int? odometerEcuKm)
    {
        var checks = new List<CheckupFinding>();
        var vins = CompareVins(report, checks);
        CheckOdometer(report, odometerEcuKm, checks);
        CheckClearing(report, checks);
        CheckRepairs(report, checks);

        var ordered = checks.OrderByDescending(c => c.Level).ToList();
        var verdict = ordered.Any(c => c.Level == FindingLevel.Danger) ? PurchaseVerdict.Suspicious
            : ordered.Any(c => c.Level == FindingLevel.Warning) ? PurchaseVerdict.Check
            : PurchaseVerdict.NoConcern;

        return report with
        {
            Purchase = new ReportPurchase
            {
                OdometerEcuKm = odometerEcuKm,
                EcuVins = vins,
                Checks = ordered,
                Verdict = verdict,
            },
        };
    }

    // ------------------------------------------------------------------ numéro de châssis

    private static List<ReportEcuVin> CompareVins(CheckupReport r, List<CheckupFinding> checks)
    {
        var vehicleVin = r.Vehicle.Vin;
        if (vehicleVin is null)
        {
            checks.Add(new(FindingLevel.Warning, "Numéro de châssis non communiqué",
                "Le véhicule ne donne pas son numéro de châssis par l'OBD : comparez celui de la carte grise (case E) " +
                "avec celui gravé sur la voiture."));
        }

        if (r.AllEcus is not { Available: true } scan)
        {
            checks.Add(new(FindingLevel.Info, "Calculateurs non comparés",
                r.AllEcus?.Message ?? "Le scan des calculateurs n'a pas été fait : impossible de vérifier qu'ils viennent tous de cette voiture."));
            return [];
        }

        var vins = scan.Ecus
            .Select(e => new ReportEcuVin(e.Name, e.Vin,
                e.Vin is null || vehicleVin is null ? null : string.Equals(e.Vin, vehicleVin, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var withVin = scan.Ecus.Where(e => e.Vin is not null).ToList();
        if (withVin.Count == 0)
        {
            checks.Add(new(FindingLevel.Info, "Numéro de châssis des calculateurs non disponible",
                "Les calculateurs de ce véhicule ne donnent pas leur numéro de châssis : comparaison impossible."));
            return vins;
        }

        if (vehicleVin is null)
            return vins;

        var foreign = scan.Ecus.Where(e => e.Vin is not null && !string.Equals(e.Vin, vehicleVin, StringComparison.OrdinalIgnoreCase)).ToList();
        if (foreign.Count == 0)
        {
            checks.Add(new(FindingLevel.Ok, "Calculateurs d'origine",
                $"Le numéro de châssis est identique dans {Plural(withVin.Count, "calculateur", "calculateurs")} : " +
                "aucun ne semble venir d'une autre voiture."));
            return vins;
        }

        foreach (var ecu in foreign)
        {
            var kind = ecu.Kind;
            var (level, advice) = kind switch
            {
                _ when kind == EcuKindLabels.Instruments =>
                    (FindingLevel.Danger, "Le tableau de bord vient d'une autre voiture : le kilométrage affiché n'est peut-être pas celui de ce véhicule. " +
                                          "Demandez la facture du remplacement et le kilométrage au moment de l'échange."),
                _ when kind == EcuKindLabels.Engine =>
                    (FindingLevel.Danger, "Le calculateur moteur (ou le moteur) vient d'une autre voiture. Demandez la facture : un échange " +
                                          "non déclaré peut cacher un moteur de plus fort kilométrage."),
                _ => (FindingLevel.Warning, "Pièce d'occasion probablement montée lors d'une réparation. Ce n'est pas forcément grave : demandez la facture."),
            };
            checks.Add(new(level, $"{ecu.Name} : numéro de châssis différent",
                $"Enregistré : {ecu.Vin} (véhicule : {vehicleVin}). {advice}"));
        }

        return vins;
    }

    // ------------------------------------------------------------------ kilométrage

    private static void CheckOdometer(CheckupReport r, int? ecuKm, List<CheckupFinding> checks)
    {
        var dashboardKm = r.Input.OdometerKm;
        if (ecuKm is null)
        {
            checks.Add(new(FindingLevel.Info, "Kilométrage non vérifiable par l'OBD",
                "Ce véhicule ne donne pas son kilométrage par l'OBD (courant avant 2019). Vérifiez-le avec le carnet d'entretien, " +
                "les factures et le rapport HistoVec (kilométrages relevés aux contrôles techniques)."));
            return;
        }

        if (dashboardKm is null)
        {
            checks.Add(new(FindingLevel.Info, $"Kilométrage du calculateur : {Km(ecuKm.Value)}",
                "Saisissez le kilométrage affiché au compteur avant le contrôle pour que CheckCar les compare."));
            return;
        }

        var diff = Math.Abs(ecuKm.Value - dashboardKm.Value);
        var tolerance = Math.Max(OdometerToleranceKm, Math.Max(ecuKm.Value, dashboardKm.Value) * OdometerTolerancePercent / 100);
        if (diff <= tolerance)
        {
            checks.Add(new(FindingLevel.Ok, "Kilométrage cohérent",
                $"Compteur : {Km(dashboardKm.Value)} · calculateur moteur : {Km(ecuKm.Value)}."));
            return;
        }

        var detail = $"Compteur : {Km(dashboardKm.Value)} · calculateur moteur : {Km(ecuKm.Value)} (écart {Km(diff)}). ";
        detail += ecuKm > dashboardKm
            ? "Le moteur a roulé davantage que ce qu'affiche le compteur : compteur trafiqué ou remplacé. Vérifiez aussi la saisie."
            : "Le compteur affiche plus que le calculateur : calculateur moteur remplacé, ou erreur de saisie.";
        checks.Add(new(FindingLevel.Danger, "Kilométrage incohérent", detail));
    }

    // ------------------------------------------------------------------ défauts masqués

    private static void CheckClearing(CheckupReport r, List<CheckupFinding> checks)
    {
        var rd = r.Readiness;
        var recentKm = rd?.DistanceSinceClearedKm is < CheckupAnalyzer.RecentClearKm;
        var recentWarmUps = rd?.WarmUpsSinceCleared is < CheckupAnalyzer.RecentClearWarmUps;
        if (recentKm || recentWarmUps)
        {
            var since = new List<string>();
            if (rd!.DistanceSinceClearedKm is { } km) since.Add(Km(km));
            if (rd.WarmUpsSinceCleared is { } w) since.Add(Plural(w, "démarrage", "démarrages"));
            checks.Add(new(FindingLevel.Danger, "Codes effacés juste avant la vente",
                $"Effacement il y a {string.Join(" et ", since)} : un défaut peut avoir été masqué. Demandez pourquoi, " +
                "ou revenez faire le contrôle après quelques jours de roulage."));
        }
        else if (rd is { IncompleteCount: >= 2 })
        {
            checks.Add(new(FindingLevel.Warning, $"{rd.IncompleteCount} autotests pas encore faits",
                "Signe d'une batterie débranchée ou de codes effacés récemment. Demandez au vendeur ce qui a été fait."));
        }
        else if (rd is not null)
        {
            checks.Add(new(FindingLevel.Ok, "Pas d'effacement récent des codes",
                rd.DistanceSinceClearedKm is { } km
                    ? $"Dernier effacement il y a {Km(km)}."
                    : "Les autotests sont faits."));
        }

        var permanentOnly = r.Codes.Where(c => c.Permanent && !c.Stored).ToList();
        if (permanentOnly.Count > 0)
        {
            checks.Add(new(FindingLevel.Danger, "Défaut effacé mais pas réparé",
                string.Join(", ", permanentOnly.Select(c => c.Code)) + " : un code permanent reste en mémoire alors que les codes " +
                "ont été effacés. La panne est toujours là."));
        }

        if (rd?.DistanceWithMilKm is { } milKm && milKm > 0)
        {
            checks.Add(new(FindingLevel.Warning, "Roulage avec le voyant moteur allumé",
                $"La voiture a parcouru {Km(milKm)} avec le voyant moteur allumé."));
        }
    }

    private static void CheckRepairs(CheckupReport r, List<CheckupFinding> checks)
    {
        var toRepair = r.Findings.Count(f => f.Level == FindingLevel.Danger);
        if (toRepair > 0)
        {
            checks.Add(new(FindingLevel.Warning, "Réparations à prévoir",
                $"{Plural(toRepair, "point « à traiter » relevé", "points « à traiter » relevés")} par le check-up (voir ci-dessous) : " +
                "faites chiffrer les réparations et négociez le prix en conséquence."));
        }
    }

    private static string Km(int km) => $"{km.ToString("N0", Fr)} km";

    private static string Plural(int n, string singular, string plural) => $"{n} {(n > 1 ? plural : singular)}";
}

/// <summary>Libellés de rôle stockés dans le rapport (ReportEcu.Kind), pour reconnaître les calculateurs sensibles.</summary>
internal static class EcuKindLabels
{
    public static readonly string Instruments = EcuKind.Instruments.Label();
    public static readonly string Engine = EcuKind.Engine.Label();
}
