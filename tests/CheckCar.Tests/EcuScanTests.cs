using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;
using CheckCar.Core.Uds;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

public class UdsDecodingTests
{
    [Theory]
    [InlineData(0x13, "Circuit ouvert")]
    [InlineData(0x1F, "Circuit intermittent")]
    [InlineData(0x11, "Court-circuit à la masse")]
    [InlineData(0x87, "Message manquant")]
    public void FaultTypes(byte ftb, string expected) => Assert.Equal(expected, UdsCodes.DescribeFaultType(ftb));

    [Fact]
    public void FaultType_ZeroOrUnknown_IsNull()
    {
        Assert.Null(UdsCodes.DescribeFaultType(0x00));
        Assert.Null(UdsCodes.DescribeFaultType(0xEE));
    }

    private static EcuDtc Dtc(byte status, DiagProtocol protocol = DiagProtocol.Uds, string code = "C0035", byte ftb = 0x1F) =>
        new(code, ftb, status, protocol, DtcDatabase.Lookup(code));

    [Theory]
    [InlineData(0x09, true, true, false, "présent")]
    [InlineData(0x28, false, true, false, "mémorisé, plus présent")]
    [InlineData(0x24, false, false, true, "en attente")]
    [InlineData(0xA9, true, true, false, "présent, voyant allumé")]
    [InlineData(0x20, false, false, false, "historique")]
    public void UdsStatus(byte status, bool active, bool confirmed, bool pending, string text)
    {
        var d = Dtc(status);
        Assert.Equal(active, d.IsActive);
        Assert.Equal(confirmed, d.IsConfirmed);
        Assert.Equal(pending, d.IsPending);
        Assert.Equal(text, d.StatusText);
    }

    [Theory]
    [InlineData(0x60, "présent")]
    [InlineData(0x20, "mémorisé, plus présent")]
    [InlineData(0x40, "en attente")]
    public void KwpStatus(byte status, string text) =>
        Assert.Equal(text, Dtc(status, DiagProtocol.Kwp, ftb: 0).StatusText);

    [Fact]
    public void FullCode_ShowsFaultTypeForUdsOnly()
    {
        Assert.Equal("C0035-1F", Dtc(0x09).FullCode);
        Assert.Equal("C0035", Dtc(0x09, ftb: 0).FullCode);
        Assert.Equal("C0035", Dtc(0x60, DiagProtocol.Kwp, ftb: 0).FullCode);
        Assert.Equal("Circuit intermittent", Dtc(0x09).FaultTypeText);
    }

    [Fact]
    public void Severity_SafetyEcus_AreHigh()
    {
        Assert.Equal(DtcSeverity.High, Dtc(0x28).SeverityIn(EcuKind.Brakes));
        Assert.Equal(DtcSeverity.High, Dtc(0x09, code: "B1A47").SeverityIn(EcuKind.Airbag));
        Assert.Equal(DtcSeverity.Moderate, Dtc(0x09, code: "B1A47").SeverityIn(EcuKind.Body));
        // Un ancien défaut (ni présent ni confirmé) n'est jamais « élevé ».
        Assert.Equal(DtcSeverity.Moderate, Dtc(0x20, code: "U0100", ftb: 0).SeverityIn(EcuKind.Instruments));
    }

    [Fact]
    public void ParseUds_SkipsEmptyRecords()
    {
        byte[] data = [0x59, 0x02, 0xFF, 0x40, 0x35, 0x1F, 0x28, 0x00, 0x00, 0x00, 0x00, 0xC1, 0x21, 0x00, 0x09];
        var dtcs = EcuScanner.ParseUdsDtcs(data);
        Assert.Equal(["C0035", "U0121"], dtcs.Select(d => d.Code));
        Assert.Equal(0x1F, dtcs[0].FaultType);
        Assert.Equal(0x09, dtcs[1].Status);
    }

