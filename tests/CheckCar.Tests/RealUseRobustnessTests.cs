using System.Diagnostics;
using System.Text;
using CheckCar.Core.Checkup;
using CheckCar.Core.Electrical;
using CheckCar.Core.Elm327;
using CheckCar.Core.Emissions;
using CheckCar.Core.Obd;
using CheckCar.Core.Transport;
using CheckCar.Transport;
using CheckCar.Transport.Simulation;

namespace CheckCar.Tests;

/// <summary>
/// Cas de l'usage réel relevés par l'audit : liaison coupée ou désynchronisée, adaptateur qui redémarre,
/// batterie jugée selon l'état du moteur, préchauffage diesel, Mode 06, calculateurs non lus, mode « batterie seule ».
/// </summary>
public class RealUseRobustnessTests
{
    /// <summary>
    /// Faux adaptateur « octets » : chaque commande écrite déclenche des morceaux de réponse,
    /// éventuellement en retard (pour imiter un ELM327 encore occupé).
    /// </summary>
    private sealed class FakeElm : PromptReaderTransport
    {
        private readonly StringBuilder _available = new();
        private readonly List<(long DueMs, string Text)> _scheduled = [];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private bool _open;

        /// <summary>(commande, nombre de fois déjà reçue) → morceaux (délai en ms, texte).</summary>
        public Func<string, int, IEnumerable<(int DelayMs, string Text)>> Respond { get; init; } = (_, _) => [];

        public List<string> Written { get; } = [];

        public override string Description => "faux adaptateur";

        public override bool IsOpen => _open;

        public override Task OpenAsync(CancellationToken ct = default)
        {
            _open = true;
            return Task.CompletedTask;
        }

        public override Task CloseAsync()
        {
            _open = false;
            return Task.CompletedTask;
        }

        protected override void DiscardInput()
        {
            Pump();
            _available.Clear();
        }

        protected override Task WriteAsync(byte[] data, CancellationToken ct)
        {
            var command = Encoding.ASCII.GetString(data).TrimEnd('\r');
            var count = Written.Count(c => c == command);
            Written.Add(command);
            foreach (var (delay, text) in Respond(command, count))
                _scheduled.Add((_clock.ElapsedMilliseconds + delay, text));
            return Task.CompletedTask;
        }

        protected override Task<int> ReadAvailableAsync(byte[] buffer, CancellationToken ct)
        {
            Pump();
            var n = Math.Min(buffer.Length, _available.Length);
            if (n > 0)
            {
                Encoding.ASCII.GetBytes(_available.ToString(0, n), 0, n, buffer, 0);
                _available.Remove(0, n);
            }

            return Task.FromResult(n);
        }

        private void Pump()
        {
            var now = _clock.ElapsedMilliseconds;
            foreach (var item in _scheduled.Where(s => s.DueMs <= now).OrderBy(s => s.DueMs).ToList())
            {
                _available.Append(item.Text);
                _scheduled.Remove(item);
            }
        }
    }

    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    /// <summary>Réponses d'un ELM327 qui s'initialise normalement.</summary>
    private static IEnumerable<(int, string)> InitAnswers(string command) => command switch
    {
        "ATZ" => [(0, "\r\rELM327 v1.5\r\r>")],
        "ATE0" => [(0, "ATE0\rOK\r\r>")],
        _ when command.StartsWith("AT", StringComparison.Ordinal) => [(0, "OK\r\r>")],
        _ => [],
    };

    // ------------------------------------------------------------------ liaison

    [Fact]
    public async Task AbandonedResponse_IsDrained_BeforeNextCommand()
    {
        await using var fake = new FakeElm
        {
            Respond = (cmd, _) => cmd switch
            {
                // L'adaptateur répond lentement : la fin de la réponse arrive après le délai.
                "0100" => [(0, "41 00 BE"), (300, " 3F A8 13\r\r>")],
                "ATRV" => [(0, "12.4V\r\r>")],
                _ => [],
            },
        };
        await fake.OpenAsync();

        await Assert.ThrowsAsync<TimeoutException>(() => fake.SendAsync("0100", TimeSpan.FromMilliseconds(100)));
        var raw = await fake.SendAsync("ATRV", TimeSpan.FromSeconds(2));

        // Sans resynchronisation, « 3F A8 13 » (la fin de 0100) aurait été pris pour la réponse à ATRV.
        Assert.Equal("12.4V", raw.Trim());
    }

