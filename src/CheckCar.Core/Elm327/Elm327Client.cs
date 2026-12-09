using System.Globalization;
using CheckCar.Core.Transport;

namespace CheckCar.Core.Elm327;

/// <summary>Un échange commande → réponse avec l'adaptateur, pour le journal.</summary>
public sealed class ElmExchangeEventArgs(string command, string response, bool isTimeout = false) : EventArgs
{
    public DateTime Timestamp { get; } = DateTime.Now;
    public string Command { get; } = command;
    public string Response { get; } = response;
    public bool IsTimeout { get; } = isTimeout;
}

public sealed class ElmException(string message) : Exception(message);

/// <summary>
/// Pilote un adaptateur ELM327 (ou compatible : STN11xx/OBDLink, vLinker…).
/// Gère l'initialisation, la détection du protocole et l'envoi des requêtes OBD.
/// </summary>
public sealed class Elm327Client(IObdTransport transport)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ResetTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(20);

    public IObdTransport Transport { get; } = transport;

    public ObdProtocol Protocol { get; private set; } = ObdProtocol.Unknown;

    public bool HeadersOn { get; private set; }

    public string? AdapterVersion { get; private set; }

    /// <summary>Ce que l'adaptateur sait faire (vérifié à la connexion) ; null si pas encore vérifié.</summary>
    public AdapterReport? Capabilities { get; set; }

    /// <summary>Levé à chaque échange (pour afficher le journal brut).</summary>
    public event EventHandler<ElmExchangeEventArgs>? Exchange;

    /// <summary>Envoie une commande et renvoie la réponse brute.</summary>
    public async Task<string> SendRawAsync(string command, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        string raw;
        try
        {
            raw = await Transport.SendAsync(command, timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            Exchange?.Invoke(this, new ElmExchangeEventArgs(command, ex.Message, isTimeout: true));
            throw;
        }

        Exchange?.Invoke(this, new ElmExchangeEventArgs(command, raw));
        return raw;
    }

    /// <summary>Envoie une commande et renvoie les lignes utiles (sans écho ni invite).</summary>
    public async Task<List<string>> SendCommandAsync(string command, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var raw = await SendRawAsync(command, timeout, ct).ConfigureAwait(false);
        return ElmResponseParser.CleanLines(raw, command);
    }

    /// <summary>Envoie une commande AT et indique si l'adaptateur a répondu « OK ».</summary>
    public async Task<bool> SendAtAsync(string command, CancellationToken ct = default)
    {
        try
        {
            var lines = await SendCommandAsync(command, ct: ct).ConfigureAwait(false);
            return lines.Any(l => l.Contains("OK", StringComparison.OrdinalIgnoreCase));
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Réinitialise l'adaptateur et le configure pour un diagnostic fiable :
    /// sans écho, avec en-têtes (pour savoir quel calculateur répond), protocole automatique.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        List<string> reset;
        try
        {
            reset = await SendCommandAsync("ATZ", ResetTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ElmException("L'adaptateur ne répond pas. Vérifiez le port, la vitesse (bauds) et qu'il est bien branché.");
        }

        AdapterVersion = reset.FirstOrDefault(l => l.Contains("ELM", StringComparison.OrdinalIgnoreCase)
                                                || l.Contains("STN", StringComparison.OrdinalIgnoreCase));
        if (AdapterVersion is null)
        {
            // Certains clones ne s'annoncent qu'avec « AT I ».
            var info = await SendCommandAsync("ATI", ct: ct).ConfigureAwait(false);
            AdapterVersion = info.FirstOrDefault(l => l.Contains("ELM", StringComparison.OrdinalIgnoreCase)
                                                   || l.Contains("STN", StringComparison.OrdinalIgnoreCase));
        }

        if (AdapterVersion is null)
            throw new ElmException("Le périphérique a répondu, mais ce n'est pas un adaptateur ELM327 reconnu.");

        await SendAtAsync("ATE0", ct).ConfigureAwait(false);   // pas d'écho
        await SendAtAsync("ATL0", ct).ConfigureAwait(false);   // pas de saut de ligne
        await SendAtAsync("ATS1", ct).ConfigureAwait(false);   // espaces entre octets (lisibilité du journal)
        HeadersOn = await SendAtAsync("ATH1", ct).ConfigureAwait(false); // en-têtes : savoir quel calculateur répond
        await SendAtAsync("ATAT1", ct).ConfigureAwait(false);  // délai adaptatif
        await SendAtAsync("ATSP0", ct).ConfigureAwait(false);  // protocole automatique
        Protocol = ObdProtocol.Unknown;
    }

    /// <summary>
    /// Remet l'adaptateur dans son état OBD habituel après un diagnostic adressé à un seul calculateur :
    /// demande générale (7DF ou 18DB33F1), aucun filtre de réception, délais automatiques.
    /// Ne lève pas d'exception si l'adaptateur a été débranché entre-temps.
    /// </summary>
    public async Task RestoreObdAddressingAsync()
    {
        // Pas de jeton d'annulation : la remise en état doit se faire même après une annulation.
        try
        {
            await SendAtAsync("ATCRA").ConfigureAwait(false);
            await SendAtAsync("ATAR").ConfigureAwait(false);
            await SendAtAsync("ATFCSM0").ConfigureAwait(false);
            if (Protocol.IsCan29Bit())
            {
                await SendAtAsync("ATCP18").ConfigureAwait(false);
                await SendAtAsync("ATSHDB33F1").ConfigureAwait(false);
            }
            else if (Protocol.IsCan())
            {
                await SendAtAsync("ATSH7DF").ConfigureAwait(false);
            }

            await SendAtAsync("ATST32").ConfigureAwait(false);
            await SendAtAsync("ATAT1").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Adaptateur débranché : rien à remettre en état.
        }
    }

    /// <summary>
    /// Lance la recherche du protocole avec la requête « 0100 » (PIDs supportés 01-20)
    /// puis lit le protocole retenu. Peut prendre plusieurs secondes.
    /// </summary>
    public async Task<ObdResponse> ConnectToVehicleAsync(CancellationToken ct = default)
    {
        const string command = "0100";
        string raw;
        try
        {
            raw = await SendRawAsync(command, SearchTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return ObdResponse.Failed(command, string.Empty, ElmError.Timeout);
        }

        var dpn = await SendCommandAsync("ATDPN", ct: ct).ConfigureAwait(false);
        Protocol = ObdProtocolExtensions.ParseDpn(dpn.FirstOrDefault());

        return ElmResponseParser.Parse(command, raw, Protocol, HeadersOn);
    }

    /// <summary>Envoie une requête OBD en hexadécimal (ex. « 010C ») et interprète la réponse.</summary>
    public async Task<ObdResponse> QueryAsync(string command, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        string raw;
        try
        {
            raw = await SendRawAsync(command, timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return ObdResponse.Failed(command, string.Empty, ElmError.Timeout);
        }

        return ElmResponseParser.Parse(command, raw, Protocol, HeadersOn);
    }

    /// <summary>Tension mesurée par l'adaptateur sur la broche 16 (batterie), en volts.</summary>
    public async Task<double?> ReadBatteryVoltageAsync(CancellationToken ct = default)
    {
        try
        {
            var lines = await SendCommandAsync("ATRV", ct: ct).ConfigureAwait(false);
            return ParseVoltage(lines.FirstOrDefault());
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>Description du protocole renvoyée par « AT DP ».</summary>
    public async Task<string?> DescribeProtocolAsync(CancellationToken ct = default)
    {
        try
        {
            var lines = await SendCommandAsync("ATDP", ct: ct).ConfigureAwait(false);
            return lines.FirstOrDefault();
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    internal static double? ParseVoltage(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        var cleaned = line.Trim().TrimEnd('V', 'v').Replace(',', '.');
        return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
