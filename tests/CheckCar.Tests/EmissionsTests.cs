using CheckCar.Core.Elm327;
using CheckCar.Core.Emissions;
using CheckCar.Core.Live;
using CheckCar.Core.Obd;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

public class ReadinessDecoderTests
{
    [Fact]
    public void Spark_EvapNotDone()
    {
        // MIL allumé, 2 codes ; continus équipés et faits ; catalyseur, EVAP, sonde, chauffage ; EVAP pas fait.
        var s = ReadinessDecoder.Decode([0x82, 0x07, 0x65, 0x04]);

        Assert.True(s.MilOn);
        Assert.Equal(2, s.DtcCount);
        Assert.False(s.IsCompressionIgnition);
        Assert.Equal(7, s.SupportedCount);
        Assert.Equal(1, s.IncompleteCount);
        Assert.False(s.Find("evap")!.Complete);
        Assert.True(s.Find("catalyst")!.Complete);
        Assert.False(s.Find("secondary-air")!.Supported);
    }

    [Fact]
    public void Diesel_UsesDieselMonitors()
    {
        // Bit 3 de B = diesel ; C = NMHC, NOx, suralimentation, capteurs, FAP, EGR ; FAP pas fait.
        var s = ReadinessDecoder.Decode([0x00, 0x0F, 0xEB, 0x40]);

        Assert.True(s.IsCompressionIgnition);
        Assert.Null(s.Find("catalyst"));
        Assert.False(s.Find("pm-filter")!.Complete);
        Assert.True(s.Find("nox")!.Supported);
        Assert.Equal(9, s.SupportedCount);
        Assert.Equal(1, s.IncompleteCount);
    }

    [Fact]
    public void ContinuousMonitors_Incomplete()
    {
        var s = ReadinessDecoder.Decode([0x00, 0x37, 0x00, 0x00]);

        Assert.False(s.Find("misfire")!.Complete);
        Assert.False(s.Find("fuel")!.Complete);
        Assert.True(s.Find("components")!.Complete);
        Assert.Equal(2, s.IncompleteCount);
    }

    [Fact]
    public void Merge_IncompleteIfAnyEcuIncomplete()
    {
        var engine = ReadinessDecoder.Decode([0x81, 0x07, 0x65, 0x04]);
        var gearbox = ReadinessDecoder.Decode([0x00, 0x44, 0x00, 0x00]); // composants pas faits

        var merged = ReadinessDecoder.Merge([engine, gearbox])!;

        Assert.True(merged.MilOn);
        Assert.False(merged.Find("components")!.Complete);
        Assert.Equal(2, merged.IncompleteCount);
    }

    [Fact]
    public void CycleState()
    {
        var cycle = ReadinessDecoder.Decode([0x00, 0x07, 0x61, 0x01]);

        Assert.Equal(DriveCycleState.Incomplete, ReadinessDecoder.CycleStateOf(cycle, "catalyst"));
        Assert.Equal(DriveCycleState.Disabled, ReadinessDecoder.CycleStateOf(cycle, "evap"));
        Assert.Equal(DriveCycleState.Complete, ReadinessDecoder.CycleStateOf(cycle, "o2-sensor"));
        Assert.Equal(DriveCycleState.Unknown, ReadinessDecoder.CycleStateOf(null, "catalyst"));
    }

    [Fact]
    public void TooShort_Throws() =>
        Assert.Throws<ArgumentException>(() => ReadinessDecoder.Decode([0x00, 0x07]));
}

public class Mode06DecoderTests
{
    [Fact]
    public void Decode_TwoTests_WithLimits()
    {
        byte[] data =
        [
            0x46,
            0x01, 0x05, 0x10, 0x01, 0x8B, 0x00, 0x00, 0x01, 0x5E,   // 395 ms, maxi 350 → échec
            0x01, 0x06, 0x10, 0x00, 0x76, 0x00, 0x00, 0x01, 0x5E,   // 118 ms → réussi
        ];

        var tests = Mode06Catalog.Decode("7E8", data).ToList();

        Assert.Equal(2, tests.Count);
        Assert.Equal(395, tests[0].Value);
        Assert.Equal(350, tests[0].Max);
        Assert.False(tests[0].Passed);
        Assert.True(tests[1].Passed);
        Assert.Equal("Sonde lambda rangée 1, sonde 1", tests[0].MonitorName);
        Assert.Equal("Temps de bascule riche → pauvre", tests[0].TestName);
        Assert.Equal("395 ms", tests[0].Scaling.Format(tests[0].Value));
    }

    [Fact]
    public void Decode_IgnoresIncompleteBlock()
    {
        byte[] data = [0x46, 0x21, 0x80, 0x20, 0x00, 0x2E, 0x00, 0x40, 0x01, 0x00, 0x21, 0x81];

        Assert.Single(Mode06Catalog.Decode("7E8", data));
    }

