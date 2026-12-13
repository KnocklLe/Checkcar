using CheckCar.Core.Checkup;
using CheckCar.Core.Elm327;
using CheckCar.Core.Live;
using CheckCar.Core.Obd;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

/// <summary>Mesures diesel du mode 01 : plusieurs valeurs par PID, l'octet A dit lesquelles existent.</summary>
public class DieselPidTests
{
    private static double Decode(byte pid, params byte[] data) => PidRegistry.Get(pid)!.Decode(data);

    [Fact]
    public void DpfPressure_SignedHundredthsOfKpa_ShownInMbar()
    {
        Assert.Equal(48, Decode(0x7A, 0x01, 0x01, 0xE0, 0, 0, 0, 0), 3);      // 480 × 0,01 kPa = 4,8 kPa = 48 mbar
        Assert.Equal(-1.5, Decode(0x7A, 0x01, 0xFF, 0xF1, 0, 0, 0, 0), 3);    // -15 × 0,01 kPa
    }

    [Fact]
    public void DpfPressure_NotSupported_IsNaN() =>
        Assert.True(double.IsNaN(Decode(0x7A, 0x06, 0x01, 0xE0, 0, 0, 0, 0)));

    [Fact]
    public void DpfTemperature_InletThenOutlet()
    {
        Assert.Equal(560, Decode(0x7C, 0x01, 0x17, 0x70, 0, 0, 0, 0, 0, 0), 3);   // 6000 / 10 - 40
        Assert.Equal(560, Decode(0x7C, 0x02, 0, 0, 0x17, 0x70, 0, 0, 0, 0), 3);   // sortie seulement
        Assert.True(double.IsNaN(Decode(0x7C, 0x00, 0x18, 0x38, 0, 0, 0, 0, 0, 0)));
    }

    [Fact]
    public void BoostDeviation_ActualMinusCommanded()
    {
        // Consigne 200 kPa (6400/32), réelle 150 kPa (4800/32).
        Assert.Equal(-50, Decode(0x70, 0x03, 0x19, 0x00, 0x12, 0xC0, 0, 0, 0, 0, 0x02), 3);
        Assert.True(double.IsNaN(Decode(0x70, 0x01, 0x19, 0x00, 0x12, 0xC0, 0, 0, 0, 0, 0x02)));
    }

    [Fact]
    public async Task DieselDemoCar_GivesDieselMeasures()
    {
        var vehicle = new VirtualVehicle();
        vehicle.UseDieselScenario();
        await using var transport = new SimulatedTransport(vehicle, ObdProtocol.Iso15765_4Can11Bit500) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        var info = await service.ConnectAsync();

        Assert.True(info.Status?.IsCompressionIgnition);
        var engine = info.Ecus[0];
        Assert.Contains((byte)0x7A, engine.SupportedPids);
        Assert.Contains((byte)0x7C, engine.SupportedPids);
        Assert.Contains((byte)0x70, engine.SupportedPids);

        var requests = LiveDataReader.AvailableRequests(info).Where(r => PidRegistry.DieselPids.Contains(r.Pid.Pid)).ToList();
        var values = await new LiveDataReader(service).ReadAsync(requests);

        Assert.InRange(values[0x7A], 30, 80);    // filtre chargé : 48 mbar au ralenti
        Assert.True(values.ContainsKey(0x7C));
        Assert.True(values.ContainsKey(0x70));
    }

    [Fact]
    public async Task PetrolDemoCar_HasNoDieselMeasures()
    {
        await using var transport = new SimulatedTransport(null, ObdProtocol.Iso15765_4Can11Bit500) { SpeedFactor = 0 };
        var info = await new ObdService(transport).ConnectAsync();

        Assert.DoesNotContain(info.Ecus[0].SupportedPids, PidRegistry.DieselPids.Contains);
    }
}

public class TripAnalyzerTests
{
    private static readonly DateTime Start = new(2026, 12, 13, 8, 0, 0);

    private static TripDiagnosis Analyze(string scenario) => TripAnalyzer.Analyze(TripScenarios.Get(scenario).Build(Start));

    private static TripFinding Finding(TripDiagnosis d, string topic) => Assert.Single(d.Findings, f => f.Topic == topic);

