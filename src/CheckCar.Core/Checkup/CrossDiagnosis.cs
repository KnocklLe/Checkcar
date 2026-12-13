using System.Globalization;

namespace CheckCar.Core.Checkup;

/// <summary>Un code défaut vu par le diagnostic croisé.</summary>
/// <param name="Code">Code sans son type de défaut (« C0035 » pour « C0035-1F »).</param>
/// <param name="Ecu">Calculateur qui l'a donné.</param>
/// <param name="Active">Défaut présent maintenant (ou confirmé par l'OBD) ; false pour un défaut ancien.</param>
public sealed record CrossCode(string Code, string Ecu, bool Active = true);

/// <summary>Valeurs figées au moment d'un défaut : PID → valeur.</summary>
public sealed record CrossFreezeFrame(string Code, IReadOnlyDictionary<byte, double> Values);

/// <summary>Ce que le diagnostic croisé regarde : tous les codes, la tension et les données figées.</summary>
public sealed record CrossInput
{
    public IReadOnlyList<CrossCode> Codes { get; init; } = [];
    public double? BatteryVoltage { get; init; }
    public bool EngineRunning { get; init; }
    public IReadOnlyList<CrossFreezeFrame> FreezeFrames { get; init; } = [];
}

/// <summary>
/// Une conclusion du diagnostic croisé : ce que plusieurs codes ont en commun, ou dans quel ordre les traiter.
/// </summary>
/// <param name="FirstCheck">Première vérification à faire.</param>
/// <param name="Codes">Codes concernés.</param>
/// <param name="Step">Ordre de réparation conseillé : 1 = d'abord (alimentation), 5 = en dernier (catalyseur, filtre).</param>
public sealed record CrossFinding(
    FindingLevel Level, string Title, string Detail, string FirstCheck, IReadOnlyList<string> Codes, int Step)
{
    public string CodesText => string.Join(", ", Codes);

    /// <summary>Ordre conseillé : alimentation, capteurs, mécanique, combustion, dépollution, puis le contexte.</summary>
    public string StepText => Step switch
    {
        1 => "1 · Alimentation et réseau",
        2 => "2 · Capteurs",
        3 => "3 · Mécanique",
        4 => "4 · Combustion",
        5 => "5 · Dépollution",
        _ => "Contexte",
    };
}

