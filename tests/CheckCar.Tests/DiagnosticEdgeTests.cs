using CheckCar.Core.Checkup;
using CheckCar.Core.Emissions;
using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Core.Live;

namespace CheckCar.Tests;

/// <summary>Cas limites de l'analyse de trajet (données abîmées, seuils et détection diesel/essence).</summary>
public class TripAnalyzerEdgeTests
{
    private static readonly DateTime FixedStart = new(2026, 6, 15, 9, 0, 0);

    /// <summary>Construit un trajet synthétique à partir de fonctions du temps (en secondes).</summary>
    private static TripRecording BuildTrip(
        double durationSeconds,
        double stepSeconds,
        bool? diesel,
        params (byte Pid, Func<double, double?> ValueAt)[] specs)
    {
        var channels = specs.Select(s =>
        {
            var def = PidRegistry.Get(s.Pid);
            return def is not null
                ? new TripChannel(def.Pid, def.Name, def.Unit, def.Decimals)
                : new TripChannel(s.Pid, $"PID {s.Pid:X2}", "", 1);
        }).ToList();

        var samples = new List<TripSample>();
        for (var i = 0; ; i++)
        {
            var t = Math.Round(i * stepSeconds, 4);
            if (t > durationSeconds + 1e-9)
                break;

            var values = new double?[specs.Length];
            for (var c = 0; c < specs.Length; c++)
                values[c] = specs[c].ValueAt(t);

            samples.Add(new TripSample(t, values));
        }

        return new TripRecording
        {
            Start = FixedStart,
            Diesel = diesel,
            Channels = channels,
            Samples = samples,
        };
    }

    // ----- 1. Données abîmées -----

    [Fact]
    public void AllNullValues_NoExceptionAndNothingChecked()
    {
        var trip = BuildTrip(140, 1, null,
            (0x0C, _ => null),
            (0x05, _ => null),
            (0x42, _ => null));

        var d = TripAnalyzer.Analyze(trip);

        Assert.Empty(d.Findings);
        Assert.Null(d.Level);
        Assert.Contains(d.NotChecked, n => n.StartsWith("Refroidissement"));
        Assert.Contains(d.NotChecked, n => n.StartsWith("Charge"));
    }

