using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using CheckCar.App.Services;
using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

/// <summary>Une ligne de la liste des codes défaut.</summary>
public sealed class DtcRow(DtcEntry entry)
{
    public DtcEntry Entry { get; } = entry;

    public string Code => Entry.Code;

    public string Description => Entry.Info.Description;

    public string Category => Entry.Info.Category;

    public string EcuText => $"{Entry.EcuName} ({Entry.EcuId})";

    public bool IsStored => Entry.Status.HasFlag(DtcStatus.Stored);

    public bool IsPending => Entry.Status.HasFlag(DtcStatus.Pending);

    public bool IsPermanent => Entry.Status.HasFlag(DtcStatus.Permanent);

    public bool IsManufacturerSpecific => Entry.Info.IsManufacturerSpecific;

    public DtcSeverity Severity => Entry.Info.Severity;

    public string SeverityText => "Gravité " + DtcDatabase.SeverityLabel(Severity).ToLowerInvariant()
                                  + " · " + DtcDatabase.SeverityAdvice(Severity);

    /// <summary>Fiche d'aide : causes probables, vérifications, conduite, ordre de prix.</summary>
    public DtcHelp Help { get; } = DtcHelpDatabase.Find(entry.Code);
}

public sealed partial class DtcViewModel : ObservableObject
{
    private readonly VehicleSession _session = VehicleSession.Current;
    private readonly Func<string, string, bool> _confirm;

    public DtcViewModel()
        : this(AskUser)
    {
    }

    public DtcViewModel(Func<string, string, bool> confirm)
    {
        _confirm = confirm;
        _session.PropertyChanged += OnSessionChanged;
    }

