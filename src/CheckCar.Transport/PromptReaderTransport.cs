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
    private readonly SemaphoreSlim _lock = new(1, 1);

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
        try
        {
            DiscardInput();
            await WriteAsync(Encoding.ASCII.GetBytes(command + "\r"), ct).ConfigureAwait(false);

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
                        return text[..prompt];
                }
                else
                {
                    await Task.Delay(5, ct).ConfigureAwait(false);
                }
            }

            throw new TimeoutException(
                $"Pas de réponse complète à « {command} » en {timeout.TotalSeconds:0.#} s. Reçu : « {received.ToString().Trim()} »");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _lock.Dispose();
        GC.SuppressFinalize(this);
    }
}
