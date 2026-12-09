using System.IO.Ports;
using System.Text;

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

    public override Task OpenAsync(CancellationToken ct = default)
    {
        if (IsOpen)
            return Task.CompletedTask;

        _port = new SerialPort(PortName, BaudRate, Parity.None, 8, StopBits.One)
        {
            Encoding = Encoding.ASCII,
            Handshake = Handshake.None,
            DtrEnable = true,
            RtsEnable = true,
            ReadTimeout = 500,
            WriteTimeout = 2000,
        };

        try
        {
            _port.Open();
        }
        catch (UnauthorizedAccessException)
        {
            _port.Dispose();
            _port = null;
            throw new IOException($"Le port {PortName} est déjà utilisé par un autre logiciel.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            _port.Dispose();
            _port = null;
            throw new IOException($"Impossible d'ouvrir {PortName} : {ex.Message}", ex);
        }

        return Task.CompletedTask;
    }

    public override Task CloseAsync()
    {
        if (_port is not null)
        {
            try
            {
                if (_port.IsOpen)
                    _port.Close();
            }
            catch (IOException)
            {
                // Adaptateur débranché : rien à faire.
            }

            _port.Dispose();
            _port = null;
        }

        return Task.CompletedTask;
    }

    protected override void DiscardInput()
    {
        if (_port is { IsOpen: true, BytesToRead: > 0 })
            _port.DiscardInBuffer();
    }

    protected override Task WriteAsync(byte[] data, CancellationToken ct)
    {
        var port = _port ?? throw new InvalidOperationException("Port fermé.");
        port.Write(data, 0, data.Length);
        return Task.CompletedTask;
    }

    protected override Task<int> ReadAvailableAsync(byte[] buffer, CancellationToken ct)
    {
        var port = _port ?? throw new InvalidOperationException("Port fermé.");
        var available = port.BytesToRead;
        if (available <= 0)
            return Task.FromResult(0);
        return Task.FromResult(port.Read(buffer, 0, Math.Min(available, buffer.Length)));
    }
}