    [Fact]
    public void NaNAndInfinityValues_IgnoredWithoutException()
    {
        var trip = BuildTrip(140, 1, false,
            (0x0C, t => t == 40 ? double.NaN : t == 41 ? double.PositiveInfinity : 850),
            (0x05, t => t == 50 ? double.PositiveInfinity : t == 51 ? double.NaN : t == 52 ? double.NegativeInfinity : 90),
            (0x42, t => t == 60 ? double.PositiveInfinity : t == 61 ? double.NaN : 14.1));

        var d = TripAnalyzer.Analyze(trip);

        Assert.DoesNotContain(d.Findings, f => f.Topic == TripAnalyzer.TopicCooling && f.Level >= FindingLevel.Warning);
        Assert.Equal(FindingLevel.Ok, Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicCharging).Level);
    }

    [Fact]
    public void UnsortedSamples_NoException()
    {
        var baseTrip = BuildTrip(140, 1, false,
            (0x0C, _ => 850),
            (0x05, _ => 90),
            (0x42, _ => 14.1));

        var samples = baseTrip.Samples.ToList();
        (samples[20], samples[22]) = (samples[22], samples[20]);
        (samples[60], samples[62]) = (samples[62], samples[60]);
        (samples[100], samples[102]) = (samples[102], samples[100]);

        var trip = new TripRecording
        {
            Start = FixedStart,
            Diesel = false,
            Channels = baseTrip.Channels,
            Samples = samples,
        };

        var d = TripAnalyzer.Analyze(trip);

        Assert.NotEmpty(d.Findings);
        Assert.Equal(FindingLevel.Ok, Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicCharging).Level);
    }

    [Fact]
    public void DuplicateTimestamps_NoException()
    {
        var baseTrip = BuildTrip(140, 1, false,
            (0x0C, _ => 850),
            (0x05, _ => 90),
            (0x42, _ => 14.1));

        var samples = baseTrip.Samples.ToList();
        samples.Insert(10, samples[10]);
        samples.Insert(50, samples[50]);
        samples.Insert(100, samples[100]);

        var trip = new TripRecording
        {
            Start = FixedStart,
            Diesel = false,
            Channels = baseTrip.Channels,
            Samples = samples,
        };

        var d = TripAnalyzer.Analyze(trip);

        Assert.Equal(FindingLevel.Ok, Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicCharging).Level);
    }

    [Fact]
    public void GapOverThreeSeconds_ValueNotCarriedOver()
    {
        // Un seul pic à 15,8 V à t = 20 s suivi d'un trou de 29 s : reporté 3 s au plus, donc pas de Danger (>= 10 s).
        var trip = BuildTrip(150, 1, false,
            (0x0C, _ => 850),
            (0x42, t => t == 20 ? 15.8 : t is > 20 and < 50 ? null : 14.1));

        var d = TripAnalyzer.Analyze(trip);

        var charging = Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicCharging);
        Assert.Equal(FindingLevel.Ok, charging.Level);
    }

    [Theory]
    [InlineData(119, false)]
    [InlineData(121, true)]
    public void MinDurationBoundary_119sRejected_121sAnalyzed(double durationSeconds, bool shouldAnalyze)
    {
        var trip = BuildTrip(durationSeconds, 1, false,
            (0x0C, _ => 850),
            (0x05, _ => 90),
            (0x42, _ => 14.1));

        var d = TripAnalyzer.Analyze(trip);

        if (shouldAnalyze)
        {
            Assert.NotEmpty(d.Findings);
            Assert.DoesNotContain(d.NotChecked, n => n.Contains("trop court"));
        }
        else
        {
            Assert.Empty(d.Findings);
            Assert.Null(d.Level);
            Assert.Contains(d.NotChecked, n => n.Contains("trop court"));
        }
    }

    [Fact]
    public void FewerThanTenSamples_RejectedEvenIfLongEnough()
    {
        // 9 relevés espacés de 20 s : durée 160 s >= 120 s, mais moins de 10 relevés.
        var trip = BuildTrip(160, 20, false,
            (0x0C, _ => 850),
            (0x05, _ => 90),
            (0x42, _ => 14.1));

        Assert.Equal(9, trip.Samples.Count);

        var d = TripAnalyzer.Analyze(trip);

        Assert.Empty(d.Findings);
        Assert.Null(d.Level);
        Assert.Contains(d.NotChecked, n => n.Contains("trop court"));
    }

    // ----- 2. Seuils (juste en dessous / juste au-dessus) -----

    [Theory]
    [InlineData(9, FindingLevel.Ok)]
    [InlineData(11, FindingLevel.Danger)]
    public void Charging_Overvoltage_DangerOnlyAboveTenSeconds(double spikeSeconds, FindingLevel expected)
    {
        var trip = BuildTrip(140, 1, false,
            (0x0C, _ => 850),
            (0x42, t => t >= 30 && t <= 30 + spikeSeconds ? 15.5 : 14.1));

        var d = TripAnalyzer.Analyze(trip);

        var charging = Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicCharging);
        Assert.Equal(expected, charging.Level);
    }

    [Fact]
    public void Charging_VoltageDropDuringCranking_Ignored()
    {
        // 20 s à 10 V sous démarreur (régime < 500 tr/min) puis charge normale moteur tournant.
        var trip = BuildTrip(140, 1, false,
            (0x0C, t => t < 20 ? 250 : 850),
            (0x42, t => t < 20 ? 10.0 : 14.1));

        var d = TripAnalyzer.Analyze(trip);

        var charging = Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicCharging);
        Assert.Equal(FindingLevel.Ok, charging.Level);
    }

    [Theory]
    [InlineData(14, FindingLevel.Ok)]
    [InlineData(16, FindingLevel.Danger)]
    public void Charging_UnderVoltageWhileRunning_DangerAtSixteenSeconds(double dropSeconds, FindingLevel expected)
    {
        var trip = BuildTrip(140, 1, false,
            (0x0C, _ => 850),
            (0x42, t => t >= 30 && t <= 30 + dropSeconds ? 11.9 : 14.1));

        var d = TripAnalyzer.Analyze(trip);

        var charging = Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicCharging);
        Assert.Equal(expected, charging.Level);
    }

    [Theory]
    [InlineData(19, false)]
    [InlineData(21, true)]
    public void Cooling_PetrolHighTemp_WarningOnlyAtTwentySeconds(double hotSeconds, bool shouldWarn)
    {
        var trip = BuildTrip(140, 1, false,
            (0x0C, _ => 2000),
            (0x05, t => t >= 30 && t <= 30 + hotSeconds ? 109 : 90));

        var d = TripAnalyzer.Analyze(trip);

        var alerts = d.Findings.Where(f => f.Topic == TripAnalyzer.TopicCooling && f.Level >= FindingLevel.Warning).ToList();
        if (shouldWarn)
            Assert.Equal(FindingLevel.Warning, Assert.Single(alerts).Level);
        else
            Assert.Empty(alerts);
    }

    [Fact]
    public void Cooling_PeakAt115Degrees_ImmediateDanger()
    {
        var trip = BuildTrip(140, 1, false,
            (0x0C, _ => 2000),
            (0x05, t => t == 60 ? 115 : 90));

        var d = TripAnalyzer.Analyze(trip);

        var cooling = Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicCooling);
        Assert.Equal(FindingLevel.Danger, cooling.Level);
        Assert.Contains("Surchauffe", cooling.Title);
    }

    [Theory]
    [InlineData(9.0, FindingLevel.Ok)]
    [InlineData(11.0, FindingLevel.Warning)]
    public void Mixture_WarmIdleTotalTrim_ThresholdAtTenPercent(double longTermTrim, FindingLevel expected)
    {
        // Petite oscillation de ±0,4 % sur le court terme (médiane 0) pour ne pas être vu comme « figé ».
        var trip = BuildTrip(140, 1, false,
            (0x0C, _ => 800),
            (0x0D, _ => 0),
            (0x05, _ => 88),
            (0x04, _ => 25),
            (0x06, t => ((int)t % 3 - 1) * 0.4),
            (0x07, _ => longTermTrim));

        var d = TripAnalyzer.Analyze(trip);

        var mixture = Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicMixture);
        Assert.Equal(expected, mixture.Level);
    }

    [Theory]
    [InlineData(0.5, false)]
    [InlineData(0.25, true)]
    public void Catalyst_SamplingRate_TwoHzNotJudged_FourHzJudged(double stepSeconds, bool shouldJudge)
    {
        var trip = BuildTrip(130, stepSeconds, false,
            (0x0C, _ => 2200),
            (0x0D, _ => 80),
            (0x05, _ => 90),
            (0x04, _ => 35),
            (0x14, t => 0.475 + 0.375 * Math.Sin(2 * Math.PI * t)),
            (0x15, _ => 0.65));

        var d = TripAnalyzer.Analyze(trip);

        if (shouldJudge)
        {
            var catalyst = Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicCatalyst);
            Assert.Equal(FindingLevel.Ok, catalyst.Level);
            Assert.DoesNotContain(d.NotChecked, n => n.StartsWith("Catalyseur"));
        }
        else
        {
            Assert.DoesNotContain(d.Findings, f => f.Topic == TripAnalyzer.TopicCatalyst);
            Assert.Contains(d.NotChecked, n => n.StartsWith("Catalyseur") && n.Contains("par seconde"));
        }
    }

    [Theory]
    [InlineData(14, FindingLevel.Ok)]
    [InlineData(25, FindingLevel.Info)]
    [InlineData(45, FindingLevel.Warning)]
    public void Dpf_WarmIdlePressure_Thresholds(double mbar, FindingLevel expected)
    {
        // Trajet >= 15 min (pas de remarque « Trajet court pour un diesel ») avec pas de 2 s (<= 3 s).
        var trip = BuildTrip(920, 2, true,
            (0x0C, _ => 800),
            (0x0D, _ => 0),
            (0x05, _ => 85),
            (0x7A, _ => mbar));

        var d = TripAnalyzer.Analyze(trip);

        var dpf = Assert.Single(d.Findings, f => f.Topic == TripAnalyzer.TopicDpf);
        Assert.Equal(expected, dpf.Level);
    }

    // ----- 3. Diesel / essence -----

    [Fact]
    public void UnknownFuelType_WithDpfChannel_TreatedAsDiesel()
    {
        var trip = BuildTrip(920, 2, null,
            (0x0C, _ => 800),
            (0x0D, _ => 0),
            (0x05, _ => 85),
            (0x7A, _ => 12));

        var d = TripAnalyzer.Analyze(trip);

        Assert.True(d.Diesel);
        Assert.Contains(d.Findings, f => f.Topic == TripAnalyzer.TopicDpf && f.Level == FindingLevel.Ok);
        Assert.DoesNotContain(d.NotChecked, n => n.StartsWith("Richesse") || n.StartsWith("Catalyseur"));
    }

    [Fact]
    public void Diesel_StandardChannels_NeverHasMixtureOrCatalyst()
    {
        var trip = BuildTrip(920, 2, true,
            (0x0C, _ => 800),
            (0x0D, _ => 0),
            (0x05, _ => 85),
            (0x42, _ => 14.1),
            (0x7A, _ => 12),
            (0x7C, _ => 280),
            (0x70, _ => 0));

        var d = TripAnalyzer.Analyze(trip);

        Assert.True(d.Diesel);
        Assert.DoesNotContain(d.Findings, f => f.Topic is TripAnalyzer.TopicMixture or TripAnalyzer.TopicCatalyst);
        Assert.DoesNotContain(d.NotChecked, n => n.StartsWith("Richesse") || n.StartsWith("Catalyseur"));
    }

    [Fact]
    public void Diesel_EvenWithFuelTrimAndLambdaChannels_NeverHasMixtureOrCatalyst()
    {
        var trip = BuildTrip(130, 0.25, true,
            (0x0C, t => t < 35 ? 800 : 2200),
            (0x0D, t => t < 35 ? 0 : 80),
            (0x05, _ => 90),
            (0x04, t => t < 35 ? 25 : 35),
            (0x06, t => ((int)(t * 4) % 3 - 1) * 0.4),
            (0x07, _ => 2.0),
            (0x14, t => 0.475 + 0.375 * Math.Sin(2 * Math.PI * t)),
            (0x15, _ => 0.65));

        var d = TripAnalyzer.Analyze(trip);

        Assert.True(d.Diesel);
        Assert.DoesNotContain(d.Findings, f => f.Topic is TripAnalyzer.TopicMixture or TripAnalyzer.TopicCatalyst);
    }

    [Fact]
    public void Petrol_WithoutIntakeOrDpfChannels_NeverHasDpfFinding()
    {
        var trip = BuildTrip(140, 1, false,
            (0x0C, _ => 850),
            (0x0D, _ => 0),
            (0x05, _ => 90),
            (0x42, _ => 14.1));

        var d = TripAnalyzer.Analyze(trip);

        Assert.False(d.Diesel);
        Assert.DoesNotContain(d.Findings, f => f.Topic == TripAnalyzer.TopicDpf);
        Assert.DoesNotContain(d.NotChecked, n => n.Contains("Filtre à particules"));
    }
}