    [Fact]
    public void SignedUnit()
    {
        var t = new MonitorTestResult("7E8", 0x01, 0x81, 0x8C, 0xFF9C, 0xFF00, 0x0064);

        Assert.Equal(-1.0, t.Value, 3);
        Assert.Equal(-2.56, t.Min, 3);
        Assert.True(t.Passed);
    }

    [Fact]
    public void TemperatureOffset() =>
        Assert.Equal(60, Mode06Catalog.Scaling(0x16).Convert(1000), 3);

    [Fact]
    public void NoLimits_IsInformative()
    {
        var t = new MonitorTestResult("7E8", 0xA3, 0x0B, 0x24, 3, 0, 0);

        Assert.False(t.HasLimits);
        Assert.True(t.Passed);
        Assert.Equal("Ratés d'allumage, cylindre 2", t.MonitorName);
        Assert.Equal("Ratés : moyenne des 10 derniers trajets", t.TestName);
    }

    [Theory]
    [InlineData(0x02, "Sonde lambda rangée 1, sonde 2")]
    [InlineData(0x05, "Sonde lambda rangée 2, sonde 1")]
    [InlineData(0x21, "Catalyseur, rangée 1")]
    [InlineData(0x45, "Chauffage sonde lambda rangée 2, sonde 1")]
    [InlineData(0xB0, "Filtre à particules, rangée 1")]
    [InlineData(0xEE, "Moniteur EE")]
    public void MonitorNames(byte mid, string expected) =>
        Assert.Equal(expected, Mode06Catalog.MonitorName(mid));

    [Theory]
    [InlineData(0x0A, 1)]   // 0,122 mV
    [InlineData(0x0B, 3)]   // 0,001 V
    [InlineData(0x10, 0)]   // 1 ms
    [InlineData(0x20, 3)]   // 1/256
    public void Decimals(byte unit, int expected) =>
        Assert.Equal(expected, Mode06Catalog.Scaling(unit).Decimals);

    [Fact]
    public void UnknownUnit_IsRaw() =>
        Assert.Equal(1234, Mode06Catalog.Scaling(0x77).Convert(1234));
}

public class FreezeFrameDecoderTests
{
    [Fact]
    public void Rpm()
    {
        var v = FreezeFrameDecoder.DecodeValue(0x0C, [0x21, 0x70])!;

        Assert.Equal("Régime moteur", v.Name);
        Assert.Equal(PidRegistry.Get(0x0C)!.FormatWithUnit(2140), v.Text);
    }

    [Fact]
    public void FuelSystemStatus() =>
        Assert.StartsWith("Boucle fermée", FreezeFrameDecoder.DecodeValue(0x03, [0x02, 0x00])!.Text);

    [Fact]
    public void UnknownOrShort_ReturnsNull()
    {
        Assert.Null(FreezeFrameDecoder.DecodeValue(0xEE, [0x01]));
        Assert.Null(FreezeFrameDecoder.DecodeValue(0x0C, [0x21]));
    }
}

public class EmissionsSimulatorTests
{
    private static async Task<(EmissionsReader Reader, ObdService Service, HashSet<byte> Pids)> ConnectAsync(
        ObdProtocol protocol, VirtualVehicle? vehicle = null)
    {
        var transport = new SimulatedTransport(vehicle, protocol) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        var info = await service.ConnectAsync();
        var pids = info.Ecus.SelectMany(e => e.SupportedPids).ToHashSet();
        return (new EmissionsReader(service), service, pids);
    }

    [Theory]
    [InlineData(ObdProtocol.Iso15765_4Can11Bit500)]
    [InlineData(ObdProtocol.Iso15765_4Can29Bit500)]
    [InlineData(ObdProtocol.Iso9141_2)]
    [InlineData(ObdProtocol.Iso14230_4KwpFast)]
    public async Task Readiness_DemoCar(ObdProtocol protocol)
    {
        var (reader, _, pids) = await ConnectAsync(protocol);

        var report = await reader.ReadReadinessAsync(pids);

        Assert.True(report.SinceCleared.MilOn);
        Assert.Equal(7, report.SinceCleared.SupportedCount);
        Assert.Equal(1, report.SinceCleared.IncompleteCount);
        Assert.False(report.SinceCleared.Find("evap")!.Complete);
        Assert.Equal(10, report.WarmUpsSinceCleared);
        Assert.Equal(1520, report.DistanceSinceClearedKm);
        Assert.Equal(2460, report.MinutesSinceCleared);
        Assert.Equal(37, report.DistanceWithMilKm);

        // Trajet en cours : l'EVAP est désactivé, le catalyseur pas encore testé (moteur juste démarré).
        Assert.NotNull(report.ThisDriveCycle);
        Assert.Equal(DriveCycleState.Disabled, report.CycleStateOf("evap"));
        Assert.Equal(DriveCycleState.Incomplete, report.CycleStateOf("catalyst"));
    }

