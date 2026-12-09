using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

/// <summary>Connexion complète (adaptateur + véhicule) via le simulateur, pour chaque famille de protocole.</summary>
public class SimulatorConnectionTests
{
    private static SimulatedTransport CreateTransport(ObdProtocol protocol, VirtualVehicle? vehicle = null) =>
        new(vehicle, protocol) { SpeedFactor = 0 };

    [Theory]
    [InlineData(ObdProtocol.Iso15765_4Can11Bit500, "7E8", "7E9")]
    [InlineData(ObdProtocol.Iso15765_4Can29Bit500, "18DAF110", "18DAF118")]
    [InlineData(ObdProtocol.Iso9141_2, "10", "18")]
    public async Task Connect_ReadsVinStatusAndEcus(ObdProtocol protocol, string engineId, string gearboxId)
    {
        await using var transport = CreateTransport(protocol);
        var service = new ObdService(transport);

        var info = await service.ConnectAsync();

        Assert.Equal(protocol, info.Protocol);
        Assert.Equal(Elm327Emulator.Version, info.AdapterVersion);
        Assert.Equal("VF1RFB00XJ1234567", info.Vin?.Vin);
        Assert.Equal("Renault", info.Vin?.Manufacturer);

        Assert.NotNull(info.Status);
        Assert.True(info.Status.MilOn);
        Assert.Equal(2, info.Status.DtcCount);

        Assert.Equal(new[] { engineId, gearboxId }, info.Ecus.Select(e => e.Id).ToArray());
        var engine = info.Ecus[0];
        Assert.Equal("Moteur (ECM)", engine.Name);
        Assert.Contains((byte)0x0C, engine.SupportedPids);  // régime (page 00)
        Assert.Contains((byte)0x31, engine.SupportedPids);  // page 20
        Assert.Contains((byte)0x42, engine.SupportedPids);  // page 40
        Assert.Equal(3, info.Ecus[1].SupportedPids.Count);

        Assert.InRange(info.BatteryVoltage ?? 0, 13.5, 14.5);
    }

    [Fact]
    public async Task IgnitionOff_ThrowsVehicleNotResponding()
    {
        await using var transport = CreateTransport(ObdProtocol.Iso15765_4Can11Bit500);
        transport.Emulator.VehicleResponds = false;
        var service = new ObdService(transport);

        var ex = await Assert.ThrowsAsync<VehicleNotRespondingException>(() => service.ConnectAsync());

        Assert.Equal(ElmError.UnableToConnect, ex.Error);
    }

    [Fact]
    public async Task CleanCar_MilOff()
    {
        var vehicle = new VirtualVehicle();
        vehicle.StoredDtcs.Clear();
        await using var transport = CreateTransport(ObdProtocol.Iso15765_4Can11Bit500, vehicle);
        var service = new ObdService(transport);

        var info = await service.ConnectAsync();

        Assert.False(info.Status!.MilOn);
        Assert.Equal(0, info.Status.DtcCount);
    }

    [Fact]
    public async Task Exchanges_AreReported()
    {
        await using var transport = CreateTransport(ObdProtocol.Iso15765_4Can11Bit500);
        var service = new ObdService(transport);
        var commands = new List<string>();
        service.Elm.Exchange += (_, e) => commands.Add(e.Command);

        await service.ConnectAsync();

        Assert.Equal("ATZ", commands[0]);
        Assert.Contains("ATH1", commands);
        Assert.Contains("0100", commands);
        Assert.Contains("0902", commands);
    }
}
