using System.Text;
using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;

namespace CheckCar.Core.Uds;

/// <summary>
/// Scan de tous les calculateurs d'un véhicule en CAN, comme une valise de garage :
/// 1. recherche : on envoie « présence testeur » (3E 00) à chaque adresse et on note qui répond ;
/// 2. lecture : pour chaque calculateur trouvé, codes défaut (UDS 19 02, sinon KWP2000 18 02)
///    et identification (nom système, référence, version du logiciel).
/// Le scan ne fait que lire. L'adaptateur est remis dans son état OBD normal à la fin, même en cas d'erreur.
/// </summary>
public sealed class EcuScanner(Elm327Client elm, string? manufacturer = null)
{
    /// <summary>Statuts demandés : présent, échoué ce cycle, en attente, confirmé, échoué depuis l'effacement, voyant.</summary>
    private const byte UdsStatusMask = 0xAF;

    private readonly string? _family = EcuCatalog.FamilyOf(manufacturer);

    /// <summary>Attente d'une réponse pendant la recherche (unités de 4 ms : 0x19 = 100 ms).</summary>
    public byte ProbeTimeout { get; init; } = 0x19;

    /// <summary>Attente d'une réponse pendant la lecture d'un calculateur (0x64 = 400 ms).</summary>
    public byte ReadTimeout { get; init; } = 0x64;

    public string? Family => _family;

    /// <summary>Le scan est possible : véhicule en CAN et adaptateur qui affiche les en-têtes.</summary>
    public string? Unsupported()
    {
        if (elm.Capabilities is { CanScanAllEcus: false, ScanBlockedBy: { } blockedBy } && elm.Protocol.IsCan())
            return $"Votre adaptateur refuse une commande nécessaire au scan des autres calculateurs ({blockedBy}). " +
                   "C'est fréquent avec les copies bon marché de l'ELM327 : un adaptateur à puce STN (OBDLink) ou un ELM327 d'origine le permet. " +
                   "Le détail est sur la page Connexion.";
        if (!elm.Protocol.IsCan())
            return "Le scan des autres calculateurs demande un véhicule en CAN (la plupart des voitures depuis 2008). " +
                   "Ce véhicule utilise un protocole plus ancien : seul le moteur est lisible par l'OBD.";
        if (!elm.HeadersOn)
            return "L'adaptateur n'indique pas quel calculateur répond (en-têtes CAN refusés) : le scan est impossible avec cet adaptateur.";
        return null;
    }

    public async Task<EcuScanResult> ScanAsync(
        bool deep, IProgress<EcuScanProgress>? progress = null, CancellationToken ct = default)
    {
        if (Unsupported() is { } reason)
            return EcuScanResult.Unavailable(reason);

        var is29 = elm.Protocol.IsCan29Bit();
        var found = new List<EcuAddress>();
        var reports = new List<EcuReport>();

        try
        {
            // 1. Recherche
            var candidates = Candidates(is29, deep);
            await SendAtAsync("ATAT0", ct).ConfigureAwait(false);
            await SendAtAsync($"ATST{ProbeTimeout:X2}", ct).ConfigureAwait(false);
            if (is29)
            {
                await SendAtAsync("ATCP18", ct).ConfigureAwait(false);
                await SendAtAsync("ATCF18DAF100", ct).ConfigureAwait(false);
                await SendAtAsync("ATCM1FFFFF00", ct).ConfigureAwait(false);
            }
            else
            {
                await SendAtAsync("ATCF700", ct).ConfigureAwait(false);
                await SendAtAsync("ATCM700", ct).ConfigureAwait(false);
            }

            for (var i = 0; i < candidates.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = candidates[i];
                progress?.Report(new(EcuScanPhase.Searching, i, candidates.Count, found.Count,
                    is29 ? candidate.Display : "adresse " + candidate.RequestHex));

                // Inutile d'interroger l'identifiant de réponse d'un calculateur déjà trouvé.
                if (found.Any(f => f.ResponseId == candidate.RequestId))
                    continue;

                await SendAtAsync("ATSH" + HeaderOf(candidate), ct).ConfigureAwait(false);
                var response = await elm.QueryAsync("3E00", ct: ct).ConfigureAwait(false);
                foreach (var message in response.Messages)
                {
                    var answersTesterPresent = message.Data is [0x7E, ..] or [0x7F, 0x3E, ..];
                    if (!answersTesterPresent || !TryParseId(message.EcuId, out var responseId))
                        continue;
                    if (found.Any(f => f.ResponseId == responseId))
                        continue;
                    found.Add(new EcuAddress(candidate.RequestId, responseId, is29));
                }
            }

            progress?.Report(new(EcuScanPhase.Searching, candidates.Count, candidates.Count, found.Count));

            // 2. Lecture de chaque calculateur
            await SendAtAsync($"ATST{ReadTimeout:X2}", ct).ConfigureAwait(false);
            for (var i = 0; i < found.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new(EcuScanPhase.Reading, i, found.Count, found.Count, found[i].Display));
                reports.Add(await ReadEcuAsync(found[i], ct).ConfigureAwait(false));
            }

            progress?.Report(new(EcuScanPhase.Reading, found.Count, found.Count, found.Count));
        }
        finally
        {
            await RestoreAsync(is29).ConfigureAwait(false);
        }

