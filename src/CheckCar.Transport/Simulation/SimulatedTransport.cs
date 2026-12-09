using CheckCar.Core.Elm327;
using CheckCar.Core.Transport;

namespace CheckCar.Transport.Simulation;

/// <summary>
/// Liaison vers un adaptateur ELM327 imaginaire branché sur une voiture de démonstration.
/// Permet d'utiliser et de tester l'application sans véhicule.
/// </summary>
public sealed class SimulatedTransport : IObdTransport
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public SimulatedTransport(VirtualVehicle? vehicle = null, ObdProtocol protocol = ObdProtocol.Iso15765_4Can11Bit500)
    {
        Emulator = new Elm327Emulator(vehicle ?? new VirtualVehicle(), protocol);
    }

    public Elm327Emulator Emulator { get; }

    /// <summary>Multiplie les délais simulés (0 = instantané, utile pour les tests).</summary>
    public double SpeedFactor { get; set; } = 1.0;

    public string Description => "Simulateur (véhicule de démonstration)";

    public bool IsOpen { get; private set; }

    public async Task OpenAsync(CancellationToken ct = default)
    {
        if (SpeedFactor > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(150 * SpeedFactor), ct).ConfigureAwait(false);
        IsOpen = true;
    }

    public async Task<string> SendAsync(string command, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!IsOpen)
            throw new InvalidOperationException("La liaison avec l'adaptateur n'est pas ouverte.");

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (text, delay) = Emulator.Process(command);
            var scaled = delay * SpeedFactor;
            if (scaled > timeout)
            {
                await Task.Delay(timeout, ct).ConfigureAwait(false);
                throw new TimeoutException($"Pas de réponse complète à « {command} » (simulateur).");
            }

            if (scaled > TimeSpan.Zero)
                await Task.Delay(scaled, ct).ConfigureAwait(false);
            return text;
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task CloseAsync()
    {
        IsOpen = false;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        IsOpen = false;
        _lock.Dispose();
        return ValueTask.CompletedTask;
    }
}
