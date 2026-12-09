using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;

namespace CheckCar.Core.Emissions;

/// <summary>
/// Lit tout ce qui concerne l'antipollution : autotests (PID 01 et 41), données figées (mode 02)
/// et résultats détaillés des tests embarqués (mode 06).
/// </summary>
public sealed class EmissionsReader(ObdService service)
{
    private Elm327Client Elm => service.Elm;

    // ------------------------------------------------------------------ autotests

    /// <summary>
    /// Lit l'état des autotests depuis l'effacement des codes et pendant le trajet en cours,
    /// ainsi que les compteurs utiles (distance et démarrages depuis l'effacement).
    /// </summary>
    /// <param name="supportedPids">PIDs du mode 01 gérés par le véhicule, pour éviter les requêtes inutiles (null = tout essayer).</param>
    /// <exception cref="ObdCommunicationException">Si le PID 01 01 ne peut pas être lu.</exception>
    public async Task<ReadinessReport> ReadReadinessAsync(
        IReadOnlyCollection<byte>? supportedPids = null, CancellationToken ct = default)
    {
        var sinceCleared = await ReadStatusPidAsync(0x01, null, ct).ConfigureAwait(false);
        if (sinceCleared.Status is null)
            throw new ObdCommunicationException("0101", sinceCleared.Error);

        bool Supported(byte pid) => supportedPids is null || supportedPids.Contains(pid);

        ReadinessStatus? thisCycle = null;
        if (Supported(0x41))
            thisCycle = (await ReadStatusPidAsync(0x41, sinceCleared.Status.IsCompressionIgnition, ct).ConfigureAwait(false)).Status;

        return new ReadinessReport
        {
            SinceCleared = sinceCleared.Status,
            ThisDriveCycle = thisCycle,
            WarmUpsSinceCleared = Supported(0x30) ? await ReadCounterAsync(0x30, 1, ct).ConfigureAwait(false) : null,
            DistanceSinceClearedKm = Supported(0x31) ? await ReadCounterAsync(0x31, 2, ct).ConfigureAwait(false) : null,
            MinutesSinceCleared = Supported(0x4E) ? await ReadCounterAsync(0x4E, 2, ct).ConfigureAwait(false) : null,
            DistanceWithMilKm = Supported(0x21) ? await ReadCounterAsync(0x21, 2, ct).ConfigureAwait(false) : null,
        };
    }

    private async Task<(ReadinessStatus? Status, ElmError Error)> ReadStatusPidAsync(
        byte pid, bool? diesel, CancellationToken ct)
    {
        var response = await Elm.QueryAsync($"01{pid:X2}", ct: ct).ConfigureAwait(false);
        if (!response.IsSuccess)
            return (null, response.Error);

        var payloads = response.Messages
            .Where(m => m.Data.Length >= 6 && m.Data[0] == 0x41 && m.Data[1] == pid)
            .Select(m => m.Data[2..6])
            .ToList();
        if (payloads.Count == 0)
            return (null, ElmError.NoData);

        // Le type de moteur est donné par le calculateur moteur : on l'applique à toutes les réponses
        // pour que la boîte de vitesses (bit à 0) ne fasse pas croire à un moteur essence.
        diesel ??= payloads.Any(p => (p[1] & 0x08) != 0);
        var statuses = payloads.Select(p => ReadinessDecoder.Decode(p, diesel)).ToList();
        return (ReadinessDecoder.Merge(statuses), ElmError.None);
    }

    private async Task<int?> ReadCounterAsync(byte pid, int byteCount, CancellationToken ct)
    {
        var response = await Elm.QueryAsync($"01{pid:X2}", ct: ct).ConfigureAwait(false);
        if (!response.IsSuccess)
            return null;

        foreach (var msg in response.Messages)
        {
            var d = msg.Data;
            if (d.Length >= 2 + byteCount && d[0] == 0x41 && d[1] == pid)
                return byteCount == 1 ? d[2] : d[2] << 8 | d[3];
        }

        return null;
    }

    // ------------------------------------------------------------------ données figées

