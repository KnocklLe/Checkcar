using System.IO.Ports;
using System.Text;
using CheckCar.Core.Transport;

namespace CheckCar.Transport;

/// <summary>
/// Adaptateur USB ou Bluetooth « classique » : les deux apparaissent sous Windows comme un port COM.
/// </summary>
public sealed class SerialTransport(string portName, int baudRate = SerialTransport.DefaultBaudRate) : PromptReaderTransport
{
    public const int DefaultBaudRate = 38400;

    /// <summary>Vitesses à essayer, de la plus courante à la plus rare.</summary>
    public static readonly int[] CommonBaudRates = [38400, 115200, 9600, 230400, 500000];

    private SerialPort? _port;

    public string PortName { get; } = portName;

    public int BaudRate { get; } = baudRate;

    public override string Description => $"{PortName} @ {BaudRate} bauds";

    public override bool IsOpen => _port?.IsOpen == true;

    /// <summary>
    /// Ouvre le port. L'ouverture se fait hors du fil de l'interface : pour un adaptateur Bluetooth,
    /// Windows établit la liaison radio pendant l'ouverture, ce qui peut prendre plusieurs secondes
    /// (ou échouer après un long délai si l'adaptateur est éteint).
    /// </summary>
    public override async Task OpenAsync(CancellationToken ct = default)
    {
        if (IsOpen)
            return;

        var port = new SerialPort(PortName, BaudRate, Parity.None, 8, StopBits.One)
        {
            Encoding = Encoding.ASCII,
            Handshake = Handshake.None,
            DtrEnable = true,
            RtsEnable = true,
            ReadTimeout = 500,
            WriteTimeout = 2000,
        };

        var opening = Task.Run(port.Open, CancellationToken.None);
        try
        {
            await opening.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // L'ouverture continue en arrière-plan : on refermera le port dès qu'elle se termine.
            _ = opening.ContinueWith(_ => port.Dispose(), TaskScheduler.Default);
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            port.Dispose();
            throw new IOException($"Le port {PortName} est déjà utilisé par un autre logiciel.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            port.Dispose();
            throw new IOException($"Impossible d'ouvrir {PortName} : {ex.Message}", ex);
        }

        _port = port;
    }

    public override Task CloseAsync()
    {
        var port = _port;
        _port = null;
        if (port is not null)
        {
            try
            {
                if (port.IsOpen)
                    port.Close();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Adaptateur débranché : rien à faire.
            }

            try
            {
                port.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
            }
        }

        return Task.CompletedTask;
    }

    protected override void DiscardInput()
    {
        var port = Port();
        Guard(() =>
        {
            if (port.BytesToRead > 0)
                port.DiscardInBuffer();
        });
    }

    protected override Task WriteAsync(byte[] data, CancellationToken ct)
    {
        var port = Port();
        Guard(() => port.Write(data, 0, data.Length));
        return Task.CompletedTask;
    }

    protected override Task<int> ReadAvailableAsync(byte[] buffer, CancellationToken ct)
    {
        var port = Port();
        var read = 0;
        Guard(() =>
        {
            var available = port.BytesToRead;
            if (available > 0)
                read = port.Read(buffer, 0, Math.Min(available, buffer.Length));
        });
        return Task.FromResult(read);
    }

    private SerialPort Port() => _port ?? throw new InvalidOperationException("Port fermé.");

    /// <summary>
    /// Traduit les erreurs du pilote quand le port disparaît (adaptateur USB arraché, Bluetooth coupé) :
    /// selon le pilote, Windows renvoie « accès refusé », une erreur d'entrée-sortie ou « port fermé ».
    /// Le délai d'écriture dépassé reste une <see cref="TimeoutException"/>.
    /// </summary>
    private static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       && ex is not AdapterDisconnectedException)
        {
            throw new AdapterDisconnectedException(ex);
        }
    }
}
