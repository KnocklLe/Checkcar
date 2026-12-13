using CheckCar.Core.Checkup;
using CheckCar.Core.Dtc;

namespace CheckCar.Tests;

public class CheckupComparisonTests
{
    private static readonly DateTime Day1 = new(2026, 11, 2, 10, 0, 0);
    private static readonly DateTime Day2 = new(2026, 12, 13, 10, 0, 0);

    private static ReportMeasure Measure(byte pid, double avg, double? min = null, double? max = null) =>
        new(pid, $"PID {pid:X2}", avg, min ?? avg, max ?? avg, avg.ToString("0.0"), "stable");

    private static ReportCode Code(string code, bool stored = true, bool pending = false, bool permanent = false) =>
        new(code, "Description", "Catégorie", "Moteur (7E8)", stored, pending, permanent, DtcSeverity.Moderate, false);

    private static ReportReadiness Readiness(int incomplete, int? kmSinceClear = 2400) => new()
    {
        Monitors = Enumerable.Range(0, 4).Select(i => new ReportMonitor($"Test {i}", i >= incomplete, false)).ToList(),
        DistanceSinceClearedKm = kmSinceClear,
    };

    private static CheckupReport Report(DateTime date, IReadOnlyList<ReportCode>? codes = null, ReportReadiness? readiness = null,
        IReadOnlyList<ReportMeasure>? measures = null, string vin = "WVWZZZ1KZBW000001", bool mil = false) => new()
    {
        Date = date,
        Vehicle = new ReportVehicle { Vin = vin },
        CodesRead = true,
        MilOn = mil,
        EngineRunning = true,
        Codes = codes ?? [],
        Readiness = readiness ?? Readiness(0),
        Measures = measures ?? WarmIdle(),
    };

    private static List<ReportMeasure> WarmIdle(double ltft = 2, double maf = 3.0, double rpmSpread = 40) =>
        [Measure(0x05, 90), Measure(0x0C, 800, 800 - rpmSpread / 2, 800 + rpmSpread / 2), Measure(0x07, ltft), Measure(0x10, maf), Measure(0x04, 22)];

    // ----- Suivi après réparation -----

    [Fact]
    public void Repair_CodeGoneAndMonitorsDone_Validated()
    {
        var before = Report(Day1, [Code("P0420")], mil: true);
        var after = Report(Day2, readiness: Readiness(0, 400));

        var c = CheckupComparer.Compare(before, after, ComparisonKind.Repair);

        Assert.Equal(FindingLevel.Ok, c.Level);
        Assert.Equal("Réparation validée", c.Title);
        var change = Assert.Single(c.Codes);
        Assert.Equal(CodeChangeKind.Gone, change.Kind);
        Assert.Contains(c.Findings, f => f.Title == "Voyant moteur éteint");
    }

    [Fact]
    public void Repair_CodeGoneButMonitorsNotDone_InProgress()
    {
        var c = CheckupComparer.Compare(Report(Day1, [Code("P0420")]), Report(Day2, readiness: Readiness(2, 12)), ComparisonKind.Repair);

        Assert.Equal(FindingLevel.Info, c.Level);
        Assert.Equal("Réparation en cours de validation", c.Title);
        Assert.Contains("autotests", c.Summary);
    }

    [Fact]
    public void Repair_CodeBackAsPending_Failed()
    {
        var c = CheckupComparer.Compare(Report(Day1, [Code("P0171")]), Report(Day2, [Code("P0171", stored: false, pending: true)]), ComparisonKind.Repair);

        Assert.Equal(FindingLevel.Danger, c.Level);
        Assert.Equal("Défaut toujours présent", c.Title);
        Assert.StartsWith("P0171", c.Summary);
    }

    [Fact]
    public void Repair_OnlyPermanentLeft_StillValidating()
    {
        var c = CheckupComparer.Compare(Report(Day1, [Code("P0420", permanent: true)]),
            Report(Day2, [Code("P0420", stored: false, permanent: true)]), ComparisonKind.Repair);

        Assert.Equal("Réparation en cours de validation", c.Title);
        var change = Assert.Single(c.Codes);
        Assert.True(change.PermanentOnly);
        Assert.Equal(FindingLevel.Info, change.Level);
    }

    [Fact]
    public void Repair_NewCode_IsReported()
    {
        var c = CheckupComparer.Compare(Report(Day1, [Code("P0420")]), Report(Day2, [Code("P0300")]), ComparisonKind.Repair);

        Assert.Contains(c.Codes, x => x is { Code: "P0300", Kind: CodeChangeKind.New });
        Assert.Contains(c.Findings, f => f.Title == "1 nouveau code défaut");
    }

    [Fact]
    public void Repair_ReportsInAnyOrder_SameResult()
    {
        var before = Report(Day1, [Code("P0420")]);
        var after = Report(Day2);

        Assert.Equal(CheckupComparer.Compare(before, after, ComparisonKind.Repair).Title,
            CheckupComparer.Compare(after, before, ComparisonKind.Repair).Title);
    }

