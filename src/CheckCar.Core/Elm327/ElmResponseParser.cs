using System.Text.RegularExpressions;

namespace CheckCar.Core.Elm327;

/// <summary>
/// Transforme le texte brut renvoyé par un ELM327 en messages par calculateur.
/// Gère : l'écho, « SEARCHING... », les erreurs, les en-têtes CAN 11/29 bits et anciens protocoles,
/// et le réassemblage des messages longs (ISO-TP, ex. le VIN).
/// </summary>
public static partial class ElmResponseParser
{
    private static readonly (string Pattern, ElmError Error)[] ErrorPatterns =
    [
        ("NO DATA", ElmError.NoData),
        ("UNABLE TO CONNECT", ElmError.UnableToConnect),
        ("CAN ERROR", ElmError.CanError),
        ("BUS BUSY", ElmError.BusBusy),
        ("BUS ERROR", ElmError.BusError),
        ("BUS INIT", ElmError.BusInitError),
        ("FB ERROR", ElmError.FeedbackError),
        ("DATA ERROR", ElmError.DataError),
        ("RX ERROR", ElmError.DataError),
        ("BUFFER FULL", ElmError.BufferFull),
        ("STOPPED", ElmError.Stopped),
        ("LV RESET", ElmError.LowPower),
        ("ERR", ElmError.BusError),
    ];

    [GeneratedRegex("^([0-9A-F]):([0-9A-F]*)$")]
    private static partial Regex IndexedLineRegex();

