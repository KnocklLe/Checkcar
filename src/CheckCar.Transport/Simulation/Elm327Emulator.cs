using System.Globalization;
using CheckCar.Core.Elm327;

namespace CheckCar.Transport.Simulation;

/// <summary>
/// Imite le comportement texte d'un ELM327 v1.5 : écho, en-têtes, espaces,
/// recherche de protocole, découpage des messages longs. Sert au mode démo et aux tests.
/// </summary>
public sealed class Elm327Emulator(VirtualVehicle vehicle, ObdProtocol vehicleProtocol = ObdProtocol.Iso15765_4Can11Bit500)
{
    public const string Version = "ELM327 v1.5";

    private bool _echo = true;
    private bool _headers;
    private bool _spaces = true;
    private bool _linefeeds;
    private bool _protocolFound;
    private string _lastCommand = string.Empty;

    // Adressage physique (diagnostic constructeur) : en-tête et filtres de réception.
    private string? _header;
    private string _priority = "18";
    private uint? _receiveAddress;
    private uint? _filter;
    private uint? _mask;

    public VirtualVehicle Vehicle { get; } = vehicle;

    public ObdProtocol VehicleProtocol { get; } = vehicleProtocol;

    /// <summary>Si false, le véhicule est « contact coupé » : aucune réponse OBD.</summary>
    public bool VehicleResponds { get; set; } = true;

    /// <summary>Version annoncée par ATZ et ATI.</summary>
    public string AdapterName { get; set; } = Version;

    /// <summary>
    /// Commandes AT refusées (« ? »), par début de commande (« CRA », « FCS »…) :
    /// imite une copie bon marché de l'ELM327.
    /// </summary>
    public HashSet<string> RefusedCommands { get; } = new(StringComparer.Ordinal);

    /// <summary>Réglage « adaptateur bas de gamme » du mode démo : refuse l'adressage d'un seul calculateur.</summary>
    public void ImitateCheapClone()
    {
        AdapterName = "ELM327 v2.1";
        RefusedCommands.UnionWith(["CRA", "FCS", "CP", "ST"]);
    }

    /// <summary>
    /// Traite une commande et renvoie le texte que l'ELM327 enverrait avant l'invite '&gt;',
    /// ainsi que le temps de réponse simulé.
    /// </summary>
    public (string Text, TimeSpan Delay) Process(string command)
    {
        var compact = command.Replace(" ", string.Empty).ToUpperInvariant();
        if (compact.Length == 0)
            compact = _lastCommand; // un simple retour chariot répète la dernière commande
        else
            _lastCommand = compact;

        var delay = TimeSpan.FromMilliseconds(25);
        List<string> lines;

        if (compact.StartsWith("AT", StringComparison.Ordinal))
            lines = HandleAt(compact[2..], ref delay);
        else if (compact.Length >= 2 && compact.Length % 2 == 0 && compact.All(Uri.IsHexDigit))
            lines = HandleObd(Convert.FromHexString(compact), ref delay);
        else
            lines = ["?"];

        var eol = _linefeeds ? "\r\n" : "\r";
        var echo = _echo ? command + eol : string.Empty;
        return (echo + string.Join(eol, lines) + eol + eol, delay);
    }

