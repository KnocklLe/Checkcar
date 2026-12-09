using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using CheckCar.App.Services;
using CheckCar.Core.Dtc;
using CheckCar.Core.Emissions;
using CheckCar.Core.Obd;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

public enum ResultLevel
{
    Ok,
    Warning,
    Danger,
}

/// <summary>Une ligne de la liste des autotests.</summary>
public sealed class MonitorRow(ReadinessMonitor monitor, DriveCycleState cycle)
{
    public string Name => monitor.Name;

    public string Description => monitor.Description;

    public bool IsComplete => monitor.Complete;

    public string StatusText => monitor.Complete ? "Fait" : "Pas encore fait";

    public string? CycleText => cycle switch
    {
        DriveCycleState.Complete => "Ce trajet : fait",
        DriveCycleState.Incomplete => "Ce trajet : en cours",
        DriveCycleState.Disabled => "Ce trajet : désactivé",
        _ => null,
    };
}

/// <summary>Une valeur des données figées.</summary>
public sealed record FreezeFrameRow(string Name, string Text);

/// <summary>Données figées d'un calculateur.</summary>
public sealed class FreezeFrameCard(FreezeFrame frame)
{
    public string Title => $"Code {frame.TriggerDtc} · {frame.EcuName}";

    public string Description => frame.TriggerInfo.Description;

    public IReadOnlyList<FreezeFrameRow> Values { get; } = frame.Values.Select(v => new FreezeFrameRow(v.Name, v.Text)).ToList();
}

/// <summary>Un résultat du mode 06.</summary>
public sealed class TestRow(MonitorTestResult test)
{
    public string Name => test.TestName;

    public string ValueText => test.Scaling.Format(test.Value);

    public bool HasLimits => test.HasLimits;

    public string LimitsText
    {
        get
        {
            if (!test.HasLimits)
                return "Sans limite";
            var min = test.Scaling.Format(test.Min);
            return OpenMaximum ? $"mini {min}" : $"{min} → {test.Scaling.Format(test.Max)}";
        }
    }

    public double Value => test.Value;

    public double Min => test.Min;

    public double Max => test.Max;

    /// <summary>Maxi à la plus grande valeur possible : pas de vraie limite haute.</summary>
    public bool OpenMaximum => test.RawMax == (test.Scaling.Signed ? 0x7FFF : 0xFFFF);

    public bool Passed => test.Passed;

    public bool IsFailed => !test.Passed;

    public string StatusText => !test.HasLimits ? "Info" : test.Passed ? "Réussi" : "Hors limites";
}

/// <summary>Les résultats du mode 06 d'un même moniteur (ex. « Catalyseur, rangée 1 »).</summary>
public sealed class TestGroup(string name, IReadOnlyList<TestRow> tests)
{
    public string Name => name;

    public IReadOnlyList<TestRow> Tests => tests;

    public bool HasFailure => tests.Any(t => t.IsFailed);
}

