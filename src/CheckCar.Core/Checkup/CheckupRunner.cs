using System.Diagnostics;
using System.Globalization;
using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Core.Emissions;
using CheckCar.Core.Live;
using CheckCar.Core.Obd;
using CheckCar.Core.Uds;

namespace CheckCar.Core.Checkup;

public enum CheckupStep
{
    Battery,
    Codes,
    Readiness,
    FreezeFrames,
    MonitorTests,
    Measures,
    AllEcus,
    Purchase,
    Analysis,
}

public enum CheckupStepState
{
    Pending,
    Running,
    Done,
    Failed,
}

/// <summary>Avancement d'une étape du check-up.</summary>
public sealed record CheckupProgress(CheckupStep Step, CheckupStepState State, string? Detail = null)
{
    public static string Title(CheckupStep step) => step switch
    {
        CheckupStep.Battery => "Tension batterie",
        CheckupStep.Codes => "Codes défaut",
        CheckupStep.Readiness => "Autotests antipollution",
        CheckupStep.FreezeFrames => "Données figées",
        CheckupStep.MonitorTests => "Résultats détaillés (mode 06)",
        CheckupStep.Measures => "Mesures moteur",
        CheckupStep.AllEcus => "Autres calculateurs (ABS, airbag…)",
        CheckupStep.Purchase => "Contrôles avant achat (châssis, kilométrage)",
        _ => "Analyse et conclusion",
    };
}

