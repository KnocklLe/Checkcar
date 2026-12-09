namespace CheckCar.Core.Transport;

/// <summary>
/// Liaison physique avec l'adaptateur OBD (USB/série, WiFi, Bluetooth, simulateur).
/// Elle envoie une commande texte et renvoie tout ce que l'adaptateur répond jusqu'à l'invite '&gt;'.
/// </summary>
public interface IObdTransport : IAsyncDisposable
{
    /// <summary>Description lisible, par ex. « COM3 @ 38400 bauds ».</summary>
    string Description { get; }

    bool IsOpen { get; }

    Task OpenAsync(CancellationToken ct = default);

    /// <summary>
    /// Envoie <paramref name="command"/> (sans le retour chariot, ajouté automatiquement)
    /// et renvoie le texte brut reçu avant l'invite '&gt;'.
    /// </summary>
    /// <exception cref="TimeoutException">Si l'invite n'arrive pas avant <paramref name="timeout"/>.</exception>
    Task<string> SendAsync(string command, TimeSpan timeout, CancellationToken ct = default);

    Task CloseAsync();
}
