using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using CheckCar.App.Services;
using CheckCar.Core.Checkup;
using CheckCar.Core.Dtc;
using CheckCar.Core.Obd;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

/// <summary>Une étape du check-up dans la liste d'avancement.</summary>
public sealed partial class CheckupStepRow(CheckupStep step) : ObservableObject
{
    public CheckupStep Step => step;

    public string Title => CheckupProgress.Title(step);

    [ObservableProperty]
    private CheckupStepState _state;

    [ObservableProperty]
    private string? _detail;

    public void Reset()
    {
        State = CheckupStepState.Pending;
        Detail = null;
    }
}

/// <summary>
/// Page « Check-up et rapport » : lit tout le véhicule en un clic, affiche le bilan,
/// l'enregistre dans l'historique et l'exporte en PDF.
/// </summary>
public sealed partial class CheckupViewModel : ObservableObject
{
    private readonly VehicleSession _session = VehicleSession.Current;
    private readonly CheckupHistory _history = new();
    private CancellationTokenSource? _cts;

    public CheckupViewModel()
    {
        _session.PropertyChanged += OnSessionChanged;
    }

    /// <summary>Étapes affichées (celle du contrôle d'achat seulement en mode achat).</summary>
    public ObservableCollection<CheckupStepRow> Steps { get; } =
        new(Enum.GetValues<CheckupStep>().Where(s => s != CheckupStep.Purchase).Select(s => new CheckupStepRow(s)));

    /// <summary>Contrôle avant achat d'occasion (au lieu du check-up classique).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OdometerLabel), nameof(RunLabel), nameof(CanChooseScan))]
    private bool _purchaseMode;

    public string OdometerLabel => PurchaseMode ? "Kilométrage affiché au compteur (km) — important" : "Kilométrage (km)";

    public string RunLabel => PurchaseMode ? "Lancer le contrôle avant achat" : "Lancer le check-up";

    partial void OnPurchaseModeChanged(bool value)
    {
        if (value)
            ScanAllEcus = true;
        Steps.Clear();
        foreach (var step in Enum.GetValues<CheckupStep>().Where(s => value || s != CheckupStep.Purchase))
            Steps.Add(new CheckupStepRow(step));
    }

    [ObservableProperty]
    private string _plate = "";

    [ObservableProperty]
    private string _odometerText = "";

    [ObservableProperty]
    private string _notes = "";

    [ObservableProperty]
    private string? _odometerError;

