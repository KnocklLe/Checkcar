using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using CheckCar.App.Controls;
using CheckCar.App.Services;
using CheckCar.Core.Checkup;
using CheckCar.Core.Electrical;
using CheckCar.Transport.Simulation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

/// <summary>Étapes du test guidé.</summary>
public enum ElectricalStage
{
    Intro,
    Rest,
    Crank,
    Idle,
    Loaded,
    Done,
}

/// <summary>
/// Page « Batterie et charge » : test guidé en quatre mesures (batterie au repos, démarrage,
/// alternateur au ralenti puis avec consommateurs). La tension est lue par l'adaptateur (AT RV).
/// </summary>
public sealed partial class ElectricalViewModel : ObservableObject
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Stopwatch _clock = new();
    private ElectricalMeasurements _measurements = new();
    private CancellationTokenSource? _cts;

    public ElectricalViewModel()
    {
        Carnet = new BatteryLogViewModel();
        Guide = new DrainGuideViewModel(Carnet);
    }

    public VehicleSession Session { get; } = VehicleSession.Current;

    /// <summary>Onglets « Carnet batterie » et « Analyse » (relevés au multimètre ou à l'adaptateur).</summary>
    public BatteryLogViewModel Carnet { get; }

    /// <summary>Onglet « Recherche de fuite ».</summary>
    public DrainGuideViewModel Guide { get; }

    /// <summary>Onglet affiché : 0 test guidé, 1 carnet, 2 analyse, 3 recherche de fuite.</summary>
    [ObservableProperty]
    private int _selectedTab;

    [RelayCommand]
    private void OpenCarnet() => SelectedTab = 1;

    /// <summary>Un message d'un onglet ne doit pas rester affiché dans un autre.</summary>
    partial void OnSelectedTabChanged(int value)
    {
        Carnet.StatusMessage = null;
        Carnet.ErrorMessage = null;
        Guide.StatusMessage = null;
        Guide.ErrorMessage = null;
    }

    /// <summary>Courbe de la tension depuis le début du test.</summary>
    public SeriesBuffer Series { get; } = new(1800);

    /// <summary>Résultats des étapes déjà mesurées.</summary>
    public ObservableCollection<CheckupFinding> Findings { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIntro), nameof(IsStepActive), nameof(IsDone), nameof(StepNumberText),
        nameof(StepTitle), nameof(StepInstructions), nameof(ActionLabel), nameof(DemoNote), nameof(CanSkip), nameof(ChartWindow))]
    [NotifyCanExecuteChangedFor(nameof(MeasureCommand), nameof(SkipCommand), nameof(SaveToLogCommand))]
    private ElectricalStage _stage = ElectricalStage.Intro;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSkip))]
    [NotifyCanExecuteChangedFor(nameof(MeasureCommand), nameof(SkipCommand), nameof(CancelCommand), nameof(StartTestCommand))]
    private bool _isMeasuring;

    /// <summary>Dernière tension lue (« 12,48 V »).</summary>
    [ObservableProperty]
    private string? _liveVoltage;

    /// <summary>Dernière tension numérique (alimente la jauge circulaire du test guidé).</summary>
    [ObservableProperty]
    private double? _liveVoltageValue;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>Augmente à chaque mesure : redessine la courbe.</summary>
    [ObservableProperty]
    private int _revision;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFindings))]
    [NotifyCanExecuteChangedFor(nameof(CopyCommand), nameof(SaveToLogCommand))]
    private ElectricalReport? _report;

    /// <summary>Le bilan affiché a déjà été enregistré dans le carnet.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveToLogCommand))]
    private bool _reportSaved;

    partial void OnReportChanged(ElectricalReport? value) => ReportSaved = false;

    public bool IsIntro => Stage == ElectricalStage.Intro;

    public bool IsStepActive => Stage is not (ElectricalStage.Intro or ElectricalStage.Done);

    public bool IsDone => Stage == ElectricalStage.Done;

    public bool HasFindings => Report is { Findings.Count: > 0 };

    public bool CanSkip => IsStepActive && !IsMeasuring;

    public bool HasCurve => Series.Points.Count > 0;

    /// <summary>Durée affichée par la courbe : 30 s pendant le test, tout le test à la fin (pour revoir la chute au démarrage).</summary>
    public double ChartWindow => IsDone && Series.Points.Count > 1
        ? Math.Max(30, Series.Points[^1].Seconds - Series.Points[0].Seconds + 2)
        : 30;

    public string StepNumberText => IsStepActive ? $"Étape {(int)Stage} sur 4" : "";

    public string StepTitle => Stage switch
    {
        ElectricalStage.Rest => "Batterie au repos",
        ElectricalStage.Crank => "Démarrage",
        ElectricalStage.Idle => "Alternateur au ralenti",
        ElectricalStage.Loaded => "Alternateur avec les consommateurs",
        _ => "",
    };

    public string StepInstructions => Stage switch
    {
        ElectricalStage.Rest =>
            "Moteur arrêté, coupez tout ce qui consomme : phares, radio, ventilation, chauffage. Si la voiture vient de rouler, attendez si possible quelques minutes : juste après un trajet, la batterie paraît plus chargée qu'en réalité. L'adaptateur reste alimenté même contact coupé.",
        ElectricalStage.Crank =>
            "Cliquez sur « Je démarre maintenant », puis démarrez le moteur dans les 20 secondes. CheckCar enregistre la chute de tension pendant que le démarreur tourne. Laissez ensuite le moteur tourner. "
            + "Diesel : mettez d'abord le contact et attendez que le voyant de préchauffage (spirale) s'éteigne, puis cliquez et démarrez.",
        ElectricalStage.Idle =>
            "Laissez le moteur tourner au ralenti sans rien allumer (phares, ventilation et chauffage coupés). La mesure dure 5 secondes.",
        ElectricalStage.Loaded =>
            "Moteur toujours au ralenti, allumez les feux de croisement, la ventilation à fond et le dégivrage arrière (et les sièges chauffants s'il y en a). Attendez quelques secondes, puis lancez la mesure (8 secondes).",
        _ => "",
    };

    public string ActionLabel => Stage switch
    {
        ElectricalStage.Rest => "Mesurer la batterie",
        ElectricalStage.Crank => "Je démarre maintenant",
        ElectricalStage.Idle => "Mesurer (5 s)",
        ElectricalStage.Loaded => "Mesurer (8 s)",
        _ => "",
    };

    /// <summary>Simulateur : la voiture virtuelle fait les gestes demandés à la place de l'utilisateur.</summary>
    private VirtualVehicle? DemoVehicle =>
        Session.Service?.Elm.Transport is SimulatedTransport sim ? sim.Emulator.Vehicle : null;

    public string? DemoNote => DemoVehicle is null
        ? null
        : Stage switch
        {
            ElectricalStage.Rest => "Démo : la voiture virtuelle a coupé son moteur.",
            ElectricalStage.Crank => "Démo : la voiture virtuelle démarrera toute seule.",
            ElectricalStage.Loaded => "Démo : la voiture virtuelle allumera ses consommateurs pendant la mesure.",
            _ => null,
        };

    public void OnNavigatedTo()
    {
        OnPropertyChanged(nameof(DemoNote));
        Carnet.OnNavigatedTo();

        // Sans adaptateur, le test guidé ne peut rien mesurer : on ouvre le carnet (relevés au multimètre).
        if (!Session.IsConnected && SelectedTab == 0 && Stage == ElectricalStage.Intro)
            SelectedTab = 1;
    }

    private bool CanStart() => !IsMeasuring;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void StartTest()
    {
        _measurements = new ElectricalMeasurements();
        Report = null;
        Findings.Clear();
        Series.Clear();
        Revision++;
        OnPropertyChanged(nameof(HasCurve));
        LiveVoltage = null;
        LiveVoltageValue = null;
        StatusMessage = null;
        ErrorMessage = null;
        _clock.Restart();
        DemoVehicle?.StopEngine();
        Stage = ElectricalStage.Rest;
    }

    private bool CanMeasure() => IsStepActive && !IsMeasuring;

    [RelayCommand(CanExecute = nameof(CanMeasure))]
    private async Task MeasureAsync()
    {
        if (Session.Service is not { } service)
        {
            ErrorMessage = "Connectez-vous d'abord au véhicule (page Connexion).";
            return;
        }

        ErrorMessage = null;
        StatusMessage = null;
        IsMeasuring = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var runner = new ElectricalTestRunner(service.Elm.ReadBatteryVoltageAsync);
        var demo = DemoVehicle;
        if (!_clock.IsRunning)
            _clock.Start();

        try
        {
            using var reservation = Session.Reserve("Test de la batterie");
            switch (Stage)
            {
                case ElectricalStage.Rest:
                {
                    var rest = await runner.MeasureSteadyAsync(TimeSpan.FromSeconds(3), OnSample, ct);
                    if (rest is null)
                    {
                        ErrorMessage = NoVoltageMessage;
                        return;
                    }

                    if (rest.Average >= ElectricalAnalyzer.EngineRunningVolts)
                    {
                        StatusMessage = $"La tension ({Volts(rest.Average)}) est celle d'un moteur qui tourne. Coupez le moteur, puis mesurez de nouveau.";
                        return;
                    }

                    Record(_measurements with { Rest = rest });
                    break;
                }

                case ElectricalStage.Crank:
                {
                    StatusMessage = "Démarrez le moteur maintenant…";
                    if (demo is not null)
                        _ = DemoStartAsync(demo, ct);
                    var crank = await runner.MeasureCrankingAsync(_measurements.Rest?.Average, OnSample, ct);
                    StatusMessage = null;
                    switch (crank.Outcome)
                    {
                        case CrankOutcome.AlreadyRunning:
                            StatusMessage = "Le moteur tournait déjà. Coupez-le, puis cliquez de nouveau sur « Je démarre maintenant » avant de démarrer.";
                            return;
                        case CrankOutcome.NoStart:
                            StatusMessage = "Aucun démarrage détecté en 20 secondes. Recommencez, ou passez cette étape.";
                            return;
                        case CrankOutcome.Interrupted:
                            StatusMessage = "L'adaptateur a cessé de répondre pendant le démarrage. S'il ne répond plus aux étapes suivantes, reconnectez-vous (page Connexion) puis revenez ici : les mesures déjà faites sont gardées.";
                            break;
                    }

                    Record(_measurements with { Crank = crank });
                    break;
                }

                case ElectricalStage.Idle:
                {
                    if (demo is { EngineRunning: false, IsCranking: false })
                        demo.EngineRunning = true;
                    var idle = await runner.MeasureSteadyAsync(TimeSpan.FromSeconds(5), OnSample, ct);
                    if (idle is null)
                    {
                        ErrorMessage = NoVoltageMessage;
                        return;
                    }

                    Record(_measurements with { Idle = idle });
                    break;
                }

                case ElectricalStage.Loaded:
                {
                    if (demo is not null)
                    {
                        if (!demo.EngineRunning && !demo.IsCranking)
                            demo.EngineRunning = true;
                        demo.ElectricalLoadOn = true;
                    }

                    SteadyMeasurement? loaded;
                    try
                    {
                        loaded = await runner.MeasureSteadyAsync(TimeSpan.FromSeconds(8), OnSample, ct);
                    }
                    finally
                    {
                        if (demo is not null)
                            demo.ElectricalLoadOn = false;
                    }

                    if (loaded is null)
                    {
                        ErrorMessage = NoVoltageMessage;
                        return;
                    }

                    Record(_measurements with { Loaded = loaded });
                    break;
                }
            }

            NextStage();
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Mesure annulée.";
        }
        finally
        {
            IsMeasuring = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private const string NoVoltageMessage =
        "L'adaptateur ne donne pas la tension. S'il s'est éteint, reconnectez-vous (page Connexion) puis revenez ici : les mesures déjà faites sont gardées.";

    private static async Task DemoStartAsync(VirtualVehicle demo, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
            demo.StartEngine();
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand(CanExecute = nameof(CanSkipStep))]
    private void Skip()
    {
        StatusMessage = null;
        ErrorMessage = null;
        NextStage();
    }

    private bool CanSkipStep() => CanSkip;

    private bool CanCancel() => IsMeasuring;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _cts?.Cancel();

    private bool CanCopy() => Report is { IsEmpty: false };

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void Copy()
    {
        if (Report is null)
            return;
        var vin = Session.Info?.Vin;
        var vehicle = vin is null ? null : $"Véhicule : {vin.Vin}" + (vin.Manufacturer is null ? "" : $" ({vin.Manufacturer})");
        Clipboard.SetText(Report.ToText(vehicle));
        StatusMessage = "Bilan copié : vous pouvez le coller dans un message ou un document.";
    }

    private bool CanSaveToLog() => Report is { IsEmpty: false } && IsDone && !ReportSaved;

    [RelayCommand(CanExecute = nameof(CanSaveToLog))]
    private void SaveToLog()
    {
        if (Report is null)
            return;
        Carnet.AddCheck(ChargingCheck.FromReport(Report, DateTimeOffset.Now));
        ReportSaved = true;
        StatusMessage = $"Bilan enregistré dans le carnet « {Carnet.Selected?.Title} » : l'onglet « Analyse » en tient compte.";
    }

    private void NextStage()
    {
        Stage = Stage == ElectricalStage.Done ? ElectricalStage.Done : Stage + 1;
        if (Stage != ElectricalStage.Done)
            return;

        // Démo : la voiture repart comme après un vrai test (moteur tournant).
        if (DemoVehicle is { EngineRunning: false, IsCranking: false } demo)
            demo.EngineRunning = true;
        Report = ElectricalAnalyzer.Analyze(_measurements);
    }

    private void Record(ElectricalMeasurements measurements)
    {
        _measurements = measurements;
        Report = ElectricalAnalyzer.Analyze(measurements);
        Findings.Clear();
        foreach (var f in Report.Findings)
            Findings.Add(f);
    }

    /// <summary>Appelé par le test (autre fil) à chaque tension lue.</summary>
    private void OnSample(VoltageSample sample)
    {
        var t = _clock.Elapsed.TotalSeconds;
        _dispatcher.InvokeAsync(() =>
        {
            Series.Add(t, sample.Volts);
            LiveVoltage = Volts(sample.Volts);
            LiveVoltageValue = sample.Volts;
            Revision++;
            OnPropertyChanged(nameof(HasCurve));
        });
    }

    private static string Volts(double v) => v.ToString("0.0#", Fr) + " V";
}
