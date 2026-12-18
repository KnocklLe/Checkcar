using System.ComponentModel;
using System.Globalization;
using CheckCar.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

public enum AppPage
{
    Connection,
    Dtc,
    Ecus,
    Live,
    Emissions,
    Electrical,
    Checkup,
    Trips,
    History,
    Home,
}

/// <summary>Fenêtre principale : menu latéral et page affichée.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public MainViewModel()
    {
        Nav = new NavAvailability(this);
        Home.NavigateRequested += page =>
        {
            if (CanOpen(page))
                CurrentPage = page;
        };
        Connection.ShowDtcRequested += () => CurrentPage = AppPage.Dtc;
        Connection.DisconnectCommand.CanExecuteChanged += (_, _) => DisconnectCommand.NotifyCanExecuteChanged();
        Dtc.ShowEcusRequested += () =>
        {
            if (CanOpen(AppPage.Ecus))
                CurrentPage = AppPage.Ecus;
        };
        Live.ShowTripsRequested += () => CurrentPage = AppPage.Trips;
        Electrical.Guide.ShowEcusRequested += () =>
        {
            if (CanOpen(AppPage.Ecus))
                CurrentPage = AppPage.Ecus;
        };
        Session.PropertyChanged += OnSessionChanged;
    }

    /// <summary>Pages accessibles dans le menu (« Nav[Dtc] »).</summary>
    public NavAvailability Nav { get; }

    public VehicleSession Session { get; } = VehicleSession.Current;

    /// <summary>Version affichée en bas du menu (celle de l'application installée).</summary>
    public string VersionText { get; } =
        "Version " + (typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "?");

    public HomeViewModel Home { get; } = new();

    public ConnectionViewModel Connection { get; } = new();

    public DtcViewModel Dtc { get; } = new();

    public EcuScanViewModel Ecus { get; } = new();

    public LiveViewModel Live { get; } = new();

    public EmissionsViewModel Emissions { get; } = new();

    public ElectricalViewModel Electrical { get; } = new();

    public CheckupViewModel Checkup { get; } = new();

    public HistoryViewModel History { get; } = new();

    public TripsViewModel Trips { get; } = new();

    public UpdatesViewModel Updates { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentViewModel))]
    private AppPage _currentPage = AppPage.Connection;

    /// <summary>Volet « Outils avancés » du menu latéral (s'ouvre tout seul si une de ces pages est affichée).</summary>
    [ObservableProperty]
    private bool _isAdvancedMenuExpanded;

    public object CurrentViewModel => CurrentPage switch
    {
        AppPage.Home => Home,
        AppPage.Dtc => Dtc,
        AppPage.Ecus => Ecus,
        AppPage.Live => Live,
        AppPage.Emissions => Emissions,
        AppPage.Electrical => Electrical,
        AppPage.Checkup => Checkup,
        AppPage.History => History,
        AppPage.Trips => Trips,
        _ => Connection,
    };

    /// <summary>Résumé court affiché en bas du menu quand un véhicule est connecté (« Volkswagen · 12,4 V ») ; null sinon.</summary>
    public string? ConnectedSummary
    {
        get
        {
            if (!Session.IsConnected)
                return null;

            var info = Session.Info;
            if (Session.AdapterOnly)
                return info?.BatteryVoltage is { } volts ? $"Batterie seule · {volts.ToString("0.0", Fr)} V" : "Batterie seule";
            var manufacturer = info?.Vin?.Manufacturer;
            var voltage = info?.BatteryVoltage is { } v ? v.ToString("0.0", Fr) + " V" : null;
            return (manufacturer, voltage) switch
            {
                ({ Length: > 0 } m, { } u) => $"{m} · {u}",
                ({ Length: > 0 } m, null) => m,
                (_, { } u) => $"Véhicule · {u}",
                _ => "Véhicule connecté",
            };
        }
    }

    private bool CanDisconnect() => !Session.IsBusy && Connection.DisconnectCommand.CanExecute(null);

    /// <summary>Déconnexion rapide depuis le bas du menu (délègue à ConnectionViewModel).</summary>
    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        if (Connection.DisconnectCommand.CanExecute(null))
            await Connection.DisconnectCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// Une page est accessible si le véhicule est connecté (sauf Connexion, Trajets, Historique et Batterie : le carnet batterie se remplit aussi au multimètre), et jamais pendant
    /// une opération qui réserve l'adaptateur (check-up, scan des calculateurs, enregistrement) : on reste alors sur sa page.
    /// </summary>
    public bool CanOpen(AppPage page)
    {
        if (page == CurrentPage)
            return true;
        if (Session.IsBusy)
            return false;
        // Mode « batterie seule » : la voiture n'est pas interrogée, seules les pages sans diagnostic restent ouvertes.
        return page is AppPage.Connection or AppPage.History or AppPage.Trips or AppPage.Electrical || Session.IsVehicleConnected;
    }

    /// <summary>Bulle d'aide des entrées du menu désactivées.</summary>
    public string NavHint => Session.BusyWith is { } busy
        ? $"{busy} en cours : attendez la fin ou annulez."
        : Session.AdapterOnly
            ? "Mode « batterie seule » : mettez le contact et connectez la voiture pour lire les codes."
            : "Connectez-vous d'abord à un véhicule";

    partial void OnCurrentPageChanged(AppPage oldValue, AppPage newValue)
    {
        Nav.Refresh();

        if (newValue is AppPage.Trips or AppPage.Ecus or AppPage.Emissions)
            IsAdvancedMenuExpanded = true;

        // Une seule page interroge le véhicule à la fois.
        if (oldValue == AppPage.Live)
            Live.OnNavigatedFrom();
        else if (oldValue == AppPage.Trips)
            Trips.OnNavigatedFrom();

        if (newValue == AppPage.Home)
            Home.OnNavigatedTo();
        else if (newValue == AppPage.Dtc)
            Dtc.OnNavigatedTo();
        else if (newValue == AppPage.Ecus)
            Ecus.OnNavigatedTo();
        else if (newValue == AppPage.Live)
            Live.OnNavigatedTo();
        else if (newValue == AppPage.Emissions)
            Emissions.OnNavigatedTo();
        else if (newValue == AppPage.Electrical)
            Electrical.OnNavigatedTo();
        else if (newValue == AppPage.Checkup)
            Checkup.OnNavigatedTo();
        else if (newValue == AppPage.History)
            History.OnNavigatedTo();
        else if (newValue == AppPage.Trips)
            Trips.OnNavigatedTo();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VehicleSession.IsConnected) or nameof(VehicleSession.IsVehicleConnected)
            or nameof(VehicleSession.IsBusy))
        {
            Nav.Refresh();
            OnPropertyChanged(nameof(NavHint));
            DisconnectCommand.NotifyCanExecuteChanged();
        }

        if (e.PropertyName is nameof(VehicleSession.IsConnected) or nameof(VehicleSession.IsVehicleConnected)
            or nameof(VehicleSession.Info))
            OnPropertyChanged(nameof(ConnectedSummary));

        if (e.PropertyName == nameof(VehicleSession.IsConnected))
        {
            // Connexion réussie depuis la page Connexion : on ouvre directement l'Accueil
            // (ou la page Batterie en mode « batterie seule »).
            if (Session.IsConnected && CurrentPage == AppPage.Connection)
                CurrentPage = Session.AdapterOnly ? AppPage.Electrical : AppPage.Home;
            // Déconnexion : les pages qui ont besoin du véhicule ne sont plus accessibles
            // (l'historique, les trajets et la batterie restent consultables).
            else if (!Session.IsConnected
                     && CurrentPage is not (AppPage.History or AppPage.Trips or AppPage.Electrical))
                CurrentPage = AppPage.Connection;
        }
    }
}

/// <summary>Disponibilité des entrées du menu, liée en XAML par « Nav[NomDeLaPage] ».</summary>
public sealed class NavAvailability(MainViewModel main) : ObservableObject
{
    public bool this[string page] => Enum.TryParse<AppPage>(page, out var p) && main.CanOpen(p);

    public void Refresh() => OnPropertyChanged("Item[]");
}
