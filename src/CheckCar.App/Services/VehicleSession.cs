using CheckCar.Core.Obd;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CheckCar.App.Services;

/// <summary>
/// Connexion en cours, partagée entre les écrans (codes défaut, données en direct, rapport…).
/// </summary>
public sealed partial class VehicleSession : ObservableObject
{
    public static VehicleSession Current { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    private ObdService? _service;

    [ObservableProperty]
    private VehicleConnectionInfo? _info;

    /// <summary>Augmente à chaque effacement des codes : les pages qui en dépendent (autotests, données figées) se relisent.</summary>
    [ObservableProperty]
    private int _codesClearedCount;

    /// <summary>
    /// Opération longue qui réoriente l'adaptateur (check-up, scan de tous les calculateurs) :
    /// pendant ce temps, aucune autre page ne doit interroger le véhicule.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    private string? _busyWith;

    public bool IsConnected => Service is not null;

    public bool IsBusy => BusyWith is not null;

    /// <summary>Réserve l'adaptateur jusqu'au Dispose du résultat (« using var _ = session.Reserve(...) »).</summary>
    public IDisposable Reserve(string what)
    {
        BusyWith = what;
        return new Reservation(this);
    }

    private sealed class Reservation(VehicleSession session) : IDisposable
    {
        public void Dispose() => session.BusyWith = null;
    }

    public void NotifyCodesCleared() => CodesClearedCount++;

    public void Attach(ObdService service, VehicleConnectionInfo info)
    {
        Service = service;
        Info = info;
    }

    /// <summary>Met à jour l'état du voyant moteur (après une lecture ou un effacement des codes).</summary>
    public void UpdateStatus(MonitorStatus? status)
    {
        if (Info is not null && status is not null)
            Info = Info with { Status = status };
    }

    public async Task DetachAsync()
    {
        var service = Service;
        Service = null;
        Info = null;
        if (service is not null)
            await service.Elm.Transport.DisposeAsync();
    }
}
