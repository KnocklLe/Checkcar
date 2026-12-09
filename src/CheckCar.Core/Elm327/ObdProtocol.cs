namespace CheckCar.Core.Elm327;

/// <summary>Protocoles OBD-II, numérotés comme dans la commande ELM327 « AT SP n ».</summary>
public enum ObdProtocol
{
    Unknown = -1,
    Auto = 0,
    SaeJ1850Pwm = 1,
    SaeJ1850Vpw = 2,
    Iso9141_2 = 3,
    Iso14230_4Kwp5Baud = 4,
    Iso14230_4KwpFast = 5,
    Iso15765_4Can11Bit500 = 6,
    Iso15765_4Can29Bit500 = 7,
    Iso15765_4Can11Bit250 = 8,
    Iso15765_4Can29Bit250 = 9,
    SaeJ1939Can29Bit250 = 10,
    UserCan1 = 11,
    UserCan2 = 12,
}

public static class ObdProtocolExtensions
{
    public static bool IsCan(this ObdProtocol p) =>
        p is >= ObdProtocol.Iso15765_4Can11Bit500 and <= ObdProtocol.UserCan2;

    public static bool IsCan29Bit(this ObdProtocol p) =>
        p is ObdProtocol.Iso15765_4Can29Bit500
          or ObdProtocol.Iso15765_4Can29Bit250
          or ObdProtocol.SaeJ1939Can29Bit250;

    public static bool IsLegacy(this ObdProtocol p) =>
        p is >= ObdProtocol.SaeJ1850Pwm and <= ObdProtocol.Iso14230_4KwpFast;

    public static string DisplayName(this ObdProtocol p) => p switch
    {
        ObdProtocol.Auto => "Automatique",
        ObdProtocol.SaeJ1850Pwm => "SAE J1850 PWM (41,6 kbaud)",
        ObdProtocol.SaeJ1850Vpw => "SAE J1850 VPW (10,4 kbaud)",
        ObdProtocol.Iso9141_2 => "ISO 9141-2",
        ObdProtocol.Iso14230_4Kwp5Baud => "ISO 14230-4 KWP2000 (init 5 bauds)",
        ObdProtocol.Iso14230_4KwpFast => "ISO 14230-4 KWP2000 (init rapide)",
        ObdProtocol.Iso15765_4Can11Bit500 => "ISO 15765-4 CAN (11 bits, 500 kbaud)",
        ObdProtocol.Iso15765_4Can29Bit500 => "ISO 15765-4 CAN (29 bits, 500 kbaud)",
        ObdProtocol.Iso15765_4Can11Bit250 => "ISO 15765-4 CAN (11 bits, 250 kbaud)",
        ObdProtocol.Iso15765_4Can29Bit250 => "ISO 15765-4 CAN (29 bits, 250 kbaud)",
        ObdProtocol.SaeJ1939Can29Bit250 => "SAE J1939 CAN (29 bits, 250 kbaud)",
        ObdProtocol.UserCan1 => "CAN utilisateur 1",
        ObdProtocol.UserCan2 => "CAN utilisateur 2",
        _ => "Inconnu",
    };

    /// <summary>
    /// Interprète la réponse à « AT DPN » : « A6 » (choisi automatiquement) ou « 6 ».
    /// </summary>
    public static ObdProtocol ParseDpn(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
            return ObdProtocol.Unknown;

        var s = response.Trim().ToUpperInvariant();
        if (s.StartsWith('A'))
            s = s[1..];
        if (s.Length != 1 || !Uri.IsHexDigit(s[0]))
            return ObdProtocol.Unknown;

        var value = Convert.ToInt32(s, 16);
        return Enum.IsDefined(typeof(ObdProtocol), value) ? (ObdProtocol)value : ObdProtocol.Unknown;
    }
}
