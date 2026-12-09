namespace CheckCar.Core.Obd;

/// <summary>État renvoyé par le PID 01 01 : voyant moteur (MIL) et nombre de codes défaut.</summary>
/// <param name="MilOn">Voyant moteur allumé.</param>
/// <param name="DtcCount">Nombre de codes défaut mémorisés liés aux émissions.</param>
/// <param name="IsCompressionIgnition">True pour un moteur diesel.</param>
public sealed record MonitorStatus(bool MilOn, int DtcCount, bool IsCompressionIgnition);

public static class ObdDecoders
{
    /// <summary>
    /// Décode un masque « PIDs supportés » (réponse aux PIDs 00, 20, 40…).
    /// Le bit de poids fort de A correspond au PID base+1, le bit de poids faible de D à base+0x20.
    /// </summary>
    public static IEnumerable<byte> DecodeSupportedPids(byte basePid, ReadOnlySpan<byte> abcd)
    {
        if (abcd.Length < 4)
            return [];

        var result = new List<byte>();
        for (var i = 0; i < 32; i++)
        {
            var b = abcd[i / 8];
            if ((b & (0x80 >> (i % 8))) != 0)
                result.Add((byte)(basePid + i + 1));
        }

        return result;
    }

    /// <summary>Décode les 4 octets du PID 01 01.</summary>
    public static MonitorStatus DecodeMonitorStatus(ReadOnlySpan<byte> abcd)
    {
        if (abcd.Length < 2)
            throw new ArgumentException("Le PID 01 01 doit contenir au moins 2 octets.", nameof(abcd));

        var a = abcd[0];
        var b = abcd[1];
        return new MonitorStatus(
            MilOn: (a & 0x80) != 0,
            DtcCount: a & 0x7F,
            IsCompressionIgnition: (b & 0x08) != 0);
    }

    /// <summary>
    /// Extrait le VIN des messages « 49 02 … » (CAN : un message long ; anciens protocoles : 5 messages).
    /// </summary>
    public static string? DecodeVin(IEnumerable<byte[]> messages)
    {
        var chars = new List<char>();
        foreach (var data in messages)
        {
            if (data.Length < 3 || data[0] != 0x49 || data[1] != 0x02)
                continue;

            // 49 02 [n° de message ou nombre d'éléments] puis les caractères
            foreach (var b in data.AsSpan(3))
            {
                var c = (char)b;
                if (char.IsAsciiLetterOrDigit(c))
                    chars.Add(char.ToUpperInvariant(c));
            }
        }

        if (chars.Count < 17)
            return null;

        return new string(chars.ToArray(), chars.Count - 17, 17);
    }

    /// <summary>
    /// Extrait les codes défaut d'une réponse aux modes 03 / 07 / 0A (premier octet 43 / 47 / 4A).
    /// En CAN, un octet indique le nombre de codes : « 43 02 01 33 04 20 » (longueur paire).
    /// Sur les anciens protocoles, il n'y a pas de compteur et chaque message contient 3 codes,
    /// complétés par des zéros : « 43 01 33 04 20 00 00 » (longueur impaire).
    /// </summary>
    public static IReadOnlyList<string> DecodeDtcs(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2)
            return [];

        var hasCount = data.Length % 2 == 0;
        var start = hasCount ? 2 : 1;
        var max = hasCount ? data[1] : int.MaxValue;

        var codes = new List<string>();
        for (var i = start; i + 1 < data.Length && codes.Count < max; i += 2)
        {
            if (data[i] == 0 && data[i + 1] == 0)
                continue; // remplissage
            codes.Add(DtcCodec.Decode(data[i], data[i + 1]));
        }

        return codes;
    }

    /// <summary>Nom lisible d'un calculateur à partir de son adresse de réponse.</summary>
    public static string DescribeEcu(string ecuId)
    {
        var id = ecuId.ToUpperInvariant();

        // CAN 11 bits : 7E8 = moteur, 7E9 = boîte, 7EA… = autres
        if (id.Length == 3 && id.StartsWith("7E", StringComparison.Ordinal))
        {
            return id[2] switch
            {
                '8' => "Moteur (ECM)",
                '9' => "Boîte de vitesses (TCM)",
                'A' => "Calculateur n°3",
                'B' => "Calculateur n°4",
                'C' => "Calculateur n°5",
                'D' => "Calculateur n°6",
                'E' => "Calculateur n°7",
                'F' => "Calculateur n°8",
                _ => $"Calculateur {id}",
            };
        }

        // CAN 29 bits (18DAF1xx) et anciens protocoles : adresse source sur 1 octet
        var source = id.Length == 8 ? id[6..] : id;
        return source switch
        {
            "10" => "Moteur (ECM)",
            "11" => "Moteur n°2",
            "18" => "Boîte de vitesses (TCM)",
            "28" => "Freinage (ABS)",
            "?" => "Calculateur",
            _ => $"Calculateur {id}",
        };
    }
}
