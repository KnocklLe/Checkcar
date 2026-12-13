using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;

namespace CheckCar.Core.Live;

/// <summary>Une mesure à lire, et le calculateur qui doit y répondre.</summary>
public sealed record LiveRequest(PidDefinition Pid, string EcuId);

/// <summary>
/// Lit des mesures en temps réel. En CAN, jusqu'à 6 PIDs sont demandés en une seule requête
/// (ex. « 010C0D05 ») : c'est 3 à 6 fois plus rapide. Si le véhicule ne le gère pas,
/// on repasse automatiquement à un PID par requête.
/// </summary>
public sealed class LiveDataReader
{
    public const int MaxPidsPerRequest = 6;

    private readonly ObdService _service;
    private int _suspiciousBatches;

    public LiveDataReader(ObdService service)
    {
        _service = service;
        MultiPidEnabled = service.Elm.Protocol.IsCan();
    }

    /// <summary>True tant que les requêtes groupées fonctionnent.</summary>
    public bool MultiPidEnabled { get; private set; }

    /// <summary>
    /// Pour chaque PID disponible dans le catalogue, choisit le calculateur qui y répond
    /// (le moteur en priorité, puisque les calculateurs sont listés dans l'ordre de réponse).
    /// </summary>
    public static IReadOnlyList<LiveRequest> AvailableRequests(VehicleConnectionInfo info)
    {
        var requests = new List<LiveRequest>();
        foreach (var def in PidRegistry.All)
        {
            var ecu = info.Ecus.FirstOrDefault(e => e.SupportedPids.Contains(def.Pid));
            if (ecu is not null)
                requests.Add(new LiveRequest(def, ecu.Id));
        }

        return requests;
    }

    /// <summary>Lit une fois toutes les mesures demandées. Les mesures sans réponse sont absentes du résultat.</summary>
    public async Task<IReadOnlyDictionary<byte, double>> ReadAsync(
        IReadOnlyList<LiveRequest> requests, CancellationToken ct = default)
    {
        var result = new Dictionary<byte, double>();

        if (MultiPidEnabled)
        {
            foreach (var batch in requests.Chunk(MaxPidsPerRequest))
            {
                var found = await QueryAsync(batch, ct).ConfigureAwait(false);
                if (found is null)
                    continue; // pas de réponse du tout : rien à conclure sur les requêtes groupées

                foreach (var (pid, value) in found)
                    result[pid] = value;

                // Le véhicule répond, mais avec un seul PID (ou aucun) sur plusieurs demandés :
                // le calculateur ne gère sans doute pas les requêtes groupées.
                if (batch.Length > 1 && found.Count <= 1 && ++_suspiciousBatches >= 2)
                {
                    MultiPidEnabled = false;
                    break;
                }
            }

            if (MultiPidEnabled)
                return result;
            result.Clear();
        }

        foreach (var request in requests)
        {
            var found = await QueryAsync([request], ct).ConfigureAwait(false);
            if (found is null)
                continue;
            foreach (var (pid, value) in found)
                result[pid] = value;
        }

        return result;
    }

    /// <summary>Valeurs reçues pour ce lot, ou null si le véhicule n'a rien répondu.</summary>
    private async Task<Dictionary<byte, double>?> QueryAsync(LiveRequest[] batch, CancellationToken ct)
    {
        var command = "01" + string.Concat(batch.Select(r => r.Pid.Pid.ToString("X2")));
        var response = await _service.Elm.QueryAsync(command, ct: ct).ConfigureAwait(false);
        if (!response.IsSuccess)
            return null;

        var values = new Dictionary<byte, double>();
        var wanted = batch.ToDictionary(r => r.Pid.Pid, r => r.EcuId);
        foreach (var (ecu, pid, data) in SplitMode01(response.Messages))
        {
            // NaN : valeur que le véhicule ne donne pas (PID à plusieurs valeurs) ou impossible : ignorée.
            if (wanted.TryGetValue(pid, out var expectedEcu) && ecu == expectedEcu && PidRegistry.Get(pid) is { } def &&
                def.Decode(data) is var value && double.IsFinite(value))
                values[pid] = value;
        }

        return values;
    }

    /// <summary>
    /// Découpe des réponses « 41 0C 1A F8 0D 00 05 7B » en (PID, octets), grâce au nombre
    /// d'octets connu de chaque PID. S'arrête au premier PID inconnu.
    /// </summary>
    public static IEnumerable<(string EcuId, byte Pid, byte[] Data)> SplitMode01(IEnumerable<EcuMessage> messages)
    {
        foreach (var msg in messages)
        {
            var d = msg.Data;
            if (d.Length < 2 || d[0] != 0x41)
                continue;

            var i = 1;
            while (i < d.Length)
            {
                var pid = d[i];
                var def = PidRegistry.Get(pid);
                if (def is null || i + 1 + def.ByteCount > d.Length)
                    break;

                yield return (msg.EcuId, pid, d[(i + 1)..(i + 1 + def.ByteCount)]);
                i += 1 + def.ByteCount;
            }
        }
    }
}
