using System.IO;
using System.Windows;
using CheckCar.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

/// <summary>Mises à jour : réglage de l'adresse, vérification (au démarrage ou à la demande), installation.</summary>
public sealed partial class UpdatesViewModel : ObservableObject
{
    private readonly UpdateService _service = new();
    private UpdateCheck? _last;

    public UpdatesViewModel()
    {
        _sourceInput = _service.Settings.Source ?? "";
        _checkAtStartup = _service.Settings.CheckAtStartup;
    }

    /// <summary>Adresse saisie dans la fenêtre de réglage.</summary>
    [ObservableProperty]
    private string _sourceInput;

    [ObservableProperty]
    private bool _checkAtStartup;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(InstallCommand), nameof(SaveCommand))]
    private bool _isWorking;

    [ObservableProperty]
    private string? _statusText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallLabel), nameof(BannerText))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private string? _availableVersion;

    /// <summary>Une nouvelle version attend d'être installée (bandeau en haut de la fenêtre).</summary>
    [ObservableProperty]
    private bool _hasUpdate;

    public string InstallLabel => $"Installer la version {AvailableVersion} et redémarrer";

    public string BannerText => $"🔄  CheckCar {AvailableVersion} est disponible.";

    public string? BuiltInText => UpdateService.BuiltInSource is { } s
        ? $"Adresse intégrée à cette version : {s} (laissez le champ vide pour l'utiliser)."
        : null;

    /// <summary>Au démarrage : vérification discrète si une adresse est réglée.</summary>
    public async Task CheckAtStartupAsync()
    {
        if (!_service.Settings.CheckAtStartup || _service.EffectiveSource is null)
            return;
        await CheckAsync();
    }

    private bool CanWork() => !IsWorking;

    [RelayCommand(CanExecute = nameof(CanWork))]
    private async Task CheckAsync()
    {
        IsWorking = true;
        StatusText = "Recherche d'une nouvelle version…";
        try
        {
            _last = await _service.CheckAsync();
            StatusText = _last.Message;
            AvailableVersion = _last.Version;
            HasUpdate = _last.State == UpdateState.Available;
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanWork))]
    private async Task SaveAsync()
    {
        if (UpdateService.Validate(SourceInput) is { } error)
        {
            StatusText = error;
            return;
        }

        try
        {
            _service.Save(new UpdateSettings
            {
                Source = string.IsNullOrWhiteSpace(SourceInput) ? null : SourceInput.Trim(),
                CheckAtStartup = CheckAtStartup,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = "Impossible d'enregistrer le réglage : " + ex.Message;
            return;
        }

        if (_service.EffectiveSource is null)
        {
            HasUpdate = false;
            AvailableVersion = null;
            StatusText = "Réglage enregistré. Aucune adresse : CheckCar ne cherchera pas de mise à jour.";
            return;
        }

        await CheckAsync();
    }

    private bool CanInstall() => !IsWorking && AvailableVersion is not null;

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        if (_last is not { State: UpdateState.Available } check)
            return;

        if (VehicleSession.Current.IsBusy)
        {
            StatusText = $"{VehicleSession.Current.BusyWith} en cours : attendez la fin avant d'installer la mise à jour.";
            return;
        }

        IsWorking = true;
        try
        {
            StatusText = "Téléchargement… 0 %";
            await _service.DownloadAndRestartAsync(check, p =>
                Application.Current.Dispatcher.Invoke(() => StatusText = $"Téléchargement… {p} %"));
        }
        catch (Exception ex)
        {
            StatusText = "Mise à jour impossible : " + ex.Message;
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var window = new Views.UpdateSettingsWindow
        {
            DataContext = this,
            Owner = Application.Current.MainWindow,
        };
        window.ShowDialog();
    }
}
