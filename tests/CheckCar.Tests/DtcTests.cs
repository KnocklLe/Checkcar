using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

public class DtcDecodingTests
{
    [Fact]
    public void Can_WithCountByte()
    {
        var codes = ObdDecoders.DecodeDtcs([0x43, 0x02, 0x01, 0x33, 0x04, 0x20]);

        Assert.Equal(new[] { "P0133", "P0420" }, codes);
    }

    [Fact]
    public void Can_NoCodes()
    {
        Assert.Empty(ObdDecoders.DecodeDtcs([0x43, 0x00]));
    }

    [Fact]
    public void Can_CountLimitsPadding()
    {
        // Compteur = 1 : les octets suivants ne sont pas des codes.
        var codes = ObdDecoders.DecodeDtcs([0x43, 0x01, 0x03, 0x01, 0x55, 0x55]);

        Assert.Equal(new[] { "P0301" }, codes);
    }

    [Fact]
    public void Legacy_NoCountByte_PaddedWithZeros()
    {
        var codes = ObdDecoders.DecodeDtcs([0x43, 0x01, 0x33, 0x04, 0x20, 0x00, 0x00]);

        Assert.Equal(new[] { "P0133", "P0420" }, codes);
    }

    [Fact]
    public void Legacy_NoCodes()
    {
        Assert.Empty(ObdDecoders.DecodeDtcs([0x43, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]));
    }

    [Fact]
    public void NegativeResponse_IsParsedAsMessage()
    {
        var r = ElmResponseParser.Parse("04", "7E8 03 7F 04 22 00 00 00 00\r\r", ObdProtocol.Iso15765_4Can11Bit500, true);

        Assert.Equal("7F0422", Assert.Single(r.Messages).DataHex);
    }
}

public class DtcDatabaseTests
{
    [Fact]
    public void Database_IsLoaded() => Assert.True(DtcDatabase.Count > 400);

    [Fact]
    public void KnownCode()
    {
        var d = DtcDatabase.Lookup("p0420");

        Assert.True(d.IsKnown);
        Assert.Equal("P0420", d.Code);
        Assert.Contains("catalyseur", d.Description);
        Assert.Equal("Systèmes antipollution", d.Category);
        Assert.False(d.IsManufacturerSpecific);
    }

    [Fact]
    public void UnknownManufacturerCode_GetsCategory()
    {
        var d = DtcDatabase.Lookup("P1336");

        Assert.False(d.IsKnown);
        Assert.True(d.IsManufacturerSpecific);
        Assert.Equal("Allumage et ratés d'allumage", d.Category);
        Assert.Contains("constructeur", d.Description);
    }

    [Theory]
    [InlineData("P0301", false)]
    [InlineData("P1234", true)]
    [InlineData("P2463", false)]
    [InlineData("P3000", true)]
    [InlineData("P3400", false)]
    [InlineData("B1000", true)]
    [InlineData("B0001", false)]
    [InlineData("C2100", true)]
    [InlineData("U0100", false)]
    [InlineData("U1000", true)]
    public void ManufacturerSpecific(string code, bool expected) =>
        Assert.Equal(expected, DtcDatabase.IsManufacturerSpecific(code));

    [Theory]
    [InlineData("P0301", DtcSeverity.High)]
    [InlineData("P0217", DtcSeverity.High)]
    [InlineData("P0524", DtcSeverity.High)]
    [InlineData("U0100", DtcSeverity.High)]
    [InlineData("P0420", DtcSeverity.Moderate)]
    [InlineData("P0456", DtcSeverity.Low)]
    [InlineData("P0128", DtcSeverity.Low)]
    public void Severity(string code, DtcSeverity expected) =>
        Assert.Equal(expected, DtcDatabase.Severity(code));

    [Fact]
    public void Parse_IgnoresCommentsAndBadLines()
    {
        var tsv = "# commentaire\n\nP0420\tCatalyseur\nmauvaise ligne\nU0100\tPerte de communication\n";

        var map = DtcDatabase.Parse(new StringReader(tsv));

        Assert.Equal(2, map.Count);
        Assert.Equal("Catalyseur", map["P0420"]);
    }
}

/// <summary>Lecture et effacement des codes sur le véhicule simulé, pour chaque famille de protocole.</summary>
public class DtcSimulatorTests
{
    private static async Task<ObdService> ConnectAsync(ObdProtocol protocol, VirtualVehicle vehicle)
    {
        var transport = new SimulatedTransport(vehicle, protocol) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        await service.ConnectAsync();
        return service;
    }

