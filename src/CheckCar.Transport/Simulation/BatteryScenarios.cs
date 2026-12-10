using CheckCar.Core.Electrical;

namespace CheckCar.Transport.Simulation;

/// <summary>Scénarios de batterie de la voiture de démonstration.</summary>
public enum BatteryScenario
{
    Healthy,
    Aging,
    Undercharged,
    AlternatorFault,
    ProgressiveDrain,
    SuspectedParasitic,
}

/// <summary>
/// Comportement électrique d'un scénario. Une fuite n'est simulée que par une évolution plausible
/// de la tension : aucune valeur de courant n'est jamais inventée.
/// </summary>
public sealed record BatteryScenarioProfile(
    BatteryScenario Scenario,
    string Title,
    string Description,
    double RestVolts,
    double DropPerDay,
    double CrankVolts,
    double IdleVolts,
    double LoadDrop,
    bool AfterFullCharge,
    TripHabit Trips,
    int BatteryAgeYears,
    IReadOnlyList<string> Accessories);

public static class BatteryScenarios
{
    public static IReadOnlyList<BatteryScenarioProfile> All { get; } =
    [
        new(BatteryScenario.Healthy, "Batterie en bon état",
            "Batterie pleine qui perd très peu à l'arrêt, démarrage et charge corrects.",
            12.66, 0.008, 10.4, 14.2, 0.3, false, TripHabit.Mixed, 2, []),
        new(BatteryScenario.Aging, "Batterie vieillissante",
            "Rechargée au chargeur, elle ne tient pas sa charge et faiblit au démarrage.",
            12.38, 0.03, 9.3, 14.2, 0.35, true, TripHabit.Mixed, 7, []),
        new(BatteryScenario.Undercharged, "Batterie insuffisamment chargée",
            "Que des petits trajets : la batterie n'est jamais pleine, mais elle tient bien à l'arrêt.",
            12.18, 0.008, 9.9, 14.3, 0.3, false, TripHabit.MostlyShort, 3, []),
        new(BatteryScenario.AlternatorFault, "Alternateur potentiellement défectueux",
            "La tension monte à peine moteur tournant : la batterie se vide en roulant.",
            12.25, 0.01, 9.9, 12.7, 0.4, false, TripHabit.Mixed, 3, []),
        new(BatteryScenario.ProgressiveDrain, "Décharge progressive à l'arrêt",
            "Batterie pleine au départ, qui baisse un peu chaque jour à l'arrêt.",
            12.62, 0.035, 10.3, 14.2, 0.3, false, TripHabit.Mixed, 3, []),
        new(BatteryScenario.SuspectedParasitic, "Consommation parasite suspectée",
            "Forte baisse de tension chaque jour à l'arrêt, avec une dashcam ajoutée. Aucun courant n'est simulé.",
            12.6, 0.10, 10.2, 14.2, 0.3, false, TripHabit.Mixed, 3, ["Dashcam"]),
    ];

    public static BatteryScenarioProfile Get(BatteryScenario scenario) => All.First(p => p.Scenario == scenario);
}

public sealed partial class VirtualVehicle
{
    private BatteryScenarioProfile? _batteryProfile;

    /// <summary>Scénario de batterie en cours (null = comportement par défaut).</summary>
    public BatteryScenarioProfile? BatteryProfile => _batteryProfile;

    /// <summary>Applique un scénario : batterie pleine (fin de trajet), démarreur et alternateur du scénario.</summary>
    public void ApplyBatteryScenario(BatteryScenario scenario)
    {
        var p = BatteryScenarios.Get(scenario);
        _batteryProfile = p;
        RestVoltage = p.RestVolts;
        CrankingVoltage = p.CrankVolts;
        ChargingVoltage = p.IdleVolts;
        LoadVoltageDrop = p.LoadDrop;
    }