    private List<string> HandleAt(string at, ref TimeSpan delay)
    {
        if (RefusedCommands.Any(r => at.StartsWith(r, StringComparison.Ordinal)))
            return ["?"];

        switch (at)
        {
            case "Z":
            case "WS":
                ResetAddressing();
                _echo = true;
                _headers = false;
                _spaces = true;
                _linefeeds = false;
                _protocolFound = false;
                delay = TimeSpan.FromMilliseconds(400);
                return [string.Empty, AdapterName];
            case "I":
                return [AdapterName];
            case "@1":
                return ["OBDII to RS232 Interpreter"];
            case "E0": _echo = false; return ["OK"];
            case "E1": _echo = true; return ["OK"];
            case "H0": _headers = false; return ["OK"];
            case "H1": _headers = true; return ["OK"];
            case "S0": _spaces = false; return ["OK"];
            case "S1": _spaces = true; return ["OK"];
            case "L0": _linefeeds = false; return ["OK"];
            case "L1": _linefeeds = true; return ["OK"];
            case "D":
                ResetAddressing();
                _headers = false;
                _spaces = true;
                return ["OK"];
            case "RV":
                return [Vehicle.BatteryVoltage.ToString("0.0", CultureInfo.InvariantCulture) + "V"];
            case "DPN":
                return [_protocolFound ? $"A{(int)VehicleProtocol:X}" : "0"];
            case "DP":
                return [_protocolFound ? "AUTO, " + ElmProtocolName(VehicleProtocol) : "AUTO"];
        }

        // Adressage : en-tête, priorité 29 bits, filtres de réception, contrôle de flux.
        if (at.StartsWith("SH", StringComparison.Ordinal))
        {
            _header = at[2..];
            return ["OK"];
        }

        if (at.StartsWith("CP", StringComparison.Ordinal))
        {
            _priority = at[2..];
            return ["OK"];
        }

        if (at.StartsWith("CRA", StringComparison.Ordinal))
        {
            _receiveAddress = at.Length > 3 ? Convert.ToUInt32(at[3..], 16) : null;
            if (at.Length == 3)
                _filter = _mask = null;
            return ["OK"];
        }

        if (at == "AR")
        {
            _receiveAddress = _filter = _mask = null;
            return ["OK"];
        }

        if (at.StartsWith("CF", StringComparison.Ordinal) && at.Length > 2)
        {
            _filter = Convert.ToUInt32(at[2..], 16);
            return ["OK"];
        }

        if (at.StartsWith("CM", StringComparison.Ordinal) && at.Length > 2)
        {
            _mask = Convert.ToUInt32(at[2..], 16);
            return ["OK"];
        }

        if (at.StartsWith("FCS", StringComparison.Ordinal))
            return ["OK"];

        if (at.StartsWith("SP", StringComparison.Ordinal) || at.StartsWith("TP", StringComparison.Ordinal))
        {
            _protocolFound = false;
            return ["OK"];
        }

        if (at.StartsWith("AT", StringComparison.Ordinal) || at.StartsWith("ST", StringComparison.Ordinal)
            || at.StartsWith("CAF", StringComparison.Ordinal))
            return ["OK"];

        return ["?"];
    }

    private List<string> HandleObd(byte[] request, ref TimeSpan delay)
    {
        var lines = new List<string>();
        if (!_protocolFound)
        {
            lines.Add("SEARCHING...");
            delay = TimeSpan.FromMilliseconds(1200);
        }

        if (!VehicleResponds)
        {
            delay = TimeSpan.FromSeconds(2);
            lines.Add("UNABLE TO CONNECT");
            return lines;
        }

        _protocolFound = true;

        // Demande adressée à un seul calculateur (diagnostic constructeur).
        if (TryGetPhysicalRequest(out var requestId))
        {
            var is29 = VehicleProtocol.IsCan29Bit();
            var answers = Vehicle.RespondPhysical(requestId, is29, request).Where(a => Accepts(a.ResponseId)).ToList();
            if (answers.Count == 0)
            {
                lines.Add("NO DATA");
                return lines;
            }

            foreach (var (id, payload) in answers)
                lines.AddRange(FormatCan(is29 ? id.ToString("X8") : id.ToString("X3"), payload));
            return lines;
        }

        var responses = Vehicle.Respond(request);
        if (responses.Count == 0)
        {
            lines.Add("NO DATA");
            return lines;
        }

        foreach (var (ecu, payload) in responses)
        {
            if (VehicleProtocol.IsLegacy())
                lines.AddRange(FormatLegacy(ecu, payload));
            else
                lines.AddRange(FormatCan(CanHeader(ecu), payload));
        }

        return lines;
    }

    // ------------------------------------------------------------------ adressage physique

    private void ResetAddressing()
    {
        _header = null;
        _priority = "18";
        _receiveAddress = _filter = _mask = null;
    }

    /// <summary>En-tête autre que la demande générale OBD (7DF / 18DB33F1) : demande à un seul calculateur.</summary>
    private bool TryGetPhysicalRequest(out uint requestId)
    {
        requestId = 0;
        if (_header is null || !VehicleProtocol.IsCan())
            return false;

        if (VehicleProtocol.IsCan29Bit())
        {
            if (_header.Length != 6 || _header == "DB33F1")
                return false;
            requestId = (Convert.ToUInt32(_priority, 16) << 24) | Convert.ToUInt32(_header, 16);
            return true;
        }

        if (_header == "7DF")
            return false;
        requestId = Convert.ToUInt32(_header, 16);
        return true;
    }

    /// <summary>Filtre de réception : adresse exacte (CRA) ou filtre + masque (CF / CM).</summary>
    private bool Accepts(uint responseId)
    {
        if (_receiveAddress is { } address)
            return responseId == address;
        if (_filter is { } filter && _mask is { } mask)
            return (responseId & mask) == (filter & mask);
        return true;
    }

    // ------------------------------------------------------------------ mise en forme CAN

    private string CanHeader(int ecu) => VehicleProtocol.IsCan29Bit()
        ? Convert.ToHexString([0x18, 0xDA, 0xF1, (byte)(ecu == VirtualVehicle.EngineEcu ? 0x10 : 0x18)])
        : (0x7E8 + ecu).ToString("X3");

