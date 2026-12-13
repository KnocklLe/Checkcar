using CheckCar.Core.Checkup;
using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

public class CrossDiagnosisTests
{
    private static IReadOnlyList<CrossFinding> Analyze(params string[] codes) =>
        CrossDiagnosis.Analyze(new CrossInput { Codes = codes.Select(c => new CrossCode(c, "Moteur")).ToList() });

    [Fact]
    public void NoCodes_NoFinding() => Assert.Empty(Analyze());

    [Fact]
    public void LeanBothBanks_CommonCause()
    {
        var f = Assert.Single(Analyze("P0171", "P0174"));

        Assert.Equal("Mélange pauvre des deux côtés : cause commune", f.Title);
        Assert.Equal(["P0171", "P0174"], f.Codes);
    }

    [Fact]
    public void OxygenSensorAndCatalyst_SensorFirst()
    {
        var f = Assert.Single(Analyze("P0133", "P0420"), x => x.Title.Contains("Sonde lambda", StringComparison.OrdinalIgnoreCase)
                                                             || x.FirstCheck.Contains("sonde", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("P0420", f.Codes);
    }

    [Fact]
    public void MisfireAndCoilSameCylinder()
    {
        var findings = Analyze("P0302", "P0352");

        var f = Assert.Single(findings);
        Assert.Equal("Cylindre 2 : la bobine d'allumage en cause", f.Title);
    }

    [Fact]
    public void MisfireAndInjectorOtherCylinder_NotLinked() =>
        Assert.DoesNotContain(Analyze("P0302", "P0203"), f => f.Title.StartsWith("Cylindre"));

    [Fact]
    public void MisfiresBeforeCatalyst()
    {
        var f = Assert.Single(Analyze("P0300", "P0420"), x => x.Title == "Réparer les ratés avant le catalyseur");

        Assert.Equal(["P0300", "P0420"], f.Codes);
    }

    [Fact]
    public void LostCommunicationSeenByTwoEcus_PointsToTheSilentOne()
    {
        var input = new CrossInput
        {
            Codes = [new CrossCode("U0121", "Moteur"), new CrossCode("U0121", "Direction"), new CrossCode("U0121", "Combiné")],
        };

        var f = Assert.Single(CrossDiagnosis.Analyze(input), x => x.Title.Contains("ABS"));
        Assert.Contains("3 calculateurs", f.Detail);
    }

    [Fact]
    public void NetworkCodesWithLowVoltage_PowerFirst()
    {
        var input = new CrossInput
        {
            BatteryVoltage = 11.8,
            Codes = [new CrossCode("U0100", "ABS"), new CrossCode("U0155", "Airbag"), new CrossCode("P0420", "Moteur")],
        };

        var findings = CrossDiagnosis.Analyze(input);

        Assert.Equal("Alimentation électrique d'abord", findings[0].Title);
        Assert.Equal(1, findings[0].Step);
        Assert.Contains("11,8 V", findings[0].Detail);
    }

    [Fact]
    public void NetworkCodesWithGoodVoltage_NoPowerFinding()
    {
        var input = new CrossInput
        {
            BatteryVoltage = 12.6,
            Codes = [new CrossCode("U0100", "ABS"), new CrossCode("U0155", "Airbag")],
        };

        Assert.DoesNotContain(CrossDiagnosis.Analyze(input), f => f.Title == "Alimentation électrique d'abord");
    }

    [Fact]
    public void LowVoltageInFreezeFrame_CountsAsPowerProblem()
    {
        var input = new CrossInput
        {
            BatteryVoltage = 12.6,
            Codes = [new CrossCode("P0335", "Moteur"), new CrossCode("C0035", "ABS"), new CrossCode("B1000", "Habitacle")],
            FreezeFrames = [new CrossFreezeFrame("P0335", new Dictionary<byte, double> { [0x42] = 10.4, [0x0C] = 250 })],
        };

        var findings = CrossDiagnosis.Analyze(input);

        Assert.Contains(findings, f => f.Title == "Alimentation électrique d'abord");
        Assert.Contains(findings, f => f.Title == "Conditions au moment des défauts" && f.Detail.Contains("tension basse"));
    }

    [Fact]
    public void SeveralSensorsLow_SharedFiveVolts()
    {
        var f = Assert.Single(Analyze("P0107", "P0122", "P0192"));

        Assert.Equal("Alimentation 5 V des capteurs", f.Title);
        Assert.Equal(2, f.Step);
    }

    [Fact]
    public void DpfWithEgrFault_EngineFirst()
    {
        var findings = Analyze("P2463", "P0401");

        Assert.Contains(findings, f => f.Title == "Réparer le défaut moteur avant le filtre à particules" && f.Codes.Contains("P0401"));
    }

    [Fact]
    public void DpfWithPressureSensorFault_SensorFirst()
    {
        var findings = Analyze("P2463", "P2453");

        Assert.Equal("Capteur de pression du filtre à particules d'abord", findings[0].Title);
    }

    [Fact]
    public void WheelSensorCascade()
    {
        var input = new CrossInput { Codes = [new CrossCode("C0035", "ABS"), new CrossCode("P0500", "Moteur")] };

        Assert.Contains(CrossDiagnosis.Analyze(input), f => f.Title == "Un capteur de roue ABS en cascade");
    }

    [Fact]
    public void OnlyOldCodes_ClearAndRetest()
    {
        var input = new CrossInput
        {
            Codes = [new CrossCode("C0035", "ABS", Active: false), new CrossCode("B1000", "Habitacle", Active: false), new CrossCode("U0155", "Airbag", Active: false)],
        };

        Assert.Contains(CrossDiagnosis.Analyze(input), f => f.Title == "Uniquement des défauts anciens");
    }

    [Fact]
    public void ColdEngineInFreezeFrame_GivesContext()
    {
        var input = new CrossInput
        {
            Codes = [new CrossCode("P0401", "Moteur")],
            FreezeFrames = [new CrossFreezeFrame("P0401", new Dictionary<byte, double> { [0x05] = 8, [0x0C] = 900 })],
        };

        var f = Assert.Single(CrossDiagnosis.Analyze(input));
        Assert.Contains("P0401 : moteur froid (8 °C)", f.Detail);
    }

    [Fact]
    public void Findings_AreOrderedByRepairStep()
    {
        var input = new CrossInput
        {
            BatteryVoltage = 11.5,
            Codes = new[] { "P0300", "P0420", "P0171", "P0174", "U0121", "U0140" }.Select(c => new CrossCode(c, c[0] == 'U' ? "ABS" : "Moteur")).ToList()
                .Append(new CrossCode("U0121", "Boîte")).Append(new CrossCode("P0107", "Moteur")).ToList(),
        };

        var steps = CrossDiagnosis.Analyze(input).Select(f => f.Step).ToList();

        Assert.Equal(steps.Order(), steps);
        Assert.Equal(1, steps[0]);
    }

    [Fact]
    public void EcuCodesWithFaultType_AreMatchedOnTheirBaseCode()
    {
        var report = new CheckupReport
        {
            Codes = [new ReportCode("P0500", "Vitesse", "", "Moteur", true, false, false, DtcSeverity.Moderate, false)],
            AllEcus = new ReportEcuScan
            {
                Available = true,
                Ecus = [new ReportEcu { Name = "ABS", CodesRead = true, Codes = [new ReportEcuCode("C0035-1F", "Capteur", "Circuit", "présent", true, true, DtcSeverity.High)] }],
            },
        };

        Assert.Contains(CrossDiagnosis.Analyze(report), f => f.Title == "Un capteur de roue ABS en cascade" && f.Codes.Contains("C0035"));
    }

    [Fact]
    public async Task DemoCar_SensorBeforeCatalyst()
    {
        var (report, _) = await CheckupRunnerTests.RunAsync(ObdProtocol.Iso15765_4Can11Bit500);

        var findings = CrossDiagnosis.Analyze(report);

        Assert.Contains(findings, f => f.Codes.Contains("P0133") && f.Codes.Contains("P0420"));
        // Les données figées gardent maintenant leurs valeurs chiffrées.
        Assert.All(report.FreezeFrames.SelectMany(f => f.Values).Where(v => v.Pid != 0x03), v => Assert.NotNull(v.Value));
    }

    [Fact]
    public async Task DieselDemoCar_EngineFaultBeforeDpf_AndDpfJudged()
    {
        var vehicle = new VirtualVehicle { TimeShift = TimeSpan.FromMinutes(20) };
        vehicle.UseDieselScenario();

        var (report, _) = await CheckupRunnerTests.RunAsync(ObdProtocol.Iso15765_4Can11Bit500, vehicle);
        var cross = CrossDiagnosis.Analyze(report);

        Assert.True(report.Readiness?.Diesel);
        Assert.Contains(report.Measures, m => m.Pid == 0x7A);
        Assert.Contains(cross, f => f.Title == "Réparer le défaut moteur avant le filtre à particules");
        Assert.Contains(cross, f => f.Title == "Turbo faible : penser au filtre à particules");
        Assert.Contains(report.Findings, f => f.Title.StartsWith("Filtre à particules"));
    }
}

public class DieselCheckupTests
{
    private static ReportMeasure Measure(byte pid, double avg, string text = "") =>
        new(pid, $"PID {pid:X2}", avg, avg, avg, text, "stable");

    private static CheckupReport Diesel(params ReportMeasure[] measures) => new()
    {
        CodesRead = true,
        EngineRunning = true,
        Readiness = new ReportReadiness { Diesel = true, Monitors = [new("Filtre à particules", true, false)] },
        Measures = measures,
    };

    [Fact]
    public void Diesel_WithoutDpfPid_SaysItIsNotReadable()
    {
        var r = CheckupAnalyzer.Analyze(Diesel(Measure(0x05, 88), Measure(0x0C, 820)));

        var f = Assert.Single(r.Findings, x => x.Title == "Filtre à particules non lisible par l'OBD standard");
        Assert.Equal(FindingLevel.Info, f.Level);
    }

    [Theory]
    [InlineData(10, FindingLevel.Ok)]
    [InlineData(30, FindingLevel.Info)]
    [InlineData(55, FindingLevel.Warning)]
    public void Diesel_DpfAtWarmIdle_IsJudged(double mbar, FindingLevel expected)
    {
        var r = CheckupAnalyzer.Analyze(Diesel(Measure(0x05, 88), Measure(0x0C, 820), Measure(0x7A, mbar, $"{mbar} mbar")));

        Assert.Equal(expected, Assert.Single(r.Findings, x => x.Title.StartsWith("Filtre à particules")).Level);
    }

    [Fact]
    public void Diesel_DpfWithColdEngine_NotJudged()
    {
        var r = CheckupAnalyzer.Analyze(Diesel(Measure(0x05, 40), Measure(0x0C, 820), Measure(0x7A, 55, "55 mbar")));

        var f = Assert.Single(r.Findings, x => x.Title.StartsWith("Filtre à particules"));
        Assert.Equal(FindingLevel.Info, f.Level);
        Assert.Contains("moteur chaud", f.Detail);
    }

    [Fact]
    public void Petrol_NoDpfFinding() =>
        Assert.DoesNotContain(CheckupAnalyzer.Analyze(new CheckupReport { EngineRunning = true, Measures = [Measure(0x05, 90)] }).Findings,
            f => f.Title.Contains("particules"));
}
