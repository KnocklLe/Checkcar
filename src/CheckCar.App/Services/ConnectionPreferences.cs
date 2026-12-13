using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CheckCar.App.ViewModels;

namespace CheckCar.App.Services;

/// <summary>Dernière connexion réussie à un vrai adaptateur (port COM ou WiFi), pour reconnecter en un clic.</summary>
public sealed record SavedConnection
{
    public ConnectionKind Kind { get; init; }
    public string? PortName { get; init; }
    public string? PortDescription { get; init; }
    public int? BaudRate { get; init; }
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? VehicleLabel { get; init; }
    public DateTime SavedAt { get; init; }
}

/// <summary>
/// Lecture et écriture de la dernière connexion dans %LOCALAPPDATA%\CheckCar\connexion.json.
/// Ne lève jamais d'exception : un fichier absent ou illisible ne bloque pas le démarrage.
/// </summary>
public static class ConnectionPreferences
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string SettingsPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CheckCar", "connexion.json");

    public static SavedConnection? Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return null;

            var saved = JsonSerializer.Deserialize<SavedConnection>(File.ReadAllText(SettingsPath), Json);
            if (saved is null)
                return null;

            return saved.Kind switch
            {
                ConnectionKind.Serial when !string.IsNullOrWhiteSpace(saved.PortName) => saved,
                ConnectionKind.Wifi when !string.IsNullOrWhiteSpace(saved.Host) => saved,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public static void Save(SavedConnection connection)
    {
        if (connection.Kind is not (ConnectionKind.Serial or ConnectionKind.Wifi))
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(connection, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Préférence facultative : on ignore silencieusement les erreurs disque.
        }
    }
}