    /// <summary>
    /// Découpe la réponse en lignes utiles : retire l'invite, l'écho de la commande,
    /// « SEARCHING... » et « BUS INIT: ...OK ».
    /// </summary>
    public static List<string> CleanLines(string raw, string? sentCommand)
    {
        var result = new List<string>();
        var echo = sentCommand is null ? null : Compact(sentCommand);

        foreach (var part in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = new string(part.Where(c => !char.IsControl(c) && c != '>').ToArray()).Trim();
            if (line.Length == 0)
                continue;
            if (echo is not null && Compact(line) == echo)
                continue;
            if (line.StartsWith("SEARCHING", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.StartsWith("BUS INIT", StringComparison.OrdinalIgnoreCase)
                && line.EndsWith("OK", StringComparison.OrdinalIgnoreCase))
                continue;

            result.Add(line);
        }

        return result;
    }

    /// <summary>Reconnaît une ligne d'erreur ELM327.</summary>
    public static ElmError MatchError(string line)
    {
        var upper = line.ToUpperInvariant();
        if (upper == "?")
            return ElmError.UnknownCommand;

        foreach (var (pattern, error) in ErrorPatterns)
        {
            if (upper.Contains(pattern))
                return error;
        }

        return ElmError.None;
    }

    /// <summary>
    /// Interprète la réponse à une requête OBD (ex. « 0100 », « 0902 »).
    /// </summary>
    /// <param name="protocol">Protocole détecté ; si inconnu, il est deviné à partir de la forme des lignes.</param>
    /// <param name="headersOn">True si « AT H1 » est actif (recommandé).</param>
    public static ObdResponse Parse(string command, string raw, ObdProtocol protocol, bool headersOn)
    {
        var dataLines = new List<string>();
        var error = ElmError.None;

        foreach (var line in CleanLines(raw, command))
        {
            if (TryCompactHex(line, out var compact))
            {
                dataLines.Add(compact);
            }
            else
            {
                var e = MatchError(line);
                if (error == ElmError.None && e != ElmError.None)
                    error = e;
            }
        }

        if (dataLines.Count == 0)
            return ObdResponse.Failed(command, raw, error == ElmError.None ? ElmError.NoData : error);

        var messages = headersOn
            ? ParseWithHeaders(dataLines, protocol)
            : ParseWithoutHeaders(dataLines);

        if (messages.Count == 0)
            return ObdResponse.Failed(command, raw, error == ElmError.None ? ElmError.DataError : error);

        return new ObdResponse { Command = command, Raw = raw, Messages = messages };
    }

    // ------------------------------------------------------------------ en-têtes actifs

    private enum Framing { Can11, Can29, Legacy }

    private static Framing GuessFraming(string compactLine, ObdProtocol protocol)
    {
        if (protocol.IsCan())
            return protocol.IsCan29Bit() ? Framing.Can29 : Framing.Can11;
        if (protocol.IsLegacy())
            return Framing.Legacy;

        // Protocole inconnu : on devine. Un en-tête CAN 11 bits fait 3 caractères (longueur impaire).
        if (compactLine.Length % 2 == 1)
            return Framing.Can11;
        if (compactLine.StartsWith("18DA", StringComparison.Ordinal) || compactLine.StartsWith("18DB", StringComparison.Ordinal))
            return Framing.Can29;
        return Framing.Legacy;
    }

    private static List<EcuMessage> ParseWithHeaders(List<string> lines, ObdProtocol protocol)
    {
        var messages = new List<EcuMessage>();
        var pending = new Dictionary<string, IsoTpBuffer>();
        var ecuOrder = new List<string>();

        foreach (var line in lines)
        {
            if (line.Contains(':'))
                continue; // format « 0: ... » : n'apparaît qu'en-têtes désactivés

            var framing = GuessFraming(line, protocol);

            if (framing == Framing.Legacy)
            {
                // [priorité][cible][source] données... [somme de contrôle]
                if (line.Length < 10 || line.Length % 2 != 0)
                    continue;
                var ecu = line.Substring(4, 2);
                if (!ecuOrder.Contains(ecu))
                    ecuOrder.Add(ecu);
                messages.Add(new EcuMessage(ecu, Convert.FromHexString(line[6..^2])));
                continue;
            }

            var headerLength = framing == Framing.Can11 ? 3 : 8;
            if (line.Length < headerLength + 2 || (line.Length - headerLength) % 2 != 0)
                continue;

            var header = line[..headerLength];
            var frame = Convert.FromHexString(line[headerLength..]);
            if (!ecuOrder.Contains(header))
                ecuOrder.Add(header);

            HandleIsoTpFrame(header, frame, pending, messages);
        }

        // Messages longs incomplets : on garde ce qui est arrivé plutôt que de tout perdre.
        foreach (var (header, buffer) in pending)
            messages.Add(new EcuMessage(header, buffer.Data.ToArray()));

        // Ordre stable : par calculateur (ordre d'apparition), puis par ordre d'arrivée.
        return messages
            .Select((m, i) => (m, i))
            .OrderBy(t => ecuOrder.IndexOf(t.m.EcuId))
            .ThenBy(t => t.i)
            .Select(t => t.m)
            .ToList();
    }

    private sealed class IsoTpBuffer(int expectedLength)
    {
        public int ExpectedLength { get; } = expectedLength;
        public List<byte> Data { get; } = [];
    }

    private static void HandleIsoTpFrame(
        string header, byte[] frame, Dictionary<string, IsoTpBuffer> pending, List<EcuMessage> messages)
    {
        if (frame.Length == 0)
            return;

        var pciType = frame[0] >> 4;
        switch (pciType)
        {
            case 0: // trame unique
            {
                var length = Math.Min(frame[0] & 0x0F, frame.Length - 1);
                if (length > 0)
                    messages.Add(new EcuMessage(header, frame[1..(1 + length)]));
                break;
            }
            case 1: // première trame d'un message long
            {
                if (frame.Length < 2)
                    return;
                var total = ((frame[0] & 0x0F) << 8) | frame[1];
                var buffer = new IsoTpBuffer(total);
                buffer.Data.AddRange(frame[2..]);
                pending[header] = buffer;
                break;
            }
            case 2: // trame consécutive
            {
                if (!pending.TryGetValue(header, out var buffer))
                    return;
                buffer.Data.AddRange(frame[1..]);
                if (buffer.Data.Count >= buffer.ExpectedLength)
                {
                    messages.Add(new EcuMessage(header, buffer.Data.Take(buffer.ExpectedLength).ToArray()));
                    pending.Remove(header);
                }
                break;
            }
            default: // 3 = contrôle de flux : ignoré
                break;
        }
    }

    // ------------------------------------------------------------------ en-têtes désactivés

    private static List<EcuMessage> ParseWithoutHeaders(List<string> lines)
    {
        const string unknownEcu = "?";
        var messages = new List<EcuMessage>();
        List<byte>? multi = null;
        var multiLength = 0;

        void FlushMulti()
        {
            if (multi is { Count: > 0 })
                messages.Add(new EcuMessage(unknownEcu, multi.Take(multiLength > 0 ? multiLength : multi.Count).ToArray()));
            multi = null;
            multiLength = 0;
        }

        foreach (var line in lines)
        {
            var indexed = IndexedLineRegex().Match(line);
            if (indexed.Success)
            {
                multi ??= [];
                multi.AddRange(Convert.FromHexString(indexed.Groups[2].Value));
                continue;
            }

            if (line.Length == 3)
            {
                // Longueur annoncée d'un message long (« 014 » = 20 octets).
                FlushMulti();
                multi = [];
                multiLength = Convert.ToInt32(line, 16);
                continue;
            }

            FlushMulti();
            if (line.Length % 2 == 0)
                messages.Add(new EcuMessage(unknownEcu, Convert.FromHexString(line)));
        }

        FlushMulti();
        return messages;
    }

    // ------------------------------------------------------------------ utilitaires

    private static string Compact(string s) => s.Replace(" ", string.Empty).ToUpperInvariant();

    /// <summary>
    /// Vérifie qu'une ligne ne contient que de l'hexadécimal (espaces tolérés, préfixe « 0: » toléré)
    /// et la renvoie sans espaces, en majuscules.
    /// </summary>
    internal static bool TryCompactHex(string line, out string compact)
    {
        compact = Compact(line);
        if (compact.Length == 0)
            return false;

        var start = 0;
        if (compact.Length >= 2 && compact[1] == ':' && Uri.IsHexDigit(compact[0]))
            start = 2;

        for (var i = start; i < compact.Length; i++)
        {
            if (!Uri.IsHexDigit(compact[i]))
                return false;
        }

        // Une ligne « 0: » sans données, ou une ligne indexée de longueur impaire, est invalide.
        return start == 0 || (compact.Length - start) % 2 == 0;
    }
}