    private IEnumerable<string> FormatCan(string header, byte[] payload)
    {
        if (payload.Length <= 7)
        {
            if (!_headers)
                return [Hex(payload)];
            var frame = Pad([(byte)payload.Length, .. payload]);
            return [Join(header, Hex(frame))];
        }

        // Message long (ISO-TP) : première trame + trames consécutives
        if (!_headers)
        {
            var result = new List<string> { payload.Length.ToString("X3") };
            result.Add("0:" + (_spaces ? " " : "") + Hex(payload[..6]));
            var index = 1;
            for (var offset = 6; offset < payload.Length; offset += 7, index++)
                result.Add($"{index & 0xF:X}:" + (_spaces ? " " : "") + Hex(payload[offset..Math.Min(offset + 7, payload.Length)]));
            return result;
        }

        var lines = new List<string>
        {
            Join(header, Hex([(byte)(0x10 | (payload.Length >> 8)), (byte)(payload.Length & 0xFF), .. payload[..6]])),
        };
        var seq = 1;
        for (var offset = 6; offset < payload.Length; offset += 7, seq++)
        {
            var chunk = payload[offset..Math.Min(offset + 7, payload.Length)];
            lines.Add(Join(header, Hex(Pad([(byte)(0x20 | (seq & 0x0F)), .. chunk]))));
        }

        return lines;
    }

    // ------------------------------------------------------------------ mise en forme ISO 9141 / KWP / J1850

    private IEnumerable<string> FormatLegacy(int ecu, byte[] payload)
    {
        var source = (byte)(ecu == VirtualVehicle.EngineEcu ? 0x10 : 0x18);
        var messages = new List<byte[]>();

        if (payload[0] is 0x43 or 0x47 or 0x4A)
        {
            // Codes défaut : pas de compteur, 3 codes par message, complétés par des zéros.
            var codes = payload[2..];
            var count = Math.Max(1, (codes.Length + 5) / 6);
            for (var i = 0; i < count; i++)
            {
                var chunk = new byte[7];
                chunk[0] = payload[0];
                codes.Skip(i * 6).Take(6).ToArray().CopyTo(chunk, 1);
                messages.Add(chunk);
            }
        }
        else if (payload.Length > 7 && payload[0] == 0x49)
        {
            // Mode 09 : les anciens protocoles envoient 4 octets par message, numérotés.
            var body = payload[3..].ToList();
            while (body.Count % 4 != 0)
                body.Insert(0, 0x00);
            for (var i = 0; i < body.Count / 4; i++)
                messages.Add([payload[0], payload[1], (byte)(i + 1), .. body.Skip(i * 4).Take(4)]);
        }
        else
        {
            messages.Add(payload);
        }

        foreach (var msg in messages)
        {
            if (!_headers)
            {
                yield return Hex(msg);
                continue;
            }

            byte[] frame = [0x48, 0x6B, source, .. msg];
            var checksum = (byte)frame.Sum(b => b);
            yield return Hex([.. frame, checksum]);
        }
    }

    // ------------------------------------------------------------------ utilitaires

    private static byte[] Pad(byte[] frame)
    {
        if (frame.Length >= 8)
            return frame;
        var padded = new byte[8];
        frame.CopyTo(padded, 0);
        return padded;
    }

    private string Hex(byte[] bytes)
    {
        var hex = bytes.Select(b => b.ToString("X2"));
        return string.Join(_spaces ? " " : string.Empty, hex);
    }

    private string Join(string header, string data)
    {
        if (!_spaces)
            return header.Replace(" ", string.Empty) + data;
        // En-tête 29 bits affiché « 18 DA F1 10 »
        var h = header.Length == 8 ? string.Join(" ", Enumerable.Range(0, 4).Select(i => header.Substring(i * 2, 2))) : header;
        return h + " " + data;
    }

    private static string ElmProtocolName(ObdProtocol p) => p switch
    {
        ObdProtocol.Iso15765_4Can11Bit500 => "ISO 15765-4 (CAN 11/500)",
        ObdProtocol.Iso15765_4Can29Bit500 => "ISO 15765-4 (CAN 29/500)",
        ObdProtocol.Iso15765_4Can11Bit250 => "ISO 15765-4 (CAN 11/250)",
        ObdProtocol.Iso15765_4Can29Bit250 => "ISO 15765-4 (CAN 29/250)",
        ObdProtocol.Iso9141_2 => "ISO 9141-2",
        ObdProtocol.Iso14230_4Kwp5Baud => "ISO 14230-4 (KWP 5BAUD)",
        ObdProtocol.Iso14230_4KwpFast => "ISO 14230-4 (KWP FAST)",
        ObdProtocol.SaeJ1850Pwm => "SAE J1850 PWM",
        ObdProtocol.SaeJ1850Vpw => "SAE J1850 VPW",
        _ => p.ToString(),
    };
}