/// <summary>
/// Diagnostic croisé : relie les codes de tous les calculateurs, la tension de la batterie et les données figées
/// pour trouver une cause commune ou l'ordre de réparation (« alimentation d'abord », « ratés avant catalyseur »…).
/// Les règles sont des classiques d'atelier ; elles orientent, elles ne remplacent pas un contrôle.
/// </summary>
public static class CrossDiagnosis
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private const int StepPower = 1;
    private const int StepSensor = 2;
    private const int StepMechanical = 3;
    private const int StepCombustion = 4;
    private const int StepAftertreatment = 5;
    private const int StepContext = 6;

    /// <summary>Calculateurs visés par les codes « perte de communication avec… » les plus courants.</summary>
    private static readonly Dictionary<string, string> LostModules = new()
    {
        ["U0100"] = "moteur",
        ["U0101"] = "de boîte de vitesses",
        ["U0121"] = "ABS",
        ["U0122"] = "de stabilité (ESP)",
        ["U0131"] = "de direction assistée",
        ["U0140"] = "d'habitacle (BSI / BCM)",
        ["U0151"] = "d'airbag",
        ["U0155"] = "du combiné d'instruments",
        ["U0164"] = "de climatisation",
    };

    /// <summary>Codes « tension basse » de capteurs alimentés en 5 V par le calculateur moteur.</summary>
    private static readonly HashSet<string> SensorLowCodes =
        ["P0107", "P0112", "P0117", "P0122", "P0192", "P0237", "P0405", "P0452", "P0532", "P2122", "P2127", "P2227"];

    private static readonly HashSet<string> SensorSupplyCodes = ["P0641", "P0642", "P0651", "P0652", "P0697", "P0698"];

    public static CrossInput FromReport(CheckupReport report)
    {
        var codes = report.Codes
            .Select(c => new CrossCode(c.Code, c.Ecu, c.Stored || c.Pending || c.Permanent))
            .ToList();
        foreach (var ecu in report.AllEcus?.Others ?? [])
            codes.AddRange(ecu.Codes.Select(c => new CrossCode(c.Code.Split('-')[0], ecu.Name, c.Active)));

        return new CrossInput
        {
            Codes = codes,
            BatteryVoltage = report.BatteryVoltage,
            EngineRunning = report.EngineRunning,
            FreezeFrames = report.FreezeFrames
                .Select(f => new CrossFreezeFrame(f.Dtc, f.Values
                    .Where(v => v is { Pid: not null, Value: not null })
                    .GroupBy(v => v.Pid!.Value)
                    .ToDictionary(g => g.Key, g => g.First().Value!.Value)))
                .ToList(),
        };
    }

    public static IReadOnlyList<CrossFinding> Analyze(CheckupReport report) => Analyze(FromReport(report));

    public static IReadOnlyList<CrossFinding> Analyze(CrossInput input)
    {
        var codes = input.Codes
            // « p0302-00 » → « P0302 » (code de base, sans le type de défaut des calculateurs UDS).
            .Select(c => c with { Code = c.Code.Trim().Split('-')[0].Trim().ToUpperInvariant() })
            .Where(c => c.Code.Length == 5)
            .ToList();
        if (codes.Count == 0)
            return [];

        var set = new Codes(codes);
        var findings = new List<CrossFinding>();

        Power(input, set, findings);
        Communication(set, findings);
        SensorSupply(set, findings);
        CoolantSensor(input, set, findings);
        AirSensor(set, findings);
        Mixture(set, findings);
        Timing(set, findings);
        Misfires(set, findings);
        OxygenSensors(set, findings);
        Diesel(set, findings);
        Aftertreatment(set, findings);
        WheelSpeed(set, findings);
        OldCodes(codes, findings);
        Context(input, findings);

        return findings
            .OrderBy(f => f.Step)
            .ThenByDescending(f => f.Level)
            .ToList();
    }

    // ----- Règles -----

    private static void Power(CrossInput input, Codes set, List<CrossFinding> f)
    {
        var voltageCodes = set.Where(c => c is "U3003" || Codes.In(c, "P0560", "P0563"));
        var networkEcus = set.All.Where(c => c.Code[0] == 'U').Select(c => c.Ecu).Distinct().Count();
        var ecusWithCodes = set.All.Select(c => c.Ecu).Distinct().Count();

        var low = input.BatteryVoltage is { } v && (input.EngineRunning ? v < 12.8 : v < 12.2);
        var lowAtFault = input.FreezeFrames.Any(ff =>
            ff.Values.TryGetValue(0x42, out var volt) && (volt < 11.0 || (volt < 12.0 && ff.Values.GetValueOrDefault((byte)0x0C) > 400)));

        if (voltageCodes.Count == 0 && !((networkEcus >= 2 || ecusWithCodes >= 3) && (low || lowAtFault)))
            return;

        var why = new List<string>();
        if (voltageCodes.Count > 0)
            why.Add("un calculateur a relevé une tension anormale");
        if (low)
            why.Add($"la tension mesurée est basse ({input.BatteryVoltage!.Value.ToString("0.0", Fr)} V" +
                    (input.EngineRunning ? " moteur tournant)" : " moteur arrêté)"));
        if (lowAtFault)
            why.Add("la tension était basse au moment d'un défaut (données figées)");
        if (ecusWithCodes >= 3)
            why.Add($"{ecusWithCodes} calculateurs ont des codes");

        f.Add(new(FindingLevel.Warning, "Alimentation électrique d'abord",
            "Ici, " + string.Join(", ", why) + ". Une batterie faible ou une mauvaise masse provoque des défauts en cascade dans plusieurs " +
            "calculateurs (pertes de communication, capteurs « hors plage »).",
            "Tester la batterie (au repos et au démarrage) et la charge, nettoyer cosses et masses, puis effacer les codes et voir lesquels reviennent.",
            voltageCodes.Concat(set.Where(c => c[0] == 'U')).Distinct().ToList(), StepPower));
    }

    private static void Communication(Codes set, List<CrossFinding> f)
    {
        foreach (var group in set.All.Where(c => LostModules.ContainsKey(c.Code)).GroupBy(c => c.Code))
        {
            var reporters = group.Select(c => c.Ecu).Distinct().ToList();
            if (reporters.Count < 2)
                continue;

            var module = LostModules[group.Key];
            f.Add(new(FindingLevel.Warning, $"Le calculateur {module} ne communique plus",
                $"{reporters.Count} calculateurs ({string.Join(", ", reporters)}) ont perdu le contact avec lui : " +
                "la cause est de son côté, pas dans chacun d'eux.",
                $"Vérifier le fusible, l'alimentation, la masse et la prise du calculateur {module}.",
                [group.Key], StepPower));
        }

        var busOff = set.Where(c => c is "U0001" or "U0002" or "U0073" or "U0074");
        if (busOff.Count > 0)
        {
            f.Add(new(FindingLevel.Warning, "Réseau de communication perturbé",
                "Un code signale le réseau CAN « hors service » : un faisceau abîmé ou un calculateur défaillant perturbe tout le réseau.",
                "Débrancher les calculateurs un par un (contact coupé) pour trouver celui qui bloque le réseau, ou contrôler les fils du réseau CAN.",
                busOff, StepPower));
        }
    }

    private static void SensorSupply(Codes set, List<CrossFinding> f)
    {
        var low = set.Where(SensorLowCodes.Contains);
        var supply = set.Where(SensorSupplyCodes.Contains);
        if (low.Count < 2 && supply.Count == 0)
            return;

        f.Add(new(FindingLevel.Warning, "Alimentation 5 V des capteurs",
            "Plusieurs capteurs signalent une tension trop basse en même temps : ils partagent la même alimentation 5 V. " +
            "Un seul capteur en court-circuit ou un faisceau pincé peut toutes les faire tomber ; ne remplacez pas tous les capteurs.",
            "Mesurer le 5 V de référence sur un capteur, puis débrancher les capteurs de ce circuit un par un jusqu'au retour du 5 V.",
            supply.Concat(low).ToList(), StepSensor));
    }

    private static void CoolantSensor(CrossInput input, Codes set, List<CrossFinding> f)
    {
        var sensor = set.Where(c => Codes.In(c, "P0115", "P0119"));
        var implausible = input.FreezeFrames
            .Where(ff => ff.Values.TryGetValue(0x05, out var t) && (t <= -39 || t >= 140))
            .Select(ff => ff.Code)
            .ToList();
        var effects = set.Where(c => c is "P0128" or "P0172" or "P0175" || Codes.In(c, "P0480", "P0483") || Codes.In(c, "P0300", "P0312"));
        if ((sensor.Count == 0 && implausible.Count == 0) || (effects.Count == 0 && implausible.Count == 0))
            return;

        f.Add(new(FindingLevel.Warning, "Sonde de température moteur d'abord",
            "Une sonde de température fausse dérègle l'injection, le démarrage à froid et le ventilateur" +
            (implausible.Count > 0 ? " ; ici, une donnée figée montre une température impossible (-40 °C ou plus de 140 °C)." : "."),
            "Moteur froid, comparer la température moteur, celle de l'air d'admission et la température extérieure : elles doivent être proches (±5 °C).",
            sensor.Concat(effects).Concat(implausible).Distinct().ToList(), StepSensor));
    }

    private static void AirSensor(Codes set, List<CrossFinding> f)
    {
        var sensor = set.Where(c => Codes.In(c, "P0100", "P0109"));
        var effects = set.Where(c => Codes.In(c, "P0171", "P0175") || c is "P0299" or "P0234" or "P0401");
        if (sensor.Count == 0 || effects.Count == 0)
            return;

        f.Add(new(FindingLevel.Warning, "Le capteur d'air fausse le reste",
            "Le calculateur dose le carburant, le turbo et la vanne EGR d'après le débitmètre ou la pression d'admission : " +
            "les autres codes en découlent souvent.",
            "Contrôler d'abord le débitmètre (ou le capteur de pression) et l'étanchéité de l'admission, effacer, puis voir ce qui revient.",
            sensor.Concat(effects).ToList(), StepSensor));
    }

    private static void Mixture(Codes set, List<CrossFinding> f)
    {
        if (set.Has("P0171") && set.Has("P0174"))
        {
            f.Add(new(FindingLevel.Warning, "Mélange pauvre des deux côtés : cause commune",
                "Les deux rangées de cylindres manquent d'essence en même temps : il est peu probable que deux sondes ou deux injecteurs lâchent ensemble.",
                "Chercher une prise d'air commune (durites, joint d'admission, recyclage des vapeurs d'huile), puis contrôler le débitmètre et la pression d'essence.",
                ["P0171", "P0174"], StepCombustion));
        }

        if (set.Has("P0172") && set.Has("P0175"))
        {
            f.Add(new(FindingLevel.Warning, "Mélange riche des deux côtés : cause commune",
                "Les deux rangées reçoivent trop d'essence : la cause est commune.",
                "Contrôler la pression d'essence (régulateur), la purge du canister (bloquée ouverte ?) et le débitmètre.",
                ["P0172", "P0175"], StepCombustion));
        }
    }

    private static void Timing(Codes set, List<CrossFinding> f)
    {
        var correlation = set.Where(c => Codes.In(c, "P0016", "P0019"));
        var sensors = set.Where(c => Codes.In(c, "P0335", "P0349") || Codes.In(c, "P0365", "P0369"));
        if (correlation.Count == 0 || sensors.Count == 0)
            return;

        f.Add(new(FindingLevel.Warning, "Capteurs de position ou distribution ?",
            "Un défaut de calage vilebrequin / arbre à cames apparaît avec un défaut de capteur : le capteur ou son câblage peut fausser le calage mesuré. " +
            "Si les capteurs sont bons, la distribution (chaîne, courroie, tendeur) peut s'être décalée : risque de casse moteur.",
            "Contrôler les capteurs vilebrequin et arbre à cames et leur câblage, puis le niveau d'huile et le calage de la distribution avant de rouler beaucoup.",
            correlation.Concat(sensors).ToList(), StepMechanical));
    }

    private static void Misfires(Codes set, List<CrossFinding> f)
    {
        var misfires = set.Where(c => Codes.In(c, "P0300", "P0312"));
        if (misfires.Count == 0)
            return;

        // Même cylindre : raté + injecteur, bobine ou bougie de préchauffage.
        foreach (var misfire in misfires.Where(c => c != "P0300"))
        {
            // P0301 à P0312 : numéro du cylindre (un code hors norme comme P030A est ignoré).
            if (!int.TryParse(misfire[3..], NumberStyles.None, CultureInfo.InvariantCulture, out var cylinder))
                continue;
            var injector = $"P02{cylinder:00}";
            var coil = $"P03{cylinder + 50:00}";
            var glow = $"P06{cylinder + 70:00}";
            if (set.Has(injector))
                f.Add(SameCylinder(misfire, injector, cylinder, "l'injecteur", "Contrôler le branchement et la résistance de l'injecteur, puis l'injecteur lui-même."));
            if (set.Has(coil))
                f.Add(SameCylinder(misfire, coil, cylinder, "la bobine d'allumage",
                    "Intervertir la bobine avec celle d'un autre cylindre : si le raté suit la bobine, c'est elle."));
            if (cylinder <= 12 && set.Has(glow))
                f.Add(SameCylinder(misfire, glow, cylinder, "la bougie de préchauffage",
                    "Mesurer la bougie de préchauffage de ce cylindre : sans elle, le cylindre rate à froid."));
        }

        var lean = set.Where(c => c is "P0171" or "P0174" or "P0087");
        if ((misfires.Contains("P0300") || misfires.Count >= 2) && lean.Count > 0)
        {
            f.Add(new(FindingLevel.Warning, "Ratés sur plusieurs cylindres et manque de carburant",
                "Plusieurs cylindres ratent alors que le mélange est pauvre : c'est un manque d'air dosé ou de carburant, pas une panne d'allumage isolée.",
                "Chercher une prise d'air et mesurer la pression de carburant en charge (filtre, pompe).",
                misfires.Concat(lean).ToList(), StepCombustion));
        }

        var catalyst = set.Where(c => c is "P0420" or "P0430");
        if (catalyst.Count > 0)
        {
            f.Add(new(FindingLevel.Warning, "Réparer les ratés avant le catalyseur",
                "Les ratés envoient de l'essence imbrûlée dans l'échappement : ils faussent le test du catalyseur et peuvent l'abîmer.",
                "Diagnostiquer les ratés (bougies, bobines, injecteurs, compression), puis refaire le test du catalyseur avant de le changer.",
                misfires.Concat(catalyst).ToList(), StepCombustion));
        }
    }

    private static void OxygenSensors(Codes set, List<CrossFinding> f)
    {
        var sensors = set.Where(c => Codes.In(c, "P0130", "P0167") || Codes.In(c, "P0030", "P0064"));
        var catalyst = set.Where(c => c is "P0420" or "P0430");
        if (sensors.Count == 0 || catalyst.Count == 0)
            return;

        f.Add(new(FindingLevel.Warning, "Sonde lambda avant le catalyseur",
            "Le test du catalyseur se fait avec les sondes lambda : une sonde lente, mal chauffée ou débranchée le fait échouer à tort.",
            "Réparer d'abord la sonde (fusible et branchement du chauffage, puis la sonde elle-même), effacer, rouler, puis refaire le test du catalyseur avant de le changer.",
            sensors.Concat(catalyst).ToList(), StepSensor));
    }

    private static CrossFinding SameCylinder(string misfire, string other, int cylinder, string part, string check) =>
        new(FindingLevel.Warning, $"Cylindre {cylinder} : {part} en cause",
            $"Le raté du cylindre {cylinder} et le défaut de {part} du même cylindre vont ensemble.",
            check, [misfire, other], StepCombustion);

    private static void Diesel(Codes set, List<CrossFinding> f)
    {
        if (set.Has("P0087"))
        {
            var railSensor = set.Where(c => Codes.In(c, "P0190", "P0194"));
            var injectors = set.Where(c => Codes.In(c, "P0200", "P0212") || Codes.In(c, "P0263", "P0298"));
            if (railSensor.Count > 0)
            {
                f.Add(new(FindingLevel.Warning, "Capteur de pression de rampe d'abord",
                    "La pression de carburant paraît basse et son capteur est lui-même en défaut : la mesure est peut-être fausse.",
                    "Contrôler le capteur de pression de rampe et son branchement avant la pompe ou les injecteurs.",
                    ["P0087", .. railSensor], StepSensor));
            }
            else if (injectors.Count > 0)
            {
                f.Add(new(FindingLevel.Warning, "Pression de rampe basse et injecteurs",
                    "La pression chute alors qu'un injecteur est en défaut : un injecteur qui fuit trop vide la rampe.",
                    "Inspecter le filtre à gazole (limaille au fond ?), puis faire contrôler les retours de fuite des injecteurs.",
                    ["P0087", .. injectors], StepCombustion));
            }
        }
    }

    private static void Aftertreatment(Codes set, List<CrossFinding> f)
    {
        var dpf = set.Where(c => c is "P2002" or "P2003" or "P2458" or "P2463" or "P244A" or "P244B");
        if (dpf.Count == 0)
            return;

        var sensor = set.Where(c => Codes.In(c, "P2452", "P2455"));
        if (sensor.Count > 0)
        {
            f.Add(new(FindingLevel.Warning, "Capteur de pression du filtre à particules d'abord",
                "Le filtre semble colmaté, mais son capteur de pression est lui-même en défaut : il donne souvent une fausse alerte.",
                "Contrôler le capteur de pression différentielle et ses deux durites (fissures, suie, eau), moteur coupé il doit indiquer environ 0.",
                [.. sensor, .. dpf], StepSensor));
        }

        var cold = set.Where(c => c is "P0128" || Codes.In(c, "P0115", "P0119"));
        if (cold.Count > 0)
        {
            f.Add(new(FindingLevel.Warning, "Moteur trop froid : le filtre ne peut pas se régénérer",
                "Le calculateur n'autorise pas la régénération du filtre à particules si le moteur ne chauffe pas assez.",
                "Contrôler le thermostat et la sonde de température (montée en température sur route) avant toute régénération forcée.",
                [.. cold, .. dpf], StepMechanical));
        }

        var engine = set.Where(c => Codes.In(c, "P0400", "P0409") || Codes.In(c, "P0380", "P0384") || Codes.In(c, "P0670", "P0682") ||
                                    Codes.In(c, "P0200", "P0212") || c is "P0087" or "P0088" or "P0093");
        if (engine.Count > 0)
        {
            f.Add(new(FindingLevel.Warning, "Réparer le défaut moteur avant le filtre à particules",
                "Un défaut moteur actif bloque les régénérations, et une vanne EGR bloquée ouverte produit beaucoup de suies.",
                "Traiter d'abord " + string.Join(", ", engine) + ", puis lancer une régénération (long trajet ou garage).",
                [.. engine, .. dpf], StepMechanical));
        }

        if (set.Has("P0299"))
        {
            f.Add(new(FindingLevel.Warning, "Turbo faible : penser au filtre à particules",
                "Un filtre bouché freine l'échappement et empêche le turbo de monter en pression ; ne condamnez pas le turbo trop vite.",
                "Mesurer la pression différentielle du filtre et contrôler les durites de turbo (traces d'huile, fissures).",
                ["P0299", .. dpf], StepAftertreatment));
        }
    }

    private static void WheelSpeed(Codes set, List<CrossFinding> f)
    {
        var wheel = set.Where(c => Codes.In(c, "C0031", "C0050"));
        var effects = set.Where(c => Codes.In(c, "P0500", "P0503") || c is "U0121" or "U0415");
        if (wheel.Count == 0 || effects.Count == 0)
            return;

        f.Add(new(FindingLevel.Warning, "Un capteur de roue ABS en cascade",
            "L'ABS donne la vitesse aux autres calculateurs (moteur, boîte, direction) : un seul capteur de roue déclenche des défauts ailleurs.",
            "Contrôler le capteur de vitesse de la roue concernée, son câble dans le passage de roue et sa cible magnétique.",
            wheel.Concat(effects).ToList(), StepSensor));
    }

    private static void OldCodes(List<CrossCode> codes, List<CrossFinding> f)
    {
        var old = codes.Where(c => !c.Active).ToList();
        if (old.Count < 3 || old.Count < codes.Count)
            return;

        f.Add(new(FindingLevel.Info, "Uniquement des défauts anciens",
            "Aucun de ces défauts n'est présent maintenant : ils datent peut-être d'une batterie à plat ou d'une intervention passée.",
            "Noter les codes, les effacer, rouler quelques jours puis refaire un check-up : seuls ceux qui reviennent comptent.",
            old.Select(c => c.Code).Distinct().ToList(), StepContext));
    }

    private static void Context(CrossInput input, List<CrossFinding> f)
    {
        var lines = new List<string>();
        var codes = new List<string>();
        foreach (var ff in input.FreezeFrames)
        {
            var parts = new List<string>();
            if (ff.Values.TryGetValue(0x05, out var t) && t is > -39 and < 40)
                parts.Add($"moteur froid ({t.ToString("0", Fr)} °C)");
            var rpm = ff.Values.GetValueOrDefault((byte)0x0C);
            var load = ff.Values.GetValueOrDefault((byte)0x04);
            if (rpm > 3000 || load > 80)
                parts.Add($"forte charge ({rpm.ToString("N0", Fr)} tr/min, charge {load.ToString("0", Fr)} %)");
            if (ff.Values.TryGetValue(0x42, out var v) && v < 12.0)
                parts.Add($"tension basse ({v.ToString("0.0", Fr)} V)");
            if (parts.Count == 0)
                continue;

            lines.Add($"{ff.Code} : {string.Join(", ", parts)}");
            codes.Add(ff.Code);
        }

        if (lines.Count == 0)
            return;

        f.Add(new(FindingLevel.Info, "Conditions au moment des défauts",
            string.Join(" ; ", lines) + ".",
            "Moteur froid : pensez préchauffage, sonde de température, injecteurs. Forte charge : alimentation en carburant, turbo, allumage. " +
            "Tension basse : batterie et charge.",
            codes, StepContext));
    }

    /// <summary>Les codes présents, avec quelques recherches pratiques.</summary>
    private sealed class Codes(List<CrossCode> all)
    {
        private readonly HashSet<string> _set = all.Select(c => c.Code).ToHashSet();

        public IReadOnlyList<CrossCode> All { get; } = all;

        public bool Has(string code) => _set.Contains(code);

        public List<string> Where(Func<string, bool> predicate) => _set.Where(predicate).Order().ToList();

        /// <summary>Le code est-il entre <paramref name="from"/> et <paramref name="to"/> (même lettre, partie hexadécimale comparée) ?</summary>
        public static bool In(string code, string from, string to) =>
            code.Length == 5 && code[0] == from[0] &&
            int.TryParse(code[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) &&
            n >= int.Parse(from[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) &&
            n <= int.Parse(to[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }
}
