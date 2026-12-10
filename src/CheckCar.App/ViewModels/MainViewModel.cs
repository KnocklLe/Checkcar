using System.ComponentModel;
using CheckCar.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;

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
}

/// <summary>Fenêtre principale : menu latéral et page affichée.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel()
    {
        Nav = new NavAvailability(this);
        Connection.ShowDtcRequested += () => CurrentPage = AppPage.Dtc;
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

    public object CurrentViewModel => CurrentPage switch
    {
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
        return page is AppPage.Connection or AppPage.History or AppPage.Trips or AppPage.Electrical || Session.IsConnected;
    }

    /// <summary>Bulle d'aide des entrées du menu désactivées.</summary>
    public string NavHint => Session.BusyWith is { } busy
        ? $"{busy} en cours : attendez la fin ou annulez."
        : "Connectez-vous d'abord à un véhicule";

    partial void OnCurrentPageChanged(AppPage oldValue, AppPage newValue)
    {
        Nav.Refresh();

        // Une seule page interroge le véhicule à la fois.
        if (oldValue == AppPage.Live)
            Live.OnNavigatedFrom();
        else if (oldValue == AppPage.Trips)
            Trips.OnNavigatedFrom();

        if (newValue == AppPage.Dtc)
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
        if (e.PropertyName is nameof(VehicleSession.IsConnected) or nameof(VehicleSession.IsBusy))
        {
            Nav.Refresh();
            OnPropertyChanged(nameof(NavHint));
        }

        // Déconnexion : les pages qui ont besoin du véhicule ne sont plus accessibles
        // (l'historique, lui, reste consultable).
        if (e.PropertyName == nameof(VehicleSession.IsConnected) && !Session.IsConnected
            && CurrentPage is not (AppPage.History or AppPage.Trips or AppPage.Electrical))
            CurrentPage = AppPage.Connection;
    }
}

/// <summary>Disponibilité des entrées du menu, liée en XAML par « Nav[NomDeLaPage] ».</summary>
public sealed class NavAvailability(MainViewModel main) : ObservableObject
{
    public bool this[string page] => Enum.TryParse<AppPage>(page, out var p) && main.CanOpen(p);

    public void Refresh() => OnPropertyChanged("Item[]");
}