    /// <summary>Lire aussi l'ABS, les airbags, l'habitacle… (scan rapide des calculateurs en CAN).</summary>
    [ObservableProperty]
    private bool _scanAllEcus = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(CancelCommand), nameof(ExportPdfCommand))]
    [NotifyPropertyChangedFor(nameof(CanChooseScan))]
    private bool _isRunning;

    /// <summary>La case « autres calculateurs » est modifiable (en contrôle d'achat, le scan est obligatoire).</summary>
    public bool CanChooseScan => !IsRunning && !PurchaseMode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportPdfCommand))]
    private bool _isExporting;

    [ObservableProperty]
    private bool _hasStarted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSummary))]
    [NotifyCanExecuteChangedFor(nameof(ExportPdfCommand))]
    private ReportSummary? _summary;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _vehicleText;

    public bool HasSummary => Summary is not null;

    public void OnNavigatedTo() => UpdateVehicleText();

    partial void OnOdometerTextChanged(string value) => OdometerError = null;

    private bool CanRun() => _session.IsVehicleConnected && !IsRunning;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        var service = _session.Service;
        var info = _session.Info;
        if (service is null || info is null)
            return;

        if (!CheckupInput.TryParseOdometer(OdometerText, out var km))
        {
            OdometerError = "Kilométrage non valide : saisissez un nombre (ex. 84250) ou laissez vide.";
            return;
        }

        var input = new CheckupInput(
            string.IsNullOrWhiteSpace(Plate) ? null : Plate.Trim().ToUpperInvariant(),
            km,
            string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim());

        foreach (var step in Steps)
            step.Reset();
        Summary = null;
        ErrorMessage = null;
        StatusMessage = "Check-up en cours… Laissez le contact mis (moteur tournant si possible).";
        HasStarted = true;
        IsRunning = true;
        _cts = new CancellationTokenSource();

        // Les avancements arrivent sur le fil de l'interface (Progress capture le contexte).
        var progress = new Progress<CheckupProgress>(p =>
        {
            if (Steps.FirstOrDefault(s => s.Step == p.Step) is not { } row)
                return;
            row.State = p.State;
            row.Detail = p.Detail;
        });

        try
        {
            CheckupReport report;
            using (_session.Reserve(PurchaseMode ? "Contrôle avant achat" : "Check-up"))
            {
                var runner = new CheckupRunner(service, info) { ScanAllEcus = ScanAllEcus, PurchaseCheck = PurchaseMode };
                report = await runner.RunAsync(input, progress, _cts.Token);
            }

            Summary = new ReportSummary(report);

            var incomplete = report.Errors.Count;
            StatusMessage = $"{(report.Purchase is null ? "Check-up" : "Contrôle avant achat")} terminé à {report.Date:HH'h'mm}" +
                            (incomplete == 0 ? "." : $", {Plural(incomplete, "étape n'a pas pu être lue", "étapes n'ont pas pu être lues")}.");

            string? savedPath = null;
            try
            {
                savedPath = await Task.Run(() => _history.Save(report));
                StatusMessage += " Enregistré dans l'historique.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ErrorMessage = "Le check-up n'a pas pu être enregistré dans l'historique : " + ex.Message;
            }

            // Comparaison d'office avec la référence « bon état » et le check-up précédent du même véhicule.
            try
            {
                var comparisons = await Task.Run(() =>
                    CheckupComparer.Automatic(report, savedPath, _history.List(), new CheckupReferenceStore()));
                if (comparisons.Count > 0)
                    Summary = new ReportSummary(report) { Comparisons = comparisons.Select(c => new ComparisonSummary(c)).ToList() };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // L'historique est illisible : le bilan reste affiché sans comparaison.
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Check-up annulé.";
            foreach (var step in Steps.Where(s => s.State == CheckupStepState.Running))
            {
                step.State = CheckupStepState.Failed;
                step.Detail = "annulé";
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObdCommunicationException or TimeoutException)
        {
            StatusMessage = null;
            ErrorMessage = "Check-up interrompu : " + ex.Message;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Cancel() => _cts?.Cancel();

    private bool CanExport() => Summary is not null && !IsRunning && !IsExporting;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportPdfAsync()
    {
        if (Summary is null)
            return;

        IsExporting = true;
        ErrorMessage = null;
        try
        {
            var path = await ReportExport.ExportPdfAsync(Summary.Report);
            if (path is not null)
                StatusMessage = $"Rapport PDF enregistré : {path}";
        }
        catch (IOException ex)
        {
            ErrorMessage = "Le PDF n'a pas pu être enregistré (est-il ouvert dans un autre programme ?) : " + ex.Message;
        }
        finally
        {
            IsExporting = false;
        }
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
        if (e.PropertyName != nameof(VehicleSession.Service))
            return;

        // Autre connexion, sans doute un autre véhicule : on repart de zéro.
        if (_session.IsVehicleConnected && !IsRunning)
        {
            Summary = null;
            HasStarted = false;
            Plate = OdometerText = Notes = "";
            ErrorMessage = StatusMessage = null;
            foreach (var step in Steps)
                step.Reset();
        }

        UpdateVehicleText();
        RunCommand.NotifyCanExecuteChanged();
    }

    private static string Plural(int n, string singular, string plural) =>
        $"{n} {(n > 1 ? plural : singular)}";
}
