using CheckCar.Core.Live;

namespace CheckCar.Tests;

public sealed class TripTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "checkcar-trajets-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    /// <summary>10 minutes à 72 km/h (12 km), un relevé par seconde, départ à 100 s (origine quelconque).</summary>
    private static TripRecording SteadyTrip(double coolantMax = 92)
    {
        var recorder = new TripRecorder("Renault · 2018", "VF1RFB00XJ1234567", "0.8.0");
        for (var i = 0; i <= 600; i++)
        {
            var values = new Dictionary<byte, double>
            {
                [0x0D] = 72,
                [0x0C] = 2200 + (i % 10) * 10,
                [0x05] = Math.Min(coolantMax, 40 + i),
            };
            if (i >= 300)
                values[0x42] = 14.1; // mesure cochée en cours de route
            recorder.Add(100 + i, values);
        }

        return recorder.Build();
    }

    [Fact]
    public void Recorder_BuildsChannelsInCatalogOrder()
    {
        var trip = SteadyTrip();

        Assert.Equal(601, trip.Samples.Count);
        Assert.Equal(0, trip.Samples[0].Seconds);
        Assert.Equal(600, trip.DurationSeconds);
        Assert.Equal(4, trip.Channels.Count);
        Assert.Equal(new byte[] { 0x0C, 0x0D, 0x05, 0x42 }.Order(), trip.Channels.Select(c => c.Pid).Order());
        // La tension n'existe qu'à partir de la 300e seconde.
        var voltage = trip.IndexOf(0x42);
        Assert.Null(trip.Samples[10].Values[voltage]);
        Assert.Equal(14.1, trip.Samples[400].Values[voltage]);
    }

    [Fact]
    public void Summary_DistanceAndStats()
    {
        var s = SteadyTrip().Summarize();

        Assert.Equal(12, s.DistanceKm!.Value, 2);
        Assert.Equal(72, s.AverageSpeed!.Value, 1);
        Assert.Equal(72, s.MaxSpeed);
        Assert.Equal(2290, s.MaxRpm);
        Assert.Equal(92, s.MaxCoolant);
        Assert.Equal(14.1, s.MinVoltage);
        Assert.Empty(s.Alerts);
        Assert.Equal("10 min 00 s · 12 km · moyenne 72 km/h", s.ShortText);
    }

    [Fact]
    public void Summary_FlagsOverheating()
    {
        var s = SteadyTrip(coolantMax: 112).Summarize();
        Assert.Contains(s.Alerts, a => a.Contains("Température moteur"));
    }

    [Fact]
    public void Summary_IgnoresGapsInDistance()
    {
        var recorder = new TripRecorder("Test", null, "0.8.0");
        recorder.Add(0, new Dictionary<byte, double> { [0x0D] = 100 });
        recorder.Add(1, new Dictionary<byte, double> { [0x0D] = 100 });
        recorder.Add(601, new Dictionary<byte, double> { [0x0D] = 100 }); // lecture coupée 10 minutes
        recorder.Add(602, new Dictionary<byte, double> { [0x0D] = 100 });

        var s = recorder.Build().Summarize();

        Assert.Equal(200.0 / 3600, s.DistanceKm!.Value, 5);
    }

    [Fact]
    public void ValueAt_ReturnsLastKnownValue()
    {
        var trip = SteadyTrip();
        var coolant = trip.IndexOf(0x05);
        var voltage = trip.IndexOf(0x42);

        Assert.Equal(50, trip.ValueAt(coolant, 10.5));
        Assert.Null(trip.ValueAt(voltage, 10));
        Assert.Equal(14.1, trip.ValueAt(voltage, 599));
        Assert.Null(trip.ValueAt(coolant, -1));
    }

    [Fact]
    public void Store_SaveListLoadDelete()
    {
        var store = new TripStore(_folder);
        var path = store.Save(SteadyTrip());
        File.WriteAllText(Path.Combine(_folder, "abime.json"), "{ pas du json");

        var file = Assert.Single(store.List());
        Assert.Equal(path, file.Path);
        Assert.Equal("Renault · 2018", file.Trip.VehicleTitle);
        Assert.Equal(601, file.Trip.Samples.Count);
        Assert.Equal(12, file.Summary.DistanceKm!.Value, 2);

        store.Delete(path);
        Assert.Empty(store.List());
    }

    [Fact]
    public void Recorder_StopsAtLimit()
    {
        var recorder = new TripRecorder("Test", null, "0.8.0");
        for (var i = 0; i < TripRecorder.MaxSamples + 10; i++)
            recorder.Add(i * 0.1, new Dictionary<byte, double> { [0x0D] = 50 });

        Assert.True(recorder.IsFull);
        Assert.Equal(TripRecorder.MaxSamples, recorder.SampleCount);
    }

    [Fact]
    public void Csv_HasHeaderAndFrenchDecimals()
    {
        var csv = SteadyTrip().ToCsv();
        var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.StartsWith("Temps (s);", lines[0]);
        Assert.Contains("Vitesse", lines[0]);
        Assert.Equal(602, lines.Length);
        Assert.Contains("14,1", lines[^1]);
    }
}