    [Fact]
    public void ParseKwp()
    {
        byte[] data = [0x58, 0x02, 0x40, 0x35, 0x60, 0x91, 0xA4, 0x20];
        var dtcs = EcuScanner.ParseKwpDtcs(data);
        Assert.Equal(["C0035", "B11A4"], dtcs.Select(d => d.Code));
        Assert.All(dtcs, d => Assert.Equal(DiagProtocol.Kwp, d.Protocol));
    }

    [Fact]
    public void CleanText_KeepsPrintableAscii()
    {
        Assert.Equal("ABS ESP", EcuScanner.CleanText([0x41, 0x42, 0x53, 0x00, 0x20, 0x45, 0x53, 0x50, 0xFF]));
        Assert.Null(EcuScanner.CleanText([0x00, 0xFF, 0x20]));
    }
}

public class EcuCatalogTests
{
    [Theory]
    [InlineData("Renault", "Renault")]
    [InlineData("Dacia", "Renault")]
    [InlineData("Volkswagen", "VAG")]
    [InlineData("Škoda", "VAG")]
    [InlineData("Ford (Europe)", "Ford")]
    [InlineData("Kia", "Hyundai-Kia")]
    [InlineData("Peugeot", null)]
    [InlineData(null, null)]
    public void Families(string? manufacturer, string? family) => Assert.Equal(family, EcuCatalog.FamilyOf(manufacturer));

    [Fact]
    public void Identify_FromBrandTable()
    {
        var (name, kind, fromAddress) = EcuCatalog.Identify(EcuAddress.Can11(0x740, 0x760), "Renault", "ABS ESP");
        Assert.Equal("ABS / ESP", name);
        Assert.Equal(EcuKind.Brakes, kind);
        Assert.True(fromAddress);
    }

    [Fact]
    public void Identify_FromSystemName_ThenAddress()
    {
        var bySystem = EcuCatalog.Identify(EcuAddress.Can11(0x740, 0x760), null, "AIRBAG");
        Assert.Equal(EcuKind.Airbag, bySystem.Kind);
        Assert.Equal("Airbags (AIRBAG)", bySystem.Name);
        Assert.False(bySystem.FromAddress);

        Assert.Equal("Calculateur 713", EcuCatalog.Identify(EcuAddress.Can11(0x713, 0x77D), null, null).Name);
        Assert.Equal("Calculateur 28", EcuCatalog.Identify(EcuAddress.Can29(0x28), null, null).Name);
        Assert.Equal(EcuKind.Engine, EcuCatalog.Identify(EcuAddress.Can29(0x10), null, null).Kind);
    }

    [Theory]
    [InlineData("ESP 9.0", EcuKind.Brakes)]
    [InlineData("SRS UNIT", EcuKind.Airbag)]
    [InlineData("KOMBI", EcuKind.Instruments)]
    [InlineData("BSI 2010", EcuKind.Body)]
    [InlineData("XYZ", EcuKind.Other)]
    public void GuessKind(string systemName, EcuKind expected) => Assert.Equal(expected, EcuCatalog.GuessKind(systemName));

    [Fact]
    public void CandidateLists()
    {
        var quick = EcuCatalog.QuickRequests11("Renault");
        Assert.Contains(0x740u, quick);
        Assert.Contains(0x7E7u, quick);
        Assert.DoesNotContain(0x713u, quick);
        Assert.Contains(0x713u, EcuCatalog.QuickRequests11(null)); // marque inconnue : toutes les marques

        var deep = EcuCatalog.DeepRequests11();
        Assert.Equal(0xF8 - 1 - 8, deep.Count);
        Assert.DoesNotContain(0x7DFu, deep);
        Assert.DoesNotContain(0x7E8u, deep);
    }

