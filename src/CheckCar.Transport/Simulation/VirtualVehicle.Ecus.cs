using System.Text;
using CheckCar.Core.Obd;

namespace CheckCar.Transport.Simulation;

/// <summary>Un calculateur de la voiture de démo joignable en diagnostic constructeur (UDS ou KWP2000).</summary>
public sealed class VirtualEcu
{
    public required string Name { get; init; }

    /// <summary>Identifiants CAN 11 bits des demandes et des réponses (ex. 740 → 760).</summary>
    public required uint RequestId { get; init; }

    public required uint ResponseId { get; init; }

    /// <summary>Adresse en CAN 29 bits (18DA xx F1).</summary>
    public required byte Target29 { get; init; }

    /// <summary>True : ne parle que KWP2000 (codes en 2 octets, pas d'identification UDS).</summary>
    public bool Kwp { get; init; }

    /// <summary>Codes défaut : code, type de défaut (UDS), octet d'état.</summary>
    public List<(string Code, byte FaultType, byte Status)> Dtcs { get; init; } = [];

    /// <summary>Identifiants texte lisibles en UDS (F197 nom, F187 référence, F195 logiciel).</summary>
    public Dictionary<ushort, string> Identifiers { get; init; } = [];

    /// <summary>False : le calculateur ne connaît pas le numéro de châssis (UDS F190 / KWP 1A 90 refusés).</summary>
    public bool HasVin { get; init; } = true;

    /// <summary>Numéro de châssis enregistré s'il diffère de celui de la voiture (calculateur d'occasion).</summary>
    public string? VinOverride { get; set; }

    /// <summary>Nombre de réponses « en attente » (7F xx 78) avant la vraie réponse (tests).</summary>
    public int PendingReplies { get; set; }

    /// <summary>Si true, refuse l'effacement (7F 14 22), comme un airbag qui garde un défaut de choc.</summary>
    public bool RefuseClear { get; set; }
}

public sealed partial class VirtualVehicle
{
    /// <summary>Calculateurs hors moteur et boîte (adresses habituelles chez Renault).</summary>
    public List<VirtualEcu> OtherEcus { get; } =
    [
        new()
        {
            Name = "ABS",
            RequestId = 0x740, ResponseId = 0x760, Target29 = 0x28,
            // Capteur de roue avant gauche intermittent : mémorisé, plus présent.
            Dtcs = [("C0035", 0x1F, 0x28)],
            Identifiers = { [0xF197] = "ABS ESP", [0xF187] = "476600123R", [0xF195] = "MK100 2.1" },
        },
        new()
        {
            Name = "Airbag",
            RequestId = 0x752, ResponseId = 0x772, Target29 = 0x58,
            HasVin = false,
            Identifiers = { [0xF197] = "AIRBAG", [0xF187] = "985101234R", [0xF195] = "ACU 4.0" },
        },
        new()
        {
            Name = "UCH",
            RequestId = 0x745, ResponseId = 0x765, Target29 = 0x40,
            // Code constructeur, circuit ouvert, présent.
            Dtcs = [("B1A47", 0x13, 0x09)],
            Identifiers = { [0xF197] = "UCH", [0xF187] = "284B12345R", [0xF195] = "BCM 07.3" },
        },
        new()
        {
            Name = "Tableau de bord",
            RequestId = 0x743, ResponseId = 0x763, Target29 = 0x60,
            // Perte de communication avec l'ABS, ancienne (mémorisée).
            Dtcs = [("U0121", 0x00, 0x28)],
            Identifiers = { [0xF197] = "CLUSTER", [0xF187] = "248108765R" },
            // Tableau de bord d'occasion, venu d'une autre voiture : le contrôle avant achat doit le signaler.
            VinOverride = "VF1RFB00XH7654321",
        },
        new()
        {
            Name = "Direction assistée",
            RequestId = 0x742, ResponseId = 0x762, Target29 = 0x30,
            Kwp = true,
        },
    ];

    /// <summary>
    /// Répond à une demande adressée à un seul calculateur (en-tête « physique » : ATSH 740, ATSH DA28F1…).
    /// Renvoie l'identifiant CAN de chaque réponse et son contenu.
    /// </summary>
    public IReadOnlyList<(uint ResponseId, byte[] Payload)> RespondPhysical(uint requestId, bool is29Bit, byte[] request)
    {
        if (request.Length == 0)
            return [];

        // Moteur et boîte : OBD (modes 01 à 0A) et UDS.
        var obdEcu = is29Bit
            ? ((requestId >> 8) & 0xFF) switch { 0x10 => EngineEcu, 0x18 => TransmissionEcu, _ => -1 }
            : requestId switch { 0x7E0 => EngineEcu, 0x7E1 => TransmissionEcu, _ => -1 };
        if (obdEcu == TransmissionEcu && !HasTransmissionEcu)
            obdEcu = -1;

        if (obdEcu >= 0)
        {
            var responseId = is29Bit ? 0x18DAF100u | (obdEcu == EngineEcu ? 0x10u : 0x18u) : 0x7E8u + (uint)obdEcu;
            if (request[0] <= 0x0A)
                return Respond(request).Where(r => r.Ecu == obdEcu).Select(r => (responseId, r.Payload)).ToList();
            return UdsObd(obdEcu, request) is { } payload ? [(responseId, payload)] : [];
        }

        var ecu = OtherEcus.FirstOrDefault(e => is29Bit ? e.Target29 == ((requestId >> 8) & 0xFF) : e.RequestId == requestId);
        if (ecu is null)
            return [];

        var id = is29Bit ? 0x18DAF100u | ecu.Target29 : ecu.ResponseId;
        return [(id, Diagnose(ecu, request))];
    }

