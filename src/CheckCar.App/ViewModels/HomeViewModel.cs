using System.ComponentModel;
using System.Globalization;
using System.IO;
using CheckCar.App.Controls;
using CheckCar.App.Services;
using CheckCar.Core.Checkup;
using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

/// <summary>
/// Page « Accueil » affichée après la connexion : état du véhicule en un coup d'œil
/// (voyant moteur, batterie, dernier check-up) et actions principales.
/// N'envoie aucune requête au véhicule : tout vient de la session et de l'historique local.
/// </summary>
public sealed partial class HomeViewModel : ObservableObject
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly VehicleSession _session = VehicleSession.Current;
    private readonly CheckupHistory _history = new();
    private string? _lastCheckupVin;
    private bool _lastCheckupLoaded;
    private int _historyLoadId;

    public HomeViewModel()
    {
        _session.PropertyChanged += OnSessionChanged;
        RefreshFromSession();
    }

    /// <summary>Demande d'ouverture d'une page depuis l'accueil.</summary>
    public event Action<AppPage>? NavigateRequested;

    // ------------------------------------------------------------------ véhicule

    [ObservableProperty]
    private string _vehicleTitle = "Véhicule connecté";

    [ObservableProperty]
    private string? _vinText;

    // ------------------------------------------------------------------ adaptateur (si limité)

    [ObservableProperty]
    private AdapterReport? _adapterWarning;

    [ObservableProperty]
    private WarningLightState _adapterLightState = WarningLightState.Off;

    // ------------------------------------------------------------------ voyant moteur

    [ObservableProperty]
    private bool _milOn;

    [ObservableProperty]
    private string _milText = "Inconnu";

    [ObservableProperty]
    private string _milDetail = "État du voyant non communiqué";

    [ObservableProperty]
    private WarningLightState _milLightState = WarningLightState.Off;

    // ------------------------------------------------------------------ batterie

    [ObservableProperty]
    private double? _batteryVoltage;

    [ObservableProperty]
    private string _batteryText = "—";

    [ObservableProperty]
    private string _batteryDetail = "Tension non disponible";

    [ObservableProperty]
    private BatteryLevel _batteryLevel = BatteryLevel.Unknown;

    [ObservableProperty]
    private WarningLightState _batteryLightState = WarningLightState.Off;

    // ------------------------------------------------------------------ dernier check-up

    [ObservableProperty]
    private string _lastCheckupTitle = "Aucun bilan enregistré";

    [ObservableProperty]
    private string _lastCheckupDetail = "Lancez un check-up pour garder un suivi.";

    [ObservableProperty]
    private CheckupVerdict? _lastCheckupVerdict;

    [ObservableProperty]
    private WarningLightState _checkupLightState = WarningLightState.Off;

    // ------------------------------------------------------------------ navigation

    [RelayCommand]
    private void Open(AppPage page) => NavigateRequested?.Invoke(page);

    /// <summary>À l'ouverture de la page : rafraîchit les infos de session et recharge le dernier check-up.</summary>
    public void OnNavigatedTo()
    {
        RefreshFromSession();
        _ = LoadLastCheckupAsync();
    }

    // ------------------------------------------------------------------ mise à jour

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(VehicleSession.Info) or nameof(VehicleSession.IsConnected)))
            return;

        RefreshFromSession();

        if (!_session.IsConnected)
        {
            _lastCheckupLoaded = false;
            _lastCheckupVin = null;
            ResetLastCheckup();
            return;
        }

        // À la connexion, Info est affecté juste après Service : on charge le dernier check-up dès que Info arrive.
        var vin = _session.Info?.Vin?.Vin;
        if (_session.Info is not null && (!_lastCheckupLoaded || !string.Equals(_lastCheckupVin, vin, StringComparison.OrdinalIgnoreCase)))
            _ = LoadLastCheckupAsync();
    }

    private void RefreshFromSession()
    {
        var info = _session.Info;
        if (info is null)
        {
            VehicleTitle = "Véhicule connecté";
            VinText = null;
            AdapterWarning = null;
            AdapterLightState = WarningLightState.Off;
            MilOn = false;
            MilText = "Inconnu";
            MilDetail = "État du voyant non communiqué";
            MilLightState = WarningLightState.Off;
            BatteryVoltage = null;
            BatteryLevel = BatteryLevel.Unknown;
            BatteryLightState = WarningLightState.Off;
            BatteryText = "—";
            BatteryDetail = "Tension non disponible";
            return;
        }

        // Titre véhicule : marque · année · carburant
        var titleParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(info.Vin?.Manufacturer))
            titleParts.Add(info.Vin.Manufacturer);
        if (info.Vin?.ModelYear is { } year)
            titleParts.Add(year.ToString(Fr));
        if (info.Status is { } status)
            titleParts.Add(status.IsCompressionIgnition ? "Diesel" : "Essence");
        VehicleTitle = titleParts.Count > 0 ? string.Join(" · ", titleParts) : "Véhicule connecté";

        VinText = info.Vin is { Vin.Length: > 0 } vin
            ? $"N° de châssis (VIN) : {vin.Vin}"
            : "Numéro de châssis (VIN) non communiqué";

        // Bandeau adaptateur uniquement si le verdict n'est pas le meilleur
        AdapterWarning = info.Adapter is { Verdict: not AdapterVerdict.Good } report ? report : null;
        AdapterLightState = info.Adapter?.Verdict switch
        {
            AdapterVerdict.Poor => WarningLightState.Danger,
            AdapterVerdict.Limited => WarningLightState.Warning,
            AdapterVerdict.Good => WarningLightState.Ok,
            _ => WarningLightState.Off,
        };

        // Voyant moteur (mêmes textes que ConnectionViewModel.ShowStatus)
        if (info.Status is { } st)
        {
            MilOn = st.MilOn;
            MilText = st.MilOn ? "Allumé" : "Éteint";
            MilDetail = st.DtcCount switch
            {
                0 => "Aucun code défaut confirmé",
                1 => "1 code défaut confirmé",
                var n => $"{n} codes défaut confirmés",
            };
            MilLightState = st.MilOn ? WarningLightState.Danger
                : st.DtcCount > 0 ? WarningLightState.Warning
                : WarningLightState.Ok;
        }
        else
        {
            MilOn = false;
            MilText = "Inconnu";
            MilDetail = "Le véhicule n'a pas répondu au PID 01 01.";
            MilLightState = WarningLightState.Off;
        }

        // Batterie (même évaluation que ConnectionViewModel.ShowResults)
        BatteryVoltage = info.BatteryVoltage;
        var (level, text) = BatteryAssessment.Assess(info.BatteryVoltage, info.EngineRunning);
        BatteryLevel = level;
        BatteryLightState = level switch
        {
            BatteryLevel.Good or BatteryLevel.Charging => WarningLightState.Ok,
            BatteryLevel.Weak => WarningLightState.Warning,
            BatteryLevel.Low or BatteryLevel.Overcharge => WarningLightState.Danger,
            _ => WarningLightState.Off,
        };
        BatteryText = info.BatteryVoltage is { } v ? v.ToString("0.0", Fr) + " V" : "—";
        BatteryDetail = text;
    }

    private async Task LoadLastCheckupAsync()
    {
        var loadId = ++_historyLoadId;
        var vin = _session.Info?.Vin?.Vin;

        IReadOnlyList<HistoryEntry> entries;
        try
        {
            entries = await Task.Run(_history.List);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            entries = [];
        }

        if (loadId != _historyLoadId)
            return;

        _lastCheckupVin = vin;
        _lastCheckupLoaded = true;

        var match = !string.IsNullOrWhiteSpace(vin)
            ? entries.FirstOrDefault(e => string.Equals(e.Report.Vehicle.Vin, vin, StringComparison.OrdinalIgnoreCase))
            : entries.FirstOrDefault();

        if (match is null)
        {
            ResetLastCheckup();
            return;
        }

        var report = match.Report;
        LastCheckupVerdict = report.Verdict;
        CheckupLightState = report.Verdict switch
        {
            CheckupVerdict.Repair => WarningLightState.Danger,
            CheckupVerdict.Watch => WarningLightState.Warning,
            _ => WarningLightState.Ok,
        };
        LastCheckupTitle = report.VerdictTitle;
        var dateText = report.Date.ToString("dd/MM/yyyy 'à' HH'h'mm", Fr);
        var codesText = !report.CodesRead ? "codes non lus"
            : report.Codes.Count == 0 ? "aucun code"
            : report.Codes.Count == 1 ? "1 code" : $"{report.Codes.Count} codes";

        LastCheckupDetail = string.IsNullOrWhiteSpace(vin)
            ? $"{dateText} · {report.VehicleTitle}"
            : $"{dateText} · {codesText}";
    }

    private void ResetLastCheckup()
    {
        LastCheckupVerdict = null;
        CheckupLightState = WarningLightState.Off;
        LastCheckupTitle = "Aucun bilan enregistré";
        LastCheckupDetail = "Lancez un check-up pour garder un suivi.";
    }
}
