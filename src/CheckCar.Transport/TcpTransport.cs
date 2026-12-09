using System.Net.Sockets;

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
        if (_stream is null)
            return;
        var trash = new byte[256];
        while (_stream.DataAvailable)
            _ = _stream.Read(trash, 0, trash.Length);
    }

    protected override async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        var stream = _stream ?? throw new InvalidOperationException("Connexion fermée.");
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
    }

    protected override async Task<int> ReadAvailableAsync(byte[] buffer, CancellationToken ct)
    {
        var stream = _stream ?? throw new InvalidOperationException("Connexion fermée.");
        if (!stream.DataAvailable)
            return 0;
        return await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
    }
}
