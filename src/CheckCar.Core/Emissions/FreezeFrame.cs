using CheckCar.Core.Dtc;
using CheckCar.Core.Live;

namespace CheckCar.Core.Emissions;

/// <summary>Une valeur figée : la mesure au moment où le défaut a été enregistré.</summary>
/// <param name="Value">Valeur chiffrée (null pour un état comme la régulation de richesse).</param>
public sealed record FreezeFrameValue(byte Pid, string Name, string Text, double? Value = null);

/// <summary>
/// Données figées (mode 02) : l'état du moteur enregistré par un calculateur au moment
/// où il a mémorisé le code défaut <see cref="TriggerDtc"/>.
/// </summary>
public sealed record FreezeFrame(
    string EcuId,
    string EcuName,
    string TriggerDtc,
    DtcDescription TriggerInfo,
    IReadOnlyList<FreezeFrameValue> Values);

public static class FreezeFrameDecoder
{
    /// <summary>PIDs lus quand le calculateur ne dit pas lesquels il a figés (ordre d'affichage).</summary>
    public static IReadOnlyList<byte> FallbackPids { get; } =
        [0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10, 0x11, 0x42];

    /// <summary>
    /// Décode une valeur figée « 42 [PID] [n° de trame] [données] » en texte lisible,
    /// ou null si le PID n'est pas connu ou si les données sont trop courtes.
    /// </summary>
    public static FreezeFrameValue? DecodeValue(byte pid, ReadOnlySpan<byte> data)
    {
        if (pid == 0x03)
            return data.Length >= 1 ? new FreezeFrameValue(pid, "État de la régulation de richesse", FuelSystemStatus(data[0])) : null;

        if (PidRegistry.Get(pid) is not { } def || data.Length < def.ByteCount)
            return null;

        var value = def.Decode(data[..def.ByteCount].ToArray());
        return double.IsFinite(value) ? new FreezeFrameValue(pid, def.Name, def.FormatWithUnit(value), value) : null;
    }

    /// <summary>PID 03 : boucle ouverte ou fermée (régulation par la sonde lambda).</summary>
    public static string FuelSystemStatus(byte a) => a switch
    {
        0x00 => "Non utilisé",
        0x01 => "Boucle ouverte : moteur pas encore chaud",
        0x02 => "Boucle fermée : régulée par la sonde lambda",
        0x04 => "Boucle ouverte : accélération forte ou décélération",
        0x08 => "Boucle ouverte : défaut détecté",
        0x10 => "Boucle fermée, avec un défaut sur une sonde",
        _ => $"Code {a:X2}",
    };
}
