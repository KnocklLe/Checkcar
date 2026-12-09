using CheckCar.Core.Elm327;
using CheckCar.Core.Obd;

namespace CheckCar.Core.Dtc;

/// <summary>Où le code a été trouvé. Un même code peut être à la fois confirmé et en attente.</summary>
[Flags]
public enum DtcStatus
{
    None = 0,

    /// <summary>Mode 03 : défaut confirmé, il allume en général le voyant moteur.</summary>
    Stored = 1,

    /// <summary>Mode 07 : défaut vu pendant le cycle en cours ou le dernier, pas encore confirmé.</summary>
    Pending = 2,

    /// <summary>Mode 0A : défaut qui ne s'efface pas avec l'outil, seulement quand le véhicule a revalidé le test.</summary>
    Permanent = 4,
}

public enum DtcSeverity
{
    Low,
    Moderate,
    High,
}

/// <summary>Signification d'un code, tirée de la base de descriptions.</summary>
/// <param name="IsKnown">False si le code n'est pas dans la base (seule la catégorie est connue).</param>
public sealed record DtcDescription(
    string Code,
    string Description,
    string Category,
    bool IsKnown,
    bool IsManufacturerSpecific,
    DtcSeverity Severity);

/// <summary>Un code défaut lu sur le véhicule.</summary>
public sealed record DtcEntry(string Code, DtcStatus Status, string EcuId, string EcuName, DtcDescription Info);

/// <summary>Résultat complet d'une lecture des codes défaut.</summary>
public sealed class DtcReadResult
{
    public IReadOnlyList<DtcEntry> Codes { get; init; } = [];

    public MonitorStatus? Status { get; init; }

    /// <summary>False si le véhicule ne gère pas les codes permanents (fréquent avant 2010).</summary>
    public bool PermanentSupported { get; init; }

    public int CountWith(DtcStatus flag) => Codes.Count(c => c.Status.HasFlag(flag));
}

/// <summary>Résultat d'une demande d'effacement (mode 04).</summary>
public sealed class DtcClearResult
{
    /// <summary>Calculateurs ayant confirmé l'effacement.</summary>
    public IReadOnlyList<string> AcceptedBy { get; init; } = [];

    /// <summary>Calculateurs ayant refusé, avec le code de refus (NRC).</summary>
    public IReadOnlyList<(string EcuId, byte Nrc)> RefusedBy { get; init; } = [];

    public ElmError Error { get; init; }

    public bool Success => AcceptedBy.Count > 0 && RefusedBy.Count == 0;

    public string Message
    {
        get
        {
            if (Success)
                return "Codes effacés. Le voyant moteur doit s'éteindre ; les tests antipollution repartent de zéro.";

            if (RefusedBy.Count > 0)
            {
                var reasons = RefusedBy
                    .Select(r => $"{ObdDecoders.DescribeEcu(r.EcuId)} : {DescribeNrc(r.Nrc)}")
                    .Distinct();
                var prefix = AcceptedBy.Count > 0 ? "Effacement partiel. Refusé par " : "Effacement refusé par ";
                return prefix + string.Join(" ; ", reasons) + ".";
            }

            return Error == ElmError.None
                ? "Le véhicule n'a pas confirmé l'effacement."
                : "Le véhicule n'a pas confirmé l'effacement : " + Error.Describe() + ".";
        }
    }

    /// <summary>Codes de refus (réponse négative 7F) les plus courants.</summary>
    public static string DescribeNrc(byte nrc) => nrc switch
    {
        0x11 => "service non supporté",
        0x12 => "fonction non supportée",
        0x22 => "conditions non remplies (coupez le moteur et laissez le contact mis)",
        0x31 => "demande hors plage",
        0x33 => "accès sécurisé refusé",
        0x78 => "réponse en attente",
        _ => $"refus (code 0x{nrc:X2})",
    };
}

/// <summary>Le véhicule n'a pas répondu correctement à une requête indispensable.</summary>
public sealed class ObdCommunicationException(string command, ElmError error)
    : Exception($"Échec de la requête {command} : {error.Describe()}.")
{
    public string Command { get; } = command;

    public ElmError Error { get; } = error;
}