    [Fact]
    public void HealthyPetrol_NothingToCheck()
    {
        var d = Analyze("demo-essence-normal");

        Assert.All(d.Findings, f => Assert.True(f.Level <= FindingLevel.Info, $"{f.Topic} : {f.Title}"));
        Assert.Equal(FindingLevel.Ok, Finding(d, TripAnalyzer.TopicCharging).Level);
        Assert.Equal(FindingLevel.Ok, Finding(d, TripAnalyzer.TopicMixture).Level);
        Assert.Equal(FindingLevel.Ok, Finding(d, TripAnalyzer.TopicIdle).Level);
        Assert.Contains(d.Findings, f => f.Title == "Montée en température normale");
        Assert.False(d.Diesel);
    }

    [Fact]
    public void ThermostatStuckOpen_IsFound()
    {
        var f = Finding(Analyze("demo-essence-thermostat"), TripAnalyzer.TopicCooling);

        Assert.Equal(FindingLevel.Warning, f.Level);
        Assert.Contains("thermostat", f.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AirLeak_LeanAtIdleOnly()
    {
        var f = Finding(Analyze("demo-essence-prise-air"), TripAnalyzer.TopicMixture);

        Assert.Equal(FindingLevel.Warning, f.Level);
        Assert.StartsWith("Prise d'air probable", f.Title);
    }

    [Fact]
    public void WeakAlternator_IsFound()
    {
        var f = Finding(Analyze("demo-essence-alternateur"), TripAnalyzer.TopicCharging);

        Assert.Equal(FindingLevel.Warning, f.Level);
        Assert.Equal("Charge faible en roulant", f.Title);
    }

    [Fact]
    public void WornCatalyst_DownstreamCopiesUpstream()
    {
        var f = Finding(Analyze("demo-essence-catalyseur"), TripAnalyzer.TopicCatalyst);

        Assert.Equal(FindingLevel.Warning, f.Level);
        Assert.Equal("Catalyseur probablement usé", f.Title);
    }

    [Fact]
    public void Catalyst_TooFewReadingsPerSecond_NotJudged()
    {
        var trip = TripScenarios.Get("demo-essence-catalyseur").Build(Start);
        var slow = new TripRecording
        {
            Start = trip.Start,
            Channels = trip.Channels,
            Samples = trip.Samples.Where((_, i) => i % 5 == 0).ToList(),   // 1 relevé par seconde
        };

        var d = TripAnalyzer.Analyze(slow);

        Assert.DoesNotContain(d.Findings, f => f.Topic == TripAnalyzer.TopicCatalyst);
        Assert.Contains(d.NotChecked, n => n.StartsWith("Catalyseur") && n.Contains("par seconde"));
    }

    [Fact]
    public void Catalyst_DoubledReadings_DoNotFakeAFastRate()
    {
        // 1 relevé par seconde, chacun en double au même instant : ce n'est pas 2 relevés par seconde.
        var trip = TripScenarios.Get("demo-essence-catalyseur").Build(Start);
        var slow = trip.Samples.Where((_, i) => i % 5 == 0).ToList();
        var doubled = new TripRecording
        {
            Start = trip.Start,
            Channels = trip.Channels,
            Samples = slow.Concat(slow).Reverse().ToList(),   // en double et dans le désordre
        };

        var d = TripAnalyzer.Analyze(doubled);

        Assert.DoesNotContain(d.Findings, f => f.Topic == TripAnalyzer.TopicCatalyst);
        Assert.Contains(d.NotChecked, n => n.StartsWith("Catalyseur") && n.Contains("par seconde"));
    }

    [Fact]
    public void HealthyDiesel_RegenerationNoticed()
    {
        var d = Analyze("demo-diesel-normal");

        Assert.True(d.Diesel);
        Assert.All(d.Findings, f => Assert.True(f.Level <= FindingLevel.Info, $"{f.Topic} : {f.Title}"));
        Assert.Contains(d.Findings, f => f is { Topic: TripAnalyzer.TopicDpf, Title: "Filtre à particules normal" });
        Assert.Contains(d.Findings, f => f.Title.StartsWith("Régénération") && f.Detail.Contains("pendant la régénération"));
        Assert.Contains(d.Findings, f => f is { Topic: TripAnalyzer.TopicBoost, Level: FindingLevel.Ok });
        Assert.Equal(FindingLevel.Ok, Finding(d, TripAnalyzer.TopicEgr).Level);
        // Pas de richesse ni de catalyseur à juger sur un diesel, et on ne le reproche pas.
        Assert.DoesNotContain(d.NotChecked, n => n.StartsWith("Richesse") || n.StartsWith("Catalyseur"));
    }

    [Fact]
    public void LoadedDpfWeakTurboCloggedEgr_AllFound()
    {
        var d = Analyze("demo-diesel-fap");

        var dpf = Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicDpf && f.Level == FindingLevel.Warning);
        Assert.Equal("Filtre à particules chargé ou colmaté", dpf.Title);
        Assert.Contains(d.Findings, f => f is { Topic: TripAnalyzer.TopicBoost, Title: "Le turbo n'atteint pas sa consigne" });
        Assert.Contains(d.Findings, f => f is { Topic: TripAnalyzer.TopicBoost, Title: "Pression de turbo faible" });
        var egr = Finding(d, TripAnalyzer.TopicEgr);
        Assert.Equal(FindingLevel.Warning, egr.Level);
        Assert.Contains("moins que demandé", egr.Detail);
        Assert.Equal("Points à vérifier", d.Title);
    }

    [Fact]
    public void Diesel_WithoutDpfMeasures_SaysTheCarMayNotGiveThem()
    {
        var trip = TripScenarios.Get("demo-diesel-normal").Build(Start);
        var keep = trip.Channels.Select((c, i) => (c, i)).Where(x => !PidRegistry.DieselPids.Contains(x.c.Pid)).ToList();
        var reduced = new TripRecording
        {
            Start = trip.Start,
            Diesel = true,
            Channels = keep.Select(x => x.c).ToList(),
            Samples = trip.Samples.Select(s => new TripSample(s.Seconds, keep.Select(x => s.Values[x.i]).ToArray())).ToList(),
        };

        var d = TripAnalyzer.Analyze(reduced);

        Assert.Contains(d.NotChecked, n => n.StartsWith("Filtre à particules") && n.Contains("outil de la marque"));
    }

    [Fact]
    public void ShortTrip_NotAnalyzed()
    {
        var trip = TripScenarios.Get("demo-essence-normal").Build(Start);
        var shortTrip = new TripRecording { Start = Start, Channels = trip.Channels, Samples = trip.Samples.Take(60).ToList() };

        var d = TripAnalyzer.Analyze(shortTrip);

        Assert.Empty(d.Findings);
        Assert.Null(d.Level);
        Assert.Equal("Analyse impossible", d.Title);
        Assert.Contains("trop court", Assert.Single(d.NotChecked));
    }

    [Fact]
    public void OnlyRpm_ListsWhatIsMissing()
    {
        var samples = Enumerable.Range(0, 600).Select(i => new TripSample(i, [800.0 + i % 3])).ToList();
        var trip = new TripRecording { Start = Start, Channels = [new TripChannel(0x0C, "Régime", "tr/min", 0)], Samples = samples };

        var d = TripAnalyzer.Analyze(trip);

        Assert.Contains(d.NotChecked, n => n.StartsWith("Refroidissement"));
        Assert.Contains(d.NotChecked, n => n.StartsWith("Charge"));
        Assert.Contains(d.NotChecked, n => n.StartsWith("Richesse"));
    }

    [Fact]
    public void Analysis_IsDeterministic_AndSortedBySeverity()
    {
        var a = Analyze("demo-diesel-fap");
        var b = Analyze("demo-diesel-fap");

        Assert.Equal(a.Findings, b.Findings);
        Assert.Equal(a.Findings.OrderByDescending(f => f.Level).Select(f => f.Level), a.Findings.Select(f => f.Level));
    }

    [Fact]
    public void AllScenarios_SurviveSaveAndLoad()
    {
        var folder = Path.Combine(Path.GetTempPath(), "checkcar-trips-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new TripStore(folder);
            foreach (var scenario in TripScenarios.All)
            {
                var trip = scenario.Build(Start);
                var loaded = TripStore.Load(store.Save(trip))!;
                Assert.Equal(trip.Diesel, loaded.Diesel);
                Assert.Equal(TripAnalyzer.Analyze(trip).Findings.Select(f => f.Title), TripAnalyzer.Analyze(loaded).Findings.Select(f => f.Title));
            }
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void TripSummary_IgnoresCrankingVoltage()
    {
        // Démarrage : la tension tombe à 10 V au démarreur puis remonte à 14 V moteur tournant.
        var samples = new List<TripSample>();
        for (var t = 0; t < 120; t++)
        {
            var rpm = t < 3 ? 200.0 : 850;
            var volt = t < 3 ? 10.1 : 14.1;
            samples.Add(new TripSample(t, [rpm, volt]));
        }

        var trip = new TripRecording
        {
            Start = Start,
            Channels = [new TripChannel(0x0C, "Régime", "tr/min", 0), new TripChannel(0x42, "Tension", "V", 2)],
            Samples = samples,
        };

        Assert.DoesNotContain(trip.Summarize().Alerts, a => a.Contains("Tension descendue"));
    }
}