/// <summary>Cas limites du diagnostic croisé des codes défaut.</summary>
public class CrossDiagnosisEdgeTests
{
    [Fact]
    public void LowercaseAndWhitespaceCodes_AreNormalized()
    {
        var input = new CrossInput
        {
            Codes = [new CrossCode(" p0171 ", "Moteur"), new CrossCode("\tp0174  ", "Moteur")],
        };

        var f = Assert.Single(CrossDiagnosis.Analyze(input));

        Assert.Equal(["P0171", "P0174"], f.Codes);
        Assert.Contains("pauvre", f.Title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UdsCodeWithFaultType_InCheckupReport_IsMatchedOnBaseCode()
    {
        var report = new CheckupReport
        {
            Codes = [new ReportCode("P0352", "Bobine cylindre 2", "", "Moteur", true, false, false, DtcSeverity.Moderate, false)],
            AllEcus = new ReportEcuScan
            {
                Available = true,
                Ecus =
                [
                    new ReportEcu
                    {
                        Name = "Calculateur auxiliaire",
                        CodesRead = true,
                        Codes = [new ReportEcuCode("P0302-00", "Raté cylindre 2", "Aucun sous-type", "présent", true, true, DtcSeverity.Moderate)],
                    },
                ],
            },
        };

        var findings = CrossDiagnosis.Analyze(report);

        var f = Assert.Single(findings, x => x.Title.Contains("Cylindre 2"));
        Assert.Contains("P0302", f.Codes);
        Assert.Contains("P0352", f.Codes);
    }

    [Fact]
    public void UdsCodeWithFaultType_InCrossInput_IsMatchedOnBaseCode()
    {
        var input = new CrossInput
        {
            Codes = [new CrossCode("P0302-00", "Moteur"), new CrossCode("P0352-00", "Moteur")],
        };

        var findings = CrossDiagnosis.Analyze(input);

        var f = Assert.Single(findings, x => x.Title.Contains("Cylindre 2"));
        Assert.Contains("P0302", f.Codes);
        Assert.Contains("P0352", f.Codes);
    }

    [Fact]
    public void DuplicateCodeAcrossTwoEcus_DoesNotDuplicateFindingsOrCodes()
    {
        var input = new CrossInput
        {
            BatteryVoltage = 11.5,
            Codes =
            [
                new CrossCode("P0302", "Moteur"),
                new CrossCode("P0302", "Boîte"),
                new CrossCode("P0352", "Moteur"),
                new CrossCode("U0100", "ABS"),
                new CrossCode("U0100", "Airbag"),
            ],
        };

        var findings = CrossDiagnosis.Analyze(input);

        var cyl = Assert.Single(findings, f => f.Title.Contains("Cylindre 2"));
        Assert.Equal(["P0302", "P0352"], cyl.Codes);

        var power = Assert.Single(findings, f => f.Step == 1 && f.Title.Contains("Alimentation"));
        Assert.Equal(power.Codes.Distinct().Count(), power.Codes.Count);
    }

    [Fact]
    public void EmptyOrMalformedCodeList_WithLowVoltageAndFreezeFrame_ReturnsEmpty()
    {
        var empty = new CrossInput
        {
            BatteryVoltage = 10.5,
            FreezeFrames = [new CrossFreezeFrame("P0171", new Dictionary<byte, double> { [0x42] = 10.2 })],
        };

        var malformed = new CrossInput
        {
            Codes = [new CrossCode("", "Moteur"), new CrossCode("   ", "Moteur"), new CrossCode("P01", "Moteur")],
            BatteryVoltage = 10.5,
        };

        Assert.Empty(CrossDiagnosis.Analyze(empty));
        Assert.Empty(CrossDiagnosis.Analyze(malformed));
    }

    [Fact]
    public void NullBatteryVoltage_NoException()
    {
        var withoutVoltageCode = new CrossInput
        {
            BatteryVoltage = null,
            Codes = [new CrossCode("U0100", "ABS"), new CrossCode("U0155", "Airbag"), new CrossCode("P0420", "Moteur")],
        };

        Assert.DoesNotContain(CrossDiagnosis.Analyze(withoutVoltageCode), f => f.Title.Contains("Alimentation"));

        var withVoltageCode = new CrossInput
        {
            BatteryVoltage = null,
            Codes = [new CrossCode("P0562", "Moteur")],
        };

        var power = Assert.Single(CrossDiagnosis.Analyze(withVoltageCode));
        Assert.Equal(1, power.Step);
        Assert.Contains("Alimentation", power.Title);
    }

    [Fact]
    public void FreezeFrameForCodeAbsentFromList_NoException()
    {
        var input = new CrossInput
        {
            Codes = [new CrossCode("P0420", "Moteur")],
            FreezeFrames = [new CrossFreezeFrame("P0171", new Dictionary<byte, double> { [0x05] = 12, [0x0C] = 900 })],
        };

        var findings = CrossDiagnosis.Analyze(input);

        var ctx = Assert.Single(findings, f => f.Step == 6);
        Assert.Contains("P0171", ctx.Codes);
    }

    [Fact]
    public void FortyCodesAtOnce_NoExceptionAndStepsOrdered()
    {
        var input = new CrossInput
        {
            BatteryVoltage = 11.4,
            FreezeFrames = [new CrossFreezeFrame("P0300", new Dictionary<byte, double> { [0x05] = 15, [0x0C] = 3500, [0x04] = 85 })],
            Codes =
            [
                new("U3003", "Moteur"), new("U0001", "ABS"), new("U0121", "Moteur"), new("U0121", "Direction"),
                new("U0100", "ABS"), new("U0140", "Airbag"), new("P0107", "Moteur"), new("P0112", "Moteur"),
                new("P0115", "Moteur"), new("P0100", "Moteur"), new("P0133", "Moteur"), new("P0190", "Moteur"),
                new("P2453", "Moteur"), new("C0035", "ABS"), new("P0500", "Moteur"), new("P0016", "Moteur"),
                new("P0335", "Moteur"), new("P0128", "Moteur"), new("P0401", "Moteur"), new("P0171", "Moteur"),
                new("P0174", "Moteur"), new("P0172", "Moteur"), new("P0175", "Moteur"), new("P0300", "Moteur"),
                new("P0301", "Moteur"), new("P0201", "Moteur"), new("P0302", "Moteur"), new("P0352", "Moteur"),
                new("P0303", "Moteur"), new("P0673", "Moteur"), new("P0087", "Moteur"), new("P0420", "Moteur"),
                new("P2463", "Moteur"), new("P0299", "Moteur"), new("P0480", "Moteur"), new("P0441", "Moteur"),
                new("P0455", "Moteur"), new("P0507", "Moteur"), new("B1000", "Habitacle"), new("C0040", "ABS"),
            ],
        };

        Assert.Equal(40, input.Codes.Count);

        var findings = CrossDiagnosis.Analyze(input);

        Assert.True(findings.Count >= 10);
        var steps = findings.Select(f => f.Step).ToList();
        Assert.Equal(steps.Order(), steps);
        Assert.Equal(1, steps[0]);
        Assert.Equal(6, steps[^1]);
    }

    [Fact]
    public void HexMisfireRangeCode_P030A_DoesNotThrow()
    {
        var input = new CrossInput
        {
            Codes = [new CrossCode("P030A", "Moteur")],
        };

        var findings = CrossDiagnosis.Analyze(input);

        Assert.NotNull(findings);
    }
}

/// <summary>Cas limites de la comparaison de check-ups et du magasin de références.</summary>
public class CheckupComparerEdgeTests : IDisposable
{
    private static readonly DateTime Day1 = new(2026, 5, 10, 10, 0, 0);
    private static readonly DateTime Day2 = new(2026, 6, 10, 10, 0, 0);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "checkcar-edge-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    private static ReportMeasure Measure(byte pid, double avg, double? min = null, double? max = null) =>
        new(pid, $"PID {pid:X2}", avg, min ?? avg, max ?? avg, avg.ToString("0.0"), "stable");

    private static ReportCode Code(string code) =>
        new(code, "Description", "Catégorie", "Moteur (7E8)", true, false, false, DtcSeverity.Moderate, false);

    private static ReportReadiness CompleteReadiness() => new()
    {
        Monitors = [new ReportMonitor("Catalyseur", true, false), new ReportMonitor("Sonde O2", true, false)],
        DistanceSinceClearedKm = 500,
    };

    private static CheckupReport BaseReport(
        DateTime date,
        string? vin = null,
        string? plate = null,
        IReadOnlyList<ReportCode>? codes = null,
        IReadOnlyList<ReportMeasure>? measures = null) => new()
    {
        Date = date,
        Vehicle = new ReportVehicle { Vin = vin },
        Input = new CheckupInput(plate),
        CodesRead = true,
        EngineRunning = true,
        Codes = codes ?? [],
        Readiness = CompleteReadiness(),
        Measures = measures ?? [Measure(0x05, 90), Measure(0x0C, 800, 785, 815)],
    };

    [Fact]
    public void NoVinAndNoPlate_SameVehicleIsNull_ComparisonStillRuns()
    {
        var before = BaseReport(Day1, codes: [Code("P0420")]);
        var after = BaseReport(Day2);

        Assert.Null(CheckupComparer.SameVehicle(before, after));
        Assert.Null(CheckupComparer.VehicleKey(before));

        var c = CheckupComparer.Compare(before, after, ComparisonKind.Repair);

        Assert.True(c.SameVehicle);
        Assert.Equal(FindingLevel.Ok, c.Level);
        var change = Assert.Single(c.Codes);
        Assert.Equal(CodeChangeKind.Gone, change.Kind);
    }

    [Fact]
    public void SameVinDifferentCaseAndWhitespace_TreatedAsSameVehicle()
    {
        var before = BaseReport(Day1, vin: "wvwzzz1kzbw000001");
        var after = BaseReport(Day2, vin: " WVWZZZ1KZBW000001 ");

        Assert.True(CheckupComparer.SameVehicle(before, after));
        Assert.Equal(CheckupComparer.VehicleKey(before), CheckupComparer.VehicleKey(after));

        var c = CheckupComparer.Compare(before, after, ComparisonKind.Reference);

        Assert.True(c.SameVehicle);
        Assert.Equal(FindingLevel.Ok, c.Level);
    }

    [Fact]
    public void MeasuresPresentOnOneSideOnly_OmittedFromComparison()
    {
        var before = BaseReport(Day1, vin: "WVWZZZ1KZBW000001", measures:
        [
            Measure(0x05, 90),
            Measure(0x0C, 800, 785, 815),
            Measure(0x07, 2.0),
            Measure(0x10, 3.0),
            Measure(0x7A, 15.0),
        ]) with { BatteryVoltage = 14.1 };

        var after = BaseReport(Day2, vin: "WVWZZZ1KZBW000001", measures:
        [
            Measure(0x05, 90),
            Measure(0x0C, 800, 785, 815),
            Measure(0x0B, 34.0),
        ]) with { BatteryVoltage = null };

        var c = CheckupComparer.Compare(before, after, ComparisonKind.Reference);

        Assert.DoesNotContain(c.Measures, m => m.Name.Contains("richesse"));
        Assert.DoesNotContain(c.Measures, m => m.Name.Contains("Débit d'air"));
        Assert.DoesNotContain(c.Measures, m => m.Name.Contains("filtre à particules"));
        Assert.DoesNotContain(c.Measures, m => m.Name.Contains("Pression d'admission"));
        Assert.DoesNotContain(c.Measures, m => m.Name.Contains("Tension"));
        Assert.Contains(c.Measures, m => m.Name.Contains("ralenti"));
        Assert.Contains(c.Measures, m => m.Name.Contains("Température"));
    }

    [Fact]
    public void Mode06_MinEqualsMax_NoDivisionByZero()
    {
        var flat = new ReportMode06(true, null,
        [
            new ReportTest("Catalyseur", "Seuil fixe", "1,0", "1 → 1", HasLimits: true, Passed: true)
            {
                Number = 1.0,
                Min = 1.0,
                Max = 1.0,
            },
        ]);

        var before = BaseReport(Day1, vin: "WVWZZZ1KZBW000001") with { Mode06 = flat };
        var after = BaseReport(Day2, vin: "WVWZZZ1KZBW000001") with { Mode06 = flat };

        var c = CheckupComparer.Compare(before, after, ComparisonKind.Reference);

        Assert.DoesNotContain(c.Findings, f => f.Title.Contains("Autotest proche"));
        Assert.Contains(c.Notes, n => n.Contains("mode 06"));
    }

    [Fact]
    public void SameDate_ComparePreservesOrderAndAutomaticSkips()
    {
        var before = BaseReport(Day1, vin: "WVWZZZ1KZBW000001", codes: [Code("P0420")]);
        var after = BaseReport(Day1, vin: "WVWZZZ1KZBW000001");

        var c = CheckupComparer.Compare(before, after, ComparisonKind.Repair);

        Assert.Same(before, c.Before);
        Assert.Same(after, c.After);
        Assert.Equal(CodeChangeKind.Gone, Assert.Single(c.Codes).Kind);

        var store = new CheckupReferenceStore(Path.Combine(_folder, "references.json"));
        var history = new[] { new HistoryEntry(Path.Combine(_folder, "before.json"), before) };
        store.Set(CheckupComparer.VehicleKey(before)!, history[0].Path);

        Assert.Empty(CheckupComparer.Automatic(after, null, history, store));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    [InlineData("[1, 2, 3]")]
    [InlineData("\"pas un dictionnaire\"")]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("{\"VIN:X\": 123}")]
    public void ReferenceStore_EmptyOrNonDictionaryJson_HandledGracefully(string json)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, $"ref-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);

        var store = new CheckupReferenceStore(path);

        Assert.Null(store.Get("VIN:X"));
        store.Set("VIN:X", @"C:\historique\2026-06-10_X.json");
        Assert.Equal("2026-06-10_X.json", new CheckupReferenceStore(path).Get("VIN:X"));
    }
}

/// <summary>Cas limites de décodage des PID diesel 0x70, 0x7A et 0x7C.</summary>
public class DieselPidEdgeTests
{
    [Theory]
    [InlineData((byte)0x70, 10)]
    [InlineData((byte)0x7A, 7)]
    [InlineData((byte)0x7C, 9)]
    public void DieselPids_ZeroMask_ReturnsNaN(byte pid, int byteCount)
    {
        var data = new byte[byteCount];
        for (var i = 1; i < data.Length; i++)
            data[i] = 0x19; // données non nulles mais masque d'octet A à 0

        var value = PidRegistry.Get(pid)!.Decode(data);

        Assert.True(double.IsNaN(value));
    }

