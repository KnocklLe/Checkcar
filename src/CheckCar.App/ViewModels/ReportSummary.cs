using System.Globalization;
using CheckCar.Core.Checkup;

namespace CheckCar.App.ViewModels;

/// <summary>Une ligne « libellé : valeur » (fiche du véhicule).</summary>
public sealed record LabeledValue(string Label, string Value);

/// <summary>
/// Bilan d'un check-up mis en forme pour l'écran. Sert à la page « Check-up et rapport »
/// et au détail de l'historique : les deux affichent exactement la même chose.
/// </summary>
public sealed class ReportSummary(CheckupReport report)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public CheckupReport Report => report;

    public CheckupVerdict Verdict => report.Verdict;

    public string VerdictTitle => report.VerdictTitle;

    public string VerdictSummary => report.VerdictSummary;

    public string KeyFacts => report.KeyFacts;

    public string VehicleTitle => report.VehicleTitle;

    public string DateText
    {
        get
        {
            var text = report.Date.ToString("dddd d MMMM yyyy 'à' HH'h'mm", Fr);
            return char.ToUpper(text[0], Fr) + text[1..];
        }
    }

    public IReadOnlyList<CheckupFinding> Findings => report.Findings;

    public IReadOnlyList<ReportCode> Codes => report.Codes;

    public bool HasCodes => report.Codes.Count > 0;

    public string CodesMessage => report.CodesRead
        ? "Aucun code défaut mémorisé dans les calculateurs."
        : "Les codes défaut n'ont pas pu être lus.";

    /// <summary>La section « Autres calculateurs » existe (scan demandé pendant le check-up).</summary>
    public ReportPurchase? Purchase => report.Purchase;

    public bool HasPurchase => report.Purchase is not null;

    public bool HasPurchaseVins => report.Purchase?.EcuVins.Count > 0;

    public IReadOnlyList<string> ManualChecks => ReportPurchase.ManualChecks;

    public bool HasAllEcus => report.AllEcus is not null;

    /// <summary>ABS, airbags, habitacle… (le moteur et la boîte sont dans « Codes défaut »).</summary>
    public IReadOnlyList<ReportEcu> OtherEcus => report.AllEcus?.Others ?? [];

    public bool HasOtherEcus => OtherEcus.Count > 0;

    public string? AllEcusMessage => report.AllEcus switch
    {
        null => null,
        { Available: false } s => s.Message,
        { } s when s.Others.Count == 0 =>
            s.Message ?? "Aucun autre calculateur n'a répondu : seuls le moteur et la boîte ont été lus.",
        _ => null,
    };

    public IReadOnlyList<ReportMeasure> Measures => report.Measures;

    public bool HasMeasures => report.Measures.Count > 0;

    public IReadOnlyList<LabeledValue> VehicleFacts { get; } = BuildFacts(report);

    public string? Notes => string.IsNullOrWhiteSpace(report.Input.Notes) ? null : report.Input.Notes.Trim();

    public string? EcusText => report.Vehicle.Ecus.Count == 0
        ? null
        : "Calculateurs qui ont répondu : " + string.Join(", ", report.Vehicle.Ecus) + ".";

    private static List<LabeledValue> BuildFacts(CheckupReport r)
    {
        var v = r.Vehicle;
        var facts = new List<LabeledValue>();

        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                facts.Add(new LabeledValue(label, value.Trim()));
        }

        Add("Véhicule", v.Manufacturer ?? "Non identifié");
        Add("Immatriculation", r.Input.Plate?.Trim().ToUpperInvariant());
        Add("N° de châssis", v.Vin);
        Add("Kilométrage", r.Input.OdometerKm is { } km ? $"{km.ToString("N0", Fr)} km" : null);
        Add("Origine", string.Join(" · ", new[] { v.Country, v.ModelYear is { } y ? $"année-modèle {y}" : null }
            .Where(s => s is not null)));
        Add("Protocole", v.Protocol);
        return facts;
    }
}
