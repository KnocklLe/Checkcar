using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using CheckCar.App.Services;
using CheckCar.Core.Checkup;
using CheckCar.Core.Dtc;
using CheckCar.Core.Uds;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

/// <summary>Un code défaut d'un calculateur, prêt à afficher.</summary>
public sealed class EcuCodeRow(EcuDtc dtc, EcuKind kind)
{
    public string Code => dtc.FullCode;

    public string Description => dtc.Info.Description;

    /// <summary>« Circuit intermittent · mémorisé, plus présent ».</summary>
    public string DetailText => dtc.FaultTypeText is { } ftb ? $"{ftb} · {dtc.StatusText}" : dtc.StatusText;

    public bool IsActive => dtc.IsActive;

    public DtcSeverity Severity => dtc.SeverityIn(kind);

    public string SeverityText => "Gravité " + DtcDatabase.SeverityLabel(Severity).ToLowerInvariant();

    public DtcHelp Help { get; } = DtcHelpDatabase.Find(dtc.Code);
}

/// <summary>Une carte « calculateur » : nom, identification, codes défaut, message après effacement.</summary>
public sealed class EcuCard
{
    public EcuCard(EcuReport report, string? message = null, bool messageIsError = false)
    {
        Report = report;
        Codes = report.Dtcs.Select(d => new EcuCodeRow(d, report.Kind)).ToList();
        Message = message;
        MessageIsError = messageIsError;
    }

    public EcuReport Report { get; }

    public IReadOnlyList<EcuCodeRow> Codes { get; }

    public string Name => Report.Name;

    /// <summary>« Freinage (ABS / ESP) · nom probable ».</summary>
    public string KindText => Report.Kind.Label() + (Report.NameFromAddress ? " · nom probable (d'après l'adresse)" : "");

    /// <summary>« 740 → 760 · UDS · réf. 476600123R · logiciel MK100 2.1 ».</summary>
    public string IdentityText => string.Join(" · ", new[]
    {
        Report.Address.Display,
        !Report.DtcsRead ? null : Report.Protocol == DiagProtocol.Uds ? "UDS" : "KWP2000",
        Report.PartNumber is null ? null : "réf. " + Report.PartNumber,
        Report.SoftwareVersion is null ? null : "logiciel " + Report.SoftwareVersion,
    }.Where(s => s is not null));

    public bool HasCodes => Codes.Count > 0;

    public bool HasNoCodes => Report.DtcsRead && Codes.Count == 0;

    public string StateText => !Report.DtcsRead ? "Codes non lus"
        : Codes.Count == 0 ? "Aucun code"
        : Codes.Count == 1 ? "1 code" : $"{Codes.Count} codes";

    /// <summary>Couleur de la carte : rouge si défaut grave présent ou confirmé, orange si défaut actuel, gris sinon.</summary>
    public FindingLevel Level
    {
        get
        {
            if (!Report.DtcsRead)
                return FindingLevel.Info;
            var current = Report.Dtcs.Where(d => d.IsActive || d.IsConfirmed).ToList();
            return current.Any(d => d.SeverityIn(Report.Kind) == DtcSeverity.High) ? FindingLevel.Danger
                : current.Count > 0 ? FindingLevel.Warning
                : Codes.Count > 0 ? FindingLevel.Info
                : FindingLevel.Ok;
        }
    }

    public string? Error => Report.Error;

    /// <summary>Le moteur et la boîte s'effacent depuis la page « Codes défaut » (effacement OBD, autotests remis à zéro).</summary>
    public bool CanClear => HasCodes && !Report.Address.IsObdAddress;

    public string? ObdNote => HasCodes && Report.Address.IsObdAddress
        ? "Ces codes sont aussi visibles et effaçables depuis la page « Codes défaut »."
        : null;

    public string? Message { get; }

    public bool MessageIsError { get; }
}

