using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Core.Transport;

namespace CheckCar.Core.Obd;

/// <summary>Un calculateur ayant répondu au véhicule.</summary>
public sealed record EcuInfo(string Id, string Name, IReadOnlyCollection<byte> SupportedPids);

/// <summary>Résumé obtenu à la connexion au véhicule.</summary>
public sealed record VehicleConnectionInfo
{
    public string? AdapterVersion { get; init; }
    public ObdProtocol Protocol { get; init; }
    public string? ProtocolDescription { get; init; }
    public double? BatteryVoltage { get; init; }
    public VinInfo? Vin { get; init; }
    public MonitorStatus? Status { get; init; }
    public IReadOnlyList<EcuInfo> Ecus { get; init; } = [];

    /// <summary>Ce que l'adaptateur sait faire (null si la vérification n'a pas pu se faire).</summary>
    public AdapterReport? Adapter { get; init; }

    /// <summary>Moteur tournant à la connexion (régime &gt; 300 tr/min), null si le régime n'a pas pu être lu.</summary>
    public bool? EngineRunning { get; init; }
}

/// <summary>Le véhicule n'a pas répondu à la première requête OBD.</summary>
public sealed class VehicleNotRespondingException(ElmError error, double? batteryVoltage)
    : Exception(BuildMessage(error, batteryVoltage))
{
    public ElmError Error { get; } = error;

    /// <summary>Tension lue par l'adaptateur avant la question au véhicule (null si l'adaptateur ne la donne pas).</summary>
    public double? BatteryVoltage { get; } = batteryVoltage;

    private static string BuildMessage(ElmError error, double? voltage)
    {
        var msg = "Le véhicule ne répond pas : " + error.Describe() + ".";
        if (voltage is < 11.5)
            msg += $" Tension mesurée : {voltage:0.0} V, le contact n'est probablement pas mis.";
        else
            msg += " Vérifiez que le contact est mis (ou le moteur démarré) et que la prise est bien enfoncée.";
        if (voltage is not null)
            msg += " Pour mesurer seulement la batterie contact coupé, utilisez « Batterie seule ».";
        return msg;
    }
}

/// <summary>Opérations OBD-II de haut niveau (au-dessus du protocole ELM327).</summary>
public sealed class ObdService(IObdTransport transport)
{
    public Elm327Client Elm { get; } = new(transport);

    /// <summary>
    /// Ouvre la liaison, initialise l'adaptateur, trouve le protocole du véhicule et lit
    /// les informations de base (VIN, voyant moteur, calculateurs, tension).
    /// </summary>
    public async Task<VehicleConnectionInfo> ConnectAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report("Ouverture de la liaison avec l'adaptateur…");
        if (!Elm.Transport.IsOpen)
            await Elm.Transport.OpenAsync(ct).ConfigureAwait(false);

        progress?.Report("Initialisation de l'adaptateur…");
        await Elm.InitializeAsync(ct).ConfigureAwait(false);

        progress?.Report("Mesure de la tension batterie…");
        var voltage = await Elm.ReadBatteryVoltageAsync(ct).ConfigureAwait(false);

        progress?.Report("Recherche du protocole du véhicule (jusqu'à 20 s)…");
        var first = await Elm.ConnectToVehicleAsync(ct).ConfigureAwait(false);
        if (!first.IsSuccess)
            throw new VehicleNotRespondingException(first.Error, voltage);

        var protocolDescription = await Elm.DescribeProtocolAsync(ct).ConfigureAwait(false);

        progress?.Report("Lecture des capteurs disponibles…");
        var supported = await ReadSupportedPidsAsync(first, ct).ConfigureAwait(false);

        progress?.Report("Lecture du voyant moteur…");
        var status = await ReadMonitorStatusAsync(ct).ConfigureAwait(false);

        progress?.Report("Lecture du numéro de châssis (VIN)…");
        var vin = await ReadVinAsync(ct).ConfigureAwait(false);

        // Moteur arrêté ou tournant : indispensable pour juger la tension de la batterie.
        var engineRunning = supported.Values.Any(set => set.Contains(0x0C))
            ? await ReadEngineRunningAsync(ct).ConfigureAwait(false)
            : null;

        progress?.Report("Vérification de l'adaptateur…");
        AdapterReport? adapter = null;
        try
        {
            adapter = await AdapterCheck.RunAsync(Elm, ct).ConfigureAwait(false);
            Elm.Capabilities = adapter;
        }
        catch (Exception ex) when (ex is TimeoutException or ObdCommunicationException)
        {
            // La vérification est un plus : la connexion reste utilisable sans elle.
        }

