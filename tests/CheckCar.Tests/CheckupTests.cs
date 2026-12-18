using System.Text;
using CheckCar.Core.Checkup;
using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;
using CheckCar.Reports;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

public class CheckupAnalyzerTests
{
    private static ReportMeasure Measure(byte pid, double avg, string text = "") =>
        new(pid, $"PID {pid:X2}", avg, avg, avg, text, "stable");

    private static CheckupReport Clean() => new()
    {
        CodesRead = true,
        BatteryVoltage = 14.1,
        EngineRunning = true,
        Readiness = new ReportReadiness
        {
            Monitors = [new("Catalyseur", true, false), new("Sondes lambda", true, false), new("Ratés d'allumage", true, true)],
            DistanceSinceClearedKm = 2400,
            WarmUpsSinceCleared = 120,
        },
        Measures = [Measure(0x05, 90, "90 °C"), Measure(0x07, 2.3, "2,3 %"), Measure(0x0C, 800)],
    };

    private static ReportCode Code(string code, bool stored = true, bool pending = false, bool permanent = false,
        DtcSeverity severity = DtcSeverity.Moderate) =>
        new(code, "Description", "Catégorie", "Moteur (ECM) (7E8)", stored, pending, permanent, severity, false);

    [Fact]
    public void CleanCar_IsGood()
    {
        var r = CheckupAnalyzer.Analyze(Clean());

        Assert.Equal(CheckupVerdict.Good, r.Verdict);
        Assert.All(r.Findings, f => Assert.Equal(FindingLevel.Ok, f.Level));
        Assert.Contains(r.Findings, f => f.Title == "Aucun code défaut");
        Assert.Contains(r.Findings, f => f.Title == "Richesse correcte");
        Assert.Equal("Normale", r.Measures.Single(m => m.Pid == 0x05).Comment);
    }

    private static ReportEcu Ecu(string name, bool safety, params ReportEcuCode[] codes) => new()
    {
        Name = name,
        Kind = name,
        Address = "740 → 760",
        CodesRead = true,
        IsSafety = safety,
        Codes = codes,
    };

    private static ReportEcuCode EcuCode(bool active, bool confirmed, DtcSeverity severity) =>
        new("C0035-1F", "Capteur de roue", "Circuit intermittent", "présent", active, confirmed, severity);

    [Theory]
    [InlineData(true, true, DtcSeverity.High, FindingLevel.Danger, CheckupVerdict.Repair)]
    [InlineData(false, true, DtcSeverity.Moderate, FindingLevel.Warning, CheckupVerdict.Watch)]
    [InlineData(false, false, DtcSeverity.Moderate, FindingLevel.Info, CheckupVerdict.Good)]
    public void OtherEcu_Levels(bool active, bool confirmed, DtcSeverity severity, FindingLevel level, CheckupVerdict verdict)
    {
        var scan = new ReportEcuScan
        {
            Available = true,
            Ecus = [Ecu("ABS / ESP", true, EcuCode(active, confirmed, severity)), Ecu("Airbags", true)],
        };

        var r = CheckupAnalyzer.Analyze(Clean() with { AllEcus = scan });

        Assert.Equal(level, Assert.Single(r.Findings, f => f.Title == "ABS / ESP : 1 code défaut").Level);
        Assert.Contains(r.Findings, f => f is { Level: FindingLevel.Ok, Title: "1 autre calculateur sans défaut", Detail: "Airbags." });
        Assert.Equal(verdict, r.Verdict);
        Assert.Contains("1 code dans les autres calculateurs", r.KeyFacts);
    }

