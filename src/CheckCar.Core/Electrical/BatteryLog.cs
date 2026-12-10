using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheckCar.Core.Electrical;

/// <summary>Type de batterie (écrit sur l'étiquette).</summary>
public enum BatteryType
{
    Unknown,
    Flooded,
    Efb,
    Agm,
}

/// <summary>Trajets habituels : une batterie qui ne fait que des petits trajets ne se recharge jamais complètement.</summary>
public enum TripHabit
{
    Unknown,
    MostlyShort,
    Mixed,
    MostlyLong,
}

/// <summary>Appareil qui a mesuré une tension.</summary>
public enum VoltageSource
{
    /// <summary>Multimètre sur les bornes de la batterie (au centième de volt).</summary>
    Multimeter,

    /// <summary>Adaptateur ELM327 (« AT RV », broche 16) : au dixième de volt, souvent 0,1 à 0,2 V d'erreur sans calibrage.</summary>
    Adapter,
}

/// <summary>Appareil qui a mesuré un courant. L'adaptateur ELM327 ne sait PAS mesurer un courant.</summary>
public enum CurrentMethod
{
    Multimeter,
    ClampMeter,

    /// <summary>Réservé à un futur appareil de mesure branché à CheckCar.</summary>
    ExternalDevice,
}

/// <summary>Relevé de tension batterie, moteur arrêté.</summary>
public sealed record VoltageReading
{
    public DateTimeOffset Time { get; init; }

    public double Volts { get; init; }

    public VoltageSource Source { get; init; }

    /// <summary>Dernière fois que la batterie a été rechargée (trajet ou chargeur). Null = inconnu.</summary>
    public DateTimeOffset? RestSince { get; init; }

    /// <summary>La batterie a été rechargée complètement au chargeur juste avant ce repos.</summary>
    public bool AfterFullCharge { get; init; }

    public double? TemperatureC { get; init; }

    public string? Note { get; init; }

    /// <summary>Heures de repos au moment de la mesure. Null = inconnu.</summary>
    [JsonIgnore]
    public double? RestHours => RestSince is { } since ? (Time - since).TotalHours : null;
}

/// <summary>Courant consommé voiture fermée, mesuré par l'utilisateur (jamais déduit d'une tension).</summary>
public sealed record CurrentReading
{
    public DateTimeOffset Time { get; init; }

    public double Milliamps { get; init; }

    public CurrentMethod Method { get; init; }

    /// <summary>Minutes écoulées depuis la fermeture de la voiture : avant la mise en veille, le courant est plus élevé.</summary>
    public double? MinutesAfterLocking { get; init; }

    public string? Note { get; init; }
}

/// <summary>Contrôle de la charge, moteur tournant (test guidé ou multimètre).</summary>
public sealed record ChargingCheck
{
    public DateTimeOffset Time { get; init; }

    public VoltageSource Source { get; init; }

    public double? RestVolts { get; init; }

    public double? CrankMinVolts { get; init; }

    public double? IdleVolts { get; init; }

    public double? LoadedVolts { get; init; }

    /// <summary>Repris du test guidé « Batterie et charge ».</summary>
    public static ChargingCheck FromReport(ElectricalReport report, DateTimeOffset time)
    {
        var m = report.Measurements;
        return new ChargingCheck
        {
            Time = time,
            Source = VoltageSource.Adapter,
            RestVolts = m.Rest?.Average,
            CrankMinVolts = m.Crank is { HasMinimum: true } crank ? crank.MinVolts : null,
            IdleVolts = m.Idle?.Average,
            LoadedVolts = m.Loaded?.Average,
        };
    }
}

/// <summary>Carnet batterie d'un véhicule : profil, relevés et mesures, enregistré sur ce PC.</summary>
public sealed class BatteryLog
{
    public const string DemoId = "demo";

    /// <summary>Nom du fichier (sans extension).</summary>
    public string Id { get; set; } = NewId();

    public string Title { get; set; } = "Mon véhicule";

    public string? Vin { get; set; }

    public bool IsDemo { get; set; }

    public BatteryType BatteryType { get; set; }

    /// <summary>Année de pose de la batterie (approximative).</summary>
    public int? BatteryYear { get; set; }

    /// <summary>Capacité en ampères-heures (sur l'étiquette, par exemple « 60Ah »).</summary>
    public int? CapacityAh { get; set; }