        return new EcuScanResult
        {
            Available = true,
            Deep = deep,
            Ecus = reports
                .OrderBy(r => r.Kind == EcuKind.Other ? 1 : 0)
                .ThenBy(r => r.Address.RequestId)
                .ToList(),
            Message = reports.Count == 0
                ? "Aucun calculateur n'a répondu. Vérifiez que le contact est mis" +
                  (deep ? "." : ", ou lancez la recherche approfondie.")
                : null,
        };
    }

    /// <summary>Efface les codes d'un seul calculateur (UDS 14 FF FF FF ou KWP 14 FF 00).</summary>
    public async Task<EcuClearResult> ClearAsync(EcuReport ecu, CancellationToken ct = default)
    {
        if (Unsupported() is { } reason)
            return new EcuClearResult(false, reason);

        var is29 = ecu.Address.Is29Bit;
        try
        {
            await SendAtAsync("ATAT0", ct).ConfigureAwait(false);
            await SendAtAsync($"ATST{ReadTimeout:X2}", ct).ConfigureAwait(false);
            await TargetAsync(ecu.Address, ct).ConfigureAwait(false);

            var command = ecu.Protocol == DiagProtocol.Uds ? "14FFFFFF" : "14FF00";
            var reply = await RequestAsync(command, ct).ConfigureAwait(false);
            return reply switch
            {
                { Positive: [0x54, ..] } => new EcuClearResult(true,
                    $"{ecu.Name} : codes effacés. Un défaut encore présent réapparaîtra au prochain contrôle du calculateur."),
                { Nrc: { } nrc } => new EcuClearResult(false, $"{ecu.Name} : effacement refusé ({UdsCodes.DescribeNrc(nrc)})."),
                _ => new EcuClearResult(false, $"{ecu.Name} : pas de réponse à la demande d'effacement."),
            };
        }
        finally
        {
            await RestoreAsync(is29).ConfigureAwait(false);
        }
    }

    /// <summary>Relit un seul calculateur déjà trouvé (par exemple après un effacement).</summary>
    public async Task<EcuReport> RereadAsync(EcuAddress address, CancellationToken ct = default)
    {
        try
        {
            await SendAtAsync("ATAT0", ct).ConfigureAwait(false);
            await SendAtAsync($"ATST{ReadTimeout:X2}", ct).ConfigureAwait(false);
            return await ReadEcuAsync(address, ct).ConfigureAwait(false);
        }
        finally
        {
            await RestoreAsync(address.Is29Bit).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ lecture d'un calculateur

    private async Task<EcuReport> ReadEcuAsync(EcuAddress address, CancellationToken ct)
    {
        await TargetAsync(address, ct).ConfigureAwait(false);

        // Codes défaut : UDS d'abord, KWP2000 si le service n'existe pas.
        var protocol = DiagProtocol.Uds;
        List<EcuDtc>? dtcs = null;
        string? error = null;

        var uds = await RequestAsync($"1902{UdsStatusMask:X2}", ct).ConfigureAwait(false);
        if (uds.Positive is [0x59, 0x02, ..] udsData)
        {
            dtcs = ParseUdsDtcs(udsData);
        }
        else
        {
            var kwp = await RequestAsync("1802FF00", ct).ConfigureAwait(false);
            if (kwp.Positive is [0x58, ..] kwpData)
            {
                protocol = DiagProtocol.Kwp;
                dtcs = ParseKwpDtcs(kwpData);
            }
            else
            {
                var nrc = uds.Nrc ?? kwp.Nrc;
                error = nrc is { } n
                    ? $"Le calculateur refuse la lecture des codes ({UdsCodes.DescribeNrc(n)})."
                    : "Le calculateur n'a pas répondu à la lecture des codes.";
            }
        }

        // Identification : nom système, référence, logiciel (UDS) et numéro de châssis (UDS ou KWP).
        string? systemName = null, partNumber = null, software = null, vin = null;
        if (protocol == DiagProtocol.Uds && (dtcs is not null || uds.Nrc is not (0x11 or null)))
        {
            systemName = await ReadTextDidAsync(0xF197, ct).ConfigureAwait(false);
            partNumber = await ReadTextDidAsync(0xF187, ct).ConfigureAwait(false);
            software = await ReadTextDidAsync(0xF195, ct).ConfigureAwait(false);
            vin = CleanVin(await ReadTextDidAsync(0xF190, ct).ConfigureAwait(false));
        }
        else if (protocol == DiagProtocol.Kwp)
        {
            var kwpVin = await RequestAsync("1A90", ct).ConfigureAwait(false);
            if (kwpVin.Positive is [0x5A, 0x90, .. var text])
                vin = CleanVin(CleanText(text));
        }

        var (name, kind, fromAddress) = EcuCatalog.Identify(address, _family, systemName);
        return new EcuReport
        {
            Address = address,
            Name = name,
            Kind = kind,
            NameFromAddress = fromAddress,
            Protocol = protocol,
            SystemName = systemName,
            PartNumber = partNumber,
            SoftwareVersion = software,
            Vin = vin,
            DtcsRead = dtcs is not null,
            Dtcs = dtcs ?? [],
            Error = error,
        };
    }

    /// <summary>Réponse UDS « 59 02 masque (DTC1 DTC2 DTC3 état)* ».</summary>
    internal static List<EcuDtc> ParseUdsDtcs(byte[] data)
    {
        var result = new List<EcuDtc>();
        for (var i = 3; i + 3 < data.Length; i += 4)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0)
                continue;
            var code = DtcCodec.Decode(data[i], data[i + 1]);
            result.Add(new EcuDtc(code, data[i + 2], data[i + 3], DiagProtocol.Uds, DtcDatabase.Lookup(code)));
        }

        return result;
    }

    /// <summary>Réponse KWP2000 « 58 nombre (DTC1 DTC2 état)* ».</summary>
    internal static List<EcuDtc> ParseKwpDtcs(byte[] data)
    {
        var result = new List<EcuDtc>();
        for (var i = 2; i + 2 < data.Length; i += 3)
        {
            if (data[i] == 0 && data[i + 1] == 0)
                continue;
            var code = DtcCodec.Decode(data[i], data[i + 1]);
            result.Add(new EcuDtc(code, 0, data[i + 2], DiagProtocol.Kwp, DtcDatabase.Lookup(code)));
        }

        return result;
    }

    private async Task<string?> ReadTextDidAsync(ushort did, CancellationToken ct)
    {
        var reply = await RequestAsync($"22{did:X4}", ct).ConfigureAwait(false);
        if (reply.Positive is not { Length: > 3 } data || data[0] != 0x62 || data[1] != did >> 8 || data[2] != (did & 0xFF))
            return null;
        return CleanText(data[3..]);
    }

    /// <summary>
    /// Numéro de châssis utilisable : 17 caractères. Les calculateurs neufs jamais programmés
    /// renvoient souvent des zéros, des espaces ou des « F » : on les ignore.
    /// </summary>
    internal static string? CleanVin(string? text)
    {
        var vin = text?.Replace(" ", "").ToUpperInvariant();
        if (vin is null || vin.Length < 17)
            return null;
        vin = vin[^17..];
        return vin.Distinct().Count() <= 2 ? null : vin;
    }

    /// <summary>Texte ASCII d'un identifiant : caractères imprimables seulement, espaces en trop retirés.</summary>
    internal static string? CleanText(byte[] bytes)
    {
        var sb = new StringBuilder();
        foreach (var b in bytes)
            sb.Append(b is >= 0x20 and < 0x7F ? (char)b : ' ');
        var text = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text;
    }

    // ------------------------------------------------------------------ échanges

    private sealed record Reply(byte[]? Positive, byte? Nrc);

    /// <summary>
    /// Envoie une demande au calculateur ciblé. Gère « réponse en attente » (7F xx 78) en redemandant
    /// et « occupé » (7F xx 21) en réessayant.
    /// </summary>
    private async Task<Reply> RequestAsync(string command, CancellationToken ct)
    {
        var sid = Convert.ToByte(command[..2], 16);
        byte? lastNrc = null;

        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var response = await elm.QueryAsync(command, ct: ct).ConfigureAwait(false);

            var positive = response.Messages.FirstOrDefault(m => m.Data.Length > 0 && m.Data[0] == sid + 0x40);
            if (positive is not null)
                return new Reply(positive.Data, null);

            var negative = response.Messages.LastOrDefault(m => m.Data is [0x7F, _, _] && m.Data[1] == sid);
            if (negative is null)
                return new Reply(null, lastNrc);

            lastNrc = negative.Data[2];
            if (lastNrc is not (0x78 or 0x21))
                return new Reply(null, lastNrc);

            await Task.Delay(lastNrc == 0x78 ? 300 : 200, ct).ConfigureAwait(false);
        }

        return new Reply(null, lastNrc);
    }

    /// <summary>Oriente l'adaptateur vers un calculateur : en-tête, filtre de réception, contrôle de flux.</summary>
    private async Task TargetAsync(EcuAddress address, CancellationToken ct)
    {
        if (address.Is29Bit)
            await SendAtAsync("ATCP18", ct).ConfigureAwait(false);
        await SendAtAsync("ATSH" + HeaderOf(address), ct).ConfigureAwait(false);
        await SendAtAsync("ATCRA" + address.ResponseHex, ct).ConfigureAwait(false);
        // Messages longs : l'adaptateur doit répondre « continuez » à l'adresse du calculateur,
        // qui ne suit pas toujours la règle « réponse − 8 » de l'OBD.
        await SendAtAsync("ATFCSH" + address.RequestHex, ct).ConfigureAwait(false);
        await SendAtAsync("ATFCSD300000", ct).ConfigureAwait(false);
        await SendAtAsync("ATFCSM1", ct).ConfigureAwait(false);
    }

    private Task RestoreAsync(bool _) => elm.RestoreObdAddressingAsync();

    private Task<bool> SendAtAsync(string command, CancellationToken ct) => elm.SendAtAsync(command, ct);

    private static string HeaderOf(EcuAddress address) =>
        address.Is29Bit ? $"DA{address.Target:X2}F1" : address.RequestHex;

    /// <summary>Adresses à essayer : celles de la marque (scan rapide) ou toutes (recherche approfondie).</summary>
    private List<EcuAddress> Candidates(bool is29, bool deep) => is29
        ? (deep ? EcuCatalog.DeepTargets29() : EcuCatalog.QuickTargets29()).Select(EcuAddress.Can29).ToList()
        : (deep ? EcuCatalog.DeepRequests11() : EcuCatalog.QuickRequests11(_family))
            .Select(id => EcuAddress.Can11(id, 0)).ToList();

    private static bool TryParseId(string ecuId, out uint id) =>
        uint.TryParse(ecuId, System.Globalization.NumberStyles.HexNumber, null, out id);
}