    /// <summary>Simule une voiture garée depuis <paramref name="days"/> jours : la tension au repos baisse selon le scénario.</summary>
    public void SetParkedDays(double days)
    {
        if (_batteryProfile is not { } p)
            return;
        RestVoltage = Math.Max(10.5, p.RestVolts - p.DropPerDay * Math.Max(0, days));
    }
}

/// <summary>
/// Remplit un carnet de démonstration en interrogeant la voiture virtuelle par l'adaptateur simulé (AT RV),
/// comme le ferait l'utilisateur : une semaine de relevés à l'arrêt, puis un contrôle de la charge.
/// </summary>
public static class BatteryDemo
{
    /// <summary>Moments des relevés, en jours depuis le dernier trajet (le matin de chaque jour).</summary>
    public static IReadOnlyList<double> ReadingDays { get; } = [0.5, 1.5, 2.5, 3.5, 4.5, 5.5, 6.5];

    public static async Task<BatteryLog> GenerateAsync(VirtualVehicle vehicle, BatteryScenario scenario,
        Func<CancellationToken, Task<double?>> readVoltage, DateTimeOffset now, CancellationToken ct = default)
    {
        var profile = BatteryScenarios.Get(scenario);
        var runner = new ElectricalTestRunner(readVoltage)
        {
            SteadyInterval = TimeSpan.Zero,
            MinSteadySamples = 3,
        };

        var log = new BatteryLog
        {
            Id = BatteryLog.DemoId,
            IsDemo = true,
            Title = "Démo — " + profile.Title,
            Trips = profile.Trips,
            BatteryYear = now.Year - profile.BatteryAgeYears,
            Accessories = [.. profile.Accessories],
        };

        vehicle.ApplyBatteryScenario(scenario);
        vehicle.StopEngine();
        var lastDrive = now - TimeSpan.FromDays(ReadingDays[^1] + 0.5);

        try
        {
            foreach (var day in ReadingDays)
            {
                vehicle.SetParkedDays(day);
                var rest = await runner.MeasureSteadyAsync(TimeSpan.Zero, ct: ct).ConfigureAwait(false)
                           ?? throw new InvalidOperationException("La voiture virtuelle ne donne pas sa tension.");
                log.Voltages.Add(new VoltageReading
                {
                    Time = lastDrive + TimeSpan.FromDays(day),
                    Volts = Math.Round(rest.Average, 2),
                    Source = VoltageSource.Adapter,
                    RestSince = lastDrive,
                    AfterFullCharge = profile.AfterFullCharge,
                    Note = day == ReadingDays[0] && profile.AfterFullCharge ? "Démo : batterie rechargée au chargeur avant" : null,
                });
            }

            // Contrôle de la charge aujourd'hui : démarrage, ralenti, puis consommateurs.
            var restVolts = log.Voltages[^1].Volts;
            vehicle.StartEngine(TimeSpan.FromMilliseconds(600));
            double? crankMin = null;
            for (var i = 0; i < 6 && vehicle.IsCranking; i++)
            {
                if (await readVoltage(ct).ConfigureAwait(false) is { } v)
                    crankMin = Math.Min(crankMin ?? v, v);
            }

            vehicle.EngineRunning = true;
            var idle = await runner.MeasureSteadyAsync(TimeSpan.Zero, ct: ct).ConfigureAwait(false);
            vehicle.ElectricalLoadOn = true;
            var loaded = await runner.MeasureSteadyAsync(TimeSpan.Zero, ct: ct).ConfigureAwait(false);
            log.ChargingChecks.Add(new ChargingCheck
            {
                Time = now,
                Source = VoltageSource.Adapter,
                RestVolts = restVolts,
                CrankMinVolts = crankMin is { } c ? Math.Round(c, 2) : null,
                IdleVolts = idle is null ? null : Math.Round(idle.Average, 2),
                LoadedVolts = loaded is null ? null : Math.Round(loaded.Average, 2),
            });
        }
        finally
        {
            vehicle.ElectricalLoadOn = false;
            vehicle.SetParkedDays(0);
        }

        return log;
    }
}
