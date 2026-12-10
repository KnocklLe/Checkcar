using CheckCar.Core.Checkup;
using CheckCar.Core.Electrical;
using CheckCar.Core.Obd;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

/// <summary>Carnet batterie : scénarios de bout en bout (simulateur → analyse) et cas typiques au multimètre.</summary>
public class BatteryDrainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.FromHours(1));

    private static VoltageReading Multimeter(double daysAgo, double volts, DateTimeOffset lastDrive, string? note = null) => new()
    {
        Time = Now - TimeSpan.FromDays(daysAgo),
        Volts = volts,
        Source = VoltageSource.Multimeter,
        RestSince = lastDrive,
        Note = note,
    };

    [Theory]
    [InlineData(BatteryScenario.Healthy, null)]
    [InlineData(BatteryScenario.Aging, HypothesisKind.AgingBattery)]
    [InlineData(BatteryScenario.Undercharged, HypothesisKind.Undercharged)]
    [InlineData(BatteryScenario.AlternatorFault, HypothesisKind.ChargingFault)]
    [InlineData(BatteryScenario.ProgressiveDrain, HypothesisKind.AbnormalDrain)]
    [InlineData(BatteryScenario.SuspectedParasitic, HypothesisKind.AbnormalDrain)]
    public async Task Scenario_ThroughSimulator_GivesExpectedMainHypothesis(BatteryScenario scenario, HypothesisKind? expected)
    {
        var vehicle = new VirtualVehicle { VoltageNoise = 0 };
        await using var transport = new SimulatedTransport(vehicle) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        await service.ConnectAsync();

        var log = await BatteryDemo.GenerateAsync(vehicle, scenario, service.Elm.ReadBatteryVoltageAsync, Now);
        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Equal(BatteryDemo.ReadingDays.Count, log.Voltages.Count);
        Assert.Single(log.ChargingChecks);
        Assert.Empty(log.Currents); // la démo n'invente jamais de courant
        Assert.False(analysis.IsInsufficient);
        if (expected is null)
        {
            Assert.Empty(analysis.Hypotheses);
            Assert.Equal(FindingLevel.Ok, analysis.Level);
        }
        else
        {
            Assert.Equal(expected, analysis.Hypotheses[0].Kind);
        }

        // Sans courant mesuré, une fuite n'est jamais « probable ».
        Assert.DoesNotContain(analysis.Hypotheses, h => h.Kind == HypothesisKind.AbnormalDrain && h.Confidence == Confidence.High);
    }

    [Fact]
    public async Task Scenario_Aging_CombinesHoldAndCrankSignals()
    {
        var vehicle = new VirtualVehicle { VoltageNoise = 0 };
        await using var transport = new SimulatedTransport(vehicle) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        await service.ConnectAsync();

        var log = await BatteryDemo.GenerateAsync(vehicle, BatteryScenario.Aging, service.Elm.ReadBatteryVoltageAsync, Now);
        var aging = BatteryDrainAnalyzer.Analyze(log, Now).Hypotheses.Single(h => h.Kind == HypothesisKind.AgingBattery);

        Assert.Equal(Confidence.High, aging.Confidence);
        Assert.True(log.ChargingChecks[0].CrankMinVolts < 9.6);
    }

    [Fact]
    public void Multimeter_StrongDropWithoutCurrent_IsPossibleDrainOnly()
    {
        var drive = Now - TimeSpan.FromDays(3.5);
        var log = new BatteryLog
        {
            Voltages =
            [
                Multimeter(3, 12.55, drive),
                Multimeter(2, 12.46, drive),
                Multimeter(1, 12.38, drive),
                Multimeter(0, 12.30, drive),
            ],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var drain = analysis.Hypotheses.Single(h => h.Kind == HypothesisKind.AbnormalDrain);

        Assert.Equal(DropRate.High, analysis.Periods.Single().Rate);
        Assert.Equal(Confidence.Medium, drain.Confidence);
        Assert.Contains(drain.Observations, o => o.Contains("ne prouve pas"));
        Assert.Equal(FindingLevel.Warning, analysis.Level);
    }

    [Fact]
    public void Multimeter_HighSleepCurrent_IsProbableDrain_WithCapacityEstimate()
    {
        var drive = Now - TimeSpan.FromDays(3.5);
        var log = new BatteryLog
        {
            CapacityAh = 60,
            Voltages = [Multimeter(3, 12.55, drive), Multimeter(0, 12.30, drive)],
            Currents = [new CurrentReading { Time = Now, Milliamps = 180, MinutesAfterLocking = 45 }],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var drain = analysis.Hypotheses[0];

        Assert.Equal(HypothesisKind.AbnormalDrain, drain.Kind);
        Assert.Equal(Confidence.High, drain.Confidence);
        Assert.Equal(FindingLevel.Danger, analysis.Level);
        Assert.Contains(drain.Observations, o => o.Contains("60 Ah"));

        // Courant déjà mesuré : on propose de chercher le circuit, plus de « mesurer le courant ».
        Assert.Contains(drain.Checks, c => c.Contains("fusibles"));
        Assert.DoesNotContain(drain.Checks, c => c.StartsWith("Mesurer le courant"));
    }

    [Fact]
    public void Comparison_AfterUnpluggingAccessory_IsReported()
    {
        var first = Now - TimeSpan.FromDays(10.5);
        var second = Now - TimeSpan.FromDays(3.5);
        var log = new BatteryLog
        {
            Accessories = ["Dashcam"],
            Voltages =
            [
                Multimeter(10, 12.60, first),
                Multimeter(7, 12.36, first),
                Multimeter(3, 12.62, second, "dashcam débranchée"),
                Multimeter(0, 12.60, second, "dashcam débranchée"),
            ],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Equal(2, analysis.Periods.Count);
        Assert.Equal(DropRate.High, analysis.Periods[0].Rate);
        Assert.Equal(DropRate.Slow, analysis.Periods[1].Rate);
        Assert.Contains(analysis.Observations, o => o.Contains("passée de") && o.Contains("dashcam débranchée"));
        Assert.Contains(analysis.Hypotheses, h => h.Kind == HypothesisKind.AccessoryDrain);
    }

    [Fact]
    public void ChargingCheck_FromGuidedTestReport_KeepsMeasuredSteps()
    {
        var measurements = new ElectricalMeasurements
        {
            Rest = new SteadyMeasurement([new(0, 12.5), new(1, 12.5)]),
            Crank = new CrankMeasurement(CrankOutcome.NoStart, [new(0, 12.5)], 12.5, null),
            Idle = new SteadyMeasurement([new(0, 14.1)]),
        };

        var check = ChargingCheck.FromReport(ElectricalAnalyzer.Analyze(measurements), Now);

        Assert.Equal(12.5, check.RestVolts);
        Assert.Null(check.CrankMinVolts); // pas de démarrage détecté : pas de minimum
        Assert.Equal(14.1, check.IdleVolts);
        Assert.Null(check.LoadedVolts);
    }

    [Fact]
    public void Analysis_Text_SeparatesObservationsFromHypotheses()
    {
        var drive = Now - TimeSpan.FromDays(3.5);
        var log = new BatteryLog { Voltages = [Multimeter(3, 12.55, drive), Multimeter(0, 12.30, drive)] };

        var text = BatteryDrainAnalyzer.Analyze(log, Now).ToText("Golf", Now);

        Assert.Contains("Observations (mesures)", text);
        Assert.Contains("Hypothèse :", text);
        Assert.Contains("jamais un courant", text);
    }

    [Fact]
    public void AfterCharger_ReadingUnderTwelveHours_IsExplainedAndNotUsedForRate()
    {
        var drive = Now - TimeSpan.FromHours(8);
        var reading = Multimeter(0, 12.70, drive) with { AfterFullCharge = true };
        var log = new BatteryLog { Voltages = [reading] };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Contains(analysis.Warnings, w => w.Contains("après le chargeur"));
        Assert.Empty(analysis.Periods.SelectMany(p => p.Valid));
    }

    [Theory]
    [InlineData(-20)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Current_ImpossibleValue_IsIgnoredWithWarning(double milliamps)
    {
        var log = new BatteryLog
        {
            Currents = [new CurrentReading { Time = Now, Milliamps = milliamps, MinutesAfterLocking = 45 }],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Contains(analysis.Warnings, w => w.Contains("Courant") && w.Contains("écarté"));
        Assert.DoesNotContain(analysis.Hypotheses, h => h.Kind == HypothesisKind.AbnormalDrain);
    }

    [Fact]
    public void Current_InTheFuture_IsIgnored()
    {
        var log = new BatteryLog
        {
            Currents = [new CurrentReading { Time = Now.AddDays(2), Milliamps = 400, MinutesAfterLocking = 45 }],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Contains(analysis.Warnings, w => w.Contains("futur"));
        Assert.DoesNotContain(analysis.Hypotheses, h => h.Kind == HypothesisKind.AbnormalDrain);
    }
}