    private byte[] Diagnose(VirtualEcu ecu, byte[] request)
    {
        var sid = request[0];
        if (ecu.PendingReplies > 0)
        {
            ecu.PendingReplies--;
            return [0x7F, sid, 0x78];
        }

        byte[] Refuse(byte nrc) => [0x7F, sid, nrc];

        switch (sid)
        {
            case 0x3E:
                // KWP2000 attend « 3E 01 » : « 3E 00 » y est refusé, mais le calculateur répond quand même.
                return ecu.Kwp ? Refuse(0x12) : [0x7E, 0x00];

            case 0x19 when request.Length >= 3 && request[1] == 0x02:
            {
                if (ecu.Kwp)
                    return Refuse(0x11);
                var mask = request[2];
                var payload = new List<byte> { 0x59, 0x02, 0xFF };
                foreach (var (code, ftb, status) in ecu.Dtcs.Where(d => (d.Status & mask) != 0))
                {
                    var (a, b) = DtcCodec.Encode(code);
                    payload.AddRange([a, b, ftb, status]);
                }

                return payload.ToArray();
            }

            case 0x18 when request.Length >= 2 && request[1] == 0x02:
            {
                if (!ecu.Kwp)
                    return Refuse(0x11);
                var payload = new List<byte> { 0x58, (byte)ecu.Dtcs.Count };
                foreach (var (code, _, status) in ecu.Dtcs)
                {
                    var (a, b) = DtcCodec.Encode(code);
                    payload.AddRange([a, b, status]);
                }

                return payload.ToArray();
            }

            case 0x1A when request.Length >= 2 && request[1] == 0x90:
                // KWP2000 : numéro de châssis
                if (!ecu.Kwp)
                    return Refuse(0x11);
                return ecu.HasVin ? [0x5A, 0x90, .. Encoding.ASCII.GetBytes(ecu.VinOverride ?? Vin)] : Refuse(0x12);

            case 0x22 when request.Length >= 3:
            {
                if (ecu.Kwp)
                    return Refuse(0x11);
                var did = (ushort)((request[1] << 8) | request[2]);
                if (did == 0xF190)
                {
                    return ecu.HasVin
                        ? [0x62, 0xF1, 0x90, .. Encoding.ASCII.GetBytes(ecu.VinOverride ?? Vin)]
                        : Refuse(0x31);
                }

                return ecu.Identifiers.TryGetValue(did, out var text)
                    ? [0x62, request[1], request[2], .. Encoding.ASCII.GetBytes(text)]
                    : Refuse(0x31);
            }

            case 0x14:
                if (ecu.RefuseClear)
                    return Refuse(0x22);
                ecu.Dtcs.Clear();
                return ecu.Kwp ? [0x54, 0xFF, 0x00] : [0x54];

            default:
                return Refuse(0x11);
        }
    }

    /// <summary>Moteur et boîte en UDS : présence, codes défaut (codes OBD + état), identification, effacement.</summary>
    private byte[]? UdsObd(int ecu, byte[] request)
    {
        var sid = request[0];
        switch (sid)
        {
            case 0x3E:
                return [0x7E, 0x00];

            case 0x19 when request.Length >= 3 && request[1] == 0x02:
            {
                var codes = new List<(string Code, byte Status)>();
                if (ecu == EngineEcu)
                {
                    // Confirmé et présent, voyant allumé ; en attente.
                    codes.AddRange(StoredDtcs.Select(c => (c, (byte)0xA9)));
                    codes.AddRange(PendingDtcs.Where(c => !StoredDtcs.Contains(c)).Select(c => (c, (byte)0x24)));
                }
                else
                {
                    codes.AddRange(TransmissionDtcs.Select(c => (c, (byte)0x29)));
                }

                var payload = new List<byte> { 0x59, 0x02, 0xFF };
                foreach (var (code, status) in codes.Where(c => (c.Status & request[2]) != 0))
                {
                    var (a, b) = DtcCodec.Encode(code);
                    payload.AddRange([a, b, 0x00, status]);
                }

                return payload.ToArray();
            }

            case 0x22 when request.Length >= 3:
            {
                var did = (request[1] << 8) | request[2];
                var text = (ecu, did) switch
                {
                    (EngineEcu, 0xF187) => "237101234R",
                    (EngineEcu, 0xF195) => "EMS3150 4.2",
                    (TransmissionEcu, 0xF187) => "310321234R",
                    (_, 0xF190) => Vin,
                    _ => null,
                };
                return text is null ? [0x7F, 0x22, 0x31] : [0x62, request[1], request[2], .. Encoding.ASCII.GetBytes(text)];
            }

            case 0x14:
                if (RefuseClearWhileRunning && EngineRunning)
                    return [0x7F, 0x14, 0x22];
                ClearObdCodes();
                return [0x54];

            default:
                return [0x7F, sid, 0x11];
        }
    }
}
