using System.Net.Sockets;
using CheckCar.Core.Transport;

namespace CheckCar.Transport;

/// <summary>
/// Adaptateur WiFi : le PC se connecte au réseau WiFi de l'adaptateur,
/// qui écoute en général sur 192.168.0.10, port 35000.
/// </summary>
public sealed class TcpTransport(string host = TcpTransport.DefaultHost, int port = TcpTransport.DefaultPort) : PromptReaderTransport
{
    public const string DefaultHost = "192.168.0.10";
    public const int DefaultPort = 35000;

    private TcpClient? _client;
    private NetworkStream? _stream;

    public string Host { get; } = host;

    public int Port { get; } = port;

    public override string Description => $"WiFi {Host}:{Port}";

    public override bool IsOpen => _client?.Connected == true;

    public override async Task OpenAsync(CancellationToken ct = default)
    {
        if (IsOpen)
            return;

        _client = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await _client.ConnectAsync(Host, Port, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            _client.Dispose();
            _client = null;
            throw new IOException(
                $"Impossible de joindre l'adaptateur WiFi {Host}:{Port}. Le PC est-il connecté au WiFi de l'adaptateur ?", ex);
        }

        _stream = _client.GetStream();
    }

    public override Task CloseAsync()
    {
        _stream?.Dispose();
        _client?.Dispose();
        _stream = null;
        _client = null;
        return Task.CompletedTask;
    }

    protected override void DiscardInput()
    {
        var stream = Stream();
        var trash = new byte[256];
        try
        {
            while (stream.DataAvailable)
            {
                if (stream.Read(trash, 0, trash.Length) == 0)
                    throw new AdapterDisconnectedException();
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       && ex is not AdapterDisconnectedException)
        {
            throw new AdapterDisconnectedException(ex);
        }
    }

    protected override async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        var stream = Stream();
        try
        {
            await stream.WriteAsync(data, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new AdapterDisconnectedException(ex);
        }
    }

    protected override async Task<int> ReadAvailableAsync(byte[] buffer, CancellationToken ct)
    {
        var stream = Stream();
        try
        {
            if (!stream.DataAvailable)
            {
                // Rien à lire : soit l'adaptateur n'a pas encore répondu, soit il a fermé la connexion
                // (dans ce cas le socket est « lisible » mais ne contient aucun octet).
                var socket = _client?.Client;
                if (socket is not null && socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                    throw new AdapterDisconnectedException("L'adaptateur WiFi a fermé la connexion (éteint, ou contact coupé). Reconnectez-vous.");
                return 0;
            }

            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0)
                throw new AdapterDisconnectedException("L'adaptateur WiFi a fermé la connexion (éteint, ou contact coupé). Reconnectez-vous.");
            return n;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       && ex is not AdapterDisconnectedException)
        {
            throw new AdapterDisconnectedException(ex);
        }
    }

    private NetworkStream Stream() => _stream ?? throw new InvalidOperationException("Connexion fermée.");
}