    [Fact]
    public void DifferentCars_NotCompared()
    {
        var c = CheckupComparer.Compare(Report(Day1, vin: "VF1AAAAAAAA000001"), Report(Day2), ComparisonKind.Repair);

        Assert.False(c.SameVehicle);
        Assert.Empty(c.Codes);
    }

    [Fact]
    public void SameVehicle_ByPlateWhenNoVin()
    {
        var a = new CheckupReport { Input = new CheckupInput("AB-123-CD") };
        var b = new CheckupReport { Input = new CheckupInput("ab 123 cd") };

        Assert.True(CheckupComparer.SameVehicle(a, b));
        Assert.Null(CheckupComparer.SameVehicle(new CheckupReport(), b));
        Assert.Equal("PLAQUE:AB123CD", CheckupComparer.VehicleKey(a));
    }

    // ----- Référence « bon état » -----

    [Fact]
    public void Reference_SameValues_Conform()
    {
        var c = CheckupComparer.Compare(Report(Day1), Report(Day2), ComparisonKind.Reference);

        Assert.Equal(FindingLevel.Ok, c.Level);
        Assert.Equal("Conforme à la référence", c.Title);
        Assert.All(c.Measures, m => Assert.Equal(FindingLevel.Ok, m.Level));
    }

    [Theory]
    [InlineData(4, FindingLevel.Ok)]
    [InlineData(7.5, FindingLevel.Info)]
    [InlineData(12.5, FindingLevel.Warning)]
    [InlineData(-7, FindingLevel.Warning)]
    public void Reference_FuelTrimDrift(double ltftNow, FindingLevel expected)
    {
        var c = CheckupComparer.Compare(Report(Day1), Report(Day2, measures: WarmIdle(ltft: ltftNow)), ComparisonKind.Reference);

        Assert.Equal(expected, c.Measures.Single(m => m.Name == "Correction de richesse long terme").Level);
    }

    [Fact]
    public void Reference_LessAirAtIdle_Warning()
    {
        var c = CheckupComparer.Compare(Report(Day1), Report(Day2, measures: WarmIdle(maf: 2.0)), ComparisonKind.Reference);

        var maf = c.Measures.Single(m => m.Name == "Débit d'air au ralenti");
        Assert.Equal(FindingLevel.Warning, maf.Level);
        Assert.Equal("-33 %", maf.Change);
        Assert.Equal("Dérive par rapport à la référence", c.Title);
    }

    [Fact]
    public void Reference_RoughIdle_IsDrift()
    {
        var c = CheckupComparer.Compare(Report(Day1), Report(Day2, measures: WarmIdle(rpmSpread: 200)), ComparisonKind.Reference);

        Assert.Equal(FindingLevel.Warning, c.Measures.Single(m => m.Name == "Stabilité du ralenti").Level);
    }

    [Fact]
    public void Reference_ColdEngine_MeasuresNotCompared()
    {
        var cold = Report(Day2, measures: [Measure(0x05, 40), Measure(0x0C, 1100), Measure(0x07, 15)]);

        var c = CheckupComparer.Compare(Report(Day1), cold, ComparisonKind.Reference);

        Assert.DoesNotContain(c.Measures, m => m.Name.StartsWith("Correction"));
        Assert.Contains(c.Notes, n => n.Contains("moteur chaud"));
    }

    [Fact]
    public void Reference_Mode06CloserToLimit()
    {
        ReportMode06 Mode06(double value) => new(true, null,
            [new ReportTest("Catalyseur", "Rapport de commutation", value.ToString(), "0 → 1", true, value <= 1) { Number = value, Min = 0, Max = 1 }]);

        var before = Report(Day1) with { Mode06 = Mode06(0.40) };
        var after = Report(Day2) with { Mode06 = Mode06(0.95) };

        var c = CheckupComparer.Compare(before, after, ComparisonKind.Reference);

        Assert.Contains(c.Findings, f => f is { Level: FindingLevel.Warning } && f.Title.StartsWith("Autotest proche de sa limite"));
    }

    [Fact]
    public void Reference_Mode06WithoutNumbers_Noted()
    {
        var old = new ReportMode06(true, null, [new ReportTest("Catalyseur", "Test", "0,4", "0 → 1", true, true)]);

        var c = CheckupComparer.Compare(Report(Day1) with { Mode06 = old }, Report(Day2) with { Mode06 = old }, ComparisonKind.Reference);

        Assert.Contains(c.Notes, n => n.Contains("mode 06"));
    }

