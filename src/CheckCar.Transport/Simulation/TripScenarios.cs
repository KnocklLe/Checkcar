using CheckCar.Core.Live;

namespace CheckCar.Transport.Simulation;

/// <summary>Un trajet de démonstration : un cas typique que l'analyse de trajet doit reconnaître.</summary>
/// <param name="Id">Nom court, utilisé pour le nom du fichier (« demo-essence-normal »).</param>
public sealed record TripScenario(string Id, string Name, string Description, Func<DateTime, TripRecording> Build);

/// <summary>
/// Trajets de démonstration fabriqués (20 minutes : démarrage à froid, ville, arrêt, route avec deux
/// accélérations franches, arrêt final), pour essayer l'analyse de trajet sans voiture et pour les tests.
/// Les valeurs sont plausibles mais simplifiées ; elles ne viennent pas d'une vraie voiture.
/// </summary>
public static class TripScenarios
{
    private const string Version = "démo";
    private const double Duration = 1200;

    private static readonly byte[] PetrolPids = [0x0C, 0x0D, 0x05, 0x46, 0x42, 0x04, 0x49, 0x0B, 0x33, 0x10, 0x06, 0x07];
    private static readonly byte[] DieselPids = [0x0C, 0x0D, 0x05, 0x46, 0x42, 0x04, 0x49, 0x0B, 0x33, 0x10, 0x2C, 0x2D, 0x7A, 0x7C, 0x70];

    public static IReadOnlyList<TripScenario> All { get; } =
    [
        new("demo-essence-normal", "Essence en bonne santé",
            "Montée en température, charge, richesse et ralenti normaux.",
            start => Petrol(start, "Démo · essence en bonne santé")),
        new("demo-essence-thermostat", "Thermostat bloqué ouvert",
            "Le moteur reste sous 70 °C malgré 20 minutes de route.",
            start => Petrol(start, "Démo · thermostat bloqué ouvert", thermostatStuck: true)),
        new("demo-essence-prise-air", "Prise d'air",
            "Le calculateur ajoute beaucoup d'essence au ralenti, mais plus en charge.",
            start => Petrol(start, "Démo · prise d'air", airLeak: true)),
        new("demo-essence-alternateur", "Alternateur faible",
            "La tension reste vers 12,3 V moteur tournant : la batterie ne se recharge pas.",
            start => Petrol(start, "Démo · alternateur faible", weakAlternator: true)),
        new("demo-essence-catalyseur", "Catalyseur usé (test rapide)",
            "Test du catalyseur : 5 mesures lues vite ; la sonde aval recopie la sonde amont.",
            start => Catalyst(start, "Démo · catalyseur usé")),
        new("demo-diesel-normal", "Diesel en bonne santé",
            "Filtre à particules, turbo et vanne EGR normaux ; régénération du filtre en fin de trajet.",
            start => Diesel(start, "Démo · diesel en bonne santé", dpfIdle: 10, boostShortfall: 0, egrError: 0, regenAtEnd: true)),
        new("demo-diesel-fap", "Diesel : filtre chargé, turbo faible",
            "Filtre à particules colmaté, turbo qui n'atteint pas sa consigne, vanne EGR encrassée.",
            start => Diesel(start, "Démo · diesel, filtre chargé et turbo faible", dpfIdle: 55, boostShortfall: 60, egrError: -25, regenAtEnd: false)),
    ];

    public static TripScenario Get(string id) => All.First(s => s.Id == id);

    // ----- Profil de conduite -----

    /// <summary>État du véhicule à l'instant t (s).</summary>
    private readonly record struct State(double Speed, double Rpm, double Pedal, double Load, bool FullThrottle, bool Revving);

    private static State Drive(double t, bool diesel)
    {
        double speed, pedal;
        var fullThrottle = false;
        var revving = false;
        if (t < 60 || t is >= 420 and < 480 || t >= 1080)
        {
            speed = 0;
            pedal = 0;
            revving = diesel && t is >= 1140 and < 1165; // montée en régime à l'arrêt (contrôle du filtre)
        }
        else if (t < 420)
        {
            // Ville : cycles de 60 s (accélération, 50 km/h, freinage, arrêt).
            var c = (t - 60) % 60;
            (speed, pedal) = c switch
            {
                < 12 => (50 * c / 12, 35.0),
                < 42 => (50.0, 15.0),
                < 52 => (50 * (52 - c) / 10, 0.0),
                _ => (0.0, 0.0),
            };
        }
        else
        {
            // Route : 85 km/h, avec deux accélérations franches de 8 s.
            fullThrottle = t is >= 700 and < 708 or >= 900 and < 908;
            speed = t < 500 ? 85 * (t - 480) / 20 : 85 + 3 * Math.Sin(t / 20);
            pedal = fullThrottle ? 100 : t < 500 ? 40 : 20;
        }

        var ratio = speed switch
        {
            < 15 => 120.0,
            < 30 => 70.0,
            < 50 => 48.0,
            < 70 => 36.0,
            _ => 26.0,
        };
        // Accélération franche en 3e : de 1900 à 3400 tr/min en 8 s.
        var rpm = revving ? 2800 : fullThrottle ? 1900 + t % 100 * 210 : Math.Max(diesel ? 820 : 780, speed * ratio);
        var load = fullThrottle ? 95 : revving ? 30 : pedal > 0 ? 20 + pedal * 0.9 : speed > 0 ? 14 : 24;
        return new State(speed, rpm, pedal, load, fullThrottle, revving);
    }

    private static double Coolant(double t, double tau, double target) => 15 + (target - 15) * (1 - Math.Exp(-t / tau));

    // ----- Essence -----

