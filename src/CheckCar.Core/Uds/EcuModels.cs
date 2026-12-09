using CheckCar.Core.Dtc;

namespace CheckCar.Core.Uds;

/// <summary>Langage de diagnostic parlé par un calculateur.</summary>
public enum DiagProtocol
{
    /// <summary>UDS (ISO 14229) : la norme actuelle.</summary>
    Uds,

    /// <summary>KWP2000 sur CAN (ISO 14230-3) : véhicules plus anciens (Renault, PSA… avant 2015 environ).</summary>
    Kwp,
}

/// <summary>Rôle d'un calculateur (sert au nom affiché et à la gravité des défauts).</summary>
public enum EcuKind
{
    Other,
    Engine,
    Transmission,
    Brakes,
    Airbag,
    Body,
    Instruments,
    Steering,
    Climate,
    Gateway,
    Infotainment,
    Parking,
}

public static class EcuKindExtensions
{
    public static string Label(this EcuKind kind) => kind switch
    {
        EcuKind.Engine => "Moteur",
        EcuKind.Transmission => "Boîte de vitesses",
        EcuKind.Brakes => "Freinage (ABS / ESP)",
        EcuKind.Airbag => "Airbags",
        EcuKind.Body => "Boîtier de servitude (carrosserie)",
        EcuKind.Instruments => "Tableau de bord",
        EcuKind.Steering => "Direction assistée",
        EcuKind.Climate => "Climatisation",
        EcuKind.Gateway => "Passerelle (gateway)",
        EcuKind.Infotainment => "Multimédia",
        EcuKind.Parking => "Aide au stationnement",
        _ => "Calculateur",
    };

    /// <summary>Calculateurs de sécurité : un défaut y est toujours prioritaire.</summary>
    public static bool IsSafety(this EcuKind kind) => kind is EcuKind.Brakes or EcuKind.Airbag or EcuKind.Steering;
}

/// <summary>
/// Adresse de diagnostic d'un calculateur sur le bus CAN : identifiant des demandes et des réponses.
/// En CAN 11 bits, par exemple 740 → 760 ; en CAN 29 bits, 18DA28F1 → 18DAF128 (adresse 28).
/// </summary>
public sealed record EcuAddress(uint RequestId, uint ResponseId, bool Is29Bit)
{
    public static EcuAddress Can11(uint request, uint response) => new(request, response, false);

    public static EcuAddress Can29(byte target) =>
        new(0x18DA00F1u | ((uint)target << 8), 0x18DAF100u | target, true);

    /// <summary>Adresse du calculateur en CAN 29 bits (octet cible).</summary>
    public byte Target => (byte)(Is29Bit ? (RequestId >> 8) & 0xFF : 0);

    public string RequestHex => Is29Bit ? RequestId.ToString("X8") : RequestId.ToString("X3");

    public string ResponseHex => Is29Bit ? ResponseId.ToString("X8") : ResponseId.ToString("X3");

    /// <summary>Texte court pour l'écran : « 740 → 760 » ou « adresse 28 ».</summary>
    public string Display => Is29Bit ? $"adresse {Target:X2}" : $"{RequestHex} → {ResponseHex}";

    /// <summary>Calculateur adressé aussi par l'OBD (moteur, boîte…), déjà lu par les pages OBD.</summary>
    public bool IsObdAddress => Is29Bit
        ? Target is 0x10 or 0x18
        : RequestId is >= 0x7E0 and <= 0x7E7;
}

/// <summary>Un code défaut lu dans un calculateur (UDS : 3 octets + état ; KWP : 2 octets + état).</summary>
public sealed record EcuDtc(string Code, byte FaultType, byte Status, DiagProtocol Protocol, DtcDescription Info)
{
    /// <summary>Code complet affiché : « C0035-1F » (UDS) ou « C0035 ».</summary>
    public string FullCode => Protocol == DiagProtocol.Uds && FaultType != 0 ? $"{Code}-{FaultType:X2}" : Code;