    [Fact]
    public async Task CancelledCommand_IsDrained_BeforeNextCommand()
    {
        await using var fake = new FakeElm
        {
            Respond = (cmd, _) => cmd switch
            {
                "03" => [(0, "43 01 33"), (250, " 00 00\r\r>")],
                "ATRV" => [(0, "12.6V\r\r>")],
                _ => [],
            },
        };
        await fake.OpenAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fake.SendAsync("03", TimeSpan.FromSeconds(5), cts.Token));

        Assert.Equal("12.6V", (await fake.SendAsync("ATRV", TimeSpan.FromSeconds(2))).Trim());
    }

    [Fact]
    public async Task SilentAdapter_IsReportedAsDisconnected()
    {
        await using var fake = new FakeElm();
        await fake.OpenAsync();
        var timeout = TimeSpan.FromMilliseconds(30);

        for (var i = 1; i < PromptReaderTransport.MaxSilentTimeouts; i++)
            await Assert.ThrowsAsync<TimeoutException>(() => fake.SendAsync("0100", timeout));

        var ex = await Assert.ThrowsAsync<AdapterDisconnectedException>(() => fake.SendAsync("0100", timeout));
        Assert.IsAssignableFrom<IOException>(ex);
    }

    [Fact]
    public async Task AnyAnswer_ResetsSilentCount()
    {
        await using var fake = new FakeElm
        {
            Respond = (cmd, _) => cmd == "ATRV" ? [(0, "12.5V\r\r>")] : [],
        };
        await fake.OpenAsync();
        var timeout = TimeSpan.FromMilliseconds(30);

        for (var round = 0; round < 3; round++)
        {
            for (var i = 1; i < PromptReaderTransport.MaxSilentTimeouts; i++)
                await Assert.ThrowsAsync<TimeoutException>(() => fake.SendAsync("0100", timeout));
            await fake.SendAsync("ATRV", TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task Discovery_SkipsOtherSpeeds_WhenPortCannotOpen()
    {
        var messages = new List<string>();

        var detected = await SerialPortDiscovery.DetectAsync(["COM249"], new SyncProgress(messages.Add));

        Assert.Null(detected);
        Assert.Single(messages); // une seule vitesse essayée, pas 5 ouvertures ratées de suite
    }

    [Fact]
    public async Task LostLink_RaisesConnectionLost()
    {
        await using var fake = new FakeElm { Respond = (cmd, _) => InitAnswers(cmd) };
        await fake.OpenAsync();
        var elm = new Elm327Client(fake);
        await elm.InitializeAsync();
        AdapterDisconnectedException? lost = null;
        elm.ConnectionLost += (_, e) => lost = e;

        for (var i = 0; i < PromptReaderTransport.MaxSilentTimeouts && lost is null; i++)
        {
            try
            {
                await elm.SendRawAsync("0100", TimeSpan.FromMilliseconds(30));
            }
            catch (Exception ex) when (ex is TimeoutException or AdapterDisconnectedException)
            {
            }
        }

        Assert.NotNull(lost);
    }

    // ------------------------------------------------------------------ redémarrage de l'adaptateur

    [Fact]
    public async Task EchoBack_AfterInit_MeansAdapterReset_AndIsRecovered()
    {
        await using var fake = new FakeElm
        {
            Respond = (cmd, count) => cmd == "010C"
                ? count == 0
                    ? [(0, "010C\r41 0C 0B B8\r\r>")]          // écho revenu, sans en-têtes : réglages d'usine
                    : [(0, "7E8 04 41 0C 0B B8\r\r>")]
                : InitAnswers(cmd),
        };
        await fake.OpenAsync();
        var elm = new Elm327Client(fake);
        await elm.InitializeAsync();

        var raw = await elm.SendRawAsync("010C");

        Assert.Contains("7E8", raw);
        Assert.Equal(1, elm.AdapterResets);
        Assert.Equal(["010C", "ATE0", "ATL0", "ATS1", "ATH1", "ATAT1", "ATSP0", "010C"],
            fake.Written.SkipWhile(c => c != "010C").ToList());
    }

    [Fact]
    public async Task LvReset_InResponse_IsRecovered()
    {
        await using var fake = new FakeElm
        {
            Respond = (cmd, count) => cmd == "0100"
                ? count == 0
                    ? [(0, "\r\rLV RESET\r\rELM327 v1.5\r\r>")]
                    : [(0, "7E8 06 41 00 BE 3F A8 13\r\r>")]
                : InitAnswers(cmd),
        };
        await fake.OpenAsync();
        var elm = new Elm327Client(fake);
        await elm.InitializeAsync();

        var response = await elm.QueryAsync("0100");

        Assert.True(response.IsSuccess);
        Assert.Equal("7E8", Assert.Single(response.Messages).EcuId);
        Assert.Equal(1, elm.AdapterResets);
    }

    [Fact]
    public async Task Banner_ForAti_IsNotAReset()
    {
        await using var fake = new FakeElm
        {
            Respond = (cmd, _) => cmd == "ATI" ? [(0, "ELM327 v1.5\r\r>")] : InitAnswers(cmd),
        };
        await fake.OpenAsync();
        var elm = new Elm327Client(fake);
        await elm.InitializeAsync();

        await elm.SendRawAsync("ATI");

        Assert.Equal(0, elm.AdapterResets);
    }

    [Fact]
    public async Task Echo_IsNotAReset_WhenAdapterNeverDisabledIt()
    {
        await using var fake = new FakeElm
        {
            Respond = (cmd, _) => cmd switch
            {
                "ATE0" => [(0, "?\r\r>")], // copie qui refuse « AT E0 » : l'écho est normal
                "0100" => [(0, "0100\r7E8 06 41 00 BE 3F A8 13\r\r>")],
                _ => InitAnswers(cmd),
            },
        };
        await fake.OpenAsync();
        var elm = new Elm327Client(fake);
        await elm.InitializeAsync();

        await elm.SendRawAsync("0100");

        Assert.Equal(0, elm.AdapterResets);
    }

    // ------------------------------------------------------------------ batterie

    [Theory]
    // moteur tournant : 12,6 V veut dire que l'alternateur ne charge pas
    [InlineData(12.6, true, BatteryLevel.Low)]
    [InlineData(13.0, true, BatteryLevel.Weak)]
    [InlineData(14.1, true, BatteryLevel.Charging)]
    [InlineData(15.2, true, BatteryLevel.Overcharge)]
    // moteur arrêté
    [InlineData(11.5, false, BatteryLevel.Low)]
    [InlineData(12.1, false, BatteryLevel.Weak)]
    [InlineData(12.6, false, BatteryLevel.Good)]
    [InlineData(13.2, false, BatteryLevel.Good)] // charge de surface après un trajet, pas un alternateur faible
    [InlineData(14.0, false, BatteryLevel.Charging)]
    // état du moteur inconnu : comme avant
    [InlineData(12.6, null, BatteryLevel.Good)]
    [InlineData(13.2, null, BatteryLevel.Weak)]
    [InlineData(14.1, null, BatteryLevel.Charging)]
    public void Battery_DependsOnEngineState(double volts, bool? running, BatteryLevel expected) =>
        Assert.Equal(expected, BatteryAssessment.Assess(volts, running).Level);

    [Fact]
    public void Checkup_EngineRunningAt12_6_IsAlternatorProblem()
    {
        var report = new CheckupReport
        {
            CodesRead = true,
            BatteryVoltage = 12.6,
            EngineRunning = true,
            Measures = [new ReportMeasure(0x0C, "Régime", 800, 780, 820, "800 tr/min", "stable")],
        };

        var analysis = CheckupAnalyzer.Analyze(report);

        var battery = Assert.Single(analysis.Findings, f => f.Title.StartsWith("Batterie", StringComparison.Ordinal));
        Assert.Equal(FindingLevel.Danger, battery.Level);
        Assert.Contains("alternateur", battery.Detail);
    }

    [Fact]
    public async Task Connect_ReadsEngineState()
    {
        await using var transport = new SimulatedTransport(null, ObdProtocol.Iso15765_4Can11Bit500) { SpeedFactor = 0 };
        var info = await new ObdService(transport).ConnectAsync();
        Assert.True(info.EngineRunning);

        transport.Emulator.Vehicle.StopEngine();
        await using var stopped = new SimulatedTransport(transport.Emulator.Vehicle, ObdProtocol.Iso15765_4Can11Bit500) { SpeedFactor = 0 };
        var stoppedInfo = await new ObdService(stopped).ConnectAsync();
        Assert.False(stoppedInfo.EngineRunning);
    }

    [Fact]
    public async Task AdapterOnly_ReadsVoltage_WithoutTalkingToTheCar()
    {
        await using var transport = new SimulatedTransport(null, ObdProtocol.Iso15765_4Can11Bit500) { SpeedFactor = 0 };
        transport.Emulator.VehicleResponds = false; // contact coupé
        var service = new ObdService(transport);
        var commands = new List<string>();
        service.Elm.Exchange += (_, e) => commands.Add(e.Command);

        var info = await service.ConnectAdapterOnlyAsync();

        Assert.NotNull(info.BatteryVoltage);
        Assert.Empty(info.Ecus);
        Assert.All(commands, c => Assert.StartsWith("AT", c)); // aucune trame OBD : la voiture reste endormie
    }

    // ------------------------------------------------------------------ démarrage (préchauffage diesel)

    private static Func<CancellationToken, Task<double?>> Script(IReadOnlyList<double> values)
    {
        var i = 0;
        return _ => Task.FromResult<double?>(values[Math.Min(i++, values.Count - 1)]);
    }

    [Fact]
    public async Task Cranking_IgnoresDieselPreheatDip()
    {
        // Préchauffage (-0,8 V quelques instants), remontée, puis le vrai coup de démarreur et la charge.
        var volts = new List<double> { 12.5, 12.5, 11.8, 11.7, 11.8 };
        volts.AddRange(Enumerable.Repeat(12.4, 30));
        volts.AddRange([10.2, 10.0, 11.8, 14.1, 14.2]);
        var runner = new ElectricalTestRunner(Script(volts))
        {
            CrankInterval = TimeSpan.FromMilliseconds(5),
            ChargeWait = TimeSpan.FromMilliseconds(50),
            CrankTimeout = TimeSpan.FromSeconds(5),
        };

        var crank = await runner.MeasureCrankingAsync(12.5);

        Assert.Equal(CrankOutcome.Started, crank.Outcome);
        Assert.Equal(10.0, crank.MinVolts);
        Assert.NotNull(crank.CrankSeconds);
    }

    [Fact]
    public async Task Cranking_PreheatOnly_IsNotAFailedStart()
    {
        var volts = new List<double> { 12.5, 11.8, 11.7, 12.4 };
        var runner = new ElectricalTestRunner(Script(volts))
        {
            CrankInterval = TimeSpan.FromMilliseconds(5),
            ChargeWait = TimeSpan.FromMilliseconds(50),
            CrankTimeout = TimeSpan.FromMilliseconds(400),
        };

        var crank = await runner.MeasureCrankingAsync(12.5);

        Assert.Equal(CrankOutcome.NoStart, crank.Outcome); // et non « le démarreur a tourné sans démarrer »
    }

    // ------------------------------------------------------------------ Mode 06

    [Fact]
    public void Mode06_UnknownSignedUnit_IsReadSigned()
    {
        var signed = Mode06Catalog.Scaling(0x95);   // plage 0x80-0xFF (inconnue) : valeurs signées
        var unsigned = Mode06Catalog.Scaling(0x50); // plage 0x01-0x7F (inconnue) : valeurs non signées

        Assert.True(signed.Signed);
        Assert.Equal(-1, signed.Convert(0xFFFF));
        Assert.False(unsigned.Signed);
        Assert.Equal(65535, unsigned.Convert(0xFFFF));
    }

    // ------------------------------------------------------------------ calculateurs non lus

    private static CheckupReport CleanWithScan(params ReportEcu[] ecus) => new()
    {
        CodesRead = true,
        BatteryVoltage = 14.1,
        EngineRunning = true,
        Measures = [new ReportMeasure(0x0C, "Régime", 800, 780, 820, "800 tr/min", "stable")],
        AllEcus = new ReportEcuScan { Available = true, Ecus = ecus },
    };

    private static ReportEcu Ecu(string name, bool obd = false, bool safety = false) => new()
    {
        Name = name,
        Kind = name,
        Address = "7E0 → 7E8",
        CodesRead = true,
        IsObd = obd,
        IsSafety = safety,
    };

    [Fact]
    public void Scan_OnlyEngineAnswered_SaysOthersWereNotRead()
    {
        var r = CheckupAnalyzer.Analyze(CleanWithScan(Ecu("Moteur", obd: true)));

        var finding = Assert.Single(r.Findings, f => f.Title == CheckupAnalyzer.UnreadSafetyTitle);
        Assert.Equal(FindingLevel.Info, finding.Level);
        Assert.DoesNotContain(r.Findings, f => f.Title.Contains("sans défaut", StringComparison.Ordinal) && f.Title.Contains("calculateur", StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_NoSafetyEcu_SaysAbsAndAirbagsNotRead()
    {
        var r = CheckupAnalyzer.Analyze(CleanWithScan(Ecu("Moteur", obd: true), Ecu("Tableau de bord")));

        Assert.Contains(r.Findings, f => f is { Title: "ABS et airbags non lus", Level: FindingLevel.Info });
    }

    [Fact]
    public void Scan_WithSafetyEcus_HasNoUnreadWarning()
    {
        var r = CheckupAnalyzer.Analyze(CleanWithScan(Ecu("Moteur", obd: true), Ecu("ABS / ESP", safety: true)));

        Assert.DoesNotContain(r.Findings, f => f.Title.Contains("non lus", StringComparison.Ordinal));
    }
}