    private static TripRecording Petrol(DateTime start, string title, bool thermostatStuck = false, bool airLeak = false, bool weakAlternator = false)
    {
        var random = new Random(title.Length * 7919);
        var recorder = new TripRecorder(title, null, Version, diesel: false);
        for (double t = 0; t <= Duration; t += 1)
        {
            var s = Drive(t, diesel: false);
            var coolant = thermostatStuck
                ? Coolant(t, 420, 66) - (s.Speed > 60 ? 4 : 0)
                : Math.Min(91, Coolant(t, 300, 95));
            var idle = s.Rpm < 1000 && s.Speed < 1;
            var trimTarget = airLeak ? idle ? 14 : s.Load > 35 && s.Rpm > 2200 ? 3 : 8 : 2;
            var stft = random.NextDouble() * 6 - 3;
            var map = s.FullThrottle ? 97 : idle ? 32 : 30 + s.Load * 0.5;
            var values = new Dictionary<byte, double>
            {
                [0x0C] = s.Rpm + random.Next(-15, 16),
                [0x0D] = Math.Round(s.Speed),
                [0x05] = Math.Round(coolant),
                [0x46] = 12,
                [0x42] = t < 5 ? 13.4 : (weakAlternator ? 12.3 : 14.1) + random.NextDouble() * 0.1 - 0.05,
                [0x04] = s.Load,
                [0x49] = s.Pedal,
                [0x0B] = Math.Round(map),
                [0x33] = 101,
                [0x10] = s.Rpm / 60 * 0.7 * 1.2 * s.Load / 100,
                [0x06] = stft,
                [0x07] = trimTarget - stft * 0.2,
            };
            recorder.Add(t, Only(values, PetrolPids));
        }

        return Stamp(recorder.Build(), start);
    }

    /// <summary>Test du catalyseur : 5 relevés par seconde de 5 mesures seulement.</summary>
    private static TripRecording Catalyst(DateTime start, string title)
    {
        var random = new Random(4242);
        var recorder = new TripRecorder(title, null, Version, diesel: false);
        for (double t = 0; t <= Duration; t += 0.2)
        {
            var s = Drive(t, diesel: false);
            var upstream = 0.45 + 0.38 * Math.Sin(2 * Math.PI * 1.1 * t);
            var downstream = 0.45 + 0.30 * Math.Sin(2 * Math.PI * 1.1 * t - 0.5) + random.NextDouble() * 0.04 - 0.02;
            recorder.Add(t, new Dictionary<byte, double>
            {
                [0x0C] = s.Rpm,
                [0x0D] = Math.Round(s.Speed),
                [0x05] = Math.Round(Math.Min(91, Coolant(t, 300, 95))),
                [0x14] = s.Speed > 0 || t > 60 ? upstream : 0.1,
                [0x15] = downstream,
            });
        }

        return Stamp(recorder.Build(), start);
    }

    // ----- Diesel -----

    private static TripRecording Diesel(DateTime start, string title, double dpfIdle, double boostShortfall, double egrError, bool regenAtEnd)
    {
        var random = new Random(title.Length * 104729);
        var recorder = new TripRecorder(title, null, Version, diesel: true);
        for (double t = 0; t <= Duration; t += 1)
        {
            var s = Drive(t, diesel: true);
            var coolant = Math.Min(89, Coolant(t, 400, 93));
            var boostTarget = 101 + Math.Max(0, s.Load - 25) * 1.8;
            var shortfall = boostShortfall * Math.Min(1, Math.Max(0, s.Load - 25) / 30);
            var boost = Math.Max(101, boostTarget - shortfall) + random.NextDouble() * 2 - 1;
            var maf = s.Rpm / 60 * 0.8 * 1.2 * s.Load / 100 * (boost / 101);
            var regen = regenAtEnd && t >= 960;
            var egrCommanded = s.FullThrottle || s.Revving || coolant < 50 || regen ? 0 : s.Speed > 0 ? 35 : 45;
            var values = new Dictionary<byte, double>
            {
                [0x0C] = s.Rpm + random.Next(-10, 11),
                [0x0D] = Math.Round(s.Speed),
                [0x05] = Math.Round(coolant),
                [0x46] = 8,
                [0x42] = t < 5 ? 13.4 : 14.2 + random.NextDouble() * 0.1 - 0.05,
                [0x04] = s.Load,
                [0x49] = s.Pedal,
                [0x0B] = Math.Round(boost),
                [0x33] = 101,
                [0x10] = maf,
                [0x2C] = egrCommanded,
                [0x2D] = egrCommanded > 0 ? egrError + random.NextDouble() * 4 - 2 : 0,
                [0x7A] = DpfPressure(dpfIdle, maf) + random.NextDouble() - 0.5,
                [0x7C] = regen ? Math.Min(610, 300 + (t - 960) * 3) : Math.Min(330, 60 + t * 0.4 + s.Load * 1.5),
                [0x70] = boost - boostTarget,
            };
            recorder.Add(t, Only(values, DieselPids));
        }

        return Stamp(recorder.Build(), start);
    }

    /// <summary>La pression du filtre croît avec le débit des gaz (un peu moins vite que lui).</summary>
    public static double DpfPressure(double idlePressure, double maf) => idlePressure * Math.Pow(Math.Max(1, maf / 2.8), 0.75);

    private static Dictionary<byte, double> Only(Dictionary<byte, double> values, byte[] pids) =>
        values.Where(kv => pids.Contains(kv.Key)).ToDictionary();

    private static TripRecording Stamp(TripRecording trip, DateTime start) => new()
    {
        FormatVersion = trip.FormatVersion,
        Start = start,
        VehicleTitle = trip.VehicleTitle,
        Vin = trip.Vin,
        AppVersion = trip.AppVersion,
        Diesel = trip.Diesel,
        Channels = trip.Channels,
        Samples = trip.Samples,
    };
}
