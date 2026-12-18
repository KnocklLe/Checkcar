using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CheckCar.App.Controls;
using CheckCar.App.Services;
using CheckCar.Core.Checkup;
using CheckCar.Core.Electrical;
using CheckCar.Core.Live;
using CheckCar.Transport.Simulation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

/// <summary>Choix d'une liste déroulante (valeur + libellé en français).</summary>
public sealed record Choice<T>(T Value, string Label);

/// <summary>Ligne de la liste des relevés de tension.</summary>
public sealed class ReadingRow(VoltageReading reading, string? rejection)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public VoltageReading Reading { get; } = reading;

    public string WhenText => Reading.Time.ToLocalTime().ToString("ddd d MMM yyyy 'à' HH:mm", Fr);

    public string VoltsText => Reading.Volts.ToString("0.00", Fr) + " V";

    public string Details
    {
        get
        {
            var parts = new List<string> { Reading.Source == VoltageSource.Multimeter ? "multimètre" : "adaptateur" };
            parts.Add(Reading.RestHours is { } h ? BatteryDrainAnalyzer.Duration(h) + " de repos" : "repos inconnu");
            if (Reading.AfterFullCharge)
                parts.Add("après recharge complète");
            if (Reading.TemperatureC is { } t)
                parts.Add(t.ToString("0", Fr) + " °C");
            if (!string.IsNullOrWhiteSpace(Reading.Note))
                parts.Add(Reading.Note.Trim());
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Pourquoi ce relevé ne sert pas (ou pas entièrement) à l'analyse.</summary>
    public string? Problem => rejection is not null
        ? "Écarté : " + rejection + "."
        : Reading.RestHours < BatteryDrainAnalyzer.MinRestHours
            ? "Repos court : ne sert pas au calcul de la baisse par jour."
            : null;

    public bool HasProblem => Problem is not null;
}

/// <summary>Ligne de la liste des contrôles de charge.</summary>
public sealed class ChargingRow(ChargingCheck check)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public ChargingCheck Check { get; } = check;

    public string WhenText => Check.Time.ToLocalTime().ToString("ddd d MMM yyyy 'à' HH:mm", Fr);

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Check.IdleVolts is { } idle)
                parts.Add("ralenti " + BatteryDrainAnalyzer.V(idle));
            if (Check.LoadedVolts is { } loaded)
                parts.Add("consommateurs " + BatteryDrainAnalyzer.V(loaded));
            if (Check.CrankMinVolts is { } crank)
                parts.Add("démarrage " + BatteryDrainAnalyzer.V(crank) + " mini");
            if (Check.RestVolts is { } rest)
                parts.Add("repos " + BatteryDrainAnalyzer.V(rest));
            var text = parts.Count == 0 ? "Aucune mesure moteur tournant" : string.Join(" · ", parts);
            return char.ToUpper(text[0], Fr) + text[1..];
        }
    }

    public string SourceText => Check.Source == VoltageSource.Multimeter ? "Multimètre" : "Adaptateur (test guidé)";

    public FindingLevel Level
    {
        get
        {
            var levels = new List<FindingLevel> { FindingLevel.Ok };
            if (Check.IdleVolts is { } idle)
                levels.Add(ElectricalAnalyzer.IdleFindingLevel(idle, Check.LoadedVolts));
            if (Check.LoadedVolts is { } loaded)
                levels.Add(ElectricalAnalyzer.LoadedFindingLevel(loaded));
            var worst = levels.Max();
            return worst == FindingLevel.Info ? FindingLevel.Ok : worst;
        }
    }
}

