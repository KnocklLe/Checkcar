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
    public static (BatteryLevel Level, string Text) Assess(double? volts) => volts switch
    {
        null => (BatteryLevel.Unknown, "Tension non disponible"),
        < 11.8 => (BatteryLevel.Low, "Batterie déchargée ou défaillante"),
        < 12.3 => (BatteryLevel.Weak, "Batterie faible, à recharger ou à tester"),
        < 13.0 => (BatteryLevel.Good, "Batterie correcte (moteur arrêté)"),
        < 13.4 => (BatteryLevel.Weak, "Charge faible : alternateur à contrôler"),
        <= 14.9 => (BatteryLevel.Charging, "Alternateur : charge correcte"),
        _ => (BatteryLevel.Overcharge, "Surcharge : régulateur d'alternateur à contrôler"),
    };
}