        progress?.Report("Connecté.");
        return new VehicleConnectionInfo
        {
            AdapterVersion = Elm.AdapterVersion,
            Protocol = Elm.Protocol,
            ProtocolDescription = protocolDescription,
            BatteryVoltage = voltage,
            Vin = vin is null ? null : VinDecoder.Decode(vin),
            Status = status,
            Ecus = supported
                .Select(kv => new EcuInfo(kv.Key, ObdDecoders.DescribeEcu(kv.Key), kv.Value))
                .ToList(),
            Adapter = adapter,
            EngineRunning = engineRunning,
        };
    }

    /// <summary>Lit le régime moteur (PID 0C) : vrai au-delà de 300 tr/min, null si le véhicule ne répond pas.</summary>
    public async Task<bool?> ReadEngineRunningAsync(CancellationToken ct = default)
    {
        var response = await Elm.QueryAsync("010C", ct: ct).ConfigureAwait(false);
        if (!response.IsSuccess)
            return null;

        foreach (var msg in response.Messages)
        {
            if (msg.Data.Length >= 4 && msg.Data[0] == 0x41 && msg.Data[1] == 0x0C)
                return (msg.Data[2] * 256 + msg.Data[3]) / 4.0 > 300;
        }

        return null;
    }

    /// <summary>
    /// Mode « batterie seule » : ouvre la liaison, initialise l'adaptateur et lit la tension, sans jamais
    /// questionner la voiture. Aucune trame n'est envoyée sur la prise OBD : une voiture endormie (contact coupé)
    /// n'est pas réveillée, et la tension mesurée est bien celle « au repos ».
    /// </summary>
    /// <exception cref="ElmException">Si l'adaptateur ne répond pas ou ne donne pas la tension.</exception>
    public async Task<VehicleConnectionInfo> ConnectAdapterOnlyAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report("Ouverture de la liaison avec l'adaptateur…");
        if (!Elm.Transport.IsOpen)
            await Elm.Transport.OpenAsync(ct).ConfigureAwait(false);

        progress?.Report("Initialisation de l'adaptateur…");
        await Elm.InitializeAsync(ct).ConfigureAwait(false);

        progress?.Report("Mesure de la tension batterie…");
        var voltage = await Elm.ReadBatteryVoltageAsync(ct).ConfigureAwait(false)
                      ?? throw new ElmException(
                          "L'adaptateur répond mais ne donne pas la tension de la batterie (commande AT RV refusée) : " +
                          "le mode « batterie seule » est impossible avec cet adaptateur. Utilisez un multimètre.");

        progress?.Report("Connecté (batterie seule).");
        return new VehicleConnectionInfo
        {
            AdapterVersion = Elm.AdapterVersion,
            Protocol = ObdProtocol.Unknown,
            BatteryVoltage = voltage,
        };
    }

    /// <summary>
    /// Lit, pour chaque calculateur, la liste des PIDs du mode 01 qu'il gère
    /// (requêtes 0100, 0120, 0140… tant que le dernier bit annonce la page suivante).
    /// </summary>
    public async Task<Dictionary<string, SortedSet<byte>>> ReadSupportedPidsAsync(
        ObdResponse? first = null, CancellationToken ct = default)
    {
        var result = new Dictionary<string, SortedSet<byte>>();

        void Accumulate(ObdResponse response, byte basePid)
        {
            foreach (var msg in response.Messages)
            {
                if (msg.Data.Length < 6 || msg.Data[0] != 0x41 || msg.Data[1] != basePid)
                    continue;
                if (!result.TryGetValue(msg.EcuId, out var set))
                    result[msg.EcuId] = set = [];
                foreach (var pid in ObdDecoders.DecodeSupportedPids(basePid, msg.Data.AsSpan(2, 4)))
                    set.Add(pid);
            }
        }

        first ??= await Elm.QueryAsync("0100", ct: ct).ConfigureAwait(false);
        if (!first.IsSuccess)
            return result;
        Accumulate(first, 0x00);

        for (var basePid = 0x20; basePid <= 0xE0; basePid += 0x20)
        {
            var b = (byte)basePid;
            if (!result.Values.Any(s => s.Contains(b)))
                break;

            var response = await Elm.QueryAsync($"01{b:X2}", ct: ct).ConfigureAwait(false);
            if (!response.IsSuccess)
                break;
            Accumulate(response, b);
        }

        return result;
    }

    /// <summary>Voyant moteur et nombre de codes défaut (cumul de tous les calculateurs).</summary>
    public async Task<MonitorStatus?> ReadMonitorStatusAsync(CancellationToken ct = default)
    {
        var response = await Elm.QueryAsync("0101", ct: ct).ConfigureAwait(false);
        if (!response.IsSuccess)
            return null;

        MonitorStatus? total = null;
        foreach (var msg in response.Messages)
        {
            if (msg.Data.Length < 6 || msg.Data[0] != 0x41 || msg.Data[1] != 0x01)
                continue;
            var s = ObdDecoders.DecodeMonitorStatus(msg.Data.AsSpan(2, 4));
            total = total is null
                ? s
                : new MonitorStatus(total.MilOn || s.MilOn, total.DtcCount + s.DtcCount,
                    total.IsCompressionIgnition || s.IsCompressionIgnition);
        }

        return total;
    }

    // ------------------------------------------------------------------ codes défaut

    /// <summary>
    /// Lit les codes confirmés (03), en attente (07) et permanents (0A) de tous les calculateurs,
    /// fusionne les doublons et ajoute la description de chaque code.
    /// </summary>
    /// <exception cref="ObdCommunicationException">Si la lecture des codes confirmés échoue.</exception>
    public async Task<DtcReadResult> ReadDtcsAsync(CancellationToken ct = default)
    {
        var (stored, storedError) = await ReadDtcModeAsync("03", 0x43, ct).ConfigureAwait(false);
        if (stored is null)
            throw new ObdCommunicationException("03", storedError);

        var (pending, _) = await ReadDtcModeAsync("07", 0x47, ct).ConfigureAwait(false);
        var (permanent, _) = await ReadDtcModeAsync("0A", 0x4A, ct).ConfigureAwait(false);
        var status = await ReadMonitorStatusAsync(ct).ConfigureAwait(false);

        var merged = new Dictionary<(string Ecu, string Code), DtcStatus>();
        void Merge(IEnumerable<(string Ecu, string Code)>? items, DtcStatus flag)
        {
            foreach (var key in items ?? [])
                merged[key] = merged.GetValueOrDefault(key) | flag;
        }

        Merge(stored, DtcStatus.Stored);
        Merge(pending, DtcStatus.Pending);
        Merge(permanent, DtcStatus.Permanent);

        var codes = merged
            .Select(kv => new DtcEntry(
                kv.Key.Code,
                kv.Value,
                kv.Key.Ecu,
                ObdDecoders.DescribeEcu(kv.Key.Ecu),
                DtcDatabase.Lookup(kv.Key.Code)))
            .OrderBy(e => e.Status.HasFlag(DtcStatus.Stored) ? 0 : e.Status.HasFlag(DtcStatus.Pending) ? 1 : 2)
            .ThenByDescending(e => e.Info.Severity)
            .ThenBy(e => e.Code, StringComparer.Ordinal)
            .ToList();

        return new DtcReadResult
        {
            Codes = codes,
            Status = status,
            PermanentSupported = permanent is not null,
        };
    }

    /// <summary>
    /// Lit un mode de codes défaut. Renvoie une liste vide si le véhicule répond « NO DATA »
    /// (aucun code), ou null si la requête a échoué.
    /// </summary>
    private async Task<(List<(string Ecu, string Code)>? Codes, ElmError Error)> ReadDtcModeAsync(
        string command, byte responseMode, CancellationToken ct)
    {
        var response = await Elm.QueryAsync(command, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (response.Error == ElmError.NoData)
            return ([], ElmError.None);
        if (!response.IsSuccess)
            return (null, response.Error);

        var codes = new List<(string, string)>();
        var answered = false;
        foreach (var msg in response.Messages)
        {
            if (msg.Data.Length == 0 || msg.Data[0] != responseMode)
                continue;
            answered = true;
            foreach (var code in ObdDecoders.DecodeDtcs(msg.Data))
                codes.Add((msg.EcuId, code));
        }

        // Seulement des refus (7F) : le mode n'est pas géré.
        return answered ? (codes, ElmError.None) : (null, ElmError.NoData);
    }

    /// <summary>
    /// Efface les codes défaut (mode 04). Efface aussi les données figées et remet à zéro
    /// les tests antipollution. Les codes permanents ne sont pas effacés.
    /// </summary>
    public async Task<DtcClearResult> ClearDtcsAsync(CancellationToken ct = default)
    {
        var response = await Elm.QueryAsync("04", TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

        var accepted = response.Messages
            .Where(m => m.Data.Length >= 1 && m.Data[0] == 0x44)
            .Select(m => m.EcuId)
            .Distinct()
            .ToList();

        var refused = response.Messages
            .Where(m => m.Data.Length >= 3 && m.Data[0] == 0x7F && m.Data[1] == 0x04 && m.Data[2] != 0x78)
            .Where(m => !accepted.Contains(m.EcuId))
            .Select(m => (m.EcuId, m.Data[2]))
            .Distinct()
            .ToList();

        return new DtcClearResult { AcceptedBy = accepted, RefusedBy = refused, Error = response.Error };
    }

    // ------------------------------------------------------------------ identification

    /// <summary>Numéro de châssis (mode 09 PID 02), ou null si le véhicule ne le fournit pas.</summary>
    public async Task<string?> ReadVinAsync(CancellationToken ct = default)
    {
        var response = await Elm.QueryAsync("0902", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (!response.IsSuccess)
            return null;

        // Un VIN par calculateur : on prend le premier complet (en général le moteur).
        foreach (var group in response.Messages.GroupBy(m => m.EcuId))
        {
            var vin = ObdDecoders.DecodeVin(group.Select(m => m.Data));
            if (vin is not null)
                return vin;
        }

        return null;
    }
}
