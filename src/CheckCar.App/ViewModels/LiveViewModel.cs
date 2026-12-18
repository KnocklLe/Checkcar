using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Data;
using CheckCar.App.Controls;
using CheckCar.App.Services;
using CheckCar.Core.Live;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace CheckCar.App.ViewModels;

/// <summary>Une mesure disponible : case à cocher dans la liste, tuile et courbe quand elle est sélectionnée.</summary>
public sealed partial class LivePidViewModel(LiveRequest request, Action<LivePidViewModel> onSelectionChanged) : ObservableObject
{
    private double _min = double.MaxValue;
    private double _max = double.MinValue;

    public LiveRequest Request { get; } = request;

    public PidDefinition Definition => Request.Pid;

    public string Name => Definition.Name;

    public string Unit => Definition.Unit;

    public string Group => Definition.Group;

    public SeriesBuffer Series { get; } = new();

    public double? LastValue { get; private set; }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isFocused;

    [ObservableProperty]
    private double? _numericValue;

    [ObservableProperty]
    private string _valueText = "—";

    [ObservableProperty]
    private string? _rangeText;

    [ObservableProperty]
    private int _revision;

    partial void OnIsSelectedChanged(bool value) => onSelectionChanged(this);

    public void Add(double seconds, double value)
    {
        Series.Add(seconds, value);
        LastValue = value;
        NumericValue = value;
        if (value < _min) _min = value;
        if (value > _max) _max = value;
        ValueText = Definition.Format(value);
        RangeText = $"min {Definition.Format(_min)} · max {Definition.Format(_max)}";
        Revision++;
    }

    public void Reset()
    {
        Series.Clear();
        LastValue = null;
        NumericValue = null;
        _min = double.MaxValue;
        _max = double.MinValue;
        ValueText = "—";
        RangeText = null;
        Revision++;
    }
}

/// <summary>Jauge circulaire vedette affichée en haut de Données en direct quand le PID correspondant est coché.</summary>
public sealed record FeaturedGaugeItem(
    LivePidViewModel Pid,
    string Label,
    double Minimum,
    double Maximum,
    double LowDanger = double.NaN,
    double LowWarning = double.NaN,
    double HighWarning = double.NaN,
    double HighDanger = double.NaN,
    string Format = "N0",
    int TickCount = 8)
{
    public string Unit => Pid.Unit;
}

/// <summary>Ligne de la vue tableau (la courbe en chiffres).</summary>
public sealed record LiveTableRow(string When, string Value);

public sealed partial class LiveViewModel : ObservableObject
{
    private const double MinCyclePeriod = 0.1;   // au plus 10 actualisations par seconde
    private const int TableRows = 20;
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly VehicleSession _session = VehicleSession.Current;
    private readonly Stopwatch _clock = new();
    private readonly List<(double Seconds, DateTime Time, Dictionary<byte, double> Values)> _history = [];
    private CancellationTokenSource? _cts;
    private object? _builtFor;
    private double _rate;
    private TripRecorder? _recorder;
    private IDisposable? _recordingLock;

