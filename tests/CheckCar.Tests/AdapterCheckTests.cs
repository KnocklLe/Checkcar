using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;
using CheckCar.Core.Uds;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

public class AdapterCheckTests
{
    private static async Task<(ObdService Service, VehicleConnectionInfo Info)> ConnectAsync(
        ObdProtocol protocol = ObdProtocol.Iso15765_4Can11Bit500, bool cheapClone = false)
    {
        var transport = new SimulatedTransport(new VirtualVehicle(), protocol) { SpeedFactor = 0 };
        if (cheapClone)
            transport.Emulator.ImitateCheapClone();
        var service = new ObdService(transport);
        return (service, await service.ConnectAsync());
    }

    [Fact]
    public async Task GoodClone_EverythingWorks()
    {
        var (service, info) = await ConnectAsync();
        var report = info.Adapter!;

        Assert.Equal(AdapterVerdict.Good, report.Verdict);
        Assert.True(report.CanScanAllEcus);
        Assert.True(report.LikelyClone); // l'émulateur annonce « v1.5 », qui n'existe pas chez ELM Electronics
        Assert.All(report.Items, i => Assert.True(i.Supported));
        Assert.NotNull(report.AverageResponseMs);
        Assert.Same(report, service.Elm.Capabilities);

        // L'adressage OBD normal est rétabli : la lecture des codes marche toujours.
        Assert.Contains((await service.ReadDtcsAsync()).Codes, c => c.Code == "P0420");
    }

    [Fact]
    public async Task CheapClone_ScanBlocked_ButObdStillWorks()
    {
        var (service, info) = await ConnectAsync(cheapClone: true);
        var report = info.Adapter!;

        Assert.Equal("ELM327 v2.1", report.Version);
        Assert.Equal(AdapterVerdict.Limited, report.Verdict);
        Assert.False(report.CanScanAllEcus);
        Assert.Equal("ATCRA", report.ScanBlockedBy);
        Assert.False(report.Items.Single(i => i.Command == "ATCRA").Supported);
        Assert.True(report.Items.Single(i => i.Command == "ATCRA").IsProblem);
        Assert.Contains(report.Notes, n => n.Contains("impossible"));

        // Le scan explique pourquoi il ne peut pas se faire, au lieu de ne rien trouver.
        var scan = await new EcuScanner(service.Elm, "Renault").ScanAsync(deep: false);
        Assert.False(scan.Available);
        Assert.Contains("adaptateur refuse", scan.Message);

        Assert.Contains((await service.ReadDtcsAsync()).Codes, c => c.Code == "P0133");
    }

    [Fact]
    public async Task LegacyVehicle_CanCommandsNotTested()
    {
        var (_, info) = await ConnectAsync(ObdProtocol.Iso9141_2);
        var report = info.Adapter!;

        Assert.Null(report.Items.Single(i => i.Command == "ATCRA").Supported);
        Assert.Equal("Non testé", report.Items.Single(i => i.Command == "ATCRA").StateText);
        Assert.False(report.CanScanAllEcus);
        Assert.Equal(AdapterVerdict.Good, report.Verdict); // l'adaptateur n'y est pour rien
        Assert.Contains(report.Notes, n => n.Contains("pas en CAN"));
    }

    [Theory]
    [InlineData("ELM327 v1.5", true)]
    [InlineData("ELM327 v2.1", true)]
    [InlineData("ELM327 v1.4b", false)]
    [InlineData("ELM327 v2.3", false)]
    [InlineData(null, false)]
    public void CloneDetection(string? version, bool clone) =>
        Assert.Equal(clone, AdapterCheck.DetectClone(version).Clone);
}
