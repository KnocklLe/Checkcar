using CheckCar.Core.Elm327;
using CheckCar.Core.Live;
using CheckCar.Core.Obd;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

public class PidRegistryTests
{
    [Fact]
    public void Pids_AreUnique() =>
        Assert.Equal(PidRegistry.All.Count, PidRegistry.All.Select(p => p.Pid).Distinct().Count());

    [Fact]
    public void Groups_AreKnown() =>
        Assert.All(PidRegistry.All, p => Assert.Contains(p.Group, PidRegistry.Groups));

    [Theory]
    [InlineData(0x0C, new byte[] { 0x1A, 0xF8 }, 1726)]      // régime
    [InlineData(0x0D, new byte[] { 0x5A }, 90)]              // vitesse
    [InlineData(0x05, new byte[] { 0x80 }, 88)]              // température d'eau
    [InlineData(0x04, new byte[] { 0xFF }, 100)]             // charge
    [InlineData(0x06, new byte[] { 0x80 }, 0)]               // correction de richesse
    [InlineData(0x06, new byte[] { 0x00 }, -100)]
    [InlineData(0x10, new byte[] { 0x01, 0x5E }, 3.5)]       // débit d'air
    [InlineData(0x0E, new byte[] { 0x94 }, 10)]              // avance
    [InlineData(0x42, new byte[] { 0x37, 0x14 }, 14.1)]      // tension
    [InlineData(0x14, new byte[] { 0x5A, 0x80 }, 0.45)]      // sonde lambda
    [InlineData(0x23, new byte[] { 0x27, 0x10 }, 1000)]      // rampe : 10 000 × 10 kPa = 1 000 bar
    [InlineData(0x3C, new byte[] { 0x1A, 0x90 }, 640)]       // catalyseur
    [InlineData(0x44, new byte[] { 0x80, 0x00 }, 1)]         // lambda commandé
    public void Decode(byte pid, byte[] data, double expected)
    {
        var def = PidRegistry.Get(pid)!;

        Assert.Equal(data.Length, def.ByteCount);
        Assert.Equal(expected, def.Decode(data), 3);
    }

    [Fact]
    public void Format_UsesFrenchDecimals() =>
        Assert.Equal("14,10 V", PidRegistry.Get(0x42)!.FormatWithUnit(14.1));
}

public class LiveDataReaderTests
{
    private static async Task<(ObdService Service, List<string> Commands)> ConnectAsync(
        ObdProtocol protocol, VirtualVehicle? vehicle = null)
    {
        var transport = new SimulatedTransport(vehicle, protocol) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        var info = await service.ConnectAsync();
        var commands = new List<string>();
        service.Elm.Exchange += (_, e) => commands.Add(e.Command);
        _lastInfo = info;
        return (service, commands);
    }

    private static VehicleConnectionInfo? _lastInfo;

    [Fact]
    public void SplitMode01_MultiplePids()
    {
        var msg = new EcuMessage("7E8", [0x41, 0x0C, 0x1A, 0xF8, 0x0D, 0x32, 0x05, 0x80]);

        var parts = LiveDataReader.SplitMode01([msg]).ToList();

        Assert.Equal(new byte[] { 0x0C, 0x0D, 0x05 }, parts.Select(p => p.Pid).ToArray());
        Assert.Equal(new byte[] { 0x1A, 0xF8 }, parts[0].Data);
    }

    [Fact]
    public void SplitMode01_StopsAtUnknownPid()
    {
        var msg = new EcuMessage("7E8", [0x41, 0x0D, 0x32, 0xEE, 0x01, 0x05, 0x80]);

        Assert.Single(LiveDataReader.SplitMode01([msg]));
    }

    [Fact]
    public async Task AvailableRequests_PreferEngineEcu()
    {
        await ConnectAsync(ObdProtocol.Iso15765_4Can11Bit500);

        var requests = LiveDataReader.AvailableRequests(_lastInfo!);

        Assert.Equal("7E8", requests.Single(r => r.Pid.Pid == 0x0C).EcuId);
        Assert.Contains(requests, r => r.Pid.Pid == 0x5C); // page 40
        Assert.DoesNotContain(requests, r => r.Pid.Pid == 0x23); // non géré par la voiture de démo
    }

    [Fact]
    public async Task Can_GroupsUpToSixPidsPerRequest()
    {
        var (service, commands) = await ConnectAsync(ObdProtocol.Iso15765_4Can11Bit500);
        var requests = LiveDataReader.AvailableRequests(_lastInfo!).Take(9).ToList();
        var reader = new LiveDataReader(service);

        var values = await reader.ReadAsync(requests);

        Assert.True(reader.MultiPidEnabled);
        Assert.Equal(9, values.Count);
        Assert.Equal(2, commands.Count);              // 6 + 3
        Assert.Equal(14, commands[0].Length);         // « 01 » + 6 PIDs
    }

    [Fact]
    public async Task Legacy_OnePidPerRequest()
    {
        var (service, commands) = await ConnectAsync(ObdProtocol.Iso9141_2);
        var requests = LiveDataReader.AvailableRequests(_lastInfo!).Take(4).ToList();
        var reader = new LiveDataReader(service);

        var values = await reader.ReadAsync(requests);

        Assert.False(reader.MultiPidEnabled);
        Assert.Equal(4, values.Count);
        Assert.Equal(4, commands.Count);
    }

    [Fact]
    public async Task FallsBackToSinglePid_WhenGroupedRequestsUnsupported()
    {
        var vehicle = new VirtualVehicle { SupportsMultiPidRequests = false };
        var (service, _) = await ConnectAsync(ObdProtocol.Iso15765_4Can11Bit500, vehicle);
        var requests = LiveDataReader.AvailableRequests(_lastInfo!).Take(12).ToList();
        var reader = new LiveDataReader(service);

        var values = await reader.ReadAsync(requests);

        Assert.False(reader.MultiPidEnabled);
        Assert.Equal(12, values.Count);
    }

    [Fact]
    public async Task Values_ArePlausible()
    {
        var (service, _) = await ConnectAsync(ObdProtocol.Iso15765_4Can29Bit500);
        var wanted = new byte[] { 0x0C, 0x0D, 0x05, 0x42, 0x10, 0x11 };
        var requests = LiveDataReader.AvailableRequests(_lastInfo!).Where(r => wanted.Contains(r.Pid.Pid)).ToList();
        var reader = new LiveDataReader(service);

        var values = await reader.ReadAsync(requests);

        Assert.InRange(values[0x0C], 700, 3000);   // régime
        Assert.InRange(values[0x0D], 0, 95);       // vitesse
        Assert.InRange(values[0x05], -10, 95);     // température d'eau
        Assert.InRange(values[0x42], 13.5, 14.5);  // tension
        Assert.InRange(values[0x10], 0.5, 40);     // débit d'air
        Assert.InRange(values[0x11], 10, 80);      // papillon
    }

    [Fact]
    public async Task SilentVehicle_ReturnsNothing_AndKeepsGroupedMode()
    {
        var transport = new SimulatedTransport { SpeedFactor = 0 };
        var service = new ObdService(transport);
        var info = await service.ConnectAsync();
        var requests = LiveDataReader.AvailableRequests(info).Take(8).ToList();
        var reader = new LiveDataReader(service);
        transport.Emulator.VehicleResponds = false;

        for (var i = 0; i < 3; i++)
            Assert.Empty(await reader.ReadAsync(requests));

        Assert.True(reader.MultiPidEnabled);
    }
}