    [Fact]
    public void OtherEcus_Unavailable_NoFinding()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with { AllEcus = new ReportEcuScan { Available = false, Message = "CAN" } });

        Assert.Equal(CheckupVerdict.Good, r.Verdict);
        Assert.DoesNotContain("autres calculateurs", r.KeyFacts);
        Assert.Equal("Les calculateurs OBD n'ont relevé aucun défaut.", r.VerdictSummary);
    }

    [Fact]
    public void StoredCode_WithMil_NeedsRepair()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with { MilOn = true, Codes = [Code("P0300")] });

        Assert.Equal(CheckupVerdict.Repair, r.Verdict);
        Assert.StartsWith("Voyant moteur allumé", r.Findings[0].Title);
        Assert.Equal(FindingLevel.Danger, r.Findings[0].Level);
    }

    [Fact]
    public void PendingOnly_IsWatch()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with { Codes = [Code("P0171", stored: false, pending: true)] });

        Assert.Equal(CheckupVerdict.Watch, r.Verdict);
        Assert.Contains(r.Findings, f => f.Title == "1 code en attente");
    }

    [Theory]
    [InlineData(11.5, CheckupVerdict.Repair)]
    [InlineData(12.1, CheckupVerdict.Watch)]
    [InlineData(12.6, CheckupVerdict.Good)]
    [InlineData(15.4, CheckupVerdict.Repair)]
    public void Battery_EngineStopped(double volts, CheckupVerdict expected) =>
        Assert.Equal(expected, CheckupAnalyzer.Analyze(Clean() with
        {
            BatteryVoltage = volts,
            EngineRunning = false,
            Measures = [Measure(0x0C, 0)],
        }).Verdict);

    [Theory]
    [InlineData(12.6, CheckupVerdict.Repair)] // moteur tournant à 12,6 V : l'alternateur ne charge pas
    [InlineData(13.0, CheckupVerdict.Watch)]
    [InlineData(14.1, CheckupVerdict.Good)]
    [InlineData(15.4, CheckupVerdict.Repair)]
    public void Battery_EngineRunning(double volts, CheckupVerdict expected) =>
        Assert.Equal(expected, CheckupAnalyzer.Analyze(Clean() with { BatteryVoltage = volts }).Verdict);

    [Fact]
    public void RecentlyCleared_IsFlagged()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with
        {
            Readiness = new ReportReadiness
            {
                Monitors = [new("Catalyseur", false, false), new("Sondes lambda", false, false), new("Ratés d'allumage", true, true)],
                DistanceSinceClearedKm = 12,
                WarmUpsSinceCleared = 1,
            },
        });

        Assert.Equal(CheckupVerdict.Watch, r.Verdict);
        var f = Assert.Single(r.Findings, f => f.Title == "Codes effacés récemment");
        Assert.Contains("12 km", f.Detail);
        Assert.Contains(r.Findings, x => x.Title == "2 autotests pas encore faits");
    }

    [Fact]
    public void SingleIncompleteMonitor_IsOnlyInfo()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with
        {
            Readiness = new ReportReadiness
            {
                Monitors = [new("Évaporation (EVAP)", false, false), new("Catalyseur", true, false)],
                DistanceSinceClearedKm = 5000,
            },
        });

        Assert.Equal(CheckupVerdict.Good, r.Verdict);
        Assert.Equal(FindingLevel.Info, r.Findings.Single(f => f.Title == "1 autotest pas encore fait").Level);
    }

    [Theory]
    [InlineData(15, FindingLevel.Warning, CheckupVerdict.Watch)]
    [InlineData(-25, FindingLevel.Danger, CheckupVerdict.Repair)]
    public void FuelTrim(double trim, FindingLevel level, CheckupVerdict verdict)
    {
        var r = CheckupAnalyzer.Analyze(Clean() with { Measures = [Measure(0x05, 90), Measure(0x07, trim, "x %")] });

        Assert.Equal(verdict, r.Verdict);
        Assert.Equal(level, r.Findings.Single(f => f.Title.StartsWith("Richesse corrigée")).Level);
    }

    [Fact]
    public void Overheating_IsDanger()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with { Measures = [Measure(0x05, 116, "116 °C")] });

        Assert.Equal(CheckupVerdict.Repair, r.Verdict);
        Assert.StartsWith("Surchauffe moteur", r.Findings[0].Title);
    }

    [Fact]
    public void EngineOff_MeasuresNotJudged()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with { EngineRunning = false, BatteryVoltage = 12.6, Measures = [Measure(0x05, 20)] });

        Assert.Null(r.Measures[0].Level);
        Assert.Contains(r.Findings, f => f is { Title: "Moteur arrêté", Level: FindingLevel.Info });
        Assert.Equal(CheckupVerdict.Good, r.Verdict);
    }

    [Fact]
    public void Errors_AreReported()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with { Errors = ["Codes défaut : délai dépassé."] });

        Assert.Equal(CheckupVerdict.Watch, r.Verdict);
        Assert.Contains(r.Findings, f => f.Title == "Lecture incomplète");
    }

    [Fact]
    public void Mode06Failure_IsWatch()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with
        {
            Mode06 = new ReportMode06(true, null, [new("Catalyseur, rangée 1", "Test 80", "0,180", "0,250 → 1,000", true, false)]),
        });

        Assert.Equal(CheckupVerdict.Watch, r.Verdict);
        Assert.Contains(r.Findings, f => f.Title == "1 résultat hors limites" && f.Detail.Contains("Catalyseur"));
    }

    [Fact]
    public void KeyFacts_SummarizeTheReport()
    {
        var r = CheckupAnalyzer.Analyze(Clean() with
        {
            MilOn = true,
            Codes = [Code("P0133"), Code("P0171", stored: false, pending: true)],
            Readiness = Clean().Readiness! with { Monitors = [new("EVAP", false, false), new("Catalyseur", true, false)] },
        });

        Assert.Equal("2 codes défaut · voyant moteur allumé · 1 autotest à faire · batterie 14,1 V", r.KeyFacts);
        Assert.Equal("aucun code défaut · voyant moteur éteint · autotests faits · batterie 14,1 V", Clean().KeyFacts);
        Assert.StartsWith("codes non lus", (Clean() with { CodesRead = false }).KeyFacts);
    }

    [Theory]
    [InlineData(FindingLevel.Ok, "OK")]
    [InlineData(FindingLevel.Info, "Info")]
    [InlineData(FindingLevel.Warning, "À surveiller")]
    [InlineData(FindingLevel.Danger, "À traiter")]
    public void FindingLevelText(FindingLevel level, string expected) =>
        Assert.Equal(expected, new CheckupFinding(level, "t", "d").LevelText);

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("84250", 84250)]
    [InlineData("84 250", 84250)]
    [InlineData("84 250 km", 84250)]
    [InlineData("84.250", 84250)]
    [InlineData(" 12KM ", 12)]
    public void Odometer_Valid(string text, int? expected)
    {
        Assert.True(CheckupInput.TryParseOdometer(text, out var km));
        Assert.Equal(expected, km);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("84,5")]
    [InlineData("3000000")]
    [InlineData("99999999999")]
    public void Odometer_Invalid(string text) =>
        Assert.False(CheckupInput.TryParseOdometer(text, out _));
}