    public LiveViewModel()
    {
        FilteredAvailable = CollectionViewSource.GetDefaultView(Available);
        FilteredAvailable.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LivePidViewModel.Group)));
        FilteredAvailable.Filter = MatchesFilter;
        _session.PropertyChanged += OnSessionChanged;
    }

    public ObservableCollection<LivePidViewModel> Available { get; } = [];

    /// <summary>Vue groupée et filtrée de Available (liée à la liste des mesures).</summary>
    public ICollectionView FilteredAvailable { get; }

    [ObservableProperty]
    private string _filterText = "";

    partial void OnFilterTextChanged(string value) => FilteredAvailable.Refresh();

    /// <summary>Vrai si le véhicule connecté est un moteur diesel (masque le bouton « Test catalyseur » essence).</summary>
    public bool IsDiesel => _session.Info?.Status?.IsCompressionIgnition == true;

    public ObservableCollection<LivePidViewModel> Selected { get; } = [];

    /// <summary>Jauges circulaires des mesures vedettes cochées (régime, vitesse, température, tension, turbo diesel).</summary>
    public ObservableCollection<FeaturedGaugeItem> FeaturedGauges { get; } = [];

    public bool HasFeaturedGauges => FeaturedGauges.Count > 0;

    public ObservableCollection<LiveTableRow> Table { get; } = [];

    public IReadOnlyList<int> WindowOptions { get; } = [30, 60, 120, 300];

    [ObservableProperty]
    private int _windowSeconds = 60;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFocus))]
    private LivePidViewModel? _focused;

    public bool HasFocus => Focused is not null;

    [ObservableProperty]
    private bool _showTable;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(ExportCsvCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private string? _statusText;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _selectionText;

    [ObservableProperty]
    private bool _hasNoPids;

    /// <summary>Un trajet est en cours d'enregistrement.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordLabel))]
    private bool _isRecording;

    [ObservableProperty]
    private string? _recordingStatus;

    /// <summary>Message après l'enregistrement d'un trajet (avec lien vers la page Trajets).</summary>
    [ObservableProperty]
    private string? _savedTripText;

    public string RecordLabel => IsRecording ? "⏹  Arrêter l'enregistrement" : "⏺  Enregistrer un trajet";

    /// <summary>Demande d'ouvrir la page « Trajets » (après un enregistrement).</summary>
    public event Action? ShowTripsRequested;

    /// <summary>À l'ouverture de la page : prépare la liste des mesures du véhicule connecté et lance la lecture.</summary>
    public void OnNavigatedTo()
    {
        if (_session.Info is { } info && !ReferenceEquals(_builtFor, info.Ecus))
        {
            Build(info);
            _builtFor = info.Ecus;
        }

        if (!IsRunning && Selected.Count > 0)
            Start();
    }

    /// <summary>En quittant la page : on arrête d'interroger le véhicule.</summary>
    public void OnNavigatedFrom() => Stop();

    private void Build(Core.Obd.VehicleConnectionInfo info)
    {
        Stop();
        Available.Clear();
        Selected.Clear();
        _history.Clear();
        Focused = null;
        PresetHint = null;
        FilterText = "";

        foreach (var request in LiveDataReader.AvailableRequests(info))
            Available.Add(new LivePidViewModel(request, OnSelectionChanged));

        // Sélection par défaut (sans déclencher une mise à jour par case)
        foreach (var pid in Available.Where(p => PidRegistry.DefaultSelection.Contains(p.Definition.Pid)))
            pid.IsSelected = true;

        HasNoPids = Available.Count == 0;
        OnPropertyChanged(nameof(IsDiesel));
        FilteredAvailable.Refresh();
        RebuildFeaturedGauges();
        UpdateSelectionText();
    }

    private bool MatchesFilter(object obj)
    {
        if (string.IsNullOrWhiteSpace(FilterText))
            return true;
        if (obj is not LivePidViewModel pid)
            return false;
        var term = FilterText.Trim();
        return Fr.CompareInfo.IndexOf(pid.Name, term, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0
               || Fr.CompareInfo.IndexOf(pid.Group, term, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
    }

    private void OnSelectionChanged(LivePidViewModel pid)
    {
        if (pid.IsSelected && !Selected.Contains(pid))
        {
            // Les tuiles gardent l'ordre du catalogue.
            var index = Available.Where(p => Selected.Contains(p) || p == pid).ToList().IndexOf(pid);
            Selected.Insert(Math.Min(index, Selected.Count), pid);
        }
        else if (!pid.IsSelected)
        {
            Selected.Remove(pid);
            if (Focused == pid)
                Focus(Selected.FirstOrDefault());
        }

        if (Focused is null && pid.IsSelected)
            Focus(pid);
        RebuildFeaturedGauges();
        UpdateSelectionText();
    }

    private void RebuildFeaturedGauges()
    {
        FeaturedGauges.Clear();
        var diesel = IsDiesel;

        void TryAdd(byte pidByte, string label, double min, double max,
            double lowDanger = double.NaN, double lowWarning = double.NaN,
            double highWarning = double.NaN, double highDanger = double.NaN,
            string format = "N0", int ticks = 8)
        {
            var item = Selected.FirstOrDefault(p => p.Definition.Pid == pidByte);
            if (item is not null)
                FeaturedGauges.Add(new FeaturedGaugeItem(item, label, min, max, lowDanger, lowWarning, highWarning, highDanger, format, ticks));
        }

        TryAdd(0x0C, "RÉGIME", 0, diesel ? 6000 : 7000,
            highWarning: diesel ? 4200 : 5500, highDanger: diesel ? 4800 : 6200,
            format: "N0", ticks: diesel ? 6 : 7);
        TryAdd(0x0D, "VITESSE", 0, 220, format: "N0", ticks: 11);
        TryAdd(0x05, "LIQUIDE", 40, 130, highWarning: 102, highDanger: 110, format: "N0", ticks: 9);
        TryAdd(0x42, "TENSION", 10, 16, lowDanger: 11.8, lowWarning: 12.3, highDanger: 14.9, format: "0.0", ticks: 6);
        if (diesel)
        {
            TryAdd(0x0B, "ADMISSION", 80, 260, highWarning: 235, highDanger: 250, format: "N0", ticks: 9);
            TryAdd(0x70, "ÉCART TURBO", -80, 80, lowDanger: -40, lowWarning: -20, highWarning: 20, highDanger: 40, format: "0", ticks: 8);
        }

        OnPropertyChanged(nameof(HasFeaturedGauges));
    }

    /// <summary>Conseil affiché sous les boutons de sélection rapide (après un clic).</summary>
    [ObservableProperty]
    private string? _presetHint;

    /// <summary>Coche d'un clic les mesures utiles à l'analyse d'un trajet, ou au test rapide du catalyseur.</summary>
    [RelayCommand]
    private void UsePreset(string? preset)
    {
        if (Available.Count == 0)
            return;

        ErrorMessage = null;
        if (preset == "catalyst")
        {
            if (_session.Info?.Status?.IsCompressionIgnition == true)
            {
                PresetHint = "Moteur diesel : ce test rapide concerne les moteurs essence (sondes lambda classiques). " +
                             "Pour un diesel, utilisez « Pour l'analyse » : filtre à particules, turbo et vanne EGR.";
                return;
            }

            if (!Available.Any(p => p.Definition.Pid == 0x14) || !Available.Any(p => p.Definition.Pid == 0x15))
            {
                PresetHint = "Ce véhicule ne donne pas les sondes lambda amont et aval « classiques » (0 à 1 V) : " +
                             "le test rapide du catalyseur n'est pas possible. L'autotest du catalyseur reste visible dans le check-up.";
                return;
            }
        }

        var wanted = preset == "catalyst" ? TripAnalyzer.CatalystPids : TripAnalyzer.RecommendedPids;
        foreach (var pid in Available)
            pid.IsSelected = wanted.Contains(pid.Definition.Pid);

        PresetHint = preset == "catalyst"
            ? "5 mesures cochées pour lire les sondes vite. Moteur chaud, enregistrez un trajet avec au moins une minute " +
              "à vitesse stable (50 à 90 km/h), puis ouvrez-le dans « Trajets »."
            : $"{Selected.Count} mesures cochées. Enregistrez un trajet d'au moins 20 minutes (démarrage à froid, ville, route, " +
              "un arrêt moteur tournant), puis ouvrez-le dans « Trajets » pour l'analyse.";
    }

    private void UpdateSelectionText() =>
        SelectionText = $"{Selected.Count} sur {Available.Count} sélectionnées";

    // ------------------------------------------------------------------ commandes

    [RelayCommand]
    private void Focus(LivePidViewModel? pid)
    {
        if (Focused is not null)
            Focused.IsFocused = false;
        Focused = pid;
        if (pid is not null)
            pid.IsFocused = true;
        RefreshTable();
    }

    private bool CanStart() => !IsRunning && _session.IsVehicleConnected;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        var service = _session.Service;
        if (service is null || IsRunning)
            return;

        ErrorMessage = null;
        IsRunning = true;
        _clock.Start();
        _cts = new CancellationTokenSource();
        _ = RunAsync(new LiveDataReader(service), _cts.Token);
    }

    private bool CanStop() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        _clock.Stop();
        IsRunning = false;
        if (IsRecording)
            FinishRecording();
        if (_history.Count > 0)
            StatusText = $"En pause · {RecordingText()} enregistrées";
    }

    // ------------------------------------------------------------------ enregistrement de trajet

    [RelayCommand]
    private void ToggleRecording()
    {
        if (IsRecording)
        {
            FinishRecording();
            return;
        }

        if (!_session.IsVehicleConnected || Selected.Count == 0)
        {
            ErrorMessage = "Connectez-vous et cochez au moins une mesure avant d'enregistrer.";
            return;
        }

        var vin = _session.Info?.Vin;
        var title = string.Join(" · ", new[] { vin?.Manufacturer, vin?.ModelYear?.ToString() }.Where(s => s is not null));
        _recorder = new TripRecorder(title.Length > 0 ? title : "Véhicule non identifié", vin?.Vin,
            typeof(LiveViewModel).Assembly.GetName().Version?.ToString(3) ?? "",
            _session.Info?.Status?.IsCompressionIgnition);
        // Les autres pages sont verrouillées pendant l'enregistrement : la lecture continue sans interruption.
        _recordingLock = _session.Reserve("Enregistrement du trajet");
        IsRecording = true;
        SavedTripText = null;
        RecordingStatus = "● Enregistrement… 0 s";
        if (!IsRunning)
            Start();
    }

    /// <summary>Termine l'enregistrement en cours et sauvegarde le trajet (aussi à la fermeture de l'appli).</summary>
    public void FinishRecording()
    {
        if (_recorder is not { } recorder)
            return;

        _recorder = null;
        _recordingLock?.Dispose();
        _recordingLock = null;
        IsRecording = false;
        RecordingStatus = null;

        if (recorder.SampleCount < 2)
        {
            SavedTripText = "Trajet trop court : rien n'a été enregistré.";
            return;
        }

        try
        {
            var trip = recorder.Build();
            new TripStore().Save(trip);
            SavedTripText = $"Trajet enregistré : {trip.Summarize().ShortText}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "Impossible d'enregistrer le trajet : " + ex.Message;
        }
    }

    [RelayCommand]
    private void ShowTrips() => ShowTripsRequested?.Invoke();

    [RelayCommand]
    private void ClearHistory()
    {
        _history.Clear();
        _clock.Reset();
        if (IsRunning)
            _clock.Start();
        foreach (var pid in Available)
            pid.Reset();
        Table.Clear();
        StatusText = IsRunning ? StatusText : null;
    }

    private bool CanExport() => !IsRunning && _history.Count > 0;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private void ExportCsv()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Exporter les données en direct",
            Filter = "Fichier CSV (Excel)|*.csv",
            FileName = $"checkcar-donnees-{DateTime.Now:yyyyMMdd-HHmm}.csv",
        };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            File.WriteAllText(dialog.FileName, BuildCsv(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            StatusText = $"Exporté : {Path.GetFileName(dialog.FileName)} ({_history.Count} lignes).";
        }
        catch (IOException ex)
        {
            ErrorMessage = "Impossible d'écrire le fichier : " + ex.Message;
        }
        catch (UnauthorizedAccessException ex)
        {
            ErrorMessage = "Impossible d'écrire le fichier : " + ex.Message;
        }
    }

    /// <summary>CSV au format Excel français : séparateur « ; », virgule décimale.</summary>
    internal string BuildCsv()
    {
        var pids = PidRegistry.All
            .Where(def => _history.Any(h => h.Values.ContainsKey(def.Pid)))
            .ToList();

        var sb = new StringBuilder();
        sb.Append("Temps (s);Heure");
        foreach (var def in pids)
            sb.Append(';').Append(def.Unit.Length == 0 ? def.Name : $"{def.Name} ({def.Unit})");
        sb.AppendLine();

        foreach (var (seconds, time, values) in _history)
        {
            sb.Append(seconds.ToString("0.00", Fr)).Append(';').Append(time.ToString("HH:mm:ss.fff", Fr));
            foreach (var def in pids)
            {
                sb.Append(';');
                if (values.TryGetValue(def.Pid, out var v))
                    sb.Append(v.ToString("0." + new string('#', Math.Max(def.Decimals, 1)), Fr));
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    // ------------------------------------------------------------------ boucle de lecture

    private async Task RunAsync(LiveDataReader reader, CancellationToken ct)
    {
        var silentCycles = 0;
        var cycle = Stopwatch.StartNew();
        _rate = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                cycle.Restart();
                var requests = Selected.Select(p => p.Request).ToList();
                if (requests.Count == 0)
                {
                    StatusText = "Cochez au moins une mesure dans la liste.";
                    await Task.Delay(300, ct);
                    continue;
                }

                var values = await reader.ReadAsync(requests, ct);
                if (ct.IsCancellationRequested)
                    break;

                var seconds = _clock.Elapsed.TotalSeconds;
                foreach (var pid in Selected)
                {
                    if (values.TryGetValue(pid.Definition.Pid, out var v))
                        pid.Add(seconds, v);
                }

                if (values.Count > 0)
                {
                    silentCycles = 0;
                    ErrorMessage = null;
                    _history.Add((seconds, DateTime.Now, new Dictionary<byte, double>(values)));
                    TrimHistory(seconds);
                    if (_recorder is { } recorder)
                    {
                        recorder.Add(seconds, values);
                        RecordingStatus = $"● Enregistrement… {TripSummary.FormatDuration(recorder.DurationSeconds)}";
                        if (recorder.IsFull)
                            FinishRecording();
                    }
                }
                else if (++silentCycles == 5)
                {
                    ErrorMessage = "Le véhicule ne répond plus. Contact coupé ? La lecture continue d'essayer.";
                }

                if (ShowTable)
                    RefreshTable();

                // Ne pas saturer l'interface : au plus 10 actualisations par seconde.
                var elapsed = cycle.Elapsed.TotalSeconds;
                if (elapsed < MinCyclePeriod)
                    await Task.Delay(TimeSpan.FromSeconds(MinCyclePeriod - elapsed), ct);

                var period = cycle.Elapsed.TotalSeconds;
                _rate = _rate == 0 ? 1 / period : _rate * 0.8 + 0.2 / period;
                StatusText = $"{values.Count} mesure{(values.Count > 1 ? "s" : "")} reçue{(values.Count > 1 ? "s" : "")} · " +
                             $"{_rate.ToString("0.0", Fr)} actualisations/s · " +
                             (reader.MultiPidEnabled ? "requêtes groupées" : "une mesure par requête") +
                             $" · {RecordingText()}";
            }
        }
        catch (OperationCanceledException)
        {
            // Pause demandée.
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            ErrorMessage = "Lecture interrompue : " + ex.Message;
            Stop();
        }
    }

    private void TrimHistory(double now)
    {
        const double maxSeconds = 1800; // 30 minutes
        if (_history.Count > 100 && _history[0].Seconds < now - maxSeconds - 30)
            _history.RemoveAll(h => h.Seconds < now - maxSeconds);
    }

    private string RecordingText()
    {
        var total = _history.Count == 0 ? 0 : _history[^1].Seconds - _history[0].Seconds;
        var span = TimeSpan.FromSeconds(total);
        var duration = span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min {span.Seconds:00} s" : $"{span.Seconds} s";
        return $"{duration} de données";
    }

    partial void OnShowTableChanged(bool value) => RefreshTable();

    private void RefreshTable()
    {
        Table.Clear();
        if (!ShowTable || Focused is null)
            return;

        var points = Focused.Series.Points;
        if (points.Count == 0)
            return;

        var last = points[^1].Seconds;
        for (var i = points.Count - 1; i >= 0 && i >= points.Count - TableRows; i--)
        {
            var ago = last - points[i].Seconds;
            Table.Add(new LiveTableRow(
                ago < 0.05 ? "maintenant" : $"il y a {ago.ToString("0.0", Fr)} s",
                Focused.Definition.FormatWithUnit(points[i].Value)));
        }
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VehicleSession.Info))
        {
            OnPropertyChanged(nameof(IsDiesel));
            RebuildFeaturedGauges();
            return;
        }

        if (e.PropertyName != nameof(VehicleSession.Service))
            return;

        // Nouvelle connexion ou déconnexion : on repart de zéro.
        Stop();
        Available.Clear();
        Selected.Clear();
        FeaturedGauges.Clear();
        OnPropertyChanged(nameof(HasFeaturedGauges));
        Table.Clear();
        _history.Clear();
        _clock.Reset();
        _builtFor = null;
        Focused = null;
        FilterText = "";
        StatusText = ErrorMessage = null;
        OnPropertyChanged(nameof(IsDiesel));
        StartCommand.NotifyCanExecuteChanged();
    }
}
