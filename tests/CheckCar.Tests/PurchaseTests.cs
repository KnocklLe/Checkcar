using CheckCar.Core.Checkup;
using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;
using CheckCar.Core.Uds;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

public class PurchaseTests
{
    private static async Task<CheckupReport> RunAsync(int? dashboardKm, VirtualVehicle? vehicle = null,
        ObdProtocol protocol = ObdProtocol.Iso15765_4Can11Bit500)
    {
        var transport = new SimulatedTransport(vehicle ?? new VirtualVehicle(), protocol) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        var info = await service.ConnectAsync();
        var runner = new CheckupRunner(service, info) { MeasureSamples = 2, ScanAllEcus = false, PurchaseCheck = true };
        return await runner.RunAsync(new CheckupInput("AB-123-CD", dashboardKm));
    }

    private static VirtualVehicle HonestCar()
    {
        var vehicle = new VirtualVehicle();
        foreach (var ecu in vehicle.OtherEcus)
            ecu.VinOverride = null;
        return vehicle;
    }

    [Fact]
    public async Task DemoCar_ForeignCluster_IsSuspicious()
    {
        var r = await RunAsync(84_300);
        var p = r.Purchase!;

        Assert.NotNull(r.AllEcus); // le scan est forcé en contrôle d'achat
        Assert.Equal(PurchaseVerdict.Suspicious, p.Verdict);
        Assert.Equal(84_312, p.OdometerEcuKm);

        var cluster = Assert.Single(p.Checks, c => c.Title == "Tableau de bord : numéro de châssis différent");
        Assert.Equal(FindingLevel.Danger, cluster.Level);
        Assert.Contains("VF1RFB00XH7654321", cluster.Detail);
        Assert.Contains(p.Checks, c => c is { Level: FindingLevel.Ok, Title: "Kilométrage cohérent" });

        Assert.Equal("DIFFÉRENT", p.EcuVins.Single(v => v.Ecu == "Tableau de bord").StateText);
        Assert.Equal("non communiqué", p.EcuVins.Single(v => v.Ecu.StartsWith("Airbags")).StateText);
        Assert.True(p.EcuVins.Single(v => v.Ecu == "Direction assistée électrique").Matches); // lu en KWP (1A 90)
    }

    [Fact]
    public async Task HonestCar_NoConcernAboutOrigin()
    {
        var r = await RunAsync(84_300, HonestCar());
        var p = r.Purchase!;

        Assert.Contains(p.Checks, c => c is { Level: FindingLevel.Ok, Title: "Calculateurs d'origine" });
        Assert.Contains(p.Checks, c => c is { Level: FindingLevel.Ok, Title: "Pas d'effacement récent des codes" });
        // Le check-up relève des réparations à faire (codes moteur, ABS) : à négocier, mais rien de suspect.
        Assert.Equal(PurchaseVerdict.Check, p.Verdict);
        Assert.Contains(p.Checks, c => c.Title == "Réparations à prévoir");
    }

    [Fact]
    public async Task RolledBackOdometer_IsSuspicious()
    {
        var r = await RunAsync(52_000, HonestCar());

        var check = Assert.Single(r.Purchase!.Checks, c => c.Title == "Kilométrage incohérent");
        Assert.Equal(FindingLevel.Danger, check.Level);
        Assert.Contains("trafiqué", check.Detail);
        Assert.Equal(PurchaseVerdict.Suspicious, r.Purchase.Verdict);
    }

    [Fact]
    public async Task NoDashboardKm_AsksForIt()
    {
        var r = await RunAsync(null, HonestCar());
        Assert.Contains(r.Purchase!.Checks, c => c.Title.StartsWith("Kilométrage du calculateur : 84"));
    }

    [Fact]
    public async Task CodesJustCleared_IsSuspicious()
    {
        var vehicle = HonestCar();
        vehicle.ClearObdCodes();
        foreach (var ecu in vehicle.OtherEcus)
            ecu.Dtcs.Clear();

        var r = await RunAsync(84_300, vehicle);

        var check = Assert.Single(r.Purchase!.Checks, c => c.Title == "Codes effacés juste avant la vente");
        Assert.Equal(FindingLevel.Danger, check.Level);
        Assert.Contains(r.Purchase.Checks, c => c.Title == "Défaut effacé mais pas réparé"); // P0420 permanent
    }

    [Fact]
    public async Task LegacyCar_CannotCompare_ButStillGivesAdvice()
    {
        var r = await RunAsync(84_300, protocol: ObdProtocol.Iso9141_2);
        var p = r.Purchase!;

        Assert.Contains(p.Checks, c => c.Title == "Calculateurs non comparés");
        Assert.Empty(p.EcuVins);
        Assert.NotEmpty(ReportPurchase.ManualChecks);
    }

    [Fact]
    public async Task PurchasePdf_IsValid()
    {
        var r = await RunAsync(84_300);
        var pdf = CheckCar.Reports.CheckupPdf.Generate(r);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));

        if (Environment.GetEnvironmentVariable("CHECKCAR_PREVIEW_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            var page = 1;
            foreach (var image in CheckCar.Reports.CheckupPdf.GeneratePreviewImages(r))
                await File.WriteAllBytesAsync(Path.Combine(dir, $"achat-{page++}.png"), image);
        }
    }

    [Fact]
    public void CleanVin_IgnoresBlankEcus()
    {
        Assert.Equal("VF1RFB00XJ1234567", EcuScanner.CleanVin("VF1RFB00XJ1234567"));
        Assert.Equal("VF1RFB00XJ1234567", EcuScanner.CleanVin(" VF1RFB00XJ1234567 "));
        Assert.Null(EcuScanner.CleanVin("00000000000000000"));
        Assert.Null(EcuScanner.CleanVin("FFFFFFFFFFFFFFFFF"));
        Assert.Null(EcuScanner.CleanVin("VF1RFB"));
    }
}