/// <summary>
/// Onglets « Carnet batterie » et « Analyse » : relevés de tension (multimètre ou adaptateur),
/// contrôles de charge, calibrage de l'adaptateur et démo, enregistrés par véhicule sur ce PC.
/// </summary>
public sealed partial class BatteryLogViewModel : ObservableObject
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly BatteryLogStore _store;
    private bool _loadingProfile;

    public BatteryLogViewModel()
        : this(new BatteryLogStore())
    {
    }

    public BatteryLogViewModel(BatteryLogStore store)
    {
        _store = store;
        Session.PropertyChanged += OnSessionChanged;
        Reload();
    }

    public VehicleSession Session { get; } = VehicleSession.Current;

    /// <summary>Signalé après chaque modification ou changement de carnet (le guide se met à jour).</summary>
    public event Action? Changed;

    // ------------------------------------------------------------------ carnets

    public ObservableCollection<BatteryLog> Logs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLinkVin), nameof(LinkVinText), nameof(CalibrationText), nameof(IsDemoLog))]
    [NotifyCanExecuteChangedFor(nameof(DeleteLogCommand))]
    private BatteryLog? _selected;

    partial void OnSelectedChanged(BatteryLog? value)
    {
        LoadProfile();
        Refresh();
    }

    public bool IsDemoLog => Selected?.IsDemo == true;

    // ------------------------------------------------------------------ profil

    public IReadOnlyList<Choice<BatteryType>> BatteryTypes { get; } =
    [
        new(BatteryType.Unknown, "Je ne sais pas"),
        new(BatteryType.Flooded, "Classique (plomb)"),
        new(BatteryType.Efb, "EFB"),
        new(BatteryType.Agm, "AGM"),
    ];

    public IReadOnlyList<Choice<TripHabit>> TripHabits { get; } =
    [
        new(TripHabit.Unknown, "Je ne sais pas"),
        new(TripHabit.MostlyShort, "Surtout des petits trajets (moins de 20 min)"),
        new(TripHabit.Mixed, "Un peu de tout"),
        new(TripHabit.MostlyLong, "Surtout des trajets de plus de 30 min"),
    ];

    [ObservableProperty]
    private string _vehicleTitle = "";

    [ObservableProperty]
    private BatteryType _batteryType;

    [ObservableProperty]
    private string _batteryYearText = "";

    [ObservableProperty]
    private string _capacityText = "";

    [ObservableProperty]
    private TripHabit _trips;

    partial void OnVehicleTitleChanged(string value) => SaveProfile();

    partial void OnBatteryTypeChanged(BatteryType value) => SaveProfile();

    partial void OnBatteryYearTextChanged(string value) => SaveProfile();

    partial void OnCapacityTextChanged(string value) => SaveProfile();

    partial void OnTripsChanged(TripHabit value) => SaveProfile();

    private void LoadProfile()
    {
        _loadingProfile = true;
        try
        {
            var log = Selected;
            VehicleTitle = log?.Title ?? "";
            BatteryType = log?.BatteryType ?? BatteryType.Unknown;
            BatteryYearText = log?.BatteryYear?.ToString(Fr) ?? "";
            CapacityText = log?.CapacityAh?.ToString(Fr) ?? "";
            Trips = log?.Trips ?? TripHabit.Unknown;

            // Nouveau relevé : même dernier trajet que le précédent (même immobilisation).
            var last = log?.Voltages.LastOrDefault();
            RestDate = last?.RestSince?.LocalDateTime.Date;
            RestTimeText = last?.RestSince?.LocalDateTime.ToString("HH:mm", Fr) ?? "";
        }
        finally
        {
            _loadingProfile = false;
        }
    }

    private void SaveProfile()
    {
        if (_loadingProfile || Selected is null)
            return;

        Update(log =>
        {
            log.Title = string.IsNullOrWhiteSpace(VehicleTitle) ? "Mon véhicule" : VehicleTitle.Trim();
            log.BatteryType = BatteryType;
            log.BatteryYear = int.TryParse(BatteryYearText.Trim(), NumberStyles.Integer, Fr, out var y) && y is >= 1990 and <= 2100 ? y : null;
            log.CapacityAh = int.TryParse(CapacityText.Trim().TrimEnd('h', 'H', 'a', 'A').Trim(), NumberStyles.Integer, Fr, out var ah) && ah is >= 10 and <= 300 ? ah : null;
            log.Trips = Trips;
        }, refreshList: false);
    }

    // ------------------------------------------------------------------ formulaire « nouveau relevé »

    public IReadOnlyList<Choice<VoltageSource>> VoltageSources { get; } =
    [
        new(VoltageSource.Multimeter, "Multimètre"),
        new(VoltageSource.Adapter, "Adaptateur CheckCar"),
    ];

    [ObservableProperty]
    private string _voltsText = "";

    [ObservableProperty]
    private VoltageSource _readingSource = VoltageSource.Multimeter;

    [ObservableProperty]
    private DateTime? _readingDate = DateTime.Today;

    [ObservableProperty]
    private string _readingTimeText = DateTime.Now.ToString("HH:mm", CultureInfo.GetCultureInfo("fr-FR"));

    [ObservableProperty]
    private DateTime? _restDate;

    [ObservableProperty]
    private string _restTimeText = "";

    [ObservableProperty]
    private bool _afterFullCharge;

    [ObservableProperty]
    private string _temperatureText = "";

    [ObservableProperty]
    private string _noteText = "";

    // ------------------------------------------------------------------ contrôle de charge, calibrage

    [ObservableProperty]
    private string _idleText = "";

    [ObservableProperty]
    private string _loadedText = "";

    [ObservableProperty]
    private string _multimeterText = "";

    public string CalibrationText => Selected is { AdapterOffset: var o } && o != 0
        ? $"Correction appliquée aux mesures de l'adaptateur : {(o > 0 ? "+" : "−")}{Math.Abs(o).ToString("0.00", Fr)} V."
        : "Adaptateur non calibré : ses tensions peuvent être fausses de 0,1 à 0,2 V.";

    // ------------------------------------------------------------------ messages et état

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MeasureWithAdapterCommand), nameof(CalibrateCommand), nameof(RunDemoCommand))]
    private bool _isBusy;

    public bool IsConnected => Session.IsConnected;

    private VirtualVehicle? DemoVehicle =>
        Session.Service?.Elm.Transport is SimulatedTransport sim ? sim.Emulator.Vehicle : null;

    public bool IsDemoConnected => DemoVehicle is not null;

    public IReadOnlyList<BatteryScenarioProfile> Scenarios => BatteryScenarios.All;

    [ObservableProperty]
    private BatteryScenarioProfile _selectedScenario = BatteryScenarios.All[0];

    private string? ConnectedVin => Session.Info?.Vin is { IsValidFormat: true } v && DemoVehicle is null ? v.Vin : null;

    public bool CanLinkVin => ConnectedVin is { } vin && Selected is { IsDemo: false } log && log.Vin != vin
                              && !Logs.Any(l => l.Vin == vin);

    public string LinkVinText => ConnectedVin is { } vin ? $"Associer ce carnet au véhicule connecté (VIN {vin})" : "";

    // ------------------------------------------------------------------ affichage

    public ObservableCollection<ReadingRow> Readings { get; } = [];

    public ObservableCollection<ChargingRow> Checks { get; } = [];

    [ObservableProperty]
    private IReadOnlyList<HistoryPoint> _chartPoints = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Periods), nameof(HasPeriods), nameof(HasAnalysis))]
    [NotifyCanExecuteChangedFor(nameof(CopyAnalysisCommand))]
    private DrainAnalysis? _analysis;

    public bool HasAnalysis => Analysis is not null;

    /// <summary>Immobilisations, de la plus récente à la plus ancienne (sans les relevés isolés).</summary>
    public IReadOnlyList<RestPeriod> Periods => Analysis?.Periods.Where(p => p.Since is not null).Reverse().ToList() ?? [];

    public bool HasPeriods => Periods.Count > 0;

    public bool HasReadings => Readings.Count > 0;

    public bool HasChecks => Checks.Count > 0;

    public string Limits => BatteryDrainAnalyzer.Limits;

    /// <summary>Limites sans le préfixe « Limites : » (la carte a déjà ce titre).</summary>
    public string LimitsText
    {
        get
        {
            var text = BatteryDrainAnalyzer.Limits;
            const string prefix = "Limites : ";
            return text.StartsWith(prefix, StringComparison.Ordinal) ? char.ToUpper(text[prefix.Length], Fr) + text[(prefix.Length + 1)..] : text;
        }
    }

    // ------------------------------------------------------------------ chargement

    private void Reload(string? selectId = null)
    {
        var logs = _store.List();
        Logs.Clear();
        foreach (var log in logs)
            Logs.Add(log);

        // Toujours un carnet personnel (enregistré au premier relevé) : la démo n'est jamais choisie par défaut.
        if (!Logs.Any(l => !l.IsDemo))
            Logs.Insert(0, new BatteryLog());

        Selected = Logs.FirstOrDefault(l => l.Id == selectId)
                   ?? Logs.FirstOrDefault(l => ConnectedVin is { } vin && l.Vin == vin)
                   ?? Logs.FirstOrDefault(l => !l.IsDemo)
                   ?? Logs[0];
    }

    public void OnNavigatedTo()
    {
        if (ConnectedVin is { } vin && Logs.FirstOrDefault(l => l.Vin == vin) is { } match && match != Selected)
            Selected = match;
        else
            Refresh();
        NotifyConnection();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VehicleSession.IsConnected) or nameof(VehicleSession.Info) or nameof(VehicleSession.IsBusy))
            NotifyConnection();
    }

    private void NotifyConnection()
    {
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsDemoConnected));
        OnPropertyChanged(nameof(CanLinkVin));
        OnPropertyChanged(nameof(LinkVinText));
        MeasureWithAdapterCommand.NotifyCanExecuteChanged();
        CalibrateCommand.NotifyCanExecuteChanged();
        RunDemoCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Recalcule l'analyse, les listes et le graphique.</summary>
    private void Refresh()
    {
        Readings.Clear();
        Checks.Clear();
        var log = Selected;
        if (log is null)
        {
            Analysis = null;
            ChartPoints = [];
            NotifyLists();
            return;
        }

        var now = DateTimeOffset.Now;
        var analysis = BatteryDrainAnalyzer.Analyze(log, now);

        foreach (var r in log.Voltages.OrderByDescending(r => r.Time))
            Readings.Add(new ReadingRow(r, BatteryDrainAnalyzer.Rejection(r, now)));
        foreach (var c in log.ChargingChecks.OrderByDescending(c => c.Time))
            Checks.Add(new ChargingRow(c));

        // Graphique : une ligne par immobilisation ; points creux = relevés qui ne servent pas au calcul.
        var points = new List<HistoryPoint>();
        var group = 0;
        foreach (var period in analysis.Periods)
        {
            foreach (var r in period.Readings)
                points.Add(new HistoryPoint(r.Time, r.Volts, group, !period.Valid.Contains(r), new ReadingRow(r, null).Details));
            group++;
        }

        foreach (var r in log.Voltages)
        {
            if (BatteryDrainAnalyzer.Rejection(r, now) is { } why && r.Volts is >= 10 and <= 13.5)
                points.Add(new HistoryPoint(r.Time, r.Volts, -1, true, "écarté : " + why));
        }

        ChartPoints = points;
        Analysis = analysis;
        NotifyLists();
        Changed?.Invoke();
    }

    private void NotifyLists()
    {
        OnPropertyChanged(nameof(HasReadings));
        OnPropertyChanged(nameof(HasChecks));
        OnPropertyChanged(nameof(CalibrationText));
    }

    /// <summary>Modifie le carnet affiché, l'enregistre et recalcule l'analyse.</summary>
    public void Update(Action<BatteryLog> change, bool refreshList = true)
    {
        if (Selected is not { } log)
            return;

        change(log);
        try
        {
            _store.Save(log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "Impossible d'enregistrer le carnet : " + ex.Message;
        }

        if (refreshList)
            Refresh();
        else
            Changed?.Invoke();
    }

    /// <summary>
    /// Résultat du test guidé, enregistré dans le carnet affiché. Avec la voiture virtuelle, il va dans le carnet
    /// de démo : les mesures simulées ne doivent jamais se mêler à celles d'un vrai véhicule.
    /// </summary>
    public void AddCheck(ChargingCheck check)
    {
        if (!IsDemoConnected || Selected is { IsDemo: true })
        {
            Update(log => log.ChargingChecks.Add(check));
            return;
        }

        var demo = Logs.FirstOrDefault(l => l.IsDemo)
                   ?? new BatteryLog { Id = BatteryLog.DemoId, IsDemo = true, Title = "Démo — test guidé" };
        demo.ChargingChecks.Add(check);
        try
        {
            _store.Save(demo);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "Impossible d'enregistrer le carnet : " + ex.Message;
        }

        Reload(demo.Id);
    }

    // ------------------------------------------------------------------ commandes : carnets

    [RelayCommand]
    private void NewLog()
    {
        var number = Logs.Count(l => !l.IsDemo) + 1;
        var vin = ConnectedVin is { } v && !Logs.Any(l => l.Vin == v) ? v : null;
        var log = new BatteryLog
        {
            Id = vin is null ? BatteryLog.NewId() : BatteryLog.IdForVin(vin),
            Title = vin is null ? $"Véhicule {number}" : $"Véhicule {number} (VIN {vin})",
            Vin = vin,
        };
        _store.Save(log);
        Logs.Add(log);
        Selected = log;
        StatusMessage = "Nouveau carnet créé : donnez-lui un nom et renseignez la batterie si vous la connaissez.";
    }

    private bool CanDeleteLog() => Selected is not null;

    [RelayCommand(CanExecute = nameof(CanDeleteLog))]
    private void DeleteLog()
    {
        if (Selected is not { } log)
            return;

        var answer = MessageBox.Show(
            $"Supprimer le carnet « {log.Title} » et ses {log.Voltages.Count} relevé(s) ?\n\nLe fichier part dans la Corbeille de Windows : vous pourrez le récupérer.",
            "Supprimer le carnet", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;

        var path = _store.PathOf(log);
        try
        {
            if (File.Exists(path))
                RecycleBin.Send(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "Impossible de supprimer le carnet : " + ex.Message;
            return;
        }

        Reload();
        StatusMessage = "Carnet envoyé à la Corbeille.";
    }

    [RelayCommand]
    private void LinkVin()
    {
        if (ConnectedVin is not { } vin)
            return;
        Update(log => log.Vin = vin);
        OnPropertyChanged(nameof(CanLinkVin));
        StatusMessage = $"Carnet associé au véhicule {vin} : il sera choisi automatiquement à la prochaine connexion.";
    }

    // ------------------------------------------------------------------ commandes : relevés

    [RelayCommand]
    private void AddReading()
    {
        ErrorMessage = null;
        StatusMessage = null;

        if (ParseNumber(VoltsText) is not { } volts || volts is < 4 or > 20)
        {
            ErrorMessage = "Tension invalide : tapez la valeur lue, par exemple 12,45.";
            return;
        }

        if (ReadingDate is not { } date || ParseTime(ReadingTimeText) is not { } time)
        {
            ErrorMessage = "Indiquez la date et l'heure de la mesure (heure au format 08:30).";
            return;
        }

        var when = new DateTimeOffset(date.Date + time);
        DateTimeOffset? restSince = null;
        if (RestDate is { } restDate)
        {
            if (ParseTime(RestTimeText) is not { } restTime)
            {
                ErrorMessage = "Indiquez l'heure du dernier trajet (format 18:30), ou videz sa date si vous ne la connaissez pas.";
                return;
            }

            restSince = new DateTimeOffset(restDate.Date + restTime);
            if (restSince > when)
            {
                ErrorMessage = "Le dernier trajet doit être avant la mesure.";
                return;
            }
        }

        double? temperature = null;
        if (!string.IsNullOrWhiteSpace(TemperatureText))
        {
            if (ParseNumber(TemperatureText) is not { } t || t is < -40 or > 60)
            {
                ErrorMessage = "Température invalide : tapez par exemple 5 ou -3 (ou laissez vide).";
                return;
            }

            temperature = t;
        }

        var reading = new VoltageReading
        {
            Time = when,
            Volts = Math.Round(volts, 2),
            Source = ReadingSource,
            RestSince = restSince,
            AfterFullCharge = AfterFullCharge,
            TemperatureC = temperature,
            Note = string.IsNullOrWhiteSpace(NoteText) ? null : NoteText.Trim(),
        };
        Update(log => log.Voltages.Add(reading));

        var rejection = BatteryDrainAnalyzer.Rejection(reading, DateTimeOffset.Now);
        StatusMessage = rejection is not null
            ? $"Relevé ajouté, mais il ne servira pas à l'analyse : {rejection}."
            : restSince is null
                ? "Relevé ajouté. Indiquez aussi quand la voiture a roulé pour la dernière fois : sans cela, il ne sert pas à calculer la baisse par jour."
                : reading.RestHours < BatteryDrainAnalyzer.MinRestHours
                    ? "Relevé ajouté. Repos de moins de 6 heures : la tension est sans doute un peu haute, refaites une mesure demain matin."
                    : "Relevé ajouté. Prochain relevé conseillé : demain à la même heure, sans rouler entre les deux.";

        VoltsText = "";
        NoteText = "";
        TemperatureText = "";
        ReadingDate = DateTime.Today;
        ReadingTimeText = DateTime.Now.ToString("HH:mm", Fr);
    }

    [RelayCommand]
    private void DeleteReading(ReadingRow? row)
    {
        if (row is null)
            return;
        Update(log => log.Voltages.Remove(row.Reading));
        StatusMessage = "Relevé supprimé.";
    }

    private bool CanUseAdapter() => !IsBusy && Session.IsConnected && !Session.IsBusy;

    [RelayCommand(CanExecute = nameof(CanUseAdapter))]
    private async Task MeasureWithAdapterAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;
        if (Session.Service is not { } service)
        {
            ErrorMessage = "Connectez d'abord l'adaptateur (page Connexion).";
            return;
        }

        IsBusy = true;
        try
        {
            double? temperature;
            SteadyMeasurement? measure;
            using (Session.Reserve("Mesure de la batterie"))
            {
                DemoVehicle?.StopEngine();
                var runner = new ElectricalTestRunner(service.Elm.ReadBatteryVoltageAsync);
                measure = await runner.MeasureSteadyAsync(TimeSpan.FromSeconds(3));
                temperature = await TryReadAmbientAsync();
            }

            if (measure is null)
            {
                ErrorMessage = "L'adaptateur ne donne pas la tension. Vérifiez qu'il est bien branché, puis reconnectez-vous.";
                return;
            }

            var volts = measure.Average + (Selected?.AdapterOffset ?? 0);
            VoltsText = volts.ToString("0.00", Fr);
            ReadingSource = VoltageSource.Adapter;
            ReadingDate = DateTime.Today;
            ReadingTimeText = DateTime.Now.ToString("HH:mm", Fr);
            if (temperature is { } t)
                TemperatureText = t.ToString("0", Fr);

            StatusMessage = volts >= BatteryDrainAnalyzer.EngineRunningVolts
                ? "Tension de moteur qui tourne : coupez le moteur et le contact, attendez, puis mesurez de nouveau."
                : "Mesure faite. Vérifiez la date du dernier trajet, puis cliquez sur « Ajouter le relevé ». En partant, débranchez l'adaptateur : il consomme lui aussi."
                  + (Session.AdapterOnly
                      ? ""
                      : " Attention : contact mis, les calculateurs consomment et la tension est un peu plus basse qu'au repos. "
                        + "Pour un vrai relevé au repos, coupez le contact et connectez-vous en « Batterie seule ».");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Température extérieure (PID 46), si la voiture la donne (contact mis). Null sinon.</summary>
    private async Task<double?> TryReadAmbientAsync()
    {
        if (Session.Service is not { } service || Session.Info is not { } info)
            return null;

        var requests = LiveDataReader.AvailableRequests(info).Where(r => r.Pid.Pid == 0x46).ToList();
        if (requests.Count == 0)
            return null;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var values = await new LiveDataReader(service).ReadAsync(requests, cts.Token);
            return values.TryGetValue(0x46, out var t) ? t : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseAdapter))]
    private async Task CalibrateAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;
        if (ParseNumber(MultimeterText) is not { } reference || reference is < 9 or > 16)
        {
            ErrorMessage = "Tapez d'abord la tension lue au multimètre sur les bornes de la batterie (par exemple 12,52).";
            return;
        }

        if (Session.Service is not { } service)
            return;

        IsBusy = true;
        try
        {
            SteadyMeasurement? measure;
            using (Session.Reserve("Calibrage de l'adaptateur"))
                measure = await new ElectricalTestRunner(service.Elm.ReadBatteryVoltageAsync).MeasureSteadyAsync(TimeSpan.FromSeconds(3));

            if (measure is null)
            {
                ErrorMessage = "L'adaptateur ne donne pas la tension.";
                return;
            }

            var offset = Math.Round(reference - measure.Average, 2);
            if (Math.Abs(offset) > 1)
            {
                ErrorMessage = $"Écart trop grand ({offset.ToString("0.00", Fr)} V) : mesurez au multimètre au même moment, contact coupé, moteur arrêté.";
                return;
            }

            Update(log => log.AdapterOffset = offset);
            MultimeterText = "";
            StatusMessage = $"Adaptateur calibré : correction de {(offset >= 0 ? "+" : "−")}{Math.Abs(offset).ToString("0.00", Fr)} V sur ses prochaines mesures.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ResetCalibration()
    {
        Update(log => log.AdapterOffset = 0);
        StatusMessage = "Calibrage effacé.";
    }

    [RelayCommand]
    private void AddChargingCheck()
    {
        ErrorMessage = null;
        StatusMessage = null;
        var idle = ParseNumber(IdleText);
        var loaded = ParseNumber(LoadedText);
        if ((idle is null && loaded is null) || idle is < 10 or > 17 || loaded is < 10 or > 17)
        {
            ErrorMessage = "Tapez la tension lue moteur tournant (au ralenti, et si possible avec phares et ventilation allumés), par exemple 14,1.";
            return;
        }

        Update(log => log.ChargingChecks.Add(new ChargingCheck
        {
            Time = DateTimeOffset.Now,
            Source = VoltageSource.Multimeter,
            IdleVolts = idle,
            LoadedVolts = loaded,
        }));
        IdleText = "";
        LoadedText = "";
        StatusMessage = "Contrôle de la charge ajouté au carnet.";
    }

    [RelayCommand]
    private void DeleteCheck(ChargingRow? row)
    {
        if (row is null)
            return;
        Update(log => log.ChargingChecks.Remove(row.Check));
    }

    private bool CanCopyAnalysis() => Analysis is not null;

    [RelayCommand(CanExecute = nameof(CanCopyAnalysis))]
    private void CopyAnalysis()
    {
        if (Analysis is null || Selected is null)
            return;
        var vehicle = Selected.Title + (Selected.Vin is { } vin ? $" (VIN {vin})" : "");
        Clipboard.SetText(Analysis.ToText(vehicle, DateTimeOffset.Now));
        StatusMessage = "Analyse copiée : vous pouvez la coller dans un message ou la montrer à un garagiste.";
    }

    // ------------------------------------------------------------------ démo

    private bool CanRunDemo() => !IsBusy && DemoVehicle is not null && !Session.IsBusy;

    [RelayCommand(CanExecute = nameof(CanRunDemo))]
    private async Task RunDemoAsync()
    {
        if (DemoVehicle is not { } vehicle || Session.Service is not { } service)
            return;

        ErrorMessage = null;
        IsBusy = true;
        try
        {
            BatteryLog log;
            using (Session.Reserve("Démo du carnet batterie"))
                log = await BatteryDemo.GenerateAsync(vehicle, SelectedScenario.Scenario, service.Elm.ReadBatteryVoltageAsync, DateTimeOffset.Now);

            _store.Save(log);
            Reload(log.Id);
            StatusMessage = $"Démo : une semaine de relevés simulée par l'adaptateur virtuel (« {SelectedScenario.Title} »). Ouvrez l'onglet « Analyse ».";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            ErrorMessage = "La démo n'a pas pu se faire : " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ------------------------------------------------------------------ utilitaires

    /// <summary>« 12,45 » ou « 12.45 ».</summary>
    internal static double? ParseNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var clean = text.Trim().Replace(" ", "").Replace(',', '.').Replace('−', '-').TrimEnd('V', 'v', '°', 'C', 'c', 'A', 'a', 'm');
        return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && !double.IsNaN(v) ? v : null;
    }

    /// <summary>« 8:30 », « 08h30 », « 8 h », « 18 ».</summary>
    internal static TimeSpan? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var parts = text.Trim().ToLowerInvariant().Replace(" ", "").Replace('h', ':').Split(':', StringSplitOptions.None);
        if (!int.TryParse(parts[0], out var hours) || hours is < 0 or > 23)
            return null;
        var minutes = 0;
        if (parts.Length > 1 && parts[1].Length > 0 && (!int.TryParse(parts[1], out minutes) || minutes is < 0 or > 59))
            return null;
        return new TimeSpan(hours, minutes, 0);
    }
}
