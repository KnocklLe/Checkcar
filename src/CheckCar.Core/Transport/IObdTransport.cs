namespace CheckCar.Core.Transport;

/// <summary>
/// La liaison avec l'adaptateur est perdue (adaptateur débranché, Bluetooth ou WiFi coupé, adaptateur muet).
/// C'est une <see cref="IOException"/> : les pages qui attrapent déjà les erreurs d'entrée-sortie la gèrent.
/// </summary>
public sealed class AdapterDisconnectedException(string message, Exception? inner = null) : IOException(message, inner)
{
    public const string DefaultMessage =
        "La liaison avec l'adaptateur est perdue (débranché, Bluetooth ou WiFi coupé). Rebranchez-le puis reconnectez-vous.";

    public AdapterDisconnectedException(Exception? inner = null)
        : this(DefaultMessage, inner)
    {
    }
}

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
