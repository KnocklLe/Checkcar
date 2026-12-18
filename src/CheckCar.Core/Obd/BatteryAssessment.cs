namespace CheckCar.Core.Obd;

public enum BatteryLevel
{
    Unknown,
    Low,
    Weak,
    Good,
    Charging,
    Overcharge,
}

/// <summary>Interprétation simple de la tension mesurée sur la prise OBD.</summary>
public static class BatteryAssessment
{
    /// <summary>Au-delà, l'alternateur surcharge (moteur tournant ou non).</summary>
    public const double OverchargeVolts = 14.9;

    /// <summary>
    /// Appréciation de la tension.
    /// </summary>
    /// <param name="volts">Tension lue (null si inconnue).</param>
    /// <param name="engineRunning">
    /// État du moteur quand il est connu (régime lu par l'OBD). Sans lui, le même 12,6 V peut vouloir dire
    /// « batterie correcte » (moteur arrêté) ou « l'alternateur ne charge pas » (moteur tournant).
    /// </param>
    public static (BatteryLevel Level, string Text) Assess(double? volts, bool? engineRunning = null) =>
        (volts, engineRunning) switch
        {
            (null, _) => (BatteryLevel.Unknown, "Tension non disponible"),
            ( > OverchargeVolts, _) => (BatteryLevel.Overcharge, "Surcharge : régulateur d'alternateur à contrôler"),

            // Moteur tournant : l'alternateur doit faire monter la tension au-dessus de celle de la batterie.
            ( < 12.8, true) => (BatteryLevel.Low, "Moteur tournant mais l'alternateur ne charge pas (courroie, alternateur ou régulateur à contrôler)"),
            ( < 13.2, true) => (BatteryLevel.Weak,
                "Charge faible moteur tournant : alternateur à contrôler (certaines voitures récentes baissent volontairement la charge, refaites la mesure au ralenti, phares allumés)"),
            (_, true) => (BatteryLevel.Charging, "Alternateur : charge correcte"),

            // Moteur arrêté : c'est la tension de la batterie elle-même.
            ( < 11.8, false) => (BatteryLevel.Low, "Batterie déchargée ou défaillante"),
            ( < 12.3, false) => (BatteryLevel.Weak, "Batterie faible, à recharger ou à tester"),
            ( < 13.0, false) => (BatteryLevel.Good, "Batterie correcte (moteur arrêté)"),
            ( < 13.6, false) => (BatteryLevel.Good,
                "Batterie correcte : tension encore haute juste après un trajet (charge de surface), à remesurer après une heure de repos"),
            (_, false) => (BatteryLevel.Charging, "Tension de charge alors que le moteur semble arrêté : chargeur branché ou régime moteur non lu"),

            // État du moteur inconnu : on devine d'après la tension.
            ( < 11.8, null) => (BatteryLevel.Low, "Batterie déchargée ou défaillante"),
            ( < 12.3, null) => (BatteryLevel.Weak, "Batterie faible, à recharger ou à tester"),
            ( < 13.0, null) => (BatteryLevel.Good, "Batterie correcte si le moteur est arrêté (moteur tournant, ce serait trop bas : l'alternateur ne chargerait pas)"),
            ( < 13.4, null) => (BatteryLevel.Weak, "Charge faible : alternateur à contrôler (ou charge de surface juste après un trajet)"),
            _ => (BatteryLevel.Charging, "Alternateur : charge correcte"),
        };
}