    [Fact]
    public async Task Readiness_AfterClear_TestsRestartThenComplete()
    {
        var vehicle = new VirtualVehicle();
        var (reader, service, pids) = await ConnectAsync(ObdProtocol.Iso15765_4Can11Bit500, vehicle);

        await service.ClearDtcsAsync();
        var justCleared = await reader.ReadReadinessAsync(pids);

        Assert.True(justCleared.SinceCleared.IncompleteCount >= 4);
        Assert.False(justCleared.SinceCleared.Find("catalyst")!.Complete);
        Assert.Equal(0, justCleared.WarmUpsSinceCleared);
        Assert.Equal(0, justCleared.DistanceWithMilKm);

        vehicle.TimeShift = TimeSpan.FromMinutes(2);
        var later = await reader.ReadReadinessAsync(pids);

        Assert.Equal(1, later.SinceCleared.IncompleteCount);   // seul l'EVAP reste à faire
        Assert.InRange(later.DistanceSinceClearedKm!.Value, 1, 2);
        Assert.InRange(later.MinutesSinceCleared!.Value, 1, 3);
    }

    [Fact]
    public async Task Readiness_VehicleSilent_Throws()
    {
        var transport = new SimulatedTransport { SpeedFactor = 0 };
        var service = new ObdService(transport);
        await service.ConnectAsync();
        transport.Emulator.VehicleResponds = false;

        await Assert.ThrowsAsync<CheckCar.Core.Dtc.ObdCommunicationException>(
            () => new EmissionsReader(service).ReadReadinessAsync());
    }

    [Theory]
    [InlineData(ObdProtocol.Iso15765_4Can11Bit500)]
    [InlineData(ObdProtocol.Iso15765_4Can29Bit500)]
    [InlineData(ObdProtocol.Iso9141_2)]
    [InlineData(ObdProtocol.SaeJ1850Pwm)]
    public async Task FreezeFrame_DemoCar(ObdProtocol protocol)
    {
        var (reader, _, _) = await ConnectAsync(protocol);

        var frames = await reader.ReadFreezeFramesAsync();

        var frame = Assert.Single(frames);
        Assert.Equal("Moteur (ECM)", frame.EcuName);
        Assert.Equal("P0133", frame.TriggerDtc);
        Assert.Equal(12, frame.Values.Count);
        Assert.Equal(PidRegistry.Get(0x0D)!.FormatWithUnit(74), frame.Values.Single(v => v.Pid == 0x0D).Text);
        Assert.Equal(0x03, frame.Values[0].Pid); // dans l'ordre des PIDs
    }

    [Fact]
    public async Task FreezeFrame_ClearedWithCodes()
    {
        var (reader, service, _) = await ConnectAsync(ObdProtocol.Iso15765_4Can11Bit500);

        await service.ClearDtcsAsync();

        Assert.Empty(await reader.ReadFreezeFramesAsync());
    }

    [Theory]
    [InlineData(ObdProtocol.Iso15765_4Can11Bit500)]
    [InlineData(ObdProtocol.Iso15765_4Can29Bit250)]
    public async Task Mode06_DemoCar(ObdProtocol protocol)
    {
        var (reader, _, _) = await ConnectAsync(protocol);

        var result = await reader.ReadMonitorTestsAsync();

        Assert.True(result.Available);
        Assert.Equal(17, result.Tests.Count);
        Assert.Equal(2, result.FailedCount);
        Assert.Contains(result.Tests, t => t is { Mid: 0x21, Passed: false });
        Assert.Contains(result.Tests, t => t is { Mid: 0xA5, Tid: 0x0C });   // page A0 atteinte
        Assert.Equal(0.18, result.Tests.Single(t => t.Mid == 0x21).Value, 2);
    }

    [Fact]
    public async Task Mode06_ResetAfterClear_ThenBack()
    {
        var vehicle = new VirtualVehicle();
        var (reader, service, _) = await ConnectAsync(ObdProtocol.Iso15765_4Can11Bit500, vehicle);

        await service.ClearDtcsAsync();
        var justCleared = await reader.ReadMonitorTestsAsync();

        Assert.Equal(0, justCleared.FailedCount);
        Assert.All(justCleared.Tests, t => Assert.False(t.HasLimits));

        vehicle.TimeShift = TimeSpan.FromMinutes(2);
        Assert.Equal(2, (await reader.ReadMonitorTestsAsync()).FailedCount);
    }

    [Fact]
    public async Task Mode06_Legacy_Unavailable()
    {
        var (reader, _, _) = await ConnectAsync(ObdProtocol.Iso9141_2);

        var result = await reader.ReadMonitorTestsAsync();

        Assert.False(result.Available);
        Assert.NotNull(result.Message);
        Assert.Empty(result.Tests);
    }
}
