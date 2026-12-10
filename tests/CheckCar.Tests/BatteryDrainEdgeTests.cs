using CheckCar.Core.Checkup;
using CheckCar.Core.Electrical;

namespace CheckCar.Tests;

/// <summary>Cas limites du carnet batterie : seuils, données manquantes, mesures incohérentes, persistance et cohérence.</summary>
public class BatteryDrainEdgeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.FromHours(1));

    private static VoltageReading Reading(
        DateTimeOffset time,
        double volts,
        DateTimeOffset? restSince,
        VoltageSource source = VoltageSource.Multimeter,
        bool afterFullCharge = false,
        double? temperatureC = null,
        string? note = null) => new()
    {
        Time = time,
        Volts = volts,
        Source = source,
        RestSince = restSince,
        AfterFullCharge = afterFullCharge,
        TemperatureC = temperatureC,
        Note = note,
    };

    /// <summary>Construit une immobilisation de deux relevés à partir du même dernier trajet.</summary>
    private static List<VoltageReading> TwoReadings(
        double firstRestHours,
        double spanHours,
        double startVolts,
        double endVolts,
        VoltageSource firstSource = VoltageSource.Multimeter,
        VoltageSource? secondSource = null,
        bool afterFullCharge = false)
    {
        var secondTime = Now;
        var firstTime = secondTime - TimeSpan.FromHours(spanHours);
        var restSince = firstTime - TimeSpan.FromHours(firstRestHours);
        return
        [
            Reading(firstTime, startVolts, restSince, firstSource, afterFullCharge),
            Reading(secondTime, endVolts, restSince, secondSource ?? firstSource, afterFullCharge),
        ];
    }

    private static void WithTempStore(Action<BatteryLogStore, string> action)
    {
        var folder = Path.Combine(Path.GetTempPath(), "CheckCar-BatteryLogEdgeTests-" + Guid.NewGuid().ToString("N"));
        try
        {
            action(new BatteryLogStore(folder), folder);
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    // ================================================================== 1. Valeurs limites

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(59)]
    public void Rest_UnderOneHour_IsRejectedWithWarning(double restMinutes)
    {
        var log = new BatteryLog
        {
            Voltages = [Reading(Now, 12.60, Now - TimeSpan.FromMinutes(restMinutes))],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Empty(analysis.Periods);
        Assert.Single(analysis.Warnings);
        Assert.True(analysis.IsInsufficient);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(3.0)]
    [InlineData(5.9)]
    public void Rest_BetweenOneAndSixHours_IsKeptButExcludedFromDropRate(double firstRestHours)
    {
        // Premier relevé entre 1 h et 6 h de repos, second relevé 24 h plus tard (donc >= 6 h).
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours, spanHours: 24, startVolts: 12.60, endVolts: 12.45),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        Assert.Equal(2, period.Readings.Count);
        Assert.Single(period.Valid);
        Assert.Equal(DropRate.Unknown, period.Rate);
        Assert.Single(analysis.Warnings);
    }

    [Fact]
    public void Rest_SixHoursAndMore_IsUsedForDropRate()
    {
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 6, spanHours: 24, startVolts: 12.60, endVolts: 12.50),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        Assert.Empty(analysis.Warnings);
        Assert.Equal(2, period.Valid.Count);
        Assert.Equal(DropRate.High, period.Rate);
    }

    [Theory]
    [InlineData(6.0, false)]
    [InlineData(11.9, false)]
    [InlineData(12.0, true)]
    [InlineData(18.0, true)]
    public void AfterFullCharge_RequiresTwelveHoursOfRestForDropRate(double firstRestHours, bool expectedUsedForRate)
    {
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours, spanHours: 24, startVolts: 12.60, endVolts: 12.50, afterFullCharge: true),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        if (expectedUsedForRate)
        {
            Assert.Equal(2, period.Valid.Count);
            Assert.Equal(DropRate.High, period.Rate);
        }
        else
        {
            Assert.Single(period.Valid);
            Assert.Equal(DropRate.Unknown, period.Rate);
        }
    }

    [Theory]
    [InlineData(13.19, false)]
    [InlineData(13.2, true)]
    [InlineData(13.8, true)]
    [InlineData(14.4, true)]
    public void RestVoltage_AtOrAboveEngineRunningThreshold_IsRejected(double volts, bool expectedRejected)
    {
        var log = new BatteryLog
        {
            Voltages = [Reading(Now, volts, Now - TimeSpan.FromHours(12))],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        if (expectedRejected)
        {
            Assert.Empty(analysis.Periods);
            Assert.Single(analysis.Warnings);
        }
        else
        {
            Assert.Single(analysis.Periods);
            Assert.Empty(analysis.Warnings);
        }
    }

    [Theory]
    [InlineData(12.0, false)]
    [InlineData(17.9, false)]
    [InlineData(18.0, true)]
    [InlineData(24.0, true)]
    public void PeriodSpan_RequiresAtLeastEighteenHours(double spanHours, bool expectedKnownRate)
    {
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 10, spanHours, startVolts: 12.60, endVolts: 12.52),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        if (expectedKnownRate)
            Assert.NotEqual(DropRate.Unknown, period.Rate);
        else
            Assert.Equal(DropRate.Unknown, period.Rate);
    }

    [Theory]
    [InlineData(4.0, 12.60, 12.54, DropRate.Slow)]     // 0,015 V/jour (< 0,02)
    [InlineData(4.0, 12.50, 12.42, DropRate.Moderate)] // 0,02 V/jour (borne basse Moderate)
    [InlineData(3.0, 12.60, 12.51, DropRate.Moderate)] // 0,03 V/jour
    [InlineData(2.5, 12.625, 12.50, DropRate.High)]    // 0,05 V/jour exact en binaire (borne basse High)
    [InlineData(2.0, 12.60, 12.46, DropRate.High)]     // 0,07 V/jour (>= 0,05)
    public void DropRate_ClassifiesSlowModerateAndHigh(double spanDays, double startVolts, double endVolts, DropRate expected)
    {
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 10, spanHours: spanDays * 24, startVolts, endVolts),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        Assert.Equal(expected, period.Rate);
    }

    [Fact]
    public void DropRate_NominalFiveHundredthsPerDay_IsClassifiedAsHigh()
    {
        // 12,60 V → 12,50 V sur 2 jours = 0,10 V en 2 jours = exactement 0,05 V/jour (seuil HighPerDay).
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 10, spanHours: 48, startVolts: 12.60, endVolts: 12.50),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        Assert.NotNull(period.PerDay);
        Assert.Equal(BatteryDrainAnalyzer.HighPerDay, period.PerDay.Value, 4);
        Assert.Equal(DropRate.High, period.Rate);
    }

    [Fact]
    public void UncertaintyOf_MatchesDevicePrecision()
    {
        var since = Now - TimeSpan.FromHours(12);
        var multimeter = Reading(Now, 12.55, since, VoltageSource.Multimeter);
        var adapter = Reading(Now, 12.5, since, VoltageSource.Adapter);

        Assert.Equal(0.0, BatteryDrainAnalyzer.UncertaintyOf([]));
        Assert.Equal(0.03, BatteryDrainAnalyzer.UncertaintyOf([multimeter]), 4);
        Assert.Equal(0.15, BatteryDrainAnalyzer.UncertaintyOf([adapter]), 4);
        Assert.Equal(0.2, BatteryDrainAnalyzer.UncertaintyOf([multimeter, adapter]), 4);
    }

    [Theory]
    [InlineData(VoltageSource.Multimeter, VoltageSource.Multimeter, 1.0, 0.02, DropRate.NotHigh)]      // <= 0,03 V, borne 0,03/j
    [InlineData(VoltageSource.Multimeter, VoltageSource.Multimeter, 2.0, 0.02, DropRate.Slow)]         // <= 0,03 V, borne 0,015/j
    [InlineData(VoltageSource.Adapter, VoltageSource.Adapter, 1.0, 0.12, DropRate.Undetermined)]       // <= 0,15 V, durée courte
    [InlineData(VoltageSource.Adapter, VoltageSource.Adapter, 4.0, 0.12, DropRate.NotHigh)]            // <= 0,15 V, borne 0,0375/j
    [InlineData(VoltageSource.Multimeter, VoltageSource.Adapter, 1.0, 0.18, DropRate.Undetermined)]    // <= 0,20 V (appareils mélangés)
    public void DropWithinUncertainty_IsNeverModerateOrHigh(
        VoltageSource firstSource,
        VoltageSource secondSource,
        double spanDays,
        double dropVolts,
        DropRate expectedRate)
    {
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 10, spanHours: spanDays * 24, startVolts: 12.60, endVolts: 12.60 - dropVolts,
                firstSource, secondSource),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        Assert.Equal(expectedRate, period.Rate);
        Assert.NotEqual(DropRate.Moderate, period.Rate);
        Assert.NotEqual(DropRate.High, period.Rate);
        Assert.DoesNotContain(analysis.Hypotheses, h => h.Kind == HypothesisKind.AbnormalDrain);
    }

    [Theory]
    [InlineData(20.0, 45.0, null)]
    [InlineData(50.0, 30.0, null)]
    [InlineData(51.0, 30.0, Confidence.Medium)]
    [InlineData(51.0, 29.0, Confidence.Low)]
    [InlineData(100.0, 30.0, Confidence.Medium)]
    [InlineData(101.0, 30.0, Confidence.High)]
    [InlineData(101.0, 29.0, Confidence.Medium)]
    [InlineData(150.0, null, Confidence.Medium)]
    public void Current_ThresholdsAndSleepDelay_SetExpectedDrainConfidence(
        double milliamps,
        double? minutesAfterLocking,
        Confidence? expectedConfidence)
    {
        // Relevés de tension stables pour isoler l'effet de la mesure de courant.
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 10, spanHours: 48, startVolts: 12.60, endVolts: 12.60),
            Currents =
            [
                new CurrentReading
                {
                    Time = Now,
                    Milliamps = milliamps,
                    Method = CurrentMethod.Multimeter,
                    MinutesAfterLocking = minutesAfterLocking,
                },
            ],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var drain = analysis.Hypotheses.SingleOrDefault(h => h.Kind == HypothesisKind.AbnormalDrain);

        if (expectedConfidence is null)
        {
            Assert.Null(drain);
        }
        else
        {
            Assert.NotNull(drain);
            Assert.Equal(expectedConfidence.Value, drain.Confidence);
        }
    }

    // ================================================================== 2. Données manquantes

    [Fact]
    public void MissingData_EmptyLog_ReturnsInsufficientDataWithoutException()
    {
        var analysis = BatteryDrainAnalyzer.Analyze(new BatteryLog(), Now);

        Assert.True(analysis.IsInsufficient);
        var hypothesis = Assert.Single(analysis.Hypotheses);
        Assert.Equal(HypothesisKind.InsufficientData, hypothesis.Kind);
        Assert.Empty(analysis.Periods);
        Assert.Empty(analysis.Warnings);
        Assert.Equal(FindingLevel.Info, analysis.Level);
    }

    [Fact]
    public void MissingData_ReadingsWithoutRestSince_WarnsAndReturnsInsufficientData()
    {
        var log = new BatteryLog
        {
            Voltages =
            [
                Reading(Now - TimeSpan.FromDays(2), 12.60, restSince: null),
                Reading(Now, 12.40, restSince: null),
            ],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.True(analysis.IsInsufficient);
        Assert.NotEmpty(analysis.Warnings);
        Assert.Equal(2, analysis.Periods.Count);
        Assert.All(analysis.Periods, p => Assert.Equal(DropRate.Unknown, p.Rate));
    }

    [Fact]
    public void MissingData_SingleValidReading_ReturnsInsufficientData()
    {
        var log = new BatteryLog
        {
            Voltages = [Reading(Now, 12.55, Now - TimeSpan.FromHours(12))],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.True(analysis.IsInsufficient);
        Assert.Equal(DropRate.Unknown, Assert.Single(analysis.Periods).Rate);
        Assert.Empty(analysis.Warnings);
    }

    [Fact]
    public void MissingData_NoCurrentAndNoChargingCheck_ConcludesOnValidPeriodAndSuggestsNextSteps()
    {
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 10, spanHours: 48, startVolts: 12.60, endVolts: 12.60),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.False(analysis.IsInsufficient);
        Assert.Empty(analysis.Hypotheses);
        Assert.Equal(FindingLevel.Ok, analysis.Level);
        Assert.True(analysis.NextSteps.Count >= 2);
    }

    [Fact]
    public void MissingData_CurrentOnlyWithoutVoltages_ReportsDrainAndInsufficientData()
    {
        var log = new BatteryLog
        {
            Currents =
            [
                new CurrentReading
                {
                    Time = Now,
                    Milliamps = 160,
                    Method = CurrentMethod.Multimeter,
                    MinutesAfterLocking = 45,
                },
            ],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.True(analysis.IsInsufficient);
        var drain = Assert.Single(analysis.Hypotheses, h => h.Kind == HypothesisKind.AbnormalDrain);
        Assert.Equal(Confidence.High, drain.Confidence);
        Assert.Contains(analysis.Hypotheses, h => h.Kind == HypothesisKind.InsufficientData);
    }

    // ================================================================== 3. Mesures incohérentes

    [Fact]
    public void Incoherent_FutureReading_IsRejectedWithWarning()
    {
        var futureTime = Now.AddHours(1);
        var log = new BatteryLog
        {
            Voltages = [Reading(futureTime, 12.55, futureTime - TimeSpan.FromHours(12))],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Empty(analysis.Periods);
        Assert.Single(analysis.Warnings);
        Assert.Contains("futur", analysis.Warnings[0], StringComparison.OrdinalIgnoreCase);
        Assert.True(analysis.IsInsufficient);
    }

    [Fact]
    public void Incoherent_RestSinceAfterReadingTime_IsRejectedWithWarning()
    {
        var log = new BatteryLog
        {
            Voltages = [Reading(Now, 12.55, restSince: Now.AddHours(2))],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Empty(analysis.Periods);
        Assert.Single(analysis.Warnings);
        Assert.True(analysis.IsInsufficient);
    }

    [Theory]
    [InlineData(3.0)]
    [InlineData(25.0)]
    [InlineData(double.NaN)]
    [InlineData(-5.0)]
    [InlineData(double.PositiveInfinity)]
    public void Incoherent_ImpossibleVoltage_IsRejectedWithoutException(double volts)
    {
        var log = new BatteryLog
        {
            Voltages = [Reading(Now, volts, Now - TimeSpan.FromHours(12))],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Empty(analysis.Periods);
        Assert.Single(analysis.Warnings);
        Assert.True(analysis.IsInsufficient);
    }

    [Fact]
    public void Incoherent_VoltageRisingWithoutRecharge_IsDropRateRising()
    {
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 10, spanHours: 48, startVolts: 12.30, endVolts: 12.50),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        Assert.Equal(DropRate.Rising, period.Rate);
        Assert.True(analysis.IsInsufficient);
        Assert.DoesNotContain(analysis.Hypotheses, h => h.Kind == HypothesisKind.AbnormalDrain);
        Assert.Contains(analysis.Observations, o => o.Contains("remonté", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Incoherent_SmallVoltageRiseWithinUncertainty_IsNotRising()
    {
        // +0,10 V à l'adaptateur (précision 0,15 V) : dans la marge d'erreur, pas classé Rising.
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 10, spanHours: 48, startVolts: 12.40, endVolts: 12.50,
                firstSource: VoltageSource.Adapter),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        Assert.NotEqual(DropRate.Rising, period.Rate);
        Assert.Equal(DropRate.Undetermined, period.Rate);
    }

    [Fact]
    public void Incoherent_MixedValidAndInvalidReadings_KeepsValidOnes()
    {
        var valid = TwoReadings(firstRestHours: 10, spanHours: 48, startVolts: 12.60, endVolts: 12.46);
        var log = new BatteryLog
        {
            Voltages =
            [
                Reading(Now.AddHours(2), 12.55, Now - TimeSpan.FromHours(10)), // futur
                Reading(Now - TimeSpan.FromHours(5), double.NaN, Now - TimeSpan.FromHours(15)), // NaN
                Reading(Now - TimeSpan.FromHours(4), 14.1, Now - TimeSpan.FromHours(15)), // moteur tournant
                valid[0],
                valid[1],
            ],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);
        var period = Assert.Single(analysis.Periods);

        Assert.Equal(3, analysis.Warnings.Count);
        Assert.Equal(2, period.Valid.Count);
        Assert.Equal(DropRate.High, period.Rate);
        Assert.False(analysis.IsInsufficient);
    }

    // ================================================================== 4. Enregistrement (BatteryLogStore)

    [Fact]
    public void Store_SaveAndLoad_RoundTripsAllFieldsWithoutLoss()
    {
        WithTempStore((store, folder) =>
        {
            var restSince = Now - TimeSpan.FromDays(3);
            var earlier = Reading(Now - TimeSpan.FromDays(2), 12.62, restSince, VoltageSource.Multimeter,
                afterFullCharge: true, temperatureC: 4.5, note: "Matin, garage non chauffé");
            var later = Reading(Now, 12.54, restSince, VoltageSource.Adapter,
                afterFullCharge: false, temperatureC: -1.0, note: "Après 2 jours");

            var current = new CurrentReading
            {
                Time = Now - TimeSpan.FromHours(1),
                Milliamps = 42.5,
                Method = CurrentMethod.ClampMeter,
                MinutesAfterLocking = 40,
                Note = "Voiture verrouillée, capot entrouvert",
            };

            var check = new ChargingCheck
            {
                Time = Now - TimeSpan.FromHours(2),
                Source = VoltageSource.Adapter,
                RestVolts = 12.52,
                CrankMinVolts = 10.15,
                IdleVolts = 14.22,
                LoadedVolts = 13.85,
            };

            var log = new BatteryLog
            {
                Id = "vin-VF1TEST0000000001",
                Title = "Mégane IV",
                Vin = "VF1TEST0000000001",
                IsDemo = false,
                BatteryType = BatteryType.Efb,
                BatteryYear = 2022,
                CapacityAh = 70,
                Trips = TripHabit.MostlyShort,
                AdapterOffset = 0.12,
                Accessories = ["Dashcam", "Traceur GPS"],
                CheckedGuideItems = ["plafonnier", "coffre"],
                // Insérés volontairement dans le désordre pour vérifier le tri à la sauvegarde.
                Voltages = [later, earlier],
                Currents = [current],
                ChargingChecks = [check],
            };

            store.Save(log);

            Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp"));

            var loaded = BatteryLogStore.Load(store.PathOf(log));

            Assert.NotNull(loaded);
            Assert.Equal(log.Id, loaded.Id);
            Assert.Equal(log.Title, loaded.Title);
            Assert.Equal(log.Vin, loaded.Vin);
            Assert.Equal(log.IsDemo, loaded.IsDemo);
            Assert.Equal(log.BatteryType, loaded.BatteryType);
            Assert.Equal(log.BatteryYear, loaded.BatteryYear);
            Assert.Equal(log.CapacityAh, loaded.CapacityAh);
            Assert.Equal(log.Trips, loaded.Trips);
            Assert.Equal(log.AdapterOffset, loaded.AdapterOffset);
            Assert.Equal(log.Accessories, loaded.Accessories);
            Assert.Equal(log.CheckedGuideItems, loaded.CheckedGuideItems);
            Assert.Equal(new[] { earlier, later }, loaded.Voltages);
            Assert.Equal(new[] { current }, loaded.Currents);
            Assert.Equal(new[] { check }, loaded.ChargingChecks);
        });
    }

    [Fact]
    public void Store_List_IgnoresCorruptedJsonFiles()
    {
        WithTempStore((store, folder) =>
        {
            var valid = new BatteryLog { Id = "valide", Title = "Clio" };
            store.Save(valid);

            File.WriteAllText(Path.Combine(folder, "corrompu.json"), "{ json tronqué");
            File.WriteAllText(Path.Combine(folder, "vide.json"), "");
            File.WriteAllText(Path.Combine(folder, "null.json"), "null");

            var list = store.List();

            var only = Assert.Single(list);
            Assert.Equal("valide", only.Id);
            Assert.Equal("Clio", only.Title);
        });
    }

    [Fact]
    public void Store_Deserialize_NullOrMissingLists_BecomeEmptyLists()
    {
        const string jsonWithNulls = """
            {
              "Id": "ancien-format",
              "Title": "   ",
              "Accessories": null,
              "CheckedGuideItems": null,
              "Voltages": null,
              "Currents": null,
              "ChargingChecks": null
            }
            """;

        var fromNulls = BatteryLogStore.Deserialize(jsonWithNulls);
        Assert.NotNull(fromNulls);
        Assert.Equal("Mon véhicule", fromNulls.Title);
        Assert.NotNull(fromNulls.Accessories);
        Assert.NotNull(fromNulls.CheckedGuideItems);
        Assert.NotNull(fromNulls.Voltages);
        Assert.NotNull(fromNulls.Currents);
        Assert.NotNull(fromNulls.ChargingChecks);
        Assert.Empty(fromNulls.Accessories);
        Assert.Empty(fromNulls.CheckedGuideItems);
        Assert.Empty(fromNulls.Voltages);
        Assert.Empty(fromNulls.Currents);
        Assert.Empty(fromNulls.ChargingChecks);

        var fromMinimal = BatteryLogStore.Deserialize("{}");
        Assert.NotNull(fromMinimal);
        Assert.Equal("Mon véhicule", fromMinimal.Title);
        Assert.Empty(fromMinimal.Voltages);
        Assert.Empty(fromMinimal.Currents);
        Assert.Empty(fromMinimal.ChargingChecks);
    }

    [Fact]
    public void Store_List_PlacesDemoLogLastAndSortsOthersAlphabetically()
    {
        WithTempStore((store, _) =>
        {
            // Titre « AAA Démo » pour s'assurer que la démo est bien en dernier malgré l'ordre alphabétique.
            store.Save(new BatteryLog { Id = BatteryLog.DemoId, Title = "AAA Démo", IsDemo = true });
            store.Save(new BatteryLog { Id = "vehicule-zoe", Title = "Zoe", IsDemo = false });
            store.Save(new BatteryLog { Id = "vehicule-clio", Title = "Clio", IsDemo = false });

            var list = store.List();

            Assert.Equal(new[] { "Clio", "Zoe", "AAA Démo" }, list.Select(l => l.Title));
            Assert.False(list[0].IsDemo);
            Assert.False(list[1].IsDemo);
            Assert.True(list[2].IsDemo);
        });
    }

    // ================================================================== 5. Cohérence du moteur

    [Theory]
    [InlineData(12.45)]
    [InlineData(12.00)]
    [InlineData(11.40)]
    public void Consistency_VoltageDropAlone_NeverYieldsHighConfidenceAbnormalDrain(double endVolts)
    {
        var log = new BatteryLog
        {
            CapacityAh = 60,
            Accessories = ["Dashcam"],
            Voltages = TwoReadings(firstRestHours: 10, spanHours: 48, startVolts: 12.60, endVolts),
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        var drain = Assert.Single(analysis.Hypotheses, h => h.Kind == HypothesisKind.AbnormalDrain);
        Assert.NotEqual(Confidence.High, drain.Confidence);
        Assert.DoesNotContain(analysis.Hypotheses, h => h.Kind == HypothesisKind.AbnormalDrain && h.Confidence == Confidence.High);
    }

    [Theory]
    [InlineData(101.0, 30.0)]
    [InlineData(180.0, 45.0)]
    [InlineData(350.0, 120.0)]
    public void Consistency_HighSleepCurrentAtOrAfterThirtyMinutes_YieldsHighConfidenceAbnormalDrain(
        double milliamps,
        double minutesAfterLocking)
    {
        var log = new BatteryLog
        {
            Voltages = TwoReadings(firstRestHours: 10, spanHours: 48, startVolts: 12.60, endVolts: 12.60),
            Currents =
            [
                new CurrentReading
                {
                    Time = Now,
                    Milliamps = milliamps,
                    Method = CurrentMethod.Multimeter,
                    MinutesAfterLocking = minutesAfterLocking,
                },
            ],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        var drain = Assert.Single(analysis.Hypotheses, h => h.Kind == HypothesisKind.AbnormalDrain);
        Assert.Equal(Confidence.High, drain.Confidence);
        Assert.Equal(FindingLevel.Danger, drain.Level);
    }

    [Fact]
    public void Consistency_Analyze_IsDeterministic()
    {
        var rest1 = Now - TimeSpan.FromDays(6);
        var rest2 = Now - TimeSpan.FromDays(3);
        var log = new BatteryLog
        {
            Title = "Test déterminisme",
            BatteryType = BatteryType.Agm,
            BatteryYear = 2020,
            CapacityAh = 65,
            Trips = TripHabit.MostlyShort,
            Accessories = ["Dashcam"],
            Voltages =
            [
                Reading(rest1 + TimeSpan.FromMinutes(30), 12.70, rest1), // écarté (< 1 h)
                Reading(rest1 + TimeSpan.FromHours(10), 12.55, rest1, temperatureC: -2),
                Reading(rest1 + TimeSpan.FromHours(58), 12.35, rest1, temperatureC: 0),
                Reading(rest2 + TimeSpan.FromHours(3), 12.40, rest2), // avertissement (1–6 h)
                Reading(rest2 + TimeSpan.FromHours(10), 12.32, rest2),
                Reading(rest2 + TimeSpan.FromHours(58), 12.22, rest2),
            ],
            Currents =
            [
                new CurrentReading { Time = Now, Milliamps = 130, Method = CurrentMethod.Multimeter, MinutesAfterLocking = 40 },
            ],
            ChargingChecks =
            [
                new ChargingCheck { Time = Now - TimeSpan.FromHours(1), Source = VoltageSource.Adapter, IdleVolts = 13.0 },
            ],
        };

        var first = BatteryDrainAnalyzer.Analyze(log, Now);
        var second = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.Equal(first.Observations, second.Observations);
        Assert.Equal(first.Warnings, second.Warnings);
        Assert.Equal(first.NextSteps, second.NextSteps);
        Assert.Equal(first.Level, second.Level);
        Assert.Equal(first.Headline, second.Headline);
        Assert.Equal(first.IsInsufficient, second.IsInsufficient);
        Assert.Equal(first.Periods.Count, second.Periods.Count);
        for (var i = 0; i < first.Periods.Count; i++)
        {
            Assert.Equal(first.Periods[i].Since, second.Periods[i].Since);
            Assert.Equal(first.Periods[i].Days, second.Periods[i].Days);
            Assert.Equal(first.Periods[i].Drop, second.Periods[i].Drop);
            Assert.Equal(first.Periods[i].Uncertainty, second.Periods[i].Uncertainty);
            Assert.Equal(first.Periods[i].Rate, second.Periods[i].Rate);
        }

        Assert.Equal(first.Hypotheses.Count, second.Hypotheses.Count);
        for (var i = 0; i < first.Hypotheses.Count; i++)
        {
            Assert.Equal(first.Hypotheses[i].Kind, second.Hypotheses[i].Kind);
            Assert.Equal(first.Hypotheses[i].Title, second.Hypotheses[i].Title);
            Assert.Equal(first.Hypotheses[i].Confidence, second.Hypotheses[i].Confidence);
            Assert.Equal(first.Hypotheses[i].Observations, second.Hypotheses[i].Observations);
            Assert.Equal(first.Hypotheses[i].Causes, second.Hypotheses[i].Causes);
            Assert.Equal(first.Hypotheses[i].Checks, second.Hypotheses[i].Checks);
        }

        Assert.Equal(first.ToText("Test", Now), second.ToText("Test", Now));
    }

    [Fact]
    public void Consistency_Hypotheses_AreSortedByDescendingConfidence()
    {
        // Carnet combinant des hypothèses de confiance High (AbnormalDrain),
        // Medium (Undercharged, AccessoryDrain) et Low (ChargingFault, AgingBattery).
        var log = new BatteryLog
        {
            BatteryYear = 2020,
            Trips = TripHabit.MostlyShort,
            Accessories = ["Alarme"],
            Voltages = TwoReadings(firstRestHours: 8, spanHours: 48, startVolts: 12.15, endVolts: 12.10),
            Currents =
            [
                new CurrentReading
                {
                    Time = Now,
                    Milliamps = 180,
                    Method = CurrentMethod.Multimeter,
                    MinutesAfterLocking = 45,
                },
            ],
            ChargingChecks =
            [
                new ChargingCheck
                {
                    Time = Now - TimeSpan.FromHours(1),
                    Source = VoltageSource.Adapter,
                    IdleVolts = 13.0,
                },
            ],
        };

        var analysis = BatteryDrainAnalyzer.Analyze(log, Now);

        Assert.True(analysis.Hypotheses.Count >= 4);
        Assert.Contains(analysis.Hypotheses, h => h.Confidence == Confidence.High);
        Assert.Contains(analysis.Hypotheses, h => h.Confidence == Confidence.Medium);
        Assert.Contains(analysis.Hypotheses, h => h.Confidence == Confidence.Low);

        for (var i = 0; i < analysis.Hypotheses.Count - 1; i++)
            Assert.True(analysis.Hypotheses[i].Confidence >= analysis.Hypotheses[i + 1].Confidence);
    }
}
