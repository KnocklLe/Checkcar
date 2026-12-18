using System.Windows;
using CheckCar.Core.Obd;
using CheckCar.Core.Transport;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CheckCar.App.Services;

/// <summary>
/// Connexion en cours, partagée entre les écrans (codes défaut, données en direct, rapport…).
/// </summary>
public sealed partial class VehicleSession : ObservableObject
{
    public static VehicleSession Current { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(IsVehicleConnected))]
    private ObdService? _service;

    [ObservableProperty]
    private VehicleConnectionInfo? _info;

    /// <summary>
    /// Mode « batterie seule » : l'adaptateur est branché mais la voiture n'est pas interrogée
    /// (contact coupé, pour mesurer la tension au repos sans la réveiller). Seule la page Batterie s'en sert.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVehicleConnected))]
    private bool _adapterOnly;

    /// <summary>Raison de la dernière déconnexion subie (adaptateur débranché…), null après une déconnexion voulue.</summary>
    [ObservableProperty]
    private string? _connectionLostMessage;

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

    /// <summary>Un adaptateur est connecté (voiture interrogée ou mode « batterie seule »).</summary>
    public bool IsConnected => Service is not null;

    /// <summary>La voiture répond : les pages de diagnostic sont utilisables.</summary>
    public bool IsVehicleConnected => Service is not null && !AdapterOnly;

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

    public void Attach(ObdService service, VehicleConnectionInfo info, bool adapterOnly = false)
    {
        if (Service is { } previous)
            previous.Elm.ConnectionLost -= OnConnectionLost;

        ConnectionLostMessage = null;
        AdapterOnly = adapterOnly;
        Service = service;
        Info = info;
        service.Elm.ConnectionLost += OnConnectionLost;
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
        AdapterOnly = false;
        if (service is not null)
        {
            service.Elm.ConnectionLost -= OnConnectionLost;
            await service.Elm.Transport.DisposeAsync();
        }
    }

    /// <summary>
    /// Adaptateur débranché, Bluetooth ou WiFi coupé : on ferme la session (une seule fois) pour que
    /// les pages repassent en « non connecté » au lieu d'échouer une à une.
    /// </summary>
    private void OnConnectionLost(object? sender, AdapterDisconnectedException e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;

        dispatcher.BeginInvoke(async () =>
        {
            if (!ReferenceEquals(Service?.Elm, sender))
                return; // déjà déconnecté, ou nouvelle connexion entre-temps
            ConnectionLostMessage = e.Message;
            await DetachAsync();
        });
    }
}
