using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheckCar.Core.Live;

/// <summary>Une mesure enregistrée pendant un trajet (PID du mode 01).</summary>
public sealed record TripChannel(byte Pid, string Name, string Unit, int Decimals)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public string Format(double value) => value.ToString("N" + Decimals, Fr);

    public string FormatWithUnit(double value) => Unit.Length == 0 ? Format(value) : $"{Format(value)} {Unit}";
}

/// <summary>Un relevé : temps depuis le début (s) et valeur de chaque mesure (null si non lue à cet instant).</summary>
public sealed record TripSample(double Seconds, double?[] Values);

/// <summary>Minimum, moyenne et maximum d'une mesure sur le trajet.</summary>
public sealed record TripChannelStats(TripChannel Channel, double Min, double Average, double Max);

/// <summary>Trajet enregistré depuis la page « Données en direct ».</summary>
public sealed class TripRecording
{
    public int FormatVersion { get; init; } = 1;

    public DateTime Start { get; init; }

    public string VehicleTitle { get; init; } = "";

    public string? Vin { get; init; }

    public string AppVersion { get; init; } = "";

    /// <summary>Moteur diesel (d'après le calculateur) ; null si inconnu (anciens trajets).</summary>
    public bool? Diesel { get; init; }

    public IReadOnlyList<TripChannel> Channels { get; init; } = [];

    public IReadOnlyList<TripSample> Samples { get; init; } = [];

    [JsonIgnore]
    public double DurationSeconds => Samples.Count < 2 ? 0 : Samples[^1].Seconds - Samples[0].Seconds;

    public int IndexOf(byte pid)
    {
        for (var i = 0; i < Channels.Count; i++)
        {
            if (Channels[i].Pid == pid)
                return i;
        }

        return -1;
    }

    /// <summary>Points (temps, valeur) d'une mesure, valeurs manquantes ignorées.</summary>
    public IEnumerable<(double Seconds, double Value)> Points(int channel)
    {
        foreach (var s in Samples)
        {
            if (channel < s.Values.Length && s.Values[channel] is { } v)
                yield return (s.Seconds, v);
        }
    }

    /// <summary>Dernière valeur connue d'une mesure à l'instant donné (relecture).</summary>
    public double? ValueAt(int channel, double seconds)
    {
        var lo = 0;
        var hi = Samples.Count - 1;
        var found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (Samples[mid].Seconds <= seconds)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        for (var i = found; i >= 0 && i > found - 50; i--)
        {
            if (channel < Samples[i].Values.Length && Samples[i].Values[channel] is { } v)
                return v;
        }

        return null;
    }

    public TripSummary Summarize() => TripSummary.From(this);

    /// <summary>CSV au format Excel français : séparateur « ; », virgule décimale.</summary>
    public string ToCsv()
    {
        var fr = CultureInfo.GetCultureInfo("fr-FR");
        var sb = new System.Text.StringBuilder("Temps (s)");
        foreach (var c in Channels)
            sb.Append(';').Append(c.Unit.Length == 0 ? c.Name : $"{c.Name} ({c.Unit})");
        sb.AppendLine();

        foreach (var s in Samples)
        {
            sb.Append(s.Seconds.ToString("0.00", fr));
            for (var i = 0; i < Channels.Count; i++)
            {
                sb.Append(';');
                if (i < s.Values.Length && s.Values[i] is { } v)
                    sb.Append(v.ToString("0." + new string('#', Math.Max(Channels[i].Decimals, 1)), fr));
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }
}

/// <summary>Résumé d'un trajet : distance, vitesses, régime, températures, tension.</summary>
public sealed class TripSummary
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Au-delà de cet écart entre deux relevés, on ne compte pas la distance (lecture interrompue).</summary>
    private const double MaxGapSeconds = 5;

    public double DurationSeconds { get; init; }

    /// <summary>Distance calculée à partir de la vitesse ; null si la vitesse n'a pas été enregistrée.</summary>
    public double? DistanceKm { get; init; }

    public double? AverageSpeed { get; init; }

    public double? MaxSpeed { get; init; }

    public double? MaxRpm { get; init; }

    public double? MaxCoolant { get; init; }

    public double? MinVoltage { get; init; }

    public IReadOnlyList<TripChannelStats> Channels { get; init; } = [];

    /// <summary>Points d'attention relevés pendant le trajet (surchauffe, tension…).</summary>
    public IReadOnlyList<string> Alerts { get; init; } = [];

    public string DurationText => FormatDuration(DurationSeconds);

    /// <summary>« 12 min 30 s · 8,4 km · moyenne 40 km/h ».</summary>
    public string ShortText
    {
        get
        {
            var parts = new List<string> { DurationText };
            if (DistanceKm is { } km)
                parts.Add($"{km.ToString(km < 10 ? "N1" : "N0", Fr)} km");
            if (AverageSpeed is { } avg)
                parts.Add($"moyenne {avg.ToString("N0", Fr)} km/h");
            return string.Join(" · ", parts);
        }
    }

    public static string FormatDuration(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes:00} min"
            : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min {span.Seconds:00} s"
            : $"{span.Seconds} s";
    }