    [Theory]
    [InlineData(new byte[] { 0x41, 0x70, 0x03, 0x19, 0x00 })]       // 3 octets au lieu de 10
    [InlineData(new byte[] { 0x41, 0x7A, 0x01, 0x01, 0xE0 })]       // 3 octets au lieu de 7
    [InlineData(new byte[] { 0x41, 0x7C, 0x01, 0x17, 0x70 })]       // 3 octets au lieu de 9
    [InlineData(new byte[] { 0x41, 0x7A })]                         // aucun octet de donnée
    public void DieselPids_TruncatedMode01Response_IgnoredBySplitMode01(byte[] payload)
    {
        var items = LiveDataReader.SplitMode01([new EcuMessage("7E8", payload)]).ToList();

        Assert.Empty(items);
    }

    // Les formules ne vérifient pas la longueur : ce sont leurs appelants (lecture en direct, données figées)
    // qui écartent les réponses trop courtes. On teste donc ce point d'entrée.
    [Fact]
    public void DieselPids_ShortFreezeFrameData_IsIgnored()
    {
        Assert.Null(FreezeFrameDecoder.DecodeValue(0x70, [0x03, 0x19, 0x00]));
        Assert.Null(FreezeFrameDecoder.DecodeValue(0x7A, [0x01, 0x01]));
        Assert.Null(FreezeFrameDecoder.DecodeValue(0x7C, []));
    }
}
