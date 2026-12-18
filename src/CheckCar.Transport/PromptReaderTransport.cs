using System.Diagnostics;
using System.Text;
using CheckCar.Core.Transport;

namespace CheckCar.Transport;

/// <summary>
/// Base commune aux liaisons « octets » (port série, TCP) : écrit la commande,
/// puis accumule la réponse jusqu'à l'invite '&gt;' de l'ELM327.
/// Une seule commande à la fois (l'ELM327 ne sait pas en traiter deux en parallèle).
/// </summary>
public abstract class PromptReaderTransport : IObdTransport
{
    /// <summary>
    /// Attente maximale de la fin d'une réponse abandonnée (annulation, délai dépassé) avant d'envoyer
    /// la commande suivante. Un ELM327 occupé qui reçoit un caractère s'interrompt et répond « STOPPED ».
    /// </summary>
    public static readonly TimeSpan ResyncTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>Au-delà de ce nombre de délais dépassés de suite sans aucun octet reçu, l'adaptateur est considéré comme perdu.</summary>
    public const int MaxSilentTimeouts = 3;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _needsResync;
    private int _silentTimeouts;

    public abstract string Description { get; }

    public abstract bool IsOpen { get; }

    public abstract Task OpenAsync(CancellationToken ct = default);

    public abstract Task CloseAsync();

    /// <summary>Supprime les octets reçus mais non lus.</summary>
    protected abstract void DiscardInput();

    protected abstract Task WriteAsync(byte[] data, CancellationToken ct);

    /// <summary>Lit ce qui est disponible (0 si rien), sans bloquer longtemps.</summary>
    protected abstract Task<int> ReadAvailableAsync(byte[] buffer, CancellationToken ct);

    public async Task<string> SendAsync(string command, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!IsOpen)
            throw new InvalidOperationException("La liaison avec l'adaptateur n'est pas ouverte.");

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        var written = false;
        var completed = false;
        var silent = false;
        try
        {
            // La réponse précédente a été abandonnée : on laisse l'adaptateur finir (invite « > »)
            // avant d'écrire, sinon il prendrait notre commande pour une interruption.
            if (_needsResync)
            {
                await WaitForPromptAsync(ResyncTimeout, ct).ConfigureAwait(false);
                _needsResync = false;
            }

            DiscardInput();
            await WriteAsync(Encoding.ASCII.GetBytes(command + "\r"), ct).ConfigureAwait(false);
            written = true;

            var received = new StringBuilder();
            var buffer = new byte[512];
            var clock = Stopwatch.StartNew();

            while (clock.Elapsed < timeout)
            {
                ct.ThrowIfCancellationRequested();
                var n = await ReadAvailableAsync(buffer, ct).ConfigureAwait(false);
                if (n > 0)
                {
                    received.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    var text = received.ToString();
                    var prompt = text.IndexOf('>');
                    if (prompt >= 0)
                    {
                        completed = true;
                        _silentTimeouts = 0;
                        return text[..prompt];
                    }
                }
                else
                {
                    await Task.Delay(5, ct).ConfigureAwait(false);
                }
            }

            // Plusieurs questions de suite sans le moindre octet en retour : l'adaptateur ne répond plus du tout
            // (Bluetooth figé, WiFi perdu, adaptateur éteint, mauvaise vitesse). Un véhicule muet, lui, fait répondre « NO DATA ».
            // Rien reçu : inutile d'attendre la fin d'une réponse qui ne vient pas avant la commande suivante.
            silent = received.Length == 0;
            if (silent && ++_silentTimeouts >= MaxSilentTimeouts)
                throw new AdapterDisconnectedException();
            if (!silent)
                _silentTimeouts = 0;

            throw new TimeoutException(
                $"Pas de réponse complète à « {command} » en {timeout.TotalSeconds:0.#} s. Reçu : « {received.ToString().Trim()} »");
        }
        finally
        {
            // Réponse abandonnée en cours de route (annulation, ou délai dépassé alors qu'elle arrivait) :
            // la commande suivante attendra d'abord la fin de celle-ci.
            if (written && !completed && !silent)
                _needsResync = true;
            try
            {
                _lock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Liaison fermée pendant la lecture (déconnexion) : plus rien à libérer.
            }
        }
    }

    /// <summary>Lit et jette ce qui arrive jusqu'à l'invite « > » (ou jusqu'au délai).</summary>
    private async Task WaitForPromptAsync(TimeSpan timeout, CancellationToken ct)
    {
        var buffer = new byte[512];
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var n = await ReadAvailableAsync(buffer, ct).ConfigureAwait(false);
            if (n > 0)
            {
                if (Array.IndexOf(buffer, (byte)'>', 0, n) >= 0)
                    return;
            }
            else
            {
                await Task.Delay(5, ct).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _lock.Dispose();
        GC.SuppressFinalize(this);
    }
}