    /// <summary>
    /// Lit les données figées (trame 0) de chaque calculateur qui en a enregistré.
    /// Liste vide si aucun calculateur n'a de données figées.
    /// </summary>
    public async Task<IReadOnlyList<FreezeFrame>> ReadFreezeFramesAsync(CancellationToken ct = default)
    {
        // Code défaut à l'origine des données figées : « 42 02 00 [code] » (0000 = aucune donnée).
        var trigger = await Elm.QueryAsync("020200", ct: ct).ConfigureAwait(false);
        if (!trigger.IsSuccess)
            return [];

        var triggers = new Dictionary<string, string>();
        foreach (var msg in trigger.Messages)
        {
            var d = msg.Data;
            if (d.Length >= 5 && d[0] == 0x42 && d[1] == 0x02 && (d[3] != 0 || d[4] != 0))
                triggers.TryAdd(msg.EcuId, DtcCodec.Decode(d[3], d[4]));
        }

        if (triggers.Count == 0)
            return [];

        var supported = await ReadSupportedAsync("02", 0x42, frameByte: true, ct).ConfigureAwait(false);

        var frames = new List<FreezeFrame>();
        foreach (var (ecu, code) in triggers)
        {
            var pids = supported.TryGetValue(ecu, out var set) && set.Count > 0
                ? set.Where(p => p != 0x02 && p % 0x20 != 0)
                : FreezeFrameDecoder.FallbackPids;

            var values = new List<FreezeFrameValue>();
            foreach (var pid in pids)
            {
                if (pid != 0x03 && Live.PidRegistry.Get(pid) is null)
                    continue; // mesure inconnue : rien de lisible à afficher

                var response = await Elm.QueryAsync($"02{pid:X2}00", ct: ct).ConfigureAwait(false);
                var msg = response.Messages.FirstOrDefault(m =>
                    m.EcuId == ecu && m.Data.Length > 3 && m.Data[0] == 0x42 && m.Data[1] == pid);
                if (msg is not null && FreezeFrameDecoder.DecodeValue(pid, msg.Data.AsSpan(3)) is { } value)
                    values.Add(value);
            }

            frames.Add(new FreezeFrame(ecu, ObdDecoders.DescribeEcu(ecu), code, DtcDatabase.Lookup(code), values));
        }

        return frames;
    }

    // ------------------------------------------------------------------ mode 06

    /// <summary>
    /// Lit les résultats détaillés des tests embarqués. Seul le format CAN est normalisé
    /// (unités et limites) ; sur les anciens protocoles, le résultat indique pourquoi rien n'est lu.
    /// </summary>
    public async Task<Mode06Result> ReadMonitorTestsAsync(CancellationToken ct = default)
    {
        if (!Elm.Protocol.IsCan())
        {
            return Mode06Result.Unavailable(
                "Sur ce protocole (véhicule ancien, avant le CAN), les résultats détaillés sont codés " +
                "différemment par chaque constructeur : CheckCar ne les affiche pas.");
        }

        var supported = await ReadSupportedAsync("06", 0x46, frameByte: false, ct).ConfigureAwait(false);
        var mids = supported.Values
            .SelectMany(s => s)
            .Where(m => !Mode06Catalog.IsSupportPage(m))
            .Distinct()
            .Order()
            .ToList();

        if (mids.Count == 0)
            return Mode06Result.Unavailable("Le véhicule ne fournit pas de résultats détaillés (mode 06).");

        var tests = new List<MonitorTestResult>();
        foreach (var mid in mids)
        {
            var response = await Elm.QueryAsync($"06{mid:X2}", ct: ct).ConfigureAwait(false);
            foreach (var msg in response.Messages)
                tests.AddRange(Mode06Catalog.Decode(msg.EcuId, msg.Data).Where(t => t.Mid == mid));
        }

        return new Mode06Result(true, null, tests);
    }

    // ------------------------------------------------------------------ commun

    /// <summary>
    /// Lit les masques « éléments gérés » d'un mode (00, 20, 40… tant que la page suivante est annoncée).
    /// Mode 02 : « 42 00 00 A B C D » (n° de trame après le PID) ; mode 06 : « 46 00 A B C D ».
    /// </summary>
    private async Task<Dictionary<string, SortedSet<byte>>> ReadSupportedAsync(
        string mode, byte responseMode, bool frameByte, CancellationToken ct)
    {
        var result = new Dictionary<string, SortedSet<byte>>();
        var offset = frameByte ? 3 : 2;

        for (var page = 0x00; page <= 0xE0; page += 0x20)
        {
            var b = (byte)page;
            if (page > 0 && !result.Values.Any(s => s.Contains(b)))
                break;

            var command = mode + b.ToString("X2") + (frameByte ? "00" : "");
            var response = await Elm.QueryAsync(command, ct: ct).ConfigureAwait(false);
            if (!response.IsSuccess)
                break;

            foreach (var msg in response.Messages)
            {
                var d = msg.Data;
                if (d.Length < offset + 4 || d[0] != responseMode || d[1] != b)
                    continue;
                if (!result.TryGetValue(msg.EcuId, out var set))
                    result[msg.EcuId] = set = [];
                foreach (var item in ObdDecoders.DecodeSupportedPids(b, d.AsSpan(offset, 4)))
                    set.Add(item);
            }
        }

        return result;
    }
}