/// <summary>
/// Page « Tests antipollution » : autotests (moniteurs), données figées et résultats détaillés (mode 06).
/// </summary>
public sealed partial class EmissionsViewModel : ObservableObject
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly VehicleSession _session = VehicleSession.Current;

    public EmissionsViewModel()
    {
        _session.PropertyChanged += OnSessionChanged;
    }

    public ObservableCollection<MonitorRow> Monitors { get; } = [];

    public ObservableCollection<FreezeFrameCard> FreezeFrames { get; } = [];

    public ObservableCollection<TestGroup> TestGroups { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReadCommand), nameof(CopyCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyCommand))]
    private bool _hasRead;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _vehicleText;

    [ObservableProperty]
    private string? _verdictTitle;

    [ObservableProperty]
    private string? _verdictDetail;

    [ObservableProperty]
    private ResultLevel _verdictLevel;

    [ObservableProperty]
    private string? _milText;

    [ObservableProperty]
    private bool _milOn;

    [ObservableProperty]
    private string? _countersText;

    [ObservableProperty]
    private string? _unsupportedText;

    [ObservableProperty]
    private bool _hasFreezeFrame;

    [ObservableProperty]
    private string? _mode06Summary;

    [ObservableProperty]
    private string? _mode06Message;

    [ObservableProperty]
    private bool _hasMode06;

    [ObservableProperty]
    private bool _mode06Expanded;

    /// <summary>À l'ouverture de la page : lecture automatique si pas encore faite pour cette connexion.</summary>
    public void OnNavigatedTo()
    {
        UpdateVehicleText();
        if (!HasRead && ReadCommand.CanExecute(null))
            ReadCommand.Execute(null);
    }

    private bool CanRead() => _session.IsConnected && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task ReadAsync()
    {
        var service = _session.Service;
        if (service is null)
            return;

        var reader = new EmissionsReader(service);
        var supported = _session.Info?.Ecus.SelectMany(e => e.SupportedPids).ToHashSet();

        IsBusy = true;
        ErrorMessage = null;
        try
        {
            StatusMessage = "Lecture des autotests…";
            var report = await reader.ReadReadinessAsync(supported);

            StatusMessage = "Lecture des données figées…";
            var frames = await reader.ReadFreezeFramesAsync();

            StatusMessage = "Lecture des résultats détaillés (mode 06)…";
            var mode06 = await reader.ReadMonitorTestsAsync();

            Show(report, frames, mode06);
            var s = report.SinceCleared;
            _session.UpdateStatus(new MonitorStatus(s.MilOn, s.DtcCount, s.IsCompressionIgnition));
            StatusMessage = $"Lecture effectuée à {DateTime.Now:HH:mm:ss}.";
        }
        catch (Exception ex) when (ex is ObdCommunicationException or IOException or InvalidOperationException or TimeoutException)
        {
            ErrorMessage = ex.Message;
            StatusMessage = null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanCopy() => HasRead && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void Copy()
    {
        Clipboard.SetText(BuildReport());
        StatusMessage = "Bilan copié dans le presse-papiers.";
    }

    private void Show(ReadinessReport report, IReadOnlyList<FreezeFrame> frames, Mode06Result mode06)
    {
        var s = report.SinceCleared;

        // Verdict
        var incomplete = s.IncompleteCount;
        if (s.SupportedCount == 0)
        {
            VerdictLevel = ResultLevel.Warning;
            VerdictTitle = "Aucun autotest déclaré";
            VerdictDetail = "Le calculateur n'indique aucun autotest antipollution.";
        }
        else if (incomplete == 0)
        {
            VerdictLevel = ResultLevel.Ok;
            VerdictTitle = "✔  Tous les autotests sont faits";
            VerdictDetail = $"Les {s.SupportedCount} systèmes antipollution surveillés ont été vérifiés par le véhicule " +
                            "depuis le dernier effacement des codes. « Fait » ne veut pas dire « bon » : regardez aussi " +
                            "les codes défaut et les résultats détaillés.";
        }
        else
        {
            VerdictLevel = ResultLevel.Warning;
            VerdictTitle = incomplete == 1
                ? "⏳  1 autotest pas encore fait"
                : $"⏳  {incomplete} autotests pas encore faits";
            VerdictDetail = "Le véhicule n'a pas encore roulé assez depuis le dernier effacement des codes (ou un " +
                            "débranchement de la batterie) pour tout vérifier. Roulez quelques jours en ville et sur route, " +
                            "puis relisez. Un contrôle antipollution peut demander que ces tests soient faits.";
        }

        MilOn = s.MilOn;
        MilText = s.MilOn
            ? $"Voyant moteur allumé · {Plural(s.DtcCount, "code défaut", "codes défaut")}"
            : "Voyant moteur éteint";

        var counters = new List<string>();
        if (report.DistanceSinceClearedKm is { } km)
            counters.Add($"{km.ToString("N0", Fr)} km");
        if (report.WarmUpsSinceCleared is { } warm)
            counters.Add(Plural(warm, "démarrage à chaud", "démarrages à chaud"));
        if (report.MinutesSinceCleared is { } min)
            counters.Add(min < 120 ? $"{min} min de fonctionnement" : $"{(min / 60).ToString("N0", Fr)} h de fonctionnement");
        CountersText = counters.Count == 0 ? null : "Depuis le dernier effacement des codes : " + string.Join(" · ", counters);
        if (report.DistanceWithMilKm is > 0 and var milKm)
            CountersText += $"\nDistance parcourue voyant allumé : {milKm.ToString("N0", Fr)} km";

        // Autotests : ceux pas encore faits d'abord.
        Monitors.Clear();
        foreach (var m in s.Supported.OrderBy(m => m.Complete).ThenBy(m => m.IsContinuous))
            Monitors.Add(new MonitorRow(m, report.CycleStateOf(m.Key)));

        var unsupported = s.Monitors.Where(m => !m.Supported).Select(m => char.ToLowerInvariant(m.Name[0]) + m.Name[1..]).ToList();
        UnsupportedText = unsupported.Count == 0
            ? null
            : "Non équipé ou non surveillé sur ce véhicule : " + string.Join(", ", unsupported) + ".";

        // Données figées
        FreezeFrames.Clear();
        foreach (var frame in frames)
            FreezeFrames.Add(new FreezeFrameCard(frame));
        HasFreezeFrame = frames.Count > 0;

        // Mode 06
        TestGroups.Clear();
        HasMode06 = mode06.Available && mode06.Tests.Count > 0;
        Mode06Message = mode06.Message;
        if (HasMode06)
        {
            foreach (var group in mode06.Tests.GroupBy(t => t.Mid))
                TestGroups.Add(new TestGroup(group.First().MonitorName, group.Select(t => new TestRow(t)).ToList()));

            var failed = mode06.FailedCount;
            Mode06Summary = $"{Plural(mode06.Tests.Count, "résultat", "résultats")} · " +
                            (failed == 0
                                ? "tous dans les limites"
                                : $"{Plural(failed, "hors limites", "hors limites")} : " +
                                  string.Join(", ", TestGroups.Where(g => g.HasFailure).Select(g => g.Name)));
            Mode06Expanded = failed > 0;
        }
        else
        {
            Mode06Summary = null;
            Mode06Expanded = false;
        }

        HasRead = true;
    }

    private string BuildReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CheckCar – tests antipollution – {DateTime.Now:dd/MM/yyyy HH:mm}");
        if (VehicleText is not null)
            sb.AppendLine(VehicleText);
        sb.AppendLine();
        sb.AppendLine(VerdictTitle?.TrimStart('✔', '⏳', ' '));
        sb.AppendLine(MilText);
        if (CountersText is not null)
            sb.AppendLine(CountersText);

        sb.AppendLine();
        sb.AppendLine("AUTOTESTS");
        foreach (var m in Monitors)
            sb.AppendLine($"  {(m.IsComplete ? "[fait]     " : "[pas fait] ")} {m.Name}" + (m.CycleText is null ? "" : $"  ({m.CycleText.ToLowerInvariant()})"));
        if (UnsupportedText is not null)
            sb.AppendLine("  " + UnsupportedText);

        sb.AppendLine();
        sb.AppendLine("DONNÉES FIGÉES");
        if (FreezeFrames.Count == 0)
            sb.AppendLine("  Aucune donnée figée enregistrée.");
        foreach (var f in FreezeFrames)
        {
            sb.AppendLine($"  {f.Title} – {f.Description}");
            foreach (var v in f.Values)
                sb.AppendLine($"    {v.Name} : {v.Text}");
        }

        sb.AppendLine();
        sb.AppendLine("RÉSULTATS DÉTAILLÉS (MODE 06)");
        if (!HasMode06)
            sb.AppendLine("  " + (Mode06Message ?? "Non disponible."));
        else
            sb.AppendLine("  " + Mode06Summary);
        foreach (var g in TestGroups)
        {
            sb.AppendLine($"  {g.Name}");
            foreach (var t in g.Tests)
                sb.AppendLine($"    {t.Name} : {t.ValueText}  ({t.LimitsText})  {t.StatusText}");
        }

        return sb.ToString();
    }

    private void UpdateVehicleText()
    {
        var vin = _session.Info?.Vin;
        VehicleText = vin is null
            ? null
            : $"Véhicule : {vin.Vin}" + (vin.Manufacturer is null ? "" : $" ({vin.Manufacturer})");
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(VehicleSession.Service) or nameof(VehicleSession.CodesClearedCount)))
            return;

        // Nouvelle connexion, déconnexion ou codes effacés : il faudra relire.
        HasRead = false;
        if (e.PropertyName == nameof(VehicleSession.Service))
        {
            Monitors.Clear();
            FreezeFrames.Clear();
            TestGroups.Clear();
            ErrorMessage = StatusMessage = null;
            UpdateVehicleText();
        }

        ReadCommand.NotifyCanExecuteChanged();
    }

    private static string Plural(int n, string singular, string plural) =>
        $"{n} {(n > 1 ? plural : singular)}";
}