    public TripHabit Trips { get; set; }

    /// <summary>Correction ajoutée aux tensions de l'adaptateur (calibrage avec un multimètre).</summary>
    public double AdapterOffset { get; set; }

    /// <summary>Équipements ajoutés ou laissés branchés (dashcam, alarme…).</summary>
    public List<string> Accessories { get; set; } = [];

    /// <summary>Points du guide de recherche de fuite déjà vérifiés.</summary>
    public List<string> CheckedGuideItems { get; set; } = [];

    public List<VoltageReading> Voltages { get; set; } = [];

    public List<CurrentReading> Currents { get; set; } = [];

    public List<ChargingCheck> ChargingChecks { get; set; } = [];

    public static string NewId() => "vehicule-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

    /// <summary>Identifiant d'un carnet lié à un numéro de série (VIN).</summary>
    public static string IdForVin(string vin)
    {
        var clean = new StringBuilder();
        foreach (var c in vin.Trim().ToUpperInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
                clean.Append(c);
        }

        return "vin-" + (clean.Length > 0 ? clean.ToString() : "inconnu");
    }

    /// <summary>Âge de la batterie en années (null si l'année de pose est inconnue).</summary>
    public int? BatteryAge(DateTimeOffset now) => BatteryYear is { } year && year <= now.Year ? now.Year - year : null;

    /// <summary>Relevés du plus ancien au plus récent.</summary>
    public void Sort()
    {
        Voltages.Sort((a, b) => a.Time.CompareTo(b.Time));
        Currents.Sort((a, b) => a.Time.CompareTo(b.Time));
        ChargingChecks.Sort((a, b) => a.Time.CompareTo(b.Time));
    }
}

/// <summary>Carnets batterie enregistrés dans %LOCALAPPDATA%\CheckCar\Batterie (un fichier JSON par véhicule).</summary>
public sealed class BatteryLogStore(string folder)
{
    public static string DefaultFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CheckCar", "Batterie");

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public BatteryLogStore()
        : this(DefaultFolder)
    {
    }

    public string Folder { get; } = folder;

    public string PathOf(BatteryLog log) => Path.Combine(Folder, log.Id + ".json");

    /// <summary>Enregistre le carnet (écrit d'abord un fichier temporaire : un arrêt brutal ne l'abîme pas).</summary>
    public void Save(BatteryLog log)
    {
        Directory.CreateDirectory(Folder);
        log.Sort();
        var path = PathOf(log);
        var temp = path + ".tmp";
        File.WriteAllText(temp, Serialize(log));
        File.Move(temp, path, overwrite: true);
    }

    public void Delete(BatteryLog log)
    {
        var path = PathOf(log);
        if (File.Exists(path))
            File.Delete(path);
    }

    /// <summary>Carnets par ordre alphabétique, carnet de démo en dernier (fichiers illisibles ignorés).</summary>
    public IReadOnlyList<BatteryLog> List()
    {
        if (!Directory.Exists(Folder))
            return [];

        var logs = new List<BatteryLog>();
        foreach (var path in Directory.EnumerateFiles(Folder, "*.json"))
        {
            if (Load(path) is { } log)
                logs.Add(log);
        }

        return logs
            .OrderBy(l => l.IsDemo)
            .ThenBy(l => l.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static BatteryLog? Load(string path)
    {
        try
        {
            var log = Deserialize(File.ReadAllText(path));
            if (log is null)
                return null;
            log.Id = Path.GetFileNameWithoutExtension(path);
            return log;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string Serialize(BatteryLog log) => JsonSerializer.Serialize(log, JsonOptions);

    /// <summary>Null si le texte n'est pas un carnet valide.</summary>
    public static BatteryLog? Deserialize(string json)
    {
        try
        {
            var log = JsonSerializer.Deserialize<BatteryLog>(json, JsonOptions);
            if (log is null)
                return null;

            // Champs absents d'un fichier abîmé ou d'une ancienne version.
            log.Accessories ??= [];
            log.CheckedGuideItems ??= [];
            log.Voltages ??= [];
            log.Currents ??= [];
            log.ChargingChecks ??= [];
            log.Title = string.IsNullOrWhiteSpace(log.Title) ? "Mon véhicule" : log.Title;
            log.Sort();
            return log;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