public class CheckupRunnerTests
{
    internal static async Task<(CheckupReport Report, List<CheckupProgress> Progress)> RunAsync(
        ObdProtocol protocol, VirtualVehicle? vehicle = null, Action<SimulatedTransport>? afterConnect = null,
        bool scanAllEcus = true)
    {
        var transport = new SimulatedTransport(vehicle, protocol) { SpeedFactor = 0 };
        var service = new ObdService(transport);
        var info = await service.ConnectAsync();
        afterConnect?.Invoke(transport);

        var progress = new List<CheckupProgress>();
        var runner = new CheckupRunner(service, info) { MeasureSamples = 3, ScanAllEcus = scanAllEcus };
        var report = await runner.RunAsync(
            new CheckupInput("AB-123-CD", 84250, "Bruit au ralenti signalé par le client."),
            new SyncProgress<CheckupProgress>(progress.Add));
        return (report, progress);
    }

    [Fact]
    public async Task DemoCar_FullReport()
    {
        var (r, progress) = await RunAsync(ObdProtocol.Iso15765_4Can11Bit500);

        Assert.Equal("VF1RFB00XJ1234567", r.Vehicle.Vin);
        Assert.Equal("Renault", r.Vehicle.Manufacturer);
        Assert.Equal(2, r.Vehicle.Ecus.Count);
        Assert.True(r.CodesRead);
        Assert.True(r.MilOn);
        Assert.Equal(3, r.Codes.Count);
        Assert.Equal(7, r.Readiness!.Monitors.Count);
        Assert.Equal("P0133", Assert.Single(r.FreezeFrames).Dtc);
        Assert.Equal(17, r.Mode06!.Tests.Count);
        Assert.True(r.EngineRunning);
        Assert.Contains(r.Measures, m => m.Pid == 0x05);
        Assert.InRange(r.BatteryVoltage!.Value, 13.5, 14.5);
        Assert.Empty(r.Errors);
        Assert.Equal(CheckupVerdict.Repair, r.Verdict);
        Assert.Equal(84250, r.Input.OdometerKm);
        Assert.Matches(@"^\d+\.\d+\.\d+$", r.AppVersion);

        // Chaque étape passe par « en cours » puis « fait ».
        foreach (var step in Enum.GetValues<CheckupStep>())
            Assert.Contains(progress, p => p.Step == step && p.State == CheckupStepState.Done);
    }