    public string? FaultTypeText => Protocol == DiagProtocol.Uds ? UdsCodes.DescribeFaultType(FaultType) : null;

    /// <summary>Le défaut est présent en ce moment.</summary>
    public bool IsActive => Protocol == DiagProtocol.Uds
        ? (Status & 0x01) != 0
        : ((Status >> 5) & 0x03) == 0x03;

    /// <summary>Défaut confirmé (mémorisé), présent ou non.</summary>
    public bool IsConfirmed => Protocol == DiagProtocol.Uds
        ? (Status & 0x08) != 0
        : ((Status >> 5) & 0x03) is 0x01 or 0x03;

    /// <summary>Défaut vu récemment, pas encore confirmé.</summary>
    public bool IsPending => Protocol == DiagProtocol.Uds
        ? (Status & 0x04) != 0
        : ((Status >> 5) & 0x03) == 0x02;

    /// <summary>Le calculateur demande l'allumage d'un voyant.</summary>
    public bool WarningLamp => (Status & 0x80) != 0;

    public string StatusText
    {
        get
        {
            var text = IsActive ? "présent"
                : IsConfirmed ? "mémorisé, plus présent"
                : IsPending ? "en attente"
                : "historique";
            return WarningLamp ? text + ", voyant allumé" : text;
        }
    }

    /// <summary>
    /// Gravité indicative : un défaut présent ou confirmé dans un calculateur de sécurité
    /// (freinage, airbags, direction) est toujours élevé.
    /// </summary>
    public DtcSeverity SeverityIn(EcuKind kind)
    {
        if (kind.IsSafety() && (IsActive || IsConfirmed))
            return DtcSeverity.High;
        if (!IsActive && !IsConfirmed && Info.Severity == DtcSeverity.High)
            return DtcSeverity.Moderate;
        return Info.Severity;
    }
}

/// <summary>Ce qu'un calculateur a répondu pendant le scan.</summary>
public sealed record EcuReport
{
    public required EcuAddress Address { get; init; }

    public required string Name { get; init; }

    public EcuKind Kind { get; init; }

    /// <summary>True si le nom vient du tableau des adresses habituelles de la marque (donc probable, pas certain).</summary>
    public bool NameFromAddress { get; init; }

    public DiagProtocol Protocol { get; init; }

    /// <summary>Nom système donné par le calculateur lui-même (UDS F197), s'il le fournit.</summary>
    public string? SystemName { get; init; }

    /// <summary>Référence pièce constructeur (UDS F187).</summary>
    public string? PartNumber { get; init; }

    /// <summary>Version du logiciel (UDS F195).</summary>
    public string? SoftwareVersion { get; init; }

    /// <summary>Numéro de châssis enregistré dans le calculateur (UDS F190, KWP 1A 90), s'il le donne.</summary>
    public string? Vin { get; init; }

    /// <summary>False si le calculateur a répondu mais pas donné ses codes défaut.</summary>
    public bool DtcsRead { get; init; }

    public IReadOnlyList<EcuDtc> Dtcs { get; init; } = [];

    /// <summary>Pourquoi les codes n'ont pas pu être lus.</summary>
    public string? Error { get; init; }
}

/// <summary>Résultat du scan de tous les calculateurs.</summary>
public sealed record EcuScanResult
{
    /// <summary>False si le scan n'a pas pu être fait (véhicule non CAN, adaptateur incompatible).</summary>
    public bool Available { get; init; }

    public string? Message { get; init; }

    public bool Deep { get; init; }

    public IReadOnlyList<EcuReport> Ecus { get; init; } = [];

    public static EcuScanResult Unavailable(string message) => new() { Available = false, Message = message };
}

public enum EcuScanPhase
{
    Searching,
    Reading,
}

/// <summary>Avancement du scan : recherche des calculateurs, puis lecture de chacun.</summary>
public sealed record EcuScanProgress(EcuScanPhase Phase, int Done, int Total, int Found, string? Current = null);

/// <summary>Résultat d'un effacement des codes d'un calculateur.</summary>
public sealed record EcuClearResult(bool Success, string Message);
