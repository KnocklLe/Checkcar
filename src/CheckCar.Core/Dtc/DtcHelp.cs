using System.Globalization;
using System.Reflection;

namespace CheckCar.Core.Dtc;

/// <summary>Fiche d'aide pour un code défaut : causes probables, vérifications faciles, conduite et ordre de prix.</summary>
/// <param name="Generic">True : conseils généraux (aucune fiche propre à ce code).</param>
public sealed record DtcHelp(
    string Title,
    IReadOnlyList<string> Causes,
    IReadOnlyList<string> Checks,
    string? Driving,
    string? Cost,
    bool Generic)
{
    /// <summary>Avertissement à afficher avec l'ordre de prix.</summary>
    public const string CostDisclaimer =
        "Ordre de prix indicatif (pièce et main-d'œuvre, garage indépendant, France). Il varie beaucoup selon le modèle : demandez un devis.";

    public bool HasCauses => Causes.Count > 0;

    public bool HasChecks => Checks.Count > 0;

    public string Disclaimer => CostDisclaimer;
}

/// <summary>
/// Fiches d'aide par code défaut (fichier dtc-aide-fr.txt intégré à la DLL).
/// Le code exact l'emporte sur une plage, et la plage la plus étroite sur une plus large.
/// </summary>
public static class DtcHelpDatabase
{
    private const string ResourceSuffix = "dtc-aide-fr.txt";

    internal sealed record Entry(char Letter, int From, int To, DtcHelp Help)
    {
        public int Width => To - From;
    }

    private static readonly Lazy<IReadOnlyList<Entry>> Entries = new(Load);

    /// <summary>Nombre de fiches (une fiche peut couvrir plusieurs codes).</summary>
    public static int Count => Entries.Value.Select(e => e.Help).Distinct().Count();

    /// <summary>Fiche propre au code, ou conseils généraux selon son type ; jamais null.</summary>
    public static DtcHelp Find(string code)
    {
        var c = code.Trim().ToUpperInvariant();
        if (TryParse(c, out var letter, out var value))
        {
            var best = Entries.Value
                .Where(e => e.Letter == letter && value >= e.From && value <= e.To)
                .MinBy(e => e.Width);
            if (best is not null)
                return best.Help;
        }

        return GenericHelp(c);
    }

    /// <summary>True si une fiche propre à ce code existe.</summary>
    public static bool HasSpecificHelp(string code) => !Find(code).Generic;

    private static DtcHelp GenericHelp(string code)
    {
        var manufacturer = DtcDatabase.IsManufacturerSpecific(code);
        var checks = new List<string>
        {
            "Notez le code et son état (présent, mémorisé, en attente) avant toute intervention.",
            "Effacez-le une fois puis roulez quelques jours : un code qui ne revient pas était souvent passager.",
        };
        checks.Add(manufacturer
            ? "C'est un code propre à la marque : cherchez « " + code + " » avec la marque et le modèle, ou demandez au garage."
            : "Cherchez « " + code + " » avec la marque et le modèle : les forums donnent souvent la cause la plus fréquente.");

        var driving = code.Length > 0 && code[0] switch
        {
            'C' => true,
            'B' => true,
            _ => false,
        }
            ? "Pour un défaut de freinage, de direction ou d'airbag, faites contrôler rapidement."
            : "Si le voyant moteur clignote ou si le moteur se comporte mal, limitez les trajets et faites contrôler.";

        return new DtcHelp("Conseils généraux", [], checks, driving, null, Generic: true);
    }

    private static bool TryParse(string code, out char letter, out int value)
    {
        letter = code.Length > 0 ? code[0] : '\0';
        value = 0;
        return code.Length == 5 && letter is 'P' or 'C' or 'B' or 'U'
            && int.TryParse(code.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static IReadOnlyList<Entry> Load()
    {
        var assembly = typeof(DtcHelpDatabase).Assembly;
        var name = assembly.GetManifestResourceNames().First(n => n.EndsWith(ResourceSuffix, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>Lit le format texte des fiches (voir l'en-tête de dtc-aide-fr.txt).</summary>
    internal static IReadOnlyList<Entry> Parse(string text)
    {
        var entries = new List<Entry>();
        List<(char, int, int)>? ranges = null;
        string? title = null, driving = null, cost = null;
        List<string> causes = [], checks = [];

        void Flush()
        {
            if (ranges is { Count: > 0 } && title is not null)
            {
                var help = new DtcHelp(title, causes, checks, driving, cost, Generic: false);
                entries.AddRange(ranges.Select(r => new Entry(r.Item1, r.Item2, r.Item3, help)));
            }

            ranges = null;
            title = driving = cost = null;
            causes = [];
            checks = [];
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                Flush();
                ranges = [];
                foreach (var part in line[1..^1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var bounds = part.Split('-', StringSplitOptions.TrimEntries);
                    if (!TryParse(bounds[0].ToUpperInvariant(), out var letter, out var from))
                        continue;
                    var to = from;
                    if (bounds.Length == 2 && !(TryParse(bounds[1].ToUpperInvariant(), out var letter2, out to) && letter2 == letter))
                        continue;
                    ranges.Add((letter, Math.Min(from, to), Math.Max(from, to)));
                }

                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0 || ranges is null)
                continue;
            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "titre": title = value; break;
                case "cause": causes.Add(value); break;
                case "verif": checks.Add(value); break;
                case "conduite": driving = value; break;
                case "prix": cost = value; break;
            }
        }

        Flush();
        return entries;
    }
}