    [Fact]
    public async Task LegacyProtocol_Works_WithoutMode06()
    {
        var (r, _) = await RunAsync(ObdProtocol.Iso9141_2);

        Assert.Equal(3, r.Codes.Count);
        Assert.False(r.Mode06!.Available);
        Assert.False(r.AllEcus!.Available);
        Assert.Contains("CAN", r.AllEcus.Message);
        Assert.NotEmpty(r.Measures);
        Assert.Empty(r.Errors);
    }

    [Fact]
    public async Task CleanCar_NotRepair()
    {
        var vehicle = new VirtualVehicle();
        vehicle.StoredDtcs.Clear();
        vehicle.PendingDtcs.Clear();
        vehicle.PermanentDtcs.Clear();
        foreach (var ecu in vehicle.OtherEcus)
            ecu.Dtcs.Clear();

        var (r, _) = await RunAsync(ObdProtocol.Iso15765_4Can11Bit500, vehicle);

        Assert.False(r.MilOn);
        Assert.Empty(r.Codes);
        Assert.Contains(r.Findings, f => f.Title == "Aucun code défaut");
        Assert.Contains(r.Findings, f => f is { Level: FindingLevel.Ok, Title: "Autres calculateurs sans défaut" });
        Assert.Contains("autres calculateurs sans défaut", r.KeyFacts);
        // Plus de code, mais le catalyseur reste hors limites dans le mode 06 : à surveiller.
        Assert.Equal(CheckupVerdict.Watch, r.Verdict);
    }

    [Fact]
    public async Task VehicleSilent_ReportsErrors_InsteadOfCrashing()
    {
        var (r, progress) = await RunAsync(ObdProtocol.Iso15765_4Can11Bit500,
            afterConnect: t => t.Emulator.VehicleResponds = false);

        Assert.False(r.CodesRead);
        Assert.Null(r.Readiness);
        Assert.NotEmpty(r.Errors);
        Assert.Contains(progress, p => p is { Step: CheckupStep.Codes, State: CheckupStepState.Failed });
        Assert.Contains(r.Findings, f => f.Title == "Lecture incomplète");
        Assert.NotEqual(CheckupVerdict.Good, r.Verdict);
    }

    [Fact]
    public async Task DemoCar_OtherEcus()
    {
        var (r, progress) = await RunAsync(ObdProtocol.Iso15765_4Can11Bit500);

        var scan = r.AllEcus!;
        Assert.True(scan.Available);
        Assert.Equal(7, scan.Ecus.Count);
        Assert.Equal(5, scan.Others.Count);
        Assert.Equal(3, scan.OtherCodeCount);

        var abs = scan.Others.Single(e => e.Name == "ABS / ESP");
        Assert.True(abs.IsSafety);
        Assert.Equal(FindingLevel.Danger, abs.Level);
        Assert.Contains("réf. 476600123R", abs.IdentityText);
        var code = Assert.Single(abs.Codes);
        Assert.Equal("C0035-1F", code.Code);
        Assert.Equal("Circuit intermittent · mémorisé, plus présent", code.DetailText);

        // Un point « à traiter » pour l'ABS, avec le conseil sécurité.
        var finding = Assert.Single(r.Findings, f => f.Title.StartsWith("ABS / ESP"));
        Assert.Equal(FindingLevel.Danger, finding.Level);
        Assert.Contains("Système de sécurité", finding.Detail);
        Assert.Contains("3 codes dans les autres calculateurs", r.KeyFacts);

        // Moteur et boîte : seulement dans « Codes défaut », pas en double dans les points relevés.
        Assert.DoesNotContain(r.Findings, f => f.Title.StartsWith("Injection"));
        Assert.Contains(progress, p => p is { Step: CheckupStep.AllEcus, State: CheckupStepState.Running, Detail: not null });
    }

    [Fact]
    public async Task OtherEcus_CanBeSkipped()
    {
        var (r, progress) = await RunAsync(ObdProtocol.Iso15765_4Can11Bit500, scanAllEcus: false);

        Assert.Null(r.AllEcus);
        Assert.Contains(progress, p => p is { Step: CheckupStep.AllEcus, State: CheckupStepState.Done, Detail: "non demandé" });
        Assert.DoesNotContain("autres calculateurs", r.KeyFacts);
    }

