using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CheckCar.App.Services;
using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;
using CheckCar.Core.Transport;
using CheckCar.Transport;
using CheckCar.Transport.Simulation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

public enum ConnectionKind
{
    Serial,
    Wifi,
    Simulator,
}

/// <summary>Une vitesse proposée dans la liste (null = détection automatique).</summary>
public sealed record BaudOption(int? Value)
{
    public override string ToString() => Value is null ? "Automatique" : $"{Value} bauds";
}

public sealed record EcuRow(string Id, string Name, int PidCount);

public sealed partial class ConnectionViewModel : ObservableObject
{
    private const int MaxLogLines = 1000;
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly VehicleSession _session = VehicleSession.Current;
    private CancellationTokenSource? _cts;

    public ConnectionViewModel()
    {
        RefreshPorts();
        SelectedKind = Ports.Count > 0 ? ConnectionKind.Serial : ConnectionKind.Simulator;

        // Le voyant moteur change après un effacement des codes : on garde la carte à jour.
        _session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VehicleSession.Info) && _session.Info is { } info)
                ShowStatus(info.Status);
        };
    }

    /// <summary>Demande d'ouverture de la page « Codes défaut ».</summary>
    public event Action? ShowDtcRequested;

    // ------------------------------------------------------------------ paramètres de connexion

    public ObservableCollection<SerialPortInfo> Ports { get; } = [];

    public IReadOnlyList<BaudOption> BaudOptions { get; } =
        [new(null), .. SerialTransport.CommonBaudRates.Select(b => new BaudOption(b))];

    [ObservableProperty]
    private ConnectionKind _selectedKind;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private SerialPortInfo? _selectedPort;

    [ObservableProperty]
    private BaudOption? _selectedBaud;

    [ObservableProperty]
    private string _wifiHost = TcpTransport.DefaultHost;

    [ObservableProperty]
    private string _wifiPort = TcpTransport.DefaultPort.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private bool _simulateIgnitionOff;

    [ObservableProperty]
    private bool _simulateCheapAdapter;

    [ObservableProperty]
    private bool _simulateDiesel;

    // ------------------------------------------------------------------ état

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(CancelCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isConnected;

    public bool IsIdle => !IsBusy && !IsConnected;

    [ObservableProperty]
    private string? _statusMessage = "Branchez l'adaptateur sur la prise OBD, mettez le contact, puis cliquez sur « Se connecter ».";

    [ObservableProperty]
    private string? _errorMessage;

    // ------------------------------------------------------------------ résultats

    [ObservableProperty] private string? _vin;
    [ObservableProperty] private string? _vinDetails;
    [ObservableProperty] private string? _milText;
    [ObservableProperty] private string? _milDetails;
    [ObservableProperty] private bool _milOn;
    [ObservableProperty] private string? _batteryText;
    [ObservableProperty] private string? _batteryDetails;
    [ObservableProperty] private BatteryLevel _batteryLevel;
    [ObservableProperty] private string? _protocolText;
    [ObservableProperty] private string? _adapterText;

    /// <summary>Vérification de l'adaptateur faite à la connexion.</summary>
    [ObservableProperty] private AdapterReport? _adapter;

    public ObservableCollection<EcuRow> Ecus { get; } = [];

    public ObservableCollection<string> Log { get; } = [];

    // ------------------------------------------------------------------ commandes

    [RelayCommand]
    private void RefreshPorts()
    {
        var previous = SelectedPort?.PortName;
        Ports.Clear();
        foreach (var port in SerialPortDiscovery.ListPorts())
            Ports.Add(port);

        SelectedPort = Ports.FirstOrDefault(p => p.PortName == previous) ?? Ports.FirstOrDefault();
        SelectedBaud ??= BaudOptions[0];
    }

    private bool CanConnect() => !IsBusy && !IsConnected;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        ErrorMessage = null;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IObdTransport? transport = null;

        try
        {
            transport = await CreateTransportAsync(ct);
            AddLog($"--- Connexion via {transport.Description}");

            var service = new ObdService(transport);
            service.Elm.Exchange += OnExchange;

            var progress = new Progress<string>(msg => StatusMessage = msg);
            var info = await service.ConnectAsync(progress, ct);

            ShowResults(info);
            _session.Attach(service, info);
            IsConnected = true;
            StatusMessage = $"Connecté au véhicule via {transport.Description}.";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Connexion annulée.";
            if (transport is not null)
                await transport.DisposeAsync();
        }
        catch (Exception ex) when (ex is ElmException or VehicleNotRespondingException or IOException
                                       or InvalidOperationException or TimeoutException)
        {
            ErrorMessage = ex.Message;
            StatusMessage = "Échec de la connexion.";
            AddLog("!!! " + ex.Message);
            if (transport is not null)
                await transport.DisposeAsync();
        }
        finally
        {
            IsBusy = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    private bool CanCancel() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _cts?.Cancel();

    private bool CanDisconnect() => IsConnected && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        if (_session.Service is { } service)
            service.Elm.Exchange -= OnExchange;
        await _session.DetachAsync();
        IsConnected = false;
        ClearResults();
        StatusMessage = "Déconnecté.";
        AddLog("--- Déconnecté");
    }

    [RelayCommand]
    private void ShowDtc() => ShowDtcRequested?.Invoke();

    [RelayCommand]
    private void CopyLog()
    {
        if (Log.Count > 0)
            Clipboard.SetText(string.Join(Environment.NewLine, Log));
    }

    [RelayCommand]
    private void ClearLog() => Log.Clear();

    // ------------------------------------------------------------------ logique

    private async Task<IObdTransport> CreateTransportAsync(CancellationToken ct)
    {
        switch (SelectedKind)
        {
            case ConnectionKind.Simulator:
            {
                var sim = new SimulatedTransport();
                sim.Emulator.VehicleResponds = !SimulateIgnitionOff;
                if (SimulateCheapAdapter)
                    sim.Emulator.ImitateCheapClone();
                if (SimulateDiesel)
                    sim.Emulator.Vehicle.UseDieselScenario();
                return sim;
            }

            case ConnectionKind.Wifi:
            {
                if (!int.TryParse(WifiPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
                    || port is < 1 or > 65535)
                    throw new InvalidOperationException("Le port WiFi doit être un nombre entre 1 et 65535 (souvent 35000).");
                if (string.IsNullOrWhiteSpace(WifiHost))
                    throw new InvalidOperationException("Indiquez l'adresse IP de l'adaptateur (souvent 192.168.0.10).");
                return new TcpTransport(WifiHost.Trim(), port);
            }

            default:
            {
                var portName = SelectedPort?.PortName
                    ?? throw new InvalidOperationException("Aucun port COM sélectionné. Branchez l'adaptateur puis cliquez sur « Actualiser ».");

                var baud = SelectedBaud?.Value;
                if (baud is null)
                {
                    var progress = new Progress<string>(msg => StatusMessage = msg);
                    var detected = await SerialPortDiscovery.DetectAsync([portName], progress, ct)
                        ?? throw new InvalidOperationException(
                            $"Aucun adaptateur ELM327 n'a répondu sur {portName}. Vérifiez le branchement, ou choisissez un autre port.");
                    AddLog($"--- Adaptateur détecté sur {detected.PortName} à {detected.BaudRate} bauds : {detected.Version}");
                    baud = detected.BaudRate;
                }

                return new SerialTransport(portName, baud.Value);
            }
        }
    }

    private void ShowResults(VehicleConnectionInfo info)
    {
        // VIN
        if (info.Vin is { } vin)
        {
            Vin = vin.Vin;
            var parts = new List<string>();
            if (vin.Manufacturer is not null) parts.Add(vin.Manufacturer);
            if (vin.Country is not null) parts.Add(vin.Country);
            if (vin.ModelYear is not null) parts.Add($"année-modèle probable {vin.ModelYear}");
            if (!vin.IsValidFormat) parts.Add("format inhabituel");
            VinDetails = parts.Count > 0 ? string.Join(" · ", parts) : "Constructeur non reconnu";
        }
        else
        {
            Vin = "Non communiqué";
            VinDetails = "Ce véhicule ne transmet pas son VIN par l'OBD (fréquent avant 2005).";
        }

        ShowStatus(info.Status);

        // Batterie
        var (level, text) = BatteryAssessment.Assess(info.BatteryVoltage);
        BatteryLevel = level;
        BatteryText = info.BatteryVoltage is { } v ? v.ToString("0.0", Fr) + " V" : "—";
        BatteryDetails = text;

        // Protocole et adaptateur
        ProtocolText = info.Protocol.DisplayName();
        AdapterText = info.AdapterVersion ?? "Adaptateur inconnu";
        Adapter = info.Adapter;

        Ecus.Clear();
        foreach (var ecu in info.Ecus)
            Ecus.Add(new EcuRow(ecu.Id, ecu.Name, ecu.SupportedPids.Count));
    }

    private void ShowStatus(MonitorStatus? status)
    {
        if (status is not null)
        {
            MilOn = status.MilOn;
            MilText = status.MilOn ? "Allumé" : "Éteint";
            MilDetails = status.DtcCount switch
            {
                0 => "Aucun code défaut confirmé",
                1 => "1 code défaut confirmé",
                var n => $"{n} codes défaut confirmés",
            };
            MilDetails += status.IsCompressionIgnition ? " · moteur diesel" : " · moteur essence";
        }
        else
        {
            MilOn = false;
            MilText = "Inconnu";
            MilDetails = "Le véhicule n'a pas répondu au PID 01 01.";
        }
    }

    private void ClearResults()
    {
        Vin = VinDetails = MilText = MilDetails = BatteryText = BatteryDetails = ProtocolText = AdapterText = null;
        MilOn = false;
        BatteryLevel = BatteryLevel.Unknown;
        Adapter = null;
        Ecus.Clear();
    }

    private void OnExchange(object? sender, ElmExchangeEventArgs e)
    {
        var response = e.Response.Replace("\r\n", " | ").Replace('\r', '|').Replace('\n', '|').Trim('|', ' ');
        var line = $"{e.Timestamp:HH:mm:ss.fff}  > {e.Command,-8} < {(e.IsTimeout ? "[délai dépassé] " : "")}{response}";
        Application.Current?.Dispatcher.BeginInvoke(() => AddLog(line));
    }

    private void AddLog(string line)
    {
        Log.Add(line);
        while (Log.Count > MaxLogLines)
            Log.RemoveAt(0);
    }
}