    [Fact]
    public void Address_Display()
    {
        Assert.Equal("740 → 760", EcuAddress.Can11(0x740, 0x760).Display);
        var a29 = EcuAddress.Can29(0x28);
        Assert.Equal("18DA28F1", a29.RequestHex);
        Assert.Equal("18DAF128", a29.ResponseHex);
        Assert.Equal("adresse 28", a29.Display);
        Assert.True(EcuAddress.Can11(0x7E0, 0x7E8).IsObdAddress);
        Assert.False(a29.IsObdAddress);
    }
}

public class EcuScannerTests
{
    private static async Task<(ObdService Service, EcuScanner Scanner, VirtualVehicle Vehicle)> ConnectAsync(
        ObdProtocol protocol = ObdProtocol.Iso15765_4Can11Bit500, VirtualVehicle? vehicle = null)
    {
        vehicle ??= new VirtualVehicle();
        var transport = new SimulatedTransport(vehicle, protocol) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        var info = await service.ConnectAsync();
        return (service, new EcuScanner(service.Elm, info.Vin?.Manufacturer), vehicle);
    }

    [Fact]
    public async Task QuickScan_DemoCar_FindsAllEcus()
    {
        var (service, scanner, _) = await ConnectAsync();
        var progress = new List<EcuScanProgress>();

        var result = await scanner.ScanAsync(deep: false, new SyncProgress<EcuScanProgress>(progress.Add));

        Assert.True(result.Available);
        Assert.Equal("Renault", scanner.Family);
        Assert.Equal(
            [0x740u, 0x742u, 0x743u, 0x745u, 0x752u, 0x7E0u, 0x7E1u],
            result.Ecus.Select(e => e.Address.RequestId).Order());

        var abs = result.Ecus.Single(e => e.Address.RequestId == 0x740);
        Assert.Equal("ABS / ESP", abs.Name);
        Assert.Equal(EcuKind.Brakes, abs.Kind);
        Assert.Equal("476600123R", abs.PartNumber);
        Assert.Equal("MK100 2.1", abs.SoftwareVersion);
        var c0035 = Assert.Single(abs.Dtcs);
        Assert.Equal("C0035-1F", c0035.FullCode);
        Assert.Equal("mémorisé, plus présent", c0035.StatusText);
        Assert.Contains("roue avant gauche", c0035.Info.Description);

        var steering = result.Ecus.Single(e => e.Address.RequestId == 0x742);
        Assert.Equal(DiagProtocol.Kwp, steering.Protocol);
        Assert.True(steering.DtcsRead);
        Assert.Empty(steering.Dtcs);

        var engine = result.Ecus.Single(e => e.Address.RequestId == 0x7E0);
        Assert.Equal(EcuKind.Engine, engine.Kind);
        Assert.Equal(["P0133", "P0420", "P0171"], engine.Dtcs.Select(d => d.Code));
        Assert.True(engine.Dtcs[0].IsActive);
        Assert.True(engine.Dtcs[2].IsPending);

        Assert.Contains(progress, p => p.Phase == EcuScanPhase.Searching);
        Assert.Contains(progress, p => p.Phase == EcuScanPhase.Reading && p.Done == p.Total && p.Found == 7);

        // L'adaptateur est revenu en mode OBD normal : la lecture habituelle des codes marche toujours.
        var obd = await service.ReadDtcsAsync();
        Assert.Contains(obd.Codes, c => c.Code == "P0420");
    }

    [Fact]
    public async Task DeepScan_FindsTheSameEcus()
    {
        var (_, scanner, _) = await ConnectAsync();
        var result = await scanner.ScanAsync(deep: true);
        Assert.True(result.Deep);
        Assert.Equal(7, result.Ecus.Count);
    }

