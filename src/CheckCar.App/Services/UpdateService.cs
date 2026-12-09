using System.IO;
using System.Reflection;
using System.Text.Json;
using Velopack;
using Velopack.Sources;

namespace CheckCar.App.Services;

/// <summary>Réglages des mises à jour, enregistrés dans %LOCALAPPDATA%\CheckCar\mises-a-jour.json.</summary>
public sealed class UpdateSettings
{
    /// <summary>Adresse où sont publiées les nouvelles versions ; vide = celle intégrée à l'appli (s'il y en a une).</summary>
    public string? Source { get; set; }

    public bool CheckAtStartup { get; set; } = true;
}

public enum UpdateState
{
    NotConfigured,
    NotInstalled,
    UpToDate,
    Available,
    Error,
}

/// <summary>Résultat d'une recherche de mise à jour.</summary>
public sealed record UpdateCheck(UpdateState State, string Message, UpdateInfo? Info = null)
{
    public string? Version => Info?.TargetFullRelease.Version.ToString();
}

/// <summary>
/// Mises à jour automatiques avec Velopack. Rien ne se passe tant qu'aucune adresse n'est réglée :
/// l'hébergement des nouvelles versions (GitHub, site web ou dossier partagé) est à choisir et créer par l'utilisateur.
/// </summary>
public sealed class UpdateService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string SettingsPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CheckCar", "mises-a-jour.json");

    /// <summary>Adresse intégrée à la compilation (propriété CheckCarUpdateSource de Directory.Build.props).</summary>
    public static string? BuiltInSource { get; } = typeof(UpdateService).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "CheckCarUpdateSource")?.Value is { Length: > 0 } v ? v.Trim() : null;

    public UpdateSettings Settings { get; private set; } = Load();

    public string? EffectiveSource =>
        string.IsNullOrWhiteSpace(Settings.Source) ? BuiltInSource : Settings.Source.Trim();

    public static UpdateSettings Load()
    {
        try
        {
            return File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<UpdateSettings>(File.ReadAllText(SettingsPath)) ?? new UpdateSettings()
                : new UpdateSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new UpdateSettings();
        }
    }

    public void Save(UpdateSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, Json));
        Settings = settings;
    }

    /// <summary>Message d'erreur si l'adresse n'est pas utilisable, null si elle convient (vide = pas de mise à jour).</summary>
    public static string? Validate(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return null;

        var s = source.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp || uri.IsFile || uri.IsUnc)
                return null;
        }

        return "Adresse non reconnue : indiquez une adresse web (https://…) ou un dossier (D:\\… ou \\\\serveur\\…).";
    }

    private static UpdateManager Create(string source) =>
        source.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
            ? new UpdateManager(new GithubSource(source.TrimEnd('/'), null, false, null))
            : new UpdateManager(source);

    public async Task<UpdateCheck> CheckAsync()
    {
        if (EffectiveSource is not { } source)
            return new UpdateCheck(UpdateState.NotConfigured, "Aucune adresse de mise à jour n'est réglée.");

        try
        {
            var manager = Create(source);
            if (!manager.IsInstalled)
            {
                return new UpdateCheck(UpdateState.NotInstalled,
                    "Les mises à jour ne fonctionnent qu'avec CheckCar installé par son installateur (pas avec une version de développement ni la version portable).");
            }

            var info = await manager.CheckForUpdatesAsync().ConfigureAwait(true);
            return info is null
                ? new UpdateCheck(UpdateState.UpToDate, $"CheckCar est à jour (version {manager.CurrentVersion}).")
                : new UpdateCheck(UpdateState.Available, $"La version {info.TargetFullRelease.Version} est disponible.", info);
        }
        catch (Exception ex)
        {
            return new UpdateCheck(UpdateState.Error, "Vérification impossible : " + ex.Message);
        }
    }

    /// <summary>Télécharge la nouvelle version puis redémarre CheckCar dessus (l'appli se ferme).</summary>
    public async Task DownloadAndRestartAsync(UpdateCheck check, Action<int> progress)
    {
        if (check.Info is not { } info || EffectiveSource is not { } source)
            return;

        var manager = Create(source);
        await manager.DownloadUpdatesAsync(info, progress).ConfigureAwait(true);
        manager.ApplyUpdatesAndRestart(info.TargetFullRelease);
    }
}
