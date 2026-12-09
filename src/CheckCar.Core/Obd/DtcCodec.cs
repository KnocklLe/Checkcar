namespace CheckCar.Core.Obd;

/// <summary>
/// Conversion entre un code défaut texte (ex. « P0420 ») et ses 2 octets OBD.
/// Octet A : 2 bits de système (P/C/B/U), 2 bits du 1er chiffre, 4 bits du 2e ; octet B : 3e et 4e chiffres.
/// </summary>
public static class DtcCodec
{
    private const string Systems = "PCBU";

    public static string Decode(byte a, byte b)
    {
        var system = Systems[a >> 6];
        var d1 = (a >> 4) & 0x03;
        var d2 = a & 0x0F;
        return $"{system}{d1}{d2:X}{b:X2}";
    }

    public static (byte A, byte B) Encode(string code)
    {
        if (code is null || code.Length != 5)
            throw new FormatException($"Code défaut invalide : « {code} ».");

        var upper = code.ToUpperInvariant();
        var system = Systems.IndexOf(upper[0]);
        var d1 = upper[1] - '0';
        if (system < 0 || d1 is < 0 or > 3)
            throw new FormatException($"Code défaut invalide : « {code} ».");

        var d2 = Convert.ToByte(upper[2].ToString(), 16);
        var b = Convert.ToByte(upper[3..], 16);
        return ((byte)((system << 6) | (d1 << 4) | d2), b);
    }
}