    /// <summary>Tensions relevées moteur tournant (plus de 500 tr/min depuis au moins 5 s).</summary>
    private static List<double> RunningVoltages(TripRecording trip)
    {
        var rpm = trip.IndexOf(0x0C);
        var volt = trip.IndexOf(0x42);
        var result = new List<double>();
        if (rpm < 0 || volt < 0)
            return result;

        double? runningSince = null;
        double? lastRpm = null;
        foreach (var s in trip.Samples)
        {
            if (rpm < s.Values.Length && s.Values[rpm] is { } r)
                lastRpm = r;
            if (lastRpm is not > 500)
            {
                runningSince = null;
                continue;
            }

            runningSince ??= s.Seconds;
            if (s.Seconds - runningSince >= 5 && volt < s.Values.Length && s.Values[volt] is { } v)
                result.Add(v);
        }

        return result;
    }

    internal static TripSummary From(TripRecording trip)
    {
        var stats = new List<TripChannelStats>();
        for (var i = 0; i < trip.Channels.Count; i++)
        {
            var values = trip.Points(i).Select(p => p.Value).ToList();
            if (values.Count > 0)
                stats.Add(new TripChannelStats(trip.Channels[i], values.Min(), values.Average(), values.Max()));
        }

        TripChannelStats? Stat(byte pid) => stats.FirstOrDefault(s => s.Channel.Pid == pid);

        double? distance = null, average = null;
        var speed = trip.IndexOf(0x0D);
        if (speed >= 0)
        {
            var points = trip.Points(speed).ToList();
            double km = 0, seconds = 0;
            for (var i = 1; i < points.Count; i++)
            {
                var dt = points[i].Seconds - points[i - 1].Seconds;
                if (dt <= 0 || dt > MaxGapSeconds)
                    continue;
                km += (points[i].Value + points[i - 1].Value) / 2 * dt / 3600;
                seconds += dt;
            }

            if (points.Count > 1)
            {
                distance = km;
                average = seconds > 0 ? km / (seconds / 3600) : null;
            }
        }

        var alerts = new List<string>();
        if (Stat(0x05) is { Max: >= 108 } coolant)
            alerts.Add($"Température moteur montée à {coolant.Channel.FormatWithUnit(coolant.Max)} : surveillez le refroidissement.");
        if (Stat(0x42) is { } voltage && RunningVoltages(trip) is { Count: > 0 } running)
        {
            // Seulement moteur tournant, hors démarrage : la chute au démarreur (vers 10 V) est normale.
            if (running.Max() > 15.2)
                alerts.Add($"Tension jusqu'à {voltage.Channel.FormatWithUnit(running.Max())} : régulateur de charge à vérifier.");
            if (running.Min() < 12.0)
                alerts.Add($"Tension descendue à {voltage.Channel.FormatWithUnit(running.Min())} moteur tournant : batterie ou alternateur à vérifier.");
        }

        if (Stat(0x07) is { } trim && Math.Abs(trim.Average) > 10)
            alerts.Add($"Correction de carburant long terme en moyenne à {trim.Channel.FormatWithUnit(trim.Average)} : dosage à vérifier.");

        return new TripSummary
        {
            DurationSeconds = trip.DurationSeconds,
            DistanceKm = distance,
            AverageSpeed = average,
            MaxSpeed = Stat(0x0D)?.Max,
            MaxRpm = Stat(0x0C)?.Max,
            MaxCoolant = Stat(0x05)?.Max,
            MinVoltage = Stat(0x42)?.Min,
            Channels = stats,
            Alerts = alerts,
        };
    }
}