    [Fact]
    public async Task UnknownBrand_NamesFromSystemName()
    {
        var vehicle = new VirtualVehicle { Vin = "ZZZ12345678901234" };
        var (_, scanner, _) = await ConnectAsync(vehicle: vehicle);

        var result = await scanner.ScanAsync(deep: false);

        Assert.Null(scanner.Family);
        var abs = result.Ecus.Single(e => e.Address.RequestId == 0x740);
        Assert.Equal(EcuKind.Brakes, abs.Kind);
        Assert.False(abs.NameFromAddress);
        Assert.Contains("ABS ESP", abs.Name);
        Assert.Equal("Calculateur 742", result.Ecus.Single(e => e.Address.RequestId == 0x742).Name);
    }

    [Fact]
    public async Task Can29Bit_Works()
    {
        var (_, scanner, _) = await ConnectAsync(ObdProtocol.Iso15765_4Can29Bit500);
        var result = await scanner.ScanAsync(deep: false);

        Assert.True(result.Available);
        Assert.Equal([0x10, 0x18, 0x28, 0x30, 0x40, 0x58, 0x60], result.Ecus.Select(e => (int)e.Address.Target).Order());
        Assert.Single(result.Ecus.Single(e => e.Address.Target == 0x28).Dtcs);
    }

    [Fact]
    public async Task LegacyProtocol_IsUnavailable()
    {
        var (_, scanner, _) = await ConnectAsync(ObdProtocol.Iso9141_2);
        var result = await scanner.ScanAsync(deep: false);
        Assert.False(result.Available);
        Assert.Contains("CAN", result.Message);
    }

    [Fact]
    public async Task ResponsePending_IsWaitedFor()
    {
        var vehicle = new VirtualVehicle();
        var (_, scanner, _) = await ConnectAsync(vehicle: vehicle);
        var abs = vehicle.OtherEcus.Single(e => e.RequestId == 0x740);

        // Le calculateur répond « patientez » à la recherche puis deux fois à la lecture des codes.
        abs.PendingReplies = 3;
        var result = await scanner.ScanAsync(deep: false);

        Assert.Single(result.Ecus.Single(e => e.Address.RequestId == 0x740).Dtcs);
    }

    [Fact]
    public async Task Clear_OneEcu()
    {
        var vehicle = new VirtualVehicle();
        var (service, scanner, _) = await ConnectAsync(vehicle: vehicle);
        var before = await scanner.ScanAsync(deep: false);
        var uch = before.Ecus.Single(e => e.Address.RequestId == 0x745);

        var cleared = await scanner.ClearAsync(uch);
        Assert.True(cleared.Success, cleared.Message);

        var after = await scanner.ScanAsync(deep: false);
        Assert.Empty(after.Ecus.Single(e => e.Address.RequestId == 0x745).Dtcs);
        Assert.Single(after.Ecus.Single(e => e.Address.RequestId == 0x740).Dtcs); // les autres ne bougent pas
        Assert.Contains(after.Ecus.Single(e => e.Address.RequestId == 0x7E0).Dtcs, d => d.Code == "P0420");

        // Effacement refusé
        vehicle.OtherEcus.Single(e => e.RequestId == 0x740).RefuseClear = true;
        var refused = await scanner.ClearAsync(after.Ecus.Single(e => e.Address.RequestId == 0x740));
        Assert.False(refused.Success);
        Assert.Contains("conditions non remplies", refused.Message);

        // Effacement KWP
        var kwp = await scanner.ClearAsync(after.Ecus.Single(e => e.Address.RequestId == 0x742));
        Assert.True(kwp.Success, kwp.Message);

        // Toujours en mode OBD normal
        Assert.True((await service.ReadDtcsAsync()).Codes.Count > 0);
    }

    [Fact]
    public async Task Cancel_RestoresAdapter()
    {
        var (service, scanner, _) = await ConnectAsync();
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<EcuScanProgress>(p =>
        {
            if (p.Phase == EcuScanPhase.Searching && p.Done == 5)
                cts.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scanner.ScanAsync(deep: true, progress, cts.Token));

        var obd = await service.ReadDtcsAsync();
        Assert.Contains(obd.Codes, c => c.Code == "P0133");
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