    [Fact]
    public void Reference_BatteryRestVoltageDrop()
    {
        var before = Report(Day1) with { EngineRunning = false, BatteryVoltage = 12.65, Measures = [] };
        var after = Report(Day2) with { EngineRunning = false, BatteryVoltage = 12.05, Measures = [] };

        var c = CheckupComparer.Compare(before, after, ComparisonKind.Reference);

        Assert.Equal(FindingLevel.Warning, c.Measures.Single(m => m.Name == "Tension batterie au repos").Level);
    }

    [Fact]
    public void Reference_DieselDpfPressureUp()
    {
        var reference = Report(Day1, measures: [.. WarmIdle(), Measure(0x7A, 12)]) with { Readiness = new ReportReadiness { Diesel = true } };
        var now = Report(Day2, measures: [.. WarmIdle(), Measure(0x7A, 30)]) with { Readiness = new ReportReadiness { Diesel = true } };

        var c = CheckupComparer.Compare(reference, now, ComparisonKind.Reference);

        Assert.Equal(FindingLevel.Warning, c.Measures.Single(m => m.Name.StartsWith("Pression du filtre")).Level);
    }
}

public class CheckupReferenceStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "checkcar-ref-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    [Fact]
    public void SetFindAndRemove()
    {
        var history = new CheckupHistory(Path.Combine(_folder, "Historique"));
        var report = new CheckupReport { Date = DateTime.Now, Vehicle = new ReportVehicle { Vin = "WVWZZZ1KZBW000001" } };
        var path = history.Save(report);
        var store = new CheckupReferenceStore(Path.Combine(_folder, "references.json"));
        var key = CheckupComparer.VehicleKey(report)!;

        store.Set(key, path);
        var reopened = new CheckupReferenceStore(store.FilePath);

        var entry = reopened.Find(report, history.List());
        Assert.NotNull(entry);
        Assert.True(reopened.IsReference(entry));
        // Le fichier des références n'est pas dans l'historique : il n'y apparaît pas comme un check-up.
        Assert.Single(history.List());

        reopened.Remove(key);
        Assert.Null(new CheckupReferenceStore(store.FilePath).Get(key));
    }

    [Fact]
    public void Automatic_ReferenceAndPreviousFaultyCheckup()
    {
        var history = new CheckupHistory(Path.Combine(_folder, "Historique"));
        var store = new CheckupReferenceStore(Path.Combine(_folder, "references.json"));
        CheckupReport Make(int day, bool faulty, string vin = "WVWZZZ1KZBW000001") => new()
        {
            Date = new DateTime(2026, 12, day, 10, 0, 0),
            Vehicle = new ReportVehicle { Vin = vin },
            CodesRead = true,
            MilOn = faulty,
            Codes = faulty ? [new ReportCode("P0420", "Catalyseur", "", "Moteur", true, false, false, DtcSeverity.Moderate, false)] : [],
        };

        var reference = history.Save(Make(1, faulty: false));
        history.Save(Make(5, faulty: true));
        history.Save(Make(6, faulty: true, vin: "VF1AAAAAAAA000001"));   // autre voiture
        var now = Make(10, faulty: false);
        var nowPath = history.Save(now);
        store.Set(CheckupComparer.VehicleKey(now)!, reference);

        var comparisons = CheckupComparer.Automatic(now, nowPath, history.List(), store);

        Assert.Equal(2, comparisons.Count);
        Assert.Equal(ComparisonKind.Reference, comparisons[0].Kind);
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0), comparisons[0].Before.Date);
        Assert.Equal(ComparisonKind.Repair, comparisons[1].Kind);
        Assert.Equal(new DateTime(2026, 12, 5, 10, 0, 0), comparisons[1].Before.Date);

        // Le check-up de référence lui-même n'est comparé à rien.
        var refEntry = history.List().Single(e => e.Path == reference);
        Assert.Empty(CheckupComparer.Automatic(refEntry.Report, refEntry.Path, history.List(), store));
    }

    [Fact]
    public void Automatic_PreviousWithoutFaults_NoRepairFollowUp()
    {
        var history = new CheckupHistory(Path.Combine(_folder, "Historique"));
        var store = new CheckupReferenceStore(Path.Combine(_folder, "references.json"));
        history.Save(new CheckupReport { Date = new DateTime(2026, 12, 1), Vehicle = new ReportVehicle { Vin = "WVWZZZ1KZBW000001" } });
        var now = new CheckupReport { Date = new DateTime(2026, 12, 10), Vehicle = new ReportVehicle { Vin = "WVWZZZ1KZBW000001" } };

        Assert.Empty(CheckupComparer.Automatic(now, null, history.List(), store));
    }

    [Fact]
    public void CorruptedFile_IsIgnored()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "references.json");
        File.WriteAllText(path, "{ pas du json");

        var store = new CheckupReferenceStore(path);

        Assert.Null(store.Get("VIN:X"));
        store.Set("VIN:X", @"C:\dossier\2026-12-13_X.json");
        Assert.Equal("2026-12-13_X.json", new CheckupReferenceStore(path).Get("VIN:X"));
    }
}