    public ObservableCollection<DtcRow> Codes { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReadCommand), nameof(ClearCommand), nameof(CopyCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearCommand), nameof(CopyCommand))]
    [NotifyPropertyChangedFor(nameof(HasNoCodes), nameof(HasCodes))]
    private bool _hasRead;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _successMessage;

    [ObservableProperty]
    private string? _summary;

    [ObservableProperty]
    private string? _vehicleText;

    [ObservableProperty]
    private bool _milOn;

    [ObservableProperty]
    private string? _milText;

    [ObservableProperty]
    private string? _permanentNote;

    /// <summary>Demande d'ouverture de la page « Tous les calculateurs ».</summary>
    public event Action? ShowEcusRequested;

    [RelayCommand]
    private void ShowEcus() => ShowEcusRequested?.Invoke();

    public bool HasNoCodes => HasRead && Codes.Count == 0;

    public bool HasCodes => HasRead && Codes.Count > 0;

    /// <summary>À l'ouverture de la page : lecture automatique si pas encore faite pour cette connexion.</summary>
    public void OnNavigatedTo()
    {
        UpdateVehicleText();
        if (!HasRead && ReadCommand.CanExecute(null))
            ReadCommand.Execute(null);
    }

    private bool CanRead() => _session.IsVehicleConnected && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task ReadAsync()
    {
        var service = _session.Service;
        if (service is null)
            return;

        IsBusy = true;
        ErrorMessage = null;
        SuccessMessage = null;
        StatusMessage = "Lecture des codes défaut…";
        try
        {
            var result = await service.ReadDtcsAsync();
            Show(result);
            _session.UpdateStatus(result.Status);
            StatusMessage = $"Lecture effectuée à {DateTime.Now:HH:mm:ss}.";
        }
        catch (Exception ex) when (ex is ObdCommunicationException or IOException or InvalidOperationException)
        {
            ErrorMessage = ex.Message;
            StatusMessage = null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanClear() => _session.IsVehicleConnected && !IsBusy && HasRead;

    [RelayCommand(CanExecute = nameof(CanClear))]
    private async Task ClearAsync()
    {
        var service = _session.Service;
        if (service is null)
            return;

        const string message =
            "Effacer les codes défaut de tous les calculateurs ?\n\n" +
            "• Faites-le moteur arrêté, contact mis.\n" +
            "• Les données figées et les tests antipollution sont aussi remis à zéro : le véhicule " +
            "peut être refusé au contrôle technique tant qu'il n'a pas roulé assez pour refaire ces tests.\n" +
            "• Si la panne n'est pas réparée, le code reviendra.\n" +
            "• Les codes permanents ne s'effacent pas avec un outil : ils disparaissent quand le véhicule a revalidé le test.";

        if (!_confirm(message, "Effacer les codes défaut"))
            return;

        IsBusy = true;
        ErrorMessage = null;
        SuccessMessage = null;
        StatusMessage = "Effacement en cours…";
        try
        {
            var result = await service.ClearDtcsAsync();
            if (result.AcceptedBy.Count > 0)
                _session.NotifyCodesCleared();
            if (result.Success)
                SuccessMessage = result.Message;
            else
                ErrorMessage = result.Message;

            // Relecture pour montrer ce qui reste (codes permanents, codes revenus immédiatement…).
            StatusMessage = "Relecture des codes…";
            var after = await service.ReadDtcsAsync();
            Show(after);
            _session.UpdateStatus(after.Status);
            StatusMessage = $"Relecture effectuée à {DateTime.Now:HH:mm:ss}.";
        }
        catch (Exception ex) when (ex is ObdCommunicationException or IOException or InvalidOperationException)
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
        var sb = new StringBuilder();
        sb.AppendLine($"CheckCar – codes défaut – {DateTime.Now:dd/MM/yyyy HH:mm}");
        if (VehicleText is not null)
            sb.AppendLine(VehicleText);
        sb.AppendLine(Summary);
        sb.AppendLine();
        foreach (var row in Codes)
        {
            var statuses = new List<string>();
            if (row.IsStored) statuses.Add("confirmé");
            if (row.IsPending) statuses.Add("en attente");
            if (row.IsPermanent) statuses.Add("permanent");
            sb.AppendLine($"{row.Code}  [{string.Join(", ", statuses)}]  {row.Description}");
            sb.AppendLine($"       {row.EcuText} · {row.Category} · gravité {DtcDatabase.SeverityLabel(row.Severity).ToLowerInvariant()}");
        }

        Clipboard.SetText(sb.ToString());
        StatusMessage = "Liste copiée dans le presse-papiers.";
    }

    private void Show(DtcReadResult result)
    {
        Codes.Clear();
        foreach (var entry in result.Codes)
            Codes.Add(new DtcRow(entry));

        var stored = result.CountWith(DtcStatus.Stored);
        var pending = result.CountWith(DtcStatus.Pending);
        var permanent = result.CountWith(DtcStatus.Permanent);

        Summary = result.Codes.Count == 0
            ? "Aucun code défaut."
            : $"{Plural(result.Codes.Count, "code trouvé", "codes trouvés")} : " +
              $"{Plural(stored, "confirmé", "confirmés")}, " +
              $"{Plural(pending, "en attente", "en attente")}, " +
              $"{Plural(permanent, "permanent", "permanents")}.";

        PermanentNote = result.PermanentSupported
            ? null
            : "Ce véhicule ne gère pas les codes permanents (normal avant 2010 environ).";

        if (result.Status is { } status)
        {
            MilOn = status.MilOn;
            MilText = status.MilOn ? "Voyant moteur allumé" : "Voyant moteur éteint";
        }
        else
        {
            MilOn = false;
            MilText = null;
        }

        HasRead = true;
        OnPropertyChanged(nameof(HasNoCodes));
        OnPropertyChanged(nameof(HasCodes));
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

        // Nouvelle connexion ou déconnexion : les codes affichés ne sont plus valables.
        Codes.Clear();
        HasRead = false;
        Summary = MilText = PermanentNote = ErrorMessage = SuccessMessage = StatusMessage = null;
        MilOn = false;
        UpdateVehicleText();
        ReadCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
    }

    private static string Plural(int n, string singular, string plural) =>
        $"{n} {(n > 1 ? plural : singular)}";

    private static bool AskUser(string message, string title) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
        == MessageBoxResult.Yes;
}