    /// <summary>IProgress sans passage par un contexte de synchronisation (ordre garanti dans les tests).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

public class CheckupHistoryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "checkcar-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task SaveListLoad_RoundTrip()
    {
        var (report, _) = await CheckupRunnerTests.RunAsync(ObdProtocol.Iso15765_4Can11Bit500);
        var history = new CheckupHistory(_folder);

        var path = history.Save(report);
        var entry = Assert.Single(history.List());
        var loaded = entry.Report;

        Assert.Equal(path, entry.Path);
        Assert.Contains("VF1RFB00XJ1234567", Path.GetFileName(path));
        Assert.Equal(report.Verdict, loaded.Verdict);
        Assert.Equal(report.Codes, loaded.Codes);
        Assert.Equal(report.Findings, loaded.Findings);
        Assert.Equal(report.Measures.Count, loaded.Measures.Count);
        Assert.Equal(report.Readiness!.Monitors, loaded.Readiness!.Monitors);
        Assert.Equal(report.Mode06!.Tests, loaded.Mode06!.Tests);
        Assert.Equal(report.FreezeFrames[0].Values, loaded.FreezeFrames[0].Values);
        Assert.Equal(report.Input, loaded.Input);
        Assert.Equal(report.Date, loaded.Date);
        Assert.Equal(report.AllEcus!.Ecus.Count, loaded.AllEcus!.Ecus.Count);
        for (var i = 0; i < report.AllEcus.Ecus.Count; i++)
        {
            Assert.Equal(report.AllEcus.Ecus[i] with { Codes = [] }, loaded.AllEcus.Ecus[i] with { Codes = [] });
            Assert.Equal(report.AllEcus.Ecus[i].Codes, loaded.AllEcus.Ecus[i].Codes);
        }

        // Fichier lisible : accents et énumérations en clair.
        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"Verdict\": \"Repair\"", json);
        Assert.Contains("Sonde lambda", json);
    }

    [Fact]
    public void SameSecond_UniqueNames_NewestFirst()
    {
        var history = new CheckupHistory(_folder);
        var date = new DateTime(2026, 12, 8, 10, 0, 0);

        history.Save(new CheckupReport { Date = date });
        history.Save(new CheckupReport { Date = date });
        history.Save(new CheckupReport { Date = date.AddDays(1) });

        var list = history.List();
        Assert.Equal(3, list.Count);
        Assert.Equal(date.AddDays(1), list[0].Report.Date);
        Assert.Equal(3, list.Select(e => e.Path).Distinct().Count());
    }

    [Fact]
    public void CorruptedFile_IsIgnored()
    {
        var history = new CheckupHistory(_folder);
        history.Save(new CheckupReport { Date = DateTime.Now });
        File.WriteAllText(Path.Combine(_folder, "abime.json"), "{ pas du json");

        Assert.Single(history.List());
    }

    [Fact]
    public void MissingFolder_IsEmpty() =>
        Assert.Empty(new CheckupHistory(Path.Combine(_folder, "absent")).List());
}

public class CheckupPdfTests
{
    [Fact]
    public async Task DemoReport_IsValidPdf()
    {
        var (report, _) = await CheckupRunnerTests.RunAsync(ObdProtocol.Iso15765_4Can11Bit500);

        var pdf = CheckupPdf.Generate(report);

        Assert.True(pdf.Length > 5_000);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));

        // Aperçu facultatif pour un contrôle visuel : CHECKCAR_PREVIEW_DIR=dossier
        if (Environment.GetEnvironmentVariable("CHECKCAR_PREVIEW_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(Path.Combine(dir, "rapport.pdf"), pdf);
            var page = 1;
            foreach (var image in CheckupPdf.GeneratePreviewImages(report))
                await File.WriteAllBytesAsync(Path.Combine(dir, $"page-{page++}.png"), image);
        }
    }

    [Fact]
    public void MinimalReport_IsValidPdf()
    {
        var report = CheckupAnalyzer.Analyze(new CheckupReport { Date = DateTime.Now, Errors = ["Codes défaut : échec."] });

        Assert.Equal("%PDF", Encoding.ASCII.GetString(CheckupPdf.Generate(report), 0, 4));
    }

    [Fact]
    public void SuggestedFileName_UsesPlate()
    {
        var report = new CheckupReport { Date = new DateTime(2026, 12, 8, 17, 30, 0), Input = new CheckupInput(" ab 123/cd ") };

        Assert.Equal("CheckCar_AB-123-CD_2026-12-08_17-30.pdf", CheckupPdf.SuggestedFileName(report));
    }
}
