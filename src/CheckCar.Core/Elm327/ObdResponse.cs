namespace CheckCar.Core.Elm327;

/// <summary>Erreurs que l'adaptateur ELM327 peut renvoyer à la place des données.</summary>
public enum ElmError
{
    None,
    NoData,
    UnableToConnect,
    CanError,
    BusError,
    BusBusy,
    BusInitError,
    FeedbackError,
    DataError,
    BufferFull,
    Stopped,
    LowPower,
    UnknownCommand,
    Timeout,
}

public static class ElmErrorExtensions
{
    public static string Describe(this ElmError error) => error switch
    {
        ElmError.None => "Aucune erreur",
        ElmError.NoData => "Pas de réponse du véhicule pour cette demande",
        ElmError.UnableToConnect => "Impossible de communiquer avec le véhicule (contact mis ?)",
        ElmError.CanError => "Erreur sur le bus CAN (câblage ou protocole)",
        ElmError.BusError => "Erreur sur le bus de diagnostic",
        ElmError.BusBusy => "Bus de diagnostic occupé",
        ElmError.BusInitError => "Échec de l'initialisation du bus",
        ElmError.FeedbackError => "Erreur de retour du bus (câblage)",
        ElmError.DataError => "Données reçues corrompues",
        ElmError.BufferFull => "Mémoire de l'adaptateur saturée",
        ElmError.Stopped => "Demande interrompue",
        ElmError.LowPower => "Tension trop basse, l'adaptateur a redémarré",
        ElmError.UnknownCommand => "Commande non reconnue par l'adaptateur",
        ElmError.Timeout => "L'adaptateur n'a pas répondu à temps",
        _ => error.ToString(),
    };
}

/// <summary>Un message complet (déjà réassemblé) envoyé par un calculateur.</summary>
/// <param name="EcuId">Identifiant de l'émetteur : « 7E8 », « 18DAF110 », « 10 », ou « ? » si les en-têtes sont désactivés.</param>
/// <param name="Data">Octets utiles, en commençant par le mode de réponse (ex. 0x41).</param>
public sealed record EcuMessage(string EcuId, byte[] Data)
{
    public string DataHex => Convert.ToHexString(Data);

    public override string ToString() => $"{EcuId}: {DataHex}";
}

/// <summary>Réponse interprétée à une requête OBD.</summary>
public sealed class ObdResponse
{
    public required string Command { get; init; }

    public required string Raw { get; init; }

    public ElmError Error { get; init; }

    public IReadOnlyList<EcuMessage> Messages { get; init; } = [];

    public bool IsSuccess => Error == ElmError.None && Messages.Count > 0;

    public static ObdResponse Failed(string command, string raw, ElmError error) =>
        new() { Command = command, Raw = raw, Error = error };
}
