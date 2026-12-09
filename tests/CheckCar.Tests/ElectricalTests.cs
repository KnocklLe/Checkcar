using CheckCar.Core.Checkup;
using CheckCar.Core.Electrical;
using CheckCar.Core.Obd;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

/// <summary>Test guidé batterie / démarrage / alternateur.</summary>
public class ElectricalTests
{
    /// <summary>Adaptateur factice : renvoie les tensions dans l'ordre, puis répète la dernière.</summary>
    private static Func<CancellationToken, Task<double?>> Script(params double?[] values)
    {
        var i = 0;
        return _ => Task.FromResult(values[Math.Min(i++, values.Length - 1)]);
    }

    private static ElectricalTestRunner Runner(Func<CancellationToken, Task<double?>> read) => new(read)
    {
        SteadyInterval = TimeSpan.Zero,
        CrankInterval = TimeSpan.FromMilliseconds(5),
        ChargeWait = TimeSpan.FromMilliseconds(50),
        CrankTimeout = TimeSpan.FromSeconds(5),
    };

    private static SteadyMeasurement Steady(params double[] volts) =>
        new(volts.Select((v, i) => new VoltageSample(i * 0.25, v)).ToList());

    private static CrankMeasurement Crank(double min, double seconds = 1.0, CrankOutcome outcome = CrankOutcome.Started) =>
        new(outcome, [new(0, 12.5), new(0.1, min), new(0.2, 14.2)], min, seconds);

