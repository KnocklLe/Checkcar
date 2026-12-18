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
    private SavedConnection? _savedConnection;
    private int? _lastUsedBaudRate;

    public ConnectionViewModel()
    {
        RefreshPorts();

        _savedConnection = ConnectionPreferences.Load();
        if (_savedConnection is not null)
        {
            ApplySavedConnection(_savedConnection);
            _isManualExpanded = false;
        }
        else
        {
            SelectedKind = Ports.Count > 0 ? ConnectionKind.Serial : ConnectionKind.Simulator;
            _isManualExpanded = true;
        }

        _session.PropertyChanged += (_, e) =>
        {
            // Le voyant moteur change après un effacement des codes : on garde la carte à jour.
            if (e.PropertyName == nameof(VehicleSession.Info) && _session.Info is { } info)
                ShowStatus(info.Status);

            // Liaison perdue (adaptateur débranché, Bluetooth coupé) : la session s'est fermée toute seule.
            if (e.PropertyName == nameof(VehicleSession.IsConnected) && !_session.IsConnected && IsConnected
                && _session.ConnectionLostMessage is not null)
            {
                IsConnected = false;
                IsAdapterOnly = false;
                ClearResults();
                StatusMessage = null;
                ErrorMessage = _session.ConnectionLostMessage ?? "La liaison avec l'adaptateur est perdue. Reconnectez-vous.";
                AddLog("!!! " + ErrorMessage);
            }
        };
    }

    /// <summary>Demande d'ouverture de la page « Codes défaut ».</summary>
    public event Action? ShowDtcRequested;

    // ------------------------------------------------------------------ connexion mémorisée

    public bool HasSavedConnection => _savedConnection is not null;

    public string? SavedConnectionTitle => _savedConnection switch
    {
        { Kind: ConnectionKind.Serial, PortName: { } port } => $"Adaptateur USB/Bluetooth · {port}",
        { Kind: ConnectionKind.Wifi, Host: { } host } => $"Adaptateur WiFi · {host}",
        _ => null,
    };

    public string? SavedConnectionDetail
    {
        get
        {
            if (_savedConnection is not { } saved)
                return null;

            var parts = new List<string>();
            if (saved.Kind == ConnectionKind.Serial && saved.BaudRate is { } baud)
                parts.Add($"{baud.ToString("N0", Fr)} bauds");
            else if (saved.Kind == ConnectionKind.Wifi && saved.Port is { } port)
                parts.Add($"port {port}");

            if (!string.IsNullOrWhiteSpace(saved.VehicleLabel))
                parts.Add(saved.VehicleLabel);

            return parts.Count > 0 ? string.Join(" · ", parts) : null;
        }
    }

    /// <summary>Volet « Autre adaptateur ou simulateur » : ouvert par défaut au premier lancement, replié si une connexion rapide existe.</summary>
    [ObservableProperty]
    private bool _isManualExpanded = true;

    /// <summary>Vérification de l'adaptateur : dépliée seulement si l'adaptateur a des limitations.</summary>
    [ObservableProperty]
    private bool _isAdapterCheckExpanded;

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
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(QuickConnectCommand), nameof(DetectAdapterCommand),
        nameof(DisconnectCommand), nameof(CancelCommand), nameof(BatteryOnlyCommand), nameof(QuickBatteryOnlyCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(QuickConnectCommand), nameof(DetectAdapterCommand),
        nameof(DisconnectCommand), nameof(BatteryOnlyCommand), nameof(QuickBatteryOnlyCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(IsVehicleConnected))]
    private bool _isConnected;

    public bool IsIdle => !IsBusy && !IsConnected;

    /// <summary>Connecté en mode « batterie seule » (la voiture n'est pas interrogée).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVehicleConnected))]
    private bool _isAdapterOnly;

    /// <summary>Connecté et la voiture répond (cartes VIN, voyant, calculateurs).</summary>
    public bool IsVehicleConnected => IsConnected && !IsAdapterOnly;

    [ObservableProperty]
    private string? _statusMessage;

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

        SelectedPort = Ports.FirstOrDefault(p => string.Equals(p.PortName, previous, StringComparison.OrdinalIgnoreCase))
                       ?? Ports.FirstOrDefault();
        SelectedBaud ??= BaudOptions[0];
        DetectAdapterCommand.NotifyCanExecuteChanged();
    }

    private bool CanConnect() => !IsBusy && !IsConnected;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task ConnectAsync() => ConnectCoreAsync(CreateTransportAsync, expandManualOnFailure: false);

    /// <summary>
    /// « Batterie seule » : contact coupé, l'adaptateur mesure la tension sans interroger la voiture
    /// (pour le carnet batterie et la recherche de décharge).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task BatteryOnlyAsync() =>
        ConnectCoreAsync(CreateTransportAsync, expandManualOnFailure: false, adapterOnly: true);

    private bool CanQuickConnect() => CanConnect() && HasSavedConnection;

    [RelayCommand(CanExecute = nameof(CanQuickConnect))]
    private async Task QuickConnectAsync()
    {
        if (PrepareSavedConnection())
            await ConnectCoreAsync(CreateTransportAsync, expandManualOnFailure: true);
    }

    [RelayCommand(CanExecute = nameof(CanQuickConnect))]
    private async Task QuickBatteryOnlyAsync()
    {
        if (PrepareSavedConnection())
            await ConnectCoreAsync(CreateTransportAsync, expandManualOnFailure: true, adapterOnly: true);
    }

    /// <summary>Remet les réglages de la connexion mémorisée ; faux si l'adaptateur n'est pas branché.</summary>
    private bool PrepareSavedConnection()
    {
        if (_savedConnection is not { } saved)
            return false;

        ErrorMessage = null;
        if (saved.Kind == ConnectionKind.Serial)
        {
            RefreshPorts();
            var match = Ports.FirstOrDefault(p =>
                string.Equals(p.PortName, saved.PortName, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                ErrorMessage = $"L'adaptateur n'est pas branché (port {saved.PortName} introuvable). Branchez-le ou choisissez un autre adaptateur.";
                IsManualExpanded = true;
                return false;
            }

            SelectedKind = ConnectionKind.Serial;
            SelectedPort = match;
            SelectedBaud = BaudOptions.FirstOrDefault(b => b.Value == saved.BaudRate) ?? BaudOptions[0];
        }
        else if (saved.Kind == ConnectionKind.Wifi)
        {
            SelectedKind = ConnectionKind.Wifi;
            if (!string.IsNullOrWhiteSpace(saved.Host))
                WifiHost = saved.Host;
            if (saved.Port is > 0 and <= 65535)
                WifiPort = saved.Port.Value.ToString(CultureInfo.InvariantCulture);
        }

        return true;
    }

    private bool CanDetectAdapter() => CanConnect() && Ports.Count > 0;

    [RelayCommand(CanExecute = nameof(CanDetectAdapter))]
    private async Task DetectAdapterAsync()
    {
        RefreshPorts();
        if (Ports.Count == 0)
        {
            ErrorMessage = "Aucun port COM détecté. Branchez l'adaptateur puis cliquez sur « Actualiser ».";
            return;
        }

        await ConnectCoreAsync(DetectAllPortsTransportAsync, expandManualOnFailure: false);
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
        IsAdapterOnly = false;
        ClearResults();
        StatusMessage = "Déconnecté.";
        AddLog("--- Déconnecté");
    }

    [RelayCommand]
    private void ShowDtc() => ShowDtcRequested?.Invoke();

    [RelayCommand]
    private void CopyLog()
    {
        if (Log.Count == 0)
            return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, Log));
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            ErrorMessage = "Le presse-papiers est occupé par un autre logiciel. Réessayez dans un instant.";
        }
    }

    [RelayCommand]
    private void ClearLog() => Log.Clear();

    // ------------------------------------------------------------------ logique

    private async Task ConnectCoreAsync(
        Func<CancellationToken, Task<IObdTransport>> createTransport,
        bool expandManualOnFailure,
        bool adapterOnly = false)
    {
        ErrorMessage = null;
        _lastUsedBaudRate = null;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IObdTransport? transport = null;
        ObdService? service = null;
        var attached = false;

        try
        {
            transport = await createTransport(ct);

            // Démo : « batterie seule » veut dire contact coupé, la voiture virtuelle s'arrête aussi.
            if (adapterOnly && transport is SimulatedTransport sim)
                sim.Emulator.Vehicle.StopEngine();

            AddLog(adapterOnly
                ? $"--- Batterie seule via {transport.Description} (la voiture n'est pas interrogée)"
                : $"--- Connexion via {transport.Description}");

            service = new ObdService(transport);
            service.Elm.Exchange += OnExchange;

            var progress = new Progress<string>(msg => StatusMessage = msg);
            var info = adapterOnly
                ? await service.ConnectAdapterOnlyAsync(progress, ct)
                : await service.ConnectAsync(progress, ct);

            IsAdapterOnly = adapterOnly;
            ShowResults(info);
            _session.Attach(service, info, adapterOnly);
            attached = true;
            IsConnected = true;
            StatusMessage = adapterOnly
                ? $"Batterie seule via {transport.Description} : la voiture n'est pas interrogée, seule la tension est lue."
                : $"Connecté via {transport.Description}.";
            if (!adapterOnly)
                RememberConnectionIfReal(info);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Connexion annulée.";
        }
        catch (Exception ex) when (ex is ElmException or VehicleNotRespondingException or IOException
                                       or InvalidOperationException or TimeoutException)
        {
            ErrorMessage = ex.Message;
            StatusMessage = null;
            AddLog("!!! " + ex.Message);
            if (expandManualOnFailure)
                IsManualExpanded = true;
        }
        finally
        {
            // Échec, annulation ou erreur inattendue : la liaison est toujours refermée (sinon le port COM reste bloqué).
            if (!attached)
            {
                if (service is not null)
                    service.Elm.Exchange -= OnExchange;
                if (transport is not null)
                    await transport.DisposeAsync();
            }

            IsBusy = false;
            _cts.Dispose();
            _cts = null;
        }
    }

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

                _lastUsedBaudRate = baud.Value;
                return new SerialTransport(portName, baud.Value);
            }
        }
    }

    private async Task<IObdTransport> DetectAllPortsTransportAsync(CancellationToken ct)
    {
        var portNames = Ports.Select(p => p.PortName).ToList();
        var progress = new Progress<string>(msg => StatusMessage = msg);
        var detected = await SerialPortDiscovery.DetectAsync(portNames, progress, ct)
            ?? throw new InvalidOperationException(
                $"Aucun adaptateur n'a répondu sur {string.Join(", ", portNames)}. Vérifiez qu'il est branché et que le contact est mis.");

        AddLog($"--- Adaptateur détecté sur {detected.PortName} à {detected.BaudRate} bauds : {detected.Version}");
        SelectedKind = ConnectionKind.Serial;
        SelectedPort = Ports.FirstOrDefault(p =>
            string.Equals(p.PortName, detected.PortName, StringComparison.OrdinalIgnoreCase)) ?? SelectedPort;
        SelectedBaud = BaudOptions.FirstOrDefault(b => b.Value == detected.BaudRate) ?? BaudOptions[0];
        _lastUsedBaudRate = detected.BaudRate;

        return new SerialTransport(detected.PortName, detected.BaudRate);
    }

    private void ApplySavedConnection(SavedConnection saved)
    {
        if (saved.Kind == ConnectionKind.Serial)
        {
            var match = Ports.FirstOrDefault(p =>
                string.Equals(p.PortName, saved.PortName, StringComparison.OrdinalIgnoreCase));
            SelectedKind = ConnectionKind.Serial;
            if (match is not null)
                SelectedPort = match;
            SelectedBaud = BaudOptions.FirstOrDefault(b => b.Value == saved.BaudRate) ?? BaudOptions[0];
        }
        else if (saved.Kind == ConnectionKind.Wifi)
        {
            SelectedKind = ConnectionKind.Wifi;
            if (!string.IsNullOrWhiteSpace(saved.Host))
                WifiHost = saved.Host;
            if (saved.Port is > 0 and <= 65535)
                WifiPort = saved.Port.Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void RememberConnectionIfReal(VehicleConnectionInfo info)
    {
        if (SelectedKind is not (ConnectionKind.Serial or ConnectionKind.Wifi))
            return;

        var vehicleParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(info.Vin?.Manufacturer))
            vehicleParts.Add(info.Vin.Manufacturer);
        if (info.Vin?.ModelYear is { } year)
            vehicleParts.Add(year.ToString(Fr));
        var vehicleLabel = vehicleParts.Count > 0 ? string.Join(" · ", vehicleParts) : null;

        SavedConnection saved;
        if (SelectedKind == ConnectionKind.Serial)
        {
            if (SelectedPort is not { } port)
                return;
            saved = new SavedConnection
            {
                Kind = ConnectionKind.Serial,
                PortName = port.PortName,
                PortDescription = port.FriendlyName,
                BaudRate = _lastUsedBaudRate ?? SelectedBaud?.Value,
                VehicleLabel = vehicleLabel,
                SavedAt = DateTime.Now,
            };
        }
        else
        {
            var host = WifiHost.Trim();
            if (host.Length == 0)
                return;
            int? port = int.TryParse(WifiPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
            saved = new SavedConnection
            {
                Kind = ConnectionKind.Wifi,
                Host = host,
                Port = port,
                VehicleLabel = vehicleLabel,
                SavedAt = DateTime.Now,
            };
        }

        ConnectionPreferences.Save(saved);
        _savedConnection = saved;
        OnPropertyChanged(nameof(HasSavedConnection));
        OnPropertyChanged(nameof(SavedConnectionTitle));
        OnPropertyChanged(nameof(SavedConnectionDetail));
        QuickConnectCommand.NotifyCanExecuteChanged();
        IsManualExpanded = false;
    }

    private void ShowResults(VehicleConnectionInfo info)
    {
        if (IsAdapterOnly)
        {
            ClearResults();
            var (onlyLevel, onlyText) = BatteryAssessment.Assess(info.BatteryVoltage, engineRunning: false);
            BatteryLevel = onlyLevel;
            BatteryText = info.BatteryVoltage is { } volts ? volts.ToString("0.0", Fr) + " V" : "—";
            BatteryDetails = onlyText;
            AdapterText = info.AdapterVersion ?? "Adaptateur inconnu";
            return;
        }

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
        var (level, text) = BatteryAssessment.Assess(info.BatteryVoltage, info.EngineRunning);
        BatteryLevel = level;
        BatteryText = info.BatteryVoltage is { } v ? v.ToString("0.0", Fr) + " V" : "—";
        BatteryDetails = text;

        // Protocole et adaptateur
        ProtocolText = info.Protocol.DisplayName();
        AdapterText = info.AdapterVersion ?? "Adaptateur inconnu";
        Adapter = info.Adapter;
        IsAdapterCheckExpanded = info.Adapter is { Verdict: not AdapterVerdict.Good };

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
        IsAdapterCheckExpanded = false;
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
