using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheckCar.Core.Checkup;

/// <summary>Un check-up enregistré.</summary>
public sealed record HistoryEntry(string Path, CheckupReport Report);

/// <summary>
/// Historique des check-ups : un fichier JSON lisible par check-up, dans
/// %LOCALAPPDATA%\CheckCar\Historique (ou le dossier donné).
/// </summary>
public sealed class CheckupHistory(string folder)
{
    public static string DefaultFolder { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CheckCar", "Historique");

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Folder { get; } = folder;

    public CheckupHistory()
        : this(DefaultFolder)
    {
    }

    /// <summary>Enregistre le rapport et renvoie le chemin du fichier créé.</summary>
    public string Save(CheckupReport report)
    {
        Directory.CreateDirectory(Folder);
        var id = string.IsNullOrWhiteSpace(report.Vehicle.Vin) ? "sans-VIN" : report.Vehicle.Vin;
        var baseName = $"{report.Date:yyyy-MM-dd_HH-mm-ss}_{id}";
        var path = System.IO.Path.Combine(Folder, baseName + ".json");
        for (var i = 2; File.Exists(path); i++)
            path = System.IO.Path.Combine(Folder, $"{baseName}_{i}.json");

        File.WriteAllText(path, Serialize(report));
        return path;
    }

    /// <summary>Tous les check-ups enregistrés, du plus récent au plus ancien (les fichiers illisibles sont ignorés).</summary>
    public IReadOnlyList<HistoryEntry> List()
    {
        if (!Directory.Exists(Folder))
            return [];

        var entries = new List<HistoryEntry>();
        foreach (var path in Directory.EnumerateFiles(Folder, "*.json"))
        {
            try
            {
                entries.Add(new HistoryEntry(path, Load(path)));
            }
            catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
            {
                // Fichier abîmé ou d'un autre format : on l'ignore.
            }
        }

        return entries.OrderByDescending(e => e.Report.Date).ToList();
    }

    public static CheckupReport Load(string path) =>
        Deserialize(File.ReadAllText(path)) ?? throw new JsonException("Fichier de check-up vide.");

    public static string Serialize(CheckupReport report) => JsonSerializer.Serialize(report, JsonOptions);

    public static CheckupReport? Deserialize(string json) => JsonSerializer.Deserialize<CheckupReport>(json, JsonOptions);
}