/// <summary>
/// Check-up en un clic : lit tout ce que l'OBD peut dire du véhicule, puis rédige le bilan.
/// Une étape qui échoue n'arrête pas les suivantes : elle est signalée dans le rapport.
/// </summary>
public sealed class CheckupRunner(ObdService service, VehicleConnectionInfo info)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Mesures relevées pendant le check-up (si le véhicule les fournit).</summary>
    public static IReadOnlyList<byte> MeasuredPids { get; } =
        [0x0C, 0x0D, 0x05, 0x5C, 0x0F, 0x04, 0x06, 0x07, 0x08, 0x09, 0x10, 0x0B, 0x11, 0x42, 0x2F, 0x23, 0x2C, 0x7A];

    /// <summary>Durée maximale du relevé des mesures.</summary>
    public TimeSpan MeasureDuration { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Nombre de lectures visé pour les moyennes.</summary>
    public int MeasureSamples { get; init; } = 10;

    /// <summary>Lit aussi les autres calculateurs (ABS, airbag, habitacle…) en CAN.</summary>
    public bool ScanAllEcus { get; init; } = true;

    /// <summary>Contrôle avant achat d'occasion : compare les numéros de châssis et le kilométrage (scan des calculateurs inclus).</summary>
    public bool PurchaseCheck { get; init; }

    public async Task<CheckupReport> RunAsync(
        CheckupInput input, IProgress<CheckupProgress>? progress = null, CancellationToken ct = default)
    {
        var errors = new List<string>();
        var emissions = new EmissionsReader(service);
        var supportedPids = info.Ecus.SelectMany(e => e.SupportedPids).ToHashSet();

        async Task<T?> Step<T>(CheckupStep step, Func<Task<T>> action, Func<T, string?>? detail = null)
        {
            progress?.Report(new(step, CheckupStepState.Running));
            try
            {
                var result = await action().ConfigureAwait(false);
                progress?.Report(new(step, CheckupStepState.Done, detail?.Invoke(result)));
                return result;
            }
            catch (Exception ex) when (ex is ObdCommunicationException or TimeoutException)
            {
                errors.Add($"{CheckupProgress.Title(step)} : {ex.Message}");
                progress?.Report(new(step, CheckupStepState.Failed, ex.Message));
                return default;
            }
        }

        // 1. Batterie (relue : le moteur a pu être démarré depuis la connexion)
        var voltage = await Step(CheckupStep.Battery,
            async () => await service.Elm.ReadBatteryVoltageAsync(ct).ConfigureAwait(false) ?? info.BatteryVoltage,
            v => v is { } x ? x.ToString("0.0", Fr) + " V" : "non disponible").ConfigureAwait(false);

        // 2. Codes défaut
        var dtcs = await Step(CheckupStep.Codes,
            () => service.ReadDtcsAsync(ct),
            r => r.Codes.Count == 0 ? "aucun code" : $"{r.Codes.Count} code(s)").ConfigureAwait(false);

        // 3. Autotests
        var readiness = await Step(CheckupStep.Readiness,
            () => emissions.ReadReadinessAsync(supportedPids, ct),
            r => r.SinceCleared.IncompleteCount == 0 ? "tous faits" : $"{r.SinceCleared.IncompleteCount} pas encore fait(s)").ConfigureAwait(false);

        // 4. Données figées
        var frames = await Step(CheckupStep.FreezeFrames,
            () => emissions.ReadFreezeFramesAsync(ct),
            f => f.Count == 0 ? "aucune" : $"code {f[0].TriggerDtc}").ConfigureAwait(false) ?? [];

        // 5. Mode 06
        var mode06 = await Step(CheckupStep.MonitorTests,
            () => emissions.ReadMonitorTestsAsync(ct),
            m => !m.Available ? "non disponible" : m.FailedCount == 0 ? $"{m.Tests.Count} résultats, tous dans les limites" : $"{m.FailedCount} hors limites").ConfigureAwait(false);

        // 6. Mesures moteur
        var measures = await Step(CheckupStep.Measures,
            () => SampleMeasuresAsync(ct),
            m => $"{m.Count} mesures").ConfigureAwait(false) ?? [];

        // 7. Autres calculateurs (scan rapide sur les adresses habituelles de la marque)
        ReportEcuScan? allEcus = null;
        if (ScanAllEcus || PurchaseCheck)
        {
            var scanProgress = progress is null ? null : new InlineProgress<EcuScanProgress>(p =>
                progress.Report(new(CheckupStep.AllEcus, CheckupStepState.Running, p.Phase == EcuScanPhase.Searching
                    ? $"recherche… {p.Found} trouvé(s)"
                    : $"lecture {Math.Min(p.Done + 1, p.Total)}/{p.Total}")));
            var scan = await Step(CheckupStep.AllEcus,
                () => new EcuScanner(service.Elm, info.Vin?.Manufacturer).ScanAsync(deep: false, scanProgress, ct),
                s => !s.Available ? "non disponible sur ce véhicule"
                    : s.Ecus.Count == 0 ? "aucun calculateur n'a répondu"
                    : $"{s.Ecus.Count} calculateur(s), {s.Ecus.Where(e => !e.Address.IsObdAddress).Sum(e => e.Dtcs.Count)} code(s) hors moteur").ConfigureAwait(false);
            allEcus = scan is null ? null : ToReport(scan);
        }
        else
        {
            progress?.Report(new(CheckupStep.AllEcus, CheckupStepState.Done, "non demandé"));
        }

        // 8. Contrôle avant achat : kilométrage enregistré par le calculateur moteur (PID A6)
        int? odometerEcu = null;
        if (PurchaseCheck)
        {
            odometerEcu = await Step(CheckupStep.Purchase,
                () => ReadOdometerAsync(supportedPids, ct),
                km => km is { } v ? $"kilométrage calculateur : {v.ToString("N0", Fr)} km" : "kilométrage non donné par l'OBD").ConfigureAwait(false);
        }
        else
        {
            progress?.Report(new(CheckupStep.Purchase, CheckupStepState.Done, "non demandé"));
        }

        progress?.Report(new(CheckupStep.Analysis, CheckupStepState.Running));
        var rpm = measures.FirstOrDefault(m => m.Pid == 0x0C);
        var (batteryLevel, batteryText) = BatteryAssessment.Assess(voltage, rpm is null ? null : rpm.Average > 300);

        var report = new CheckupReport
        {
            Date = DateTime.Now,
            AppVersion = typeof(CheckupRunner).Assembly.GetName().Version?.ToString(3) ?? "",
            Input = input,
            Vehicle = new ReportVehicle
            {
                Vin = info.Vin?.Vin,
                Manufacturer = info.Vin?.Manufacturer,
                Country = info.Vin?.Country,
                ModelYear = info.Vin?.ModelYear,
                Protocol = info.Protocol.DisplayName(),
                Adapter = info.AdapterVersion,
                Ecus = info.Ecus.Select(e => $"{e.Name} ({e.Id})").ToList(),
            },
            BatteryVoltage = voltage,
            BatteryLevel = batteryLevel,
            BatteryText = batteryText,
            EngineRunning = rpm is { Average: > 300 },
            CodesRead = dtcs is not null,
            MilOn = dtcs?.Status?.MilOn ?? readiness?.SinceCleared.MilOn ?? info.Status?.MilOn ?? false,
            PermanentSupported = dtcs?.PermanentSupported ?? false,
            Codes = dtcs?.Codes.Select(ToReport).ToList() ?? [],
            Readiness = readiness is null ? null : ToReport(readiness),
            FreezeFrames = frames.Select(f => new ReportFreezeFrame(
                f.TriggerDtc, f.TriggerInfo.Description, $"{f.EcuName} ({f.EcuId})",
                f.Values.Select(v => new ReportValue(v.Name, v.Text) { Pid = v.Pid, Value = v.Value }).ToList())).ToList(),
            Mode06 = mode06 is null ? null : new ReportMode06(mode06.Available, mode06.Message,
                mode06.Tests.Select(t => new ReportTest(
                    t.MonitorName,
                    t.TestName,
                    t.Scaling.Format(t.Value),
                    !t.HasLimits ? "sans limite" : $"{t.Scaling.Format(t.Min)} → {t.Scaling.Format(t.Max)}",
                    t.HasLimits,
                    t.Passed)
                {
                    Number = t.Value,
                    Min = t.HasLimits ? t.Min : null,
                    Max = t.HasLimits ? t.Max : null,
                }).ToList()),
            Measures = measures,
            AllEcus = allEcus,
            Errors = errors,
        };

        report = CheckupAnalyzer.Analyze(report);
        if (PurchaseCheck)
            report = PurchaseAnalyzer.Analyze(report, odometerEcu);
        progress?.Report(new(CheckupStep.Analysis, CheckupStepState.Done,
            report.Purchase is { } purchase ? $"{report.VerdictTitle} · achat : {purchase.VerdictTitle.ToLowerInvariant()}" : report.VerdictTitle));
        return report;
    }

    private static ReportCode ToReport(DtcEntry e) => new(
        e.Code,
        e.Info.Description,
        e.Info.Category,
        $"{e.EcuName} ({e.EcuId})",
        e.Status.HasFlag(DtcStatus.Stored),
        e.Status.HasFlag(DtcStatus.Pending),
        e.Status.HasFlag(DtcStatus.Permanent),
        e.Info.Severity,
        e.Info.IsManufacturerSpecific);

    private static ReportEcuScan ToReport(EcuScanResult scan) => new()
    {
        Available = scan.Available,
        Message = scan.Message,
        Ecus = scan.Ecus.Select(e => new ReportEcu
        {
            Name = e.Name,
            Kind = e.Kind.Label(),
            Address = e.Address.Display,
            NameProbable = e.NameFromAddress,
            PartNumber = e.PartNumber,
            Software = e.SoftwareVersion,
            Vin = e.Vin,
            CodesRead = e.DtcsRead,
            Error = e.Error,
            IsObd = e.Address.IsObdAddress,
            IsSafety = e.Kind.IsSafety(),
            Codes = e.Dtcs.Select(d => new ReportEcuCode(
                d.FullCode, d.Info.Description, d.FaultTypeText, d.StatusText,
                d.IsActive, d.IsConfirmed, d.SeverityIn(e.Kind))).ToList(),
        }).ToList(),
    };

    private static ReportReadiness ToReport(ReadinessReport r) => new()
    {
        Monitors = r.SinceCleared.Supported
            .OrderBy(m => m.Complete)
            .Select(m => new ReportMonitor(m.Name, m.Complete, m.IsContinuous))
            .ToList(),
        Diesel = r.SinceCleared.IsCompressionIgnition,
        DistanceSinceClearedKm = r.DistanceSinceClearedKm,
        WarmUpsSinceCleared = r.WarmUpsSinceCleared,
        MinutesSinceCleared = r.MinutesSinceCleared,
        DistanceWithMilKm = r.DistanceWithMilKm,
    };

    /// <summary>Kilométrage enregistré par le calculateur moteur (PID A6, véhicules récents) ; null s'il n'est pas disponible.</summary>
    private async Task<int?> ReadOdometerAsync(HashSet<byte> supportedPids, CancellationToken ct)
    {
        if (!supportedPids.Contains(0xA6))
            return null;

        var response = await service.Elm.QueryAsync("01A6", ct: ct).ConfigureAwait(false);
        var message = response.Messages.FirstOrDefault(m => m.Data is [0x41, 0xA6, _, _, _, _, ..]);
        if (message is null)
            return null;

        var km = PidRegistry.Get(0xA6)!.Decode(message.Data[2..6]);
        return (int)Math.Round(km);
    }

    /// <summary>Relève les mesures principales plusieurs fois et en garde moyenne, mini et maxi.</summary>
    private async Task<IReadOnlyList<ReportMeasure>> SampleMeasuresAsync(CancellationToken ct)
    {
        var requests = LiveDataReader.AvailableRequests(info)
            .Where(r => MeasuredPids.Contains(r.Pid.Pid))
            .OrderBy(r => MeasuredPids.ToList().IndexOf(r.Pid.Pid))
            .ToList();
        if (requests.Count == 0)
            return [];

        var reader = new LiveDataReader(service);
        var samples = requests.ToDictionary(r => r.Pid.Pid, _ => new List<double>());
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < MeasureSamples && (i < 2 || clock.Elapsed < MeasureDuration); i++)
        {
            var values = await reader.ReadAsync(requests, ct).ConfigureAwait(false);
            foreach (var (pid, value) in values)
                samples[pid].Add(value);
        }

        if (samples.Values.All(s => s.Count == 0))
            throw new ObdCommunicationException("01", ElmError.NoData);

        return requests
            .Where(r => samples[r.Pid.Pid].Count > 0)
            .Select(r =>
            {
                var s = samples[r.Pid.Pid];
                var def = r.Pid;
                var (avg, min, max) = (s.Average(), s.Min(), s.Max());
                var range = def.Format(min) == def.Format(max) ? "stable" : $"{def.Format(min)} … {def.FormatWithUnit(max)}";
                return new ReportMeasure(def.Pid, def.Name, avg, min, max, def.FormatWithUnit(avg), range);
            })
            .ToList();
    }
}

/// <summary>Avancement transmis tout de suite, sans passer par le fil de l'interface (contrairement à Progress).</summary>
internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