    [Fact]
    public void Analyze_HealthySystem_IsGood()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements
        {
            Rest = Steady(12.6, 12.6, 12.5),
            Crank = Crank(10.3),
            Idle = Steady(14.1, 14.2),
            Loaded = Steady(13.8, 13.7),
        });

        Assert.Equal(FindingLevel.Ok, report.Level);
        Assert.Equal("Batterie et charge en bon état", report.Title);
        Assert.Equal(4, report.Findings.Count);
        Assert.Equal("Batterie 12,57 V · démarrage 10,3 V mini · ralenti 14,15 V · consommateurs 13,75 V", report.Summary);
    }

    [Fact]
    public void Analyze_WeakBatteryAndBigDip_IsDanger()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements
        {
            Rest = Steady(12.1),
            Crank = Crank(9.2),
        });

        Assert.Equal(FindingLevel.Danger, report.Level);
        Assert.Equal("À faire contrôler", report.Title);
        Assert.Contains(report.Findings, f => f is { Level: FindingLevel.Warning } && f.Title.StartsWith("Batterie faible"));
        Assert.Contains(report.Findings, f => f is { Level: FindingLevel.Danger } && f.Title.StartsWith("Démarrage : forte chute"));
    }

    [Theory]
    [InlineData(9.8, FindingLevel.Warning)]
    [InlineData(10.0, FindingLevel.Ok)]
    [InlineData(9.5, FindingLevel.Danger)]
    public void Analyze_CrankThresholds(double min, FindingLevel expected)
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements { Crank = Crank(min) });
        Assert.Equal(expected, report.Findings.Single().Level);
    }

    [Fact]
    public void Analyze_LongCrank_AddsInfo()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements { Crank = Crank(10.4, seconds: 4.2) });
        Assert.Equal(2, report.Findings.Count);
        Assert.Equal("Démarrage long (4,2 s)", report.Findings[1].Title);
        Assert.Equal(FindingLevel.Ok, report.Level);
    }

    [Fact]
    public void Analyze_SmartAlternator_LowIdleButLoadedOk_IsNotAWarning()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements
        {
            Idle = Steady(12.95, 13.0),
            Loaded = Steady(13.6),
        });

        Assert.Equal(FindingLevel.Info, report.Findings[0].Level);
        Assert.StartsWith("Alternateur : charge réduite au ralenti", report.Findings[0].Title);
        Assert.Equal(FindingLevel.Ok, report.Level);
        Assert.Equal("Rien d'anormal sur ce qui a été mesuré", report.Title);
    }

    [Fact]
    public void Analyze_LowIdleWithoutLoadMeasure_IsWarning()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements { Idle = Steady(13.0) });
        Assert.Equal(FindingLevel.Warning, report.Level);
    }

    [Fact]
    public void Analyze_AlternatorNotCharging_IsDanger()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements
        {
            Idle = Steady(12.4),
            Loaded = Steady(12.0),
        });

        Assert.Equal(FindingLevel.Danger, report.Level);
        Assert.All(report.Findings, f => Assert.Equal(FindingLevel.Danger, f.Level));
    }

    [Fact]
    public void Analyze_Overcharge_IsDanger()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements { Idle = Steady(15.6) });
        Assert.Equal("Alternateur : surcharge (15,6 V)", report.Findings.Single().Title);
        Assert.Equal(FindingLevel.Danger, report.Level);
    }

    [Fact]
    public void Analyze_SkippedSteps_SayWhatWasNotMeasured()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements { Rest = Steady(12.5), Crank = Crank(10.2) });

        Assert.Equal(FindingLevel.Ok, report.Level);
        Assert.Equal("Rien d'anormal sur ce qui a été mesuré", report.Title);
        Assert.Equal("Batterie 12,5 V · démarrage 10,2 V mini · non mesuré : ralenti, consommateurs", report.Summary);
    }

    [Fact]
    public void Analyze_Nothing_IsEmpty()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements());
        Assert.True(report.IsEmpty);
        Assert.Equal("Aucune mesure", report.Title);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public void ToText_ContainsVerdictAndFindings()
    {
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements { Rest = Steady(11.7) });
        var text = report.ToText("Véhicule : VF1RFB00XJ1234567");

        Assert.Contains("Verdict : À faire contrôler", text);
        Assert.Contains("[À traiter] Batterie déchargée ou défaillante (11,7 V)", text);
        Assert.Contains("VF1RFB00XJ1234567", text);
    }

    [Fact]
    public async Task Steady_AveragesAndSkipsMissingReadings()
    {
        var runner = Runner(Script(12.4, null, 12.6, 12.5));
        var m = await runner.MeasureSteadyAsync(TimeSpan.Zero);

        Assert.NotNull(m);
        Assert.Equal(3, m.Samples.Count);
        Assert.Equal(12.5, m.Average, 3);
    }

    [Fact]
    public async Task Steady_NoVoltage_ReturnsNull()
    {
        var m = await Runner(Script((double?)null)).MeasureSteadyAsync(TimeSpan.Zero);
        Assert.Null(m);
    }

    [Fact]
    public async Task Cranking_DetectsDipThenCharge()
    {
        var crank = await Runner(Script(12.5, 12.5, 10.4, 10.1, 10.3, 12.0, 14.2, 14.3)).MeasureCrankingAsync(12.5);

        Assert.Equal(CrankOutcome.Started, crank.Outcome);
        Assert.Equal(10.1, crank.MinVolts);
        Assert.NotNull(crank.CrankSeconds);
        Assert.True(crank.HasMinimum);
    }

    [Fact]
    public async Task Cranking_EngineAlreadyRunning()
    {
        var crank = await Runner(Script(14.1, 14.2, 14.1)).MeasureCrankingAsync(null);
        Assert.Equal(CrankOutcome.AlreadyRunning, crank.Outcome);
        Assert.False(crank.HasMinimum);
    }

    [Fact]
    public async Task Cranking_AdapterStopsAnswering_IsInterrupted()
    {
        var crank = await Runner(Script(12.5, 10.2, null)).MeasureCrankingAsync(12.5);
        Assert.Equal(CrankOutcome.Interrupted, crank.Outcome);
        Assert.Equal(FindingLevel.Warning, ElectricalAnalyzer.Analyze(new ElectricalMeasurements { Crank = crank }).Level);
    }

    [Fact]
    public async Task Cranking_VoltageNeverRises_IsNoCharge()
    {
        var crank = await Runner(Script(12.5, 10.2, 10.3, 12.3)).MeasureCrankingAsync(12.5);

        Assert.Equal(CrankOutcome.DippedNoCharge, crank.Outcome);
        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements { Crank = crank });
        Assert.Contains(report.Findings, f => f.Title == "Après le démarrage, la tension n'est pas montée");
    }

    [Fact]
    public async Task Cranking_NoStartWithinTimeout()
    {
        var runner = new ElectricalTestRunner(Script(12.5))
        {
            CrankTimeout = TimeSpan.FromMilliseconds(100),
            CrankInterval = TimeSpan.FromMilliseconds(5),
        };

        var crank = await runner.MeasureCrankingAsync(12.5);
        Assert.Equal(CrankOutcome.NoStart, crank.Outcome);
    }

    [Fact]
    public async Task Simulator_FullTest_HealthyDemoCar()
    {
        var vehicle = new VirtualVehicle();
        await using var transport = new SimulatedTransport(vehicle) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        await service.ConnectAsync();
        var runner = new ElectricalTestRunner(service.Elm.ReadBatteryVoltageAsync)
        {
            SteadyInterval = TimeSpan.FromMilliseconds(5),
            CrankInterval = TimeSpan.FromMilliseconds(5),
        };

        vehicle.StopEngine();
        var rest = await runner.MeasureSteadyAsync(TimeSpan.FromMilliseconds(50));

        vehicle.StartEngine(TimeSpan.FromMilliseconds(300));
        var crank = await runner.MeasureCrankingAsync(rest?.Average);

        var idle = await runner.MeasureSteadyAsync(TimeSpan.FromMilliseconds(50));
        vehicle.ElectricalLoadOn = true;
        var loaded = await runner.MeasureSteadyAsync(TimeSpan.FromMilliseconds(50));

        Assert.NotNull(rest);
        Assert.InRange(rest.Average, 12.4, 12.6);
        Assert.Equal(CrankOutcome.Started, crank.Outcome);
        Assert.InRange(crank.MinVolts!.Value, 10.1, 10.6);
        Assert.InRange(idle!.Average, 13.9, 14.3);
        Assert.InRange(loaded!.Average, 13.5, 13.9);

        var report = ElectricalAnalyzer.Analyze(new ElectricalMeasurements { Rest = rest, Crank = crank, Idle = idle, Loaded = loaded });
        Assert.Equal(FindingLevel.Ok, report.Level);
        Assert.True(vehicle.EngineRunning);
    }
}