/// <summary>
/// Page « Tous les calculateurs » : recherche les calculateurs du véhicule (ABS, airbags, habitacle…),
/// lit leurs codes défaut et permet de les effacer un par un.
/// </summary>
public sealed partial class EcuScanViewModel : ObservableObject
{
    private readonly VehicleSession _session = VehicleSession.Current;
    private readonly Func<string, string, bool> _confirm;
    private CancellationTokenSource? _cts;

    public EcuScanViewModel()
        : this(AskUser)
    {
    }

    public EcuScanViewModel(Func<string, string, bool> confirm)
    {
        _confirm = confirm;
        _session.PropertyChanged += OnSessionChanged;
    }

    public ObservableCollection<EcuCard> Ecus { get; } = [];

    [ObservableProperty]
    private bool _deepScan;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(CancelCommand), nameof(ClearCommand), nameof(CopyCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoEcus))]
    [NotifyCanExecuteChangedFor(nameof(CopyCommand))]
    private bool _hasScanned;

    [ObservableProperty]
    private bool _progressIndeterminate = true;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private double _progressMaximum = 1;

    [ObservableProperty]
    private string? _progressText;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _summary;

    [ObservableProperty]
    private string? _emptyMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    private string? _unsupportedMessage;

    [ObservableProperty]
    private string? _vehicleText;

    public bool HasNoEcus => HasScanned && Ecus.Count == 0;

    public void OnNavigatedTo()
    {
        UpdateVehicleText();
        UnsupportedMessage = _session.Service is { } service ? new EcuScanner(service.Elm).Unsupported() : null;
    }

    private EcuScanner? CreateScanner() =>
        _session.Service is { } service ? new EcuScanner(service.Elm, _session.Info?.Vin?.Manufacturer) : null;

    private bool CanScan() => _session.IsVehicleConnected && !IsBusy && UnsupportedMessage is null;

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        var scanner = CreateScanner();
        if (scanner is null)
            return;

        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        ProgressIndeterminate = true;
        ProgressText = "Préparation de l'adaptateur…";
        _cts = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();

        var progress = new Progress<EcuScanProgress>(p =>
        {
            ProgressIndeterminate = false;
            ProgressMaximum = Math.Max(1, p.Total);
            ProgressValue = p.Done;
            ProgressText = p.Phase == EcuScanPhase.Searching
                ? $"Recherche des calculateurs… {p.Current} ({Math.Min(p.Done + 1, p.Total)}/{p.Total}) · " +
                  Plural(p.Found, "calculateur trouvé", "calculateurs trouvés")
                : p.Done < p.Total
                    ? $"Lecture des codes défaut : calculateur {p.Done + 1} sur {p.Total} ({p.Current})…"
                    : "Lecture terminée.";
        });

        try
        {
            using var _ = _session.Reserve(DeepScan ? "Recherche approfondie des calculateurs" : "Recherche des calculateurs");
            var result = await scanner.ScanAsync(DeepScan, progress, _cts.Token);
            if (!result.Available)
            {
                UnsupportedMessage = result.Message;
                return;
            }

            Ecus.Clear();
            foreach (var ecu in result.Ecus)
                Ecus.Add(new EcuCard(ecu));
            EmptyMessage = result.Message;
            HasScanned = true;
            OnPropertyChanged(nameof(HasNoEcus));
            UpdateSummary();
            StatusMessage = $"{(result.Deep ? "Recherche approfondie" : "Recherche")} terminée à {DateTime.Now:HH:mm:ss} " +
                            $"({clock.Elapsed.TotalSeconds:0} s).";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Recherche annulée. L'adaptateur est revenu en mode OBD normal.";
        }
        catch (Exception ex) when (ex is ObdCommunicationException or IOException or InvalidOperationException or TimeoutException)
        {
            ErrorMessage = "Recherche interrompue : " + ex.Message;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            ProgressText = null;
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => _cts?.Cancel();

    private bool CanClear(EcuCard? card) => card is { CanClear: true } && _session.IsVehicleConnected && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanClear))]
    private async Task ClearAsync(EcuCard? card)
    {
        var scanner = CreateScanner();
        if (card is null || scanner is null)
            return;

        var message =
            $"Effacer les codes défaut du calculateur « {card.Name} » ?\n\n" +
            "• Faites-le moteur arrêté, contact mis.\n" +
            "• Seul ce calculateur est concerné.\n" +
            "• Si la panne n'est pas réparée, le code reviendra (parfois tout de suite).";
        message += card.Report.Kind switch
        {
            EcuKind.Airbag =>
                "\n\n⚠ Airbags : n'effacez qu'une fois la cause réparée. Si le voyant airbag reste allumé, " +
                "les airbags peuvent ne pas se déclencher en cas de choc : faites contrôler le système.",
            EcuKind.Brakes or EcuKind.Steering =>
                "\n\n⚠ Système de sécurité : si le voyant reste allumé après l'effacement, faites contrôler le véhicule avant de rouler.",
            _ => "",
        };

        if (!_confirm(message, "Effacer les codes d'un calculateur"))
            return;

        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        ProgressIndeterminate = true;
        ProgressText = $"Effacement des codes : {card.Name}…";
        try
        {
            using var _ = _session.Reserve("Effacement des codes d'un calculateur");
            var cleared = await scanner.ClearAsync(card.Report);
            ProgressText = "Relecture du calculateur…";
            var after = await scanner.RereadAsync(card.Report.Address);
            var index = Ecus.IndexOf(card);
            if (index >= 0)
                Ecus[index] = new EcuCard(after, cleared.Message, !cleared.Success);
            UpdateSummary();
        }
        catch (Exception ex) when (ex is ObdCommunicationException or IOException or InvalidOperationException or TimeoutException)
        {
            ErrorMessage = "Effacement interrompu : " + ex.Message;
        }
        finally
        {
            ProgressText = null;
            IsBusy = false;
        }
    }

    private bool CanCopy() => HasScanned && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void Copy()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CheckCar – tous les calculateurs – {DateTime.Now:dd/MM/yyyy HH:mm}");
        if (VehicleText is not null)
            sb.AppendLine(VehicleText);
        sb.AppendLine(Summary);
        foreach (var card in Ecus)
        {
            sb.AppendLine();
            sb.AppendLine($"{card.Name}  [{card.IdentityText}]");
            if (card.Error is not null)
                sb.AppendLine($"    {card.Error}");
            else if (card.Codes.Count == 0)
                sb.AppendLine("    aucun code défaut");
            foreach (var code in card.Codes)
                sb.AppendLine($"    {code.Code}  {code.Description}  ({code.DetailText})");
        }

        Clipboard.SetText(sb.ToString());
        StatusMessage = "Rapport copié dans le presse-papiers.";
    }

    private void UpdateSummary()
    {
        if (Ecus.Count == 0)
        {
            Summary = "Aucun calculateur n'a répondu.";
            return;
        }

        var withCodes = Ecus.Count(e => e.HasCodes);
        var codes = Ecus.Sum(e => e.Codes.Count);
        Summary = Plural(Ecus.Count, "calculateur a répondu", "calculateurs ont répondu") + " · " +
                  (withCodes == 0
                      ? "aucun code défaut"
                      : $"{Plural(withCodes, "avec des codes défaut", "avec des codes défaut")} ({Plural(codes, "code", "codes")})");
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

        // Nouvelle connexion ou déconnexion : les résultats affichés ne sont plus valables.
        Ecus.Clear();
        HasScanned = false;
        Summary = StatusMessage = ErrorMessage = EmptyMessage = UnsupportedMessage = null;
        UpdateVehicleText();
        ScanCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
    }

    private static string Plural(int n, string singular, string plural) =>
        $"{n} {(n > 1 ? plural : singular)}";

    private static bool AskUser(string message, string title) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
        == MessageBoxResult.Yes;
}