/// <summary>
/// Enregistre un trajet relevé par relevé. Les mesures peuvent changer en cours de route
/// (case cochée ou décochée) : chaque nouvelle mesure ajoute une colonne.
/// </summary>
public sealed class TripRecorder(string vehicleTitle, string? vin, string appVersion, bool? diesel = null)
{
    /// <summary>Limite de sécurité : 4 heures à 10 relevés par seconde.</summary>
    public const int MaxSamples = 144_000;

    private readonly List<TripChannel> _channels = [];
    private readonly List<(double Seconds, Dictionary<byte, double> Values)> _samples = [];
    private double? _origin;

    public DateTime Start { get; } = DateTime.Now;

    public int SampleCount => _samples.Count;

    public double DurationSeconds => _samples.Count < 2 ? 0 : _samples[^1].Seconds - _samples[0].Seconds;

    public bool IsFull => _samples.Count >= MaxSamples;

    /// <summary>Ajoute un relevé ; <paramref name="seconds"/> peut partir de n'importe quelle origine.</summary>
    public void Add(double seconds, IReadOnlyDictionary<byte, double> values)
    {
        if (values.Count == 0 || IsFull)
            return;

        _origin ??= seconds;
        foreach (var pid in values.Keys)
        {
            if (_channels.All(c => c.Pid != pid) && PidRegistry.Get(pid) is { } def)
                _channels.Add(new TripChannel(def.Pid, def.Name, def.Unit, def.Decimals));
        }

        _samples.Add((seconds - _origin.Value, new Dictionary<byte, double>(values)));
    }

    public TripRecording Build()
    {
        var channels = _channels.OrderBy(c => PidRegistry.All.ToList().FindIndex(p => p.Pid == c.Pid)).ToList();
        return new TripRecording
        {
            Start = Start,
            VehicleTitle = vehicleTitle,
            Vin = vin,
            AppVersion = appVersion,
            Diesel = diesel,
            Channels = channels,
            Samples = _samples
                .Select(s => new TripSample(Math.Round(s.Seconds, 2),
                    channels.Select(c => s.Values.TryGetValue(c.Pid, out var v) ? Math.Round(v, Math.Max(c.Decimals, 1) + 1) : (double?)null).ToArray()))
                .ToList(),
        };
    }
}

/// <summary>Un trajet enregistré sur le disque (pour la liste de la page « Trajets »).</summary>
public sealed record TripFile(string Path, TripRecording Trip, TripSummary Summary);

/// <summary>Trajets enregistrés dans %LOCALAPPDATA%\CheckCar\Trajets (un fichier JSON par trajet).</summary>
public sealed class TripStore(string folder)
{
    public static string DefaultFolder { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CheckCar", "Trajets");

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public TripStore()
        : this(DefaultFolder)
    {
    }

    public string Folder { get; } = folder;

    public string Save(TripRecording trip)
    {
        Directory.CreateDirectory(Folder);
        var baseName = $"{trip.Start:yyyy-MM-dd_HH-mm-ss}_trajet";
        var path = System.IO.Path.Combine(Folder, baseName + ".json");
        for (var i = 2; File.Exists(path); i++)
            path = System.IO.Path.Combine(Folder, $"{baseName}_{i}.json");

        File.WriteAllText(path, JsonSerializer.Serialize(trip, Json));
        return path;
    }

    /// <summary>Enregistre sous un nom fixe (remplace le fichier s'il existe), pour les trajets de démonstration.</summary>
    public string SaveAs(TripRecording trip, string name)
    {
        Directory.CreateDirectory(Folder);
        var path = System.IO.Path.Combine(Folder, name + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(trip, Json));
        return path;
    }

    public static TripRecording? Load(string path)
    {
        try
        {
            var trip = JsonSerializer.Deserialize<TripRecording>(File.ReadAllText(path), Json);
            return trip is { Channels: not null, Samples: not null } ? trip : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Trajets du plus récent au plus ancien (fichiers illisibles ignorés).</summary>
    public IReadOnlyList<TripFile> List()
    {
        if (!Directory.Exists(Folder))
            return [];

        return Directory.EnumerateFiles(Folder, "*.json")
            .Select(p => (Path: p, Trip: Load(p)))
            .Where(x => x.Trip is not null)
            .Select(x => new TripFile(x.Path, x.Trip!, x.Trip!.Summarize()))
            .OrderByDescending(f => f.Trip.Start)
            .ToList();
    }

    public void Delete(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }
}