    [Theory]
    [InlineData(ObdProtocol.Iso15765_4Can11Bit500)]
    [InlineData(ObdProtocol.Iso15765_4Can29Bit500)]
    [InlineData(ObdProtocol.Iso9141_2)]
    public async Task Read_MergesStoredPendingAndPermanent(ObdProtocol protocol)
    {
        var service = await ConnectAsync(protocol, new VirtualVehicle());

        var result = await service.ReadDtcsAsync();

        Assert.True(result.PermanentSupported);
        Assert.Equal(3, result.Codes.Count);

        var p0420 = Assert.Single(result.Codes, c => c.Code == "P0420");
        Assert.Equal(DtcStatus.Stored | DtcStatus.Permanent, p0420.Status);
        Assert.Equal("Moteur (ECM)", p0420.EcuName);

        Assert.Equal(DtcStatus.Stored, Assert.Single(result.Codes, c => c.Code == "P0133").Status);
        Assert.Equal(DtcStatus.Pending, Assert.Single(result.Codes, c => c.Code == "P0171").Status);

        // Les codes confirmés viennent en premier.
        Assert.Equal(DtcStatus.Pending, result.Codes[^1].Status);
        Assert.True(result.Status!.MilOn);
    }

    [Theory]
    [InlineData(ObdProtocol.Iso15765_4Can11Bit500)]
    [InlineData(ObdProtocol.Iso9141_2)]
    public async Task Read_ManyCodes_MultiFrameAndSeveralMessages(ObdProtocol protocol)
    {
        var vehicle = new VirtualVehicle();
        vehicle.StoredDtcs.Clear();
        vehicle.StoredDtcs.AddRange(["P0300", "P0301", "P0302", "P0303", "P0304"]);
        vehicle.TransmissionDtcs.Add("P0700");
        var service = await ConnectAsync(protocol, vehicle);

        var result = await service.ReadDtcsAsync();

        var stored = result.Codes.Where(c => c.Status.HasFlag(DtcStatus.Stored)).ToList();
        Assert.Equal(6, stored.Count);
        Assert.Contains(stored, c => c.Code == "P0700" && c.EcuName == "Boîte de vitesses (TCM)");
        Assert.All(stored.Where(c => c.Code.StartsWith("P030")), c => Assert.Equal(DtcSeverity.High, c.Info.Severity));
    }

    [Fact]
    public async Task Read_CleanCar_NoCodes()
    {
        var vehicle = new VirtualVehicle();
        vehicle.StoredDtcs.Clear();
        vehicle.PendingDtcs.Clear();
        vehicle.PermanentDtcs.Clear();
        var service = await ConnectAsync(ObdProtocol.Iso15765_4Can11Bit500, vehicle);

        var result = await service.ReadDtcsAsync();

        Assert.Empty(result.Codes);
        Assert.False(result.Status!.MilOn);
    }

    [Fact]
    public async Task Clear_RemovesStoredAndPending_ButNotPermanent()
    {
        var service = await ConnectAsync(ObdProtocol.Iso15765_4Can11Bit500, new VirtualVehicle());

        var clear = await service.ClearDtcsAsync();
        var after = await service.ReadDtcsAsync();

        Assert.True(clear.Success);
        Assert.Equal(new[] { "7E8", "7E9" }, clear.AcceptedBy.ToArray());
        var remaining = Assert.Single(after.Codes);
        Assert.Equal("P0420", remaining.Code);
        Assert.Equal(DtcStatus.Permanent, remaining.Status);
        Assert.False(after.Status!.MilOn);
    }

    [Fact]
    public async Task Clear_RefusedWhileEngineRunning()
    {
        var vehicle = new VirtualVehicle { RefuseClearWhileRunning = true };
        var service = await ConnectAsync(ObdProtocol.Iso15765_4Can11Bit500, vehicle);

        var clear = await service.ClearDtcsAsync();

        Assert.False(clear.Success);
        Assert.Equal(("7E8", (byte)0x22), Assert.Single(clear.RefusedBy));
        Assert.Contains("conditions non remplies", clear.Message);
        Assert.Equal(2, (await service.ReadDtcsAsync()).CountWith(DtcStatus.Stored));
    }

    [Fact]
    public async Task Clear_VehicleSilent_ReportsFailure()
    {
        var transport = new SimulatedTransport { SpeedFactor = 0 };
        var service = new ObdService(transport);
        await service.ConnectAsync();
        transport.Emulator.VehicleResponds = false;

        var clear = await service.ClearDtcsAsync();

        Assert.False(clear.Success);
        Assert.Contains("n'a pas confirmé", clear.Message);
    }
}
