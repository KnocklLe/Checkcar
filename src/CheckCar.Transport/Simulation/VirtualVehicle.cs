using CheckCar.Core.Obd;

namespace CheckCar.Transport.Simulation;

/// <summary>
/// Voiture de démonstration : répond aux requêtes OBD comme un vrai véhicule
/// (calculateur moteur + calculateur de boîte). Elle roule en boucle sur un cycle de 60 s
/// (ralenti, accélération, croisière à 90 km/h, décélération) et chauffe progressivement.
/// </summary>
public sealed partial class VirtualVehicle
{
    public const int EngineEcu = 0;
    public const int TransmissionEcu = 1;

    private readonly Random _random = new();
    private readonly DateTime _startedAt = DateTime.Now;

    public string Vin { get; set; } = "VF1RFB00XJ1234567";

    /// <summary>Kilométrage enregistré par le calculateur moteur (PID A6).</summary>
    public double OdometerKm { get; set; } = 84_312;

    public List<string> StoredDtcs { get; } = ["P0133", "P0420"];

    public List<string> PendingDtcs { get; } = ["P0171"];

    /// <summary>Codes permanents : l'outil ne peut pas les effacer (seule une revalidation du test le fait).</summary>
    public List<string> PermanentDtcs { get; } = ["P0420"];

    /// <summary>Codes du calculateur de boîte.</summary>
    public List<string> TransmissionDtcs { get; } = [];

    /// <summary>Si true, l'effacement est refusé moteur tournant (réponse 7F 04 22), comme sur beaucoup de véhicules.</summary>
    public bool RefuseClearWhileRunning { get; set; }

    /// <summary>Si false, seul le premier PID d'une requête groupée reçoit une réponse (calculateur ancien ou non conforme).</summary>
    public bool SupportsMultiPidRequests { get; set; } = true;

    private bool _engineRunning = true;
    private DateTime? _crankUntil;

    public bool EngineRunning
    {
        get
        {
            FinishCranking();
            return _engineRunning;
        }
        set
        {
            _engineRunning = value;
            _crankUntil = null;
        }
    }

    public bool HasTransmissionEcu { get; set; } = true;

    /// <summary>
    /// Moteur diesel : donne les mesures du filtre à particules (PID 7A, 7C) et du turbo (PID 70),
    /// et ses autotests sont ceux d'un diesel.
    /// </summary>
    public bool Diesel { get; set; }

    /// <summary>Pression différentielle du filtre à particules au ralenti (mbar) ; plus de 40 = filtre chargé.</summary>
    public double DpfIdlePressure { get; set; } = 12;

    /// <summary>Pression de turbo qui manque par rapport à la consigne (kPa) : fuite ou turbo fatigué.</summary>
    public double BoostShortfall { get; set; }

    /// <summary>
    /// Fait de la voiture de démonstration un diesel au filtre à particules chargé et au turbo un peu faible,
    /// avec les codes défaut qui vont avec (filtre, vanne EGR, manque de pression).
    /// </summary>
    public void UseDieselScenario()
    {
        Diesel = true;
        DpfIdlePressure = 48;
        BoostShortfall = 40;
        StoredDtcs.Clear();
        StoredDtcs.AddRange(["P2463", "P0401"]);
        PendingDtcs.Clear();
        PendingDtcs.Add("P0299");
        PermanentDtcs.Clear();
        PermanentDtcs.Add("P2463");
    }

    /// <summary>Tension de la batterie moteur arrêté.</summary>
    public double RestVoltage { get; set; } = 12.48;

    /// <summary>Tension pendant que le démarreur tourne.</summary>
    public double CrankingVoltage { get; set; } = 10.2;

    /// <summary>Tension de charge au ralenti (alternateur).</summary>
    public double ChargingVoltage { get; set; } = 14.1;

    /// <summary>Phares, ventilation et dégivrage allumés : la tension de charge baisse un peu.</summary>
    public bool ElectricalLoadOn { get; set; }

    /// <summary>Baisse de la tension de charge quand les consommateurs sont allumés.</summary>
    public double LoadVoltageDrop { get; set; } = 0.35;

    /// <summary>Bruit de mesure de la tension (1 = normal, 0 = valeurs exactes pour les tests).</summary>
    public double VoltageNoise { get; set; } = 1;

    /// <summary>Le démarreur tourne (voir <see cref="StartEngine"/>).</summary>
    public bool IsCranking => _crankUntil is { } end && DateTime.Now < end;

    public double BatteryVoltage
    {
        get
        {
            var noise = (_random.NextDouble() - 0.5) * 0.2 * VoltageNoise;
            if (IsCranking)
                return CrankingVoltage + _random.NextDouble() * 0.35 * VoltageNoise;
            if (EngineRunning)
                return ChargingVoltage - (ElectricalLoadOn ? LoadVoltageDrop : 0) + noise;
            return RestVoltage + noise * 0.3;
        }
    }

    /// <summary>Démarre le moteur : le démarreur tourne pendant <paramref name="crank"/> (la tension chute), puis le moteur tourne.</summary>
    public void StartEngine(TimeSpan? crank = null)
    {
        _engineRunning = false;
        _crankUntil = DateTime.Now + (crank ?? TimeSpan.FromSeconds(1.2));
    }

    /// <summary>Coupe le moteur et les consommateurs.</summary>
    public void StopEngine()
    {
        EngineRunning = false;
        ElectricalLoadOn = false;
    }

    private void FinishCranking()
    {
        if (_crankUntil is { } end && DateTime.Now >= end)
        {
            _engineRunning = true;
            _crankUntil = null;
        }
    }

    /// <summary>Avance l'horloge de la voiture (tests : simuler des minutes de roulage).</summary>
    public TimeSpan TimeShift { get; set; }

    private double Elapsed => (DateTime.Now - _startedAt + TimeShift).TotalSeconds;

    /// <summary>Répond à une requête (mode + PID). Liste vide = aucun calculateur ne répond.</summary>
    public IReadOnlyList<(int Ecu, byte[] Payload)> Respond(byte[] request)
    {
        if (request.Length == 0)
            return [];

        var mode = request[0];
        var responses = new List<(int, byte[])>();

        switch (mode)
        {
            case 0x01 when request.Length >= 2:
            {
                var pids = request[1..];
                if (pids.Length > 6)
                    break; // au-delà de 6 PIDs, la requête est invalide
                if (!SupportsMultiPidRequests)
                    pids = pids[..1];

                var drive = DriveState();
                AddIfNotNull(responses, EngineEcu, Mode01(pids, pid => EngineMode01(pid, drive)));
                if (HasTransmissionEcu)
                    AddIfNotNull(responses, TransmissionEcu, Mode01(pids, pid => TransmissionMode01(pid, drive)));
                break;
            }

            case 0x03:
                responses.Add((EngineEcu, EncodeDtcs(0x43, StoredDtcs)));
                if (HasTransmissionEcu)
                    responses.Add((TransmissionEcu, EncodeDtcs(0x43, TransmissionDtcs)));
                break;

            case 0x07:
                responses.Add((EngineEcu, EncodeDtcs(0x47, PendingDtcs)));
                if (HasTransmissionEcu)
                    responses.Add((TransmissionEcu, [0x47, 0x00]));
                break;

            case 0x0A:
                responses.Add((EngineEcu, EncodeDtcs(0x4A, PermanentDtcs)));
                break;

            case 0x04:
                if (RefuseClearWhileRunning && EngineRunning)
                {
                    responses.Add((EngineEcu, [0x7F, 0x04, 0x22]));
                    break;
                }

                ClearObdCodes();
                responses.Add((EngineEcu, [0x44]));
                if (HasTransmissionEcu)
                    responses.Add((TransmissionEcu, [0x44]));
                break;

            case 0x09 when request.Length >= 2:
                AddIfNotNull(responses, EngineEcu, EngineMode09(request[1]));
                break;

            case 0x02 when request.Length >= 3 && request[2] == 0x00:
                AddIfNotNull(responses, EngineEcu, EngineMode02(request[1]));
                break;

            case 0x06 when request.Length >= 2:
                AddIfNotNull(responses, EngineEcu, EngineMode06(request[1]));
                break;
        }

        return responses;
    }

    /// <summary>Effacement des codes moteur et boîte (mode 04, ou UDS 14 adressé au moteur).</summary>
    public void ClearObdCodes()
    {
        StoredDtcs.Clear();
        PendingDtcs.Clear();
        TransmissionDtcs.Clear();
        // L'effacement remet aussi à zéro les données figées et les autotests.
        _freezeFrame = null;
        _clearedAt = Elapsed;
    }

    /// <summary>Assemble « 41 pid1 données1 pid2 données2… » ; null si aucun PID n'est géré.</summary>
    private static byte[]? Mode01(byte[] pids, Func<byte, byte[]?> valueOf)
    {
        var payload = new List<byte> { 0x41 };
        foreach (var pid in pids)
        {
            if (valueOf(pid) is { } data)
            {
                payload.Add(pid);
                payload.AddRange(data);
            }
        }

        return payload.Count > 1 ? payload.ToArray() : null;
    }

    private static void AddIfNotNull(List<(int, byte[])> list, int ecu, byte[]? payload)
    {
        if (payload is not null)
            list.Add((ecu, payload));
    }

    private static byte[] EncodeDtcs(byte responseMode, List<string> codes)
    {
        var bytes = new List<byte> { responseMode, (byte)codes.Count };
        foreach (var code in codes)
        {
            var (a, b) = DtcCodec.Encode(code);
            bytes.Add(a);
            bytes.Add(b);
        }

        return bytes.ToArray();
    }

    // ------------------------------------------------------------------ cycle de conduite

    private readonly record struct Drive(double Speed, double Rpm, double Throttle, double Load, double Elapsed, double CycleTime);

    private Drive DriveState()
    {
        var elapsed = Elapsed;
        if (!EngineRunning)
            return new Drive(0, 0, 0, 0, elapsed, 0);

        var t = elapsed % 60;
        double speed, throttle;
        if (t < 10)
        {
            speed = 0;
            throttle = 0;
        }
        else if (t < 22)
        {
            var p = (t - 10) / 12;
            speed = 90 * p * p * (3 - 2 * p);
            throttle = 55 - 30 * p;
        }
        else if (t < 40)
        {
            speed = 90 + 2 * Math.Sin(t);
            throttle = 18 + Math.Sin(t * 0.7) * 3;
        }
        else if (t < 50)
        {
            var p = (t - 40) / 10;
            speed = 90 * (1 - p * p * (3 - 2 * p));
            throttle = 0;
        }
        else
        {
            speed = 0;
            throttle = 0;
        }

        // Boîte 5 rapports : régime proportionnel à la vitesse dans chaque rapport.
        var ratio = speed switch
        {
            < 15 => 120.0,
            < 30 => 70.0,
            < 50 => 48.0,
            < 70 => 36.0,
            _ => 26.0,
        };
        var rpm = Math.Max(800 + _random.Next(-20, 21), speed * ratio);
        var load = throttle > 0 ? 20 + throttle * 1.1 : speed > 0 ? 12 : 22;
        return new Drive(speed, rpm, throttle, Math.Min(load, 100), elapsed, t);
    }

    /// <summary>Monte vers <paramref name="target"/> avec une constante de temps <paramref name="tau"/> (s).</summary>
    private static double WarmUp(double from, double target, double elapsed, double tau) =>
        target - (target - from) * Math.Exp(-elapsed / tau);

    private byte[]? EngineMode01(byte pid, Drive d)
    {
        var coolant = WarmUp(12, 90, d.Elapsed, 90) + _random.NextDouble() - 0.5;
        var maf = d.Rpm / 60 * 0.6 * 1.2 * (d.Load / 100) * 1.6;

        // Diesel : turbo demandé selon la charge, filtre à particules dont la pression suit le débit des gaz.
        var boostTarget = 101 + Math.Max(0, d.Load - 25) * 1.8;
        var boostActual = Math.Max(101, boostTarget - BoostShortfall * Math.Min(1, Math.Max(0, d.Load - 25) / 30)) + _random.NextDouble() * 2 - 1;
        var dpf = DpfIdlePressure * Math.Pow(Math.Max(1, maf / 3.4), 0.75) + _random.NextDouble() - 0.5;
        var dpfTemp = WarmUp(12, 180 + d.Load * 3, d.Elapsed, 120);

        return pid switch
        {
            0x00 => [0xBE, 0x3F, 0xB8, 0x13],
            0x01 => [(byte)((StoredDtcs.Count > 0 ? 0x80 : 0x00) | StoredDtcs.Count), .. MonitorBytes(thisCycle: false)],
            0x03 => [0x02, 0x00],
            0x04 => Percent(d.Load),
            0x05 => Temp(coolant),
            0x06 => Trim(_random.NextDouble() * 6 - 3),
            0x07 => Trim(7.8),                                       // mélange pauvre corrigé (P0171)
            0x0B => [Byte(Diesel ? boostActual : 25 + d.Load * 0.75)],
            0x0C => Word(d.Rpm * 4),
            0x0D => [Byte(d.Speed)],
            0x0E => [Byte((10 + d.Speed * 0.1 - d.Throttle * 0.1 + 64) * 2)],
            0x0F => Temp(30 - d.Speed * 0.08),
            0x10 => Word(maf * 100),
            0x11 => Percent(14 + d.Throttle),
            0x13 => [0x03],
            0x14 => [Byte((0.45 + 0.38 * Math.Sin(d.Elapsed * 7.5)) * 200), 0x80],
            0x15 => [Byte((0.68 + (_random.NextDouble() - 0.5) * 0.04) * 200), 0xFF],
            0x1C => [0x06],                                          // EOBD
            0x1F => Word(d.Elapsed),
            0x20 => [0x80, 0x03, 0xA0, 0x11],
            0x21 => Word(StoredDtcs.Count > 0 && _clearedAt is null ? 37 : 0),
            0x2F => Percent(62 - d.Elapsed / 600),
            0x30 => [(byte)(_clearedAt is null ? 10 : 0)],
            0x31 => Word(_clearedAt is null ? 1520 : SinceCleared * 0.0125),     // ~45 km/h de moyenne
            0x33 => [0x65],
            0x3C => Word((WarmUp(12, 350 + d.Load * 4, d.Elapsed, 60) + 40) * 10),
            0x40 => [0xC4, 0x8C, 0x80, 0x15],                        // … et la page 60
            0x60 => Diesel ? [0x00, 0x01, 0x00, 0x51] : [0x00, 0x00, 0x00, 0x01], // diesel : 70, 7A, 7C ; puis page 80
            0x70 when Diesel => [0x03, .. Word(boostTarget * 32), .. Word(boostActual * 32), 0x00, 0x00, 0x00, 0x00, 0x02],
            0x7A when Diesel => [0x01, .. Word((ushort)(short)Math.Round(dpf * 10)), 0x00, 0x00, 0x00, 0x00],
            0x7C when Diesel => [0x01, .. Word((dpfTemp + 40) * 10), 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
            0x80 => [0x00, 0x00, 0x00, 0x01],                        // page A0 seulement
            0xA0 => [0x04, 0x00, 0x00, 0x00],                        // A6 : kilométrage
            0xA6 => Dword((OdometerKm + d.Elapsed * 0.0125) * 10),
            0x41 => [0x00, .. MonitorBytes(thisCycle: true)],
            0x42 => Word(BatteryVoltage * 1000),
            0x46 => Temp(12),
            0x49 => Percent(d.Throttle * 1.4),
            0x4D => Word(StoredDtcs.Count > 0 && _clearedAt is null ? 55 : 0),
            0x4E => Word(_clearedAt is null ? 2460 : SinceCleared / 60),
            0x51 => [(byte)(Diesel ? 0x04 : 0x01)],                  // diesel ou essence
            0x5C => Temp(WarmUp(12, 95, d.Elapsed, 160)),
            0x5E => Word(maf * 0.331 * 20),
            _ => null,
        };
    }

    // ------------------------------------------------------------------ autotests antipollution

    private double? _clearedAt;

    private double SinceCleared => _clearedAt is { } t ? Elapsed - t : Elapsed;

    /// <summary>Autotests non continus équipés (octet C) : catalyseur, EVAP, sondes lambda et leur chauffage.</summary>
    private const byte NonContinuousSupported = 0x65;

    private const byte EvapBit = 0x04;

    /// <summary>Roulage nécessaire (s) pour que chaque autotest se termine : (bit de l'octet C/D, durée).</summary>
    private static readonly (byte Bit, double Seconds)[] MonitorDurations =
    [
        (0x40, 20),  // chauffage des sondes lambda
        (0x20, 40),  // sondes lambda
        (0x01, 75),  // catalyseur
    ];

    /// <summary>
    /// Octets B C D des PIDs 01 (depuis l'effacement) et 41 (trajet en cours).
    /// Avant tout effacement, tout est fait sauf l'EVAP (cas courant : il demande un démarrage à froid
    /// après une nuit à l'arrêt). Après un effacement ou au démarrage, les tests se refont un à un.
    /// </summary>
    private byte[] MonitorBytes(bool thisCycle)
    {
        var since = thisCycle ? Elapsed : SinceCleared;
        var restarted = thisCycle || _clearedAt is not null;

        // Tests continus (ratés, alimentation, composants) : faits après quelques secondes.
        var b = (byte)(0x07 | (restarted && since < 5 ? 0x30 : 0x00) | (Diesel ? 0x08 : 0x00));
        if (Diesel)
        {
            // Catalyseur d'oxydation, suralimentation, capteurs d'échappement, filtre à particules, EGR ;
            // le filtre et l'EGR sont revérifiés après une minute de roulage.
            const byte dieselMonitors = 0xE9;
            var todo = restarted && since < 60 ? (byte)0xC0 : (byte)0x00;
            return [b, dieselMonitors, (byte)(todo & dieselMonitors)];
        }

        byte incomplete = EvapBit;
        if (restarted)
        {
            foreach (var (bit, seconds) in MonitorDurations)
            {
                if (since < seconds)
                    incomplete |= bit;
            }
        }

        // Pendant ce trajet, l'EVAP est désactivé (conditions de température non réunies).
        var c = thisCycle ? (byte)(NonContinuousSupported & ~EvapBit) : NonContinuousSupported;
        var d = (byte)(incomplete & c);
        return [b, c, d];
    }

    // ------------------------------------------------------------------ données figées (mode 02)

    private string _freezeFrameDtc = "P0133";

    /// <summary>Valeurs figées au moment du défaut P0133 (null après un effacement).</summary>
    private Dictionary<byte, byte[]>? _freezeFrame = new()
    {
        [0x03] = [0x02, 0x00],
        [0x04] = Percent(41.2),
        [0x05] = Temp(86),
        [0x06] = Trim(3.1),
        [0x07] = Trim(7.8),
        [0x0B] = [48],
        [0x0C] = Word(2140 * 4),
        [0x0D] = [74],
        [0x0E] = [Byte((18.5 + 64) * 2)],
        [0x0F] = Temp(24),
        [0x10] = Word(14.6 * 100),
        [0x11] = Percent(19.6),
    };

    private byte[]? EngineMode02(byte pid)
    {
        if (pid == 0x02)
        {
            var (a, b) = _freezeFrame is null ? ((byte)0, (byte)0) : DtcCodec.Encode(_freezeFrameDtc);
            return [0x42, 0x02, 0x00, a, b];
        }

        if (_freezeFrame is null)
            return null;

        if (pid % 0x20 == 0)
            return [0x42, pid, 0x00, .. SupportMask([0x02, .. _freezeFrame.Keys], pid)];

        return _freezeFrame.TryGetValue(pid, out var data) ? [0x42, pid, 0x00, .. data] : null;
    }

    // ------------------------------------------------------------------ résultats des tests (mode 06)

    /// <summary>Un test : (MID, TID, UASID, valeur, mini, maxi) en valeurs brutes.</summary>
    private static readonly (byte Mid, byte Tid, byte Unit, ushort Value, ushort Min, ushort Max)[] MonitorTests =
    [
        // Sonde lambda amont : bascule riche → pauvre trop lente (cohérent avec P0133).
        (0x01, 0x05, 0x10, 395, 0, 350),
        (0x01, 0x06, 0x10, 118, 0, 350),
        (0x01, 0x81, 0x0B, 795, 600, 1100),
        // Sonde lambda aval
        (0x02, 0x07, 0x0B, 82, 0, 400),
        (0x02, 0x08, 0x0B, 812, 600, 1275),
        // Catalyseur : capacité de stockage d'oxygène trop faible (cohérent avec P0420).
        (0x21, 0x80, 0x20, 46, 64, 256),
        // Chauffage des sondes (résistance)
        (0x41, 0x81, 0x14, 6, 2, 12),
        (0x42, 0x81, 0x14, 5, 2, 12),
        // Ratés d'allumage : compteurs informatifs, sans limites.
        (0xA1, 0x0B, 0x24, 1, 0, 0),
        (0xA2, 0x0B, 0x24, 0, 0, 0),
        (0xA2, 0x0C, 0x24, 0, 0, 0),
        (0xA3, 0x0B, 0x24, 3, 0, 0),
        (0xA3, 0x0C, 0x24, 1, 0, 0),
        (0xA4, 0x0B, 0x24, 0, 0, 0),
        (0xA4, 0x0C, 0x24, 0, 0, 0),
        (0xA5, 0x0B, 0x24, 0, 0, 0),
        (0xA5, 0x0C, 0x24, 0, 0, 0),
    ];

    /// <summary>
    /// Roulage nécessaire (s) après un effacement pour que les résultats d'un moniteur reviennent :
    /// d'ici là, le calculateur renvoie des zéros (valeur et limites), comme un vrai véhicule.
    /// </summary>
    private static double Mode06Duration(byte mid) => mid switch
    {
        0x01 or 0x02 => 40,     // sondes lambda
        0x21 => 75,             // catalyseur
        0x41 or 0x42 => 20,     // chauffage des sondes
        _ => 5,                 // ratés d'allumage (test continu)
    };

    private byte[]? EngineMode06(byte mid)
    {
        if (mid % 0x20 == 0)
            return [0x46, mid, .. SupportMask(MonitorTests.Select(t => t.Mid), mid)];

        var tests = MonitorTests.Where(t => t.Mid == mid).ToList();
        if (tests.Count == 0)
            return null;

        var bytes = new List<byte> { 0x46 };
        var reset = _clearedAt is not null && SinceCleared < Mode06Duration(mid);
        foreach (var t in tests)
        {
            bytes.AddRange([t.Mid, t.Tid, t.Unit]);
            bytes.AddRange(Word(reset ? 0 : t.Value));
            bytes.AddRange(Word(reset ? 0 : t.Min));
            bytes.AddRange(Word(reset ? 0 : t.Max));
        }

        return bytes.ToArray();
    }

    /// <summary>
    /// Masque « éléments gérés » de la page <paramref name="page"/> (00, 20, 40…) : un bit par élément
    /// de page+1 à page+0x20, le dernier bit annonçant qu'il reste des éléments plus loin.
    /// </summary>
    private static byte[] SupportMask(IEnumerable<byte> items, byte page)
    {
        var list = items.ToList();
        var mask = new byte[4];
        foreach (var item in list)
        {
            var index = item - page - 1;
            if (index is >= 0 and < 32)
                mask[index / 8] |= (byte)(0x80 >> (index % 8));
        }

        if (list.Any(i => i > page + 0x20))
            mask[3] |= 0x01;
        return mask;
    }

    private byte[]? TransmissionMode01(byte pid, Drive d) => pid switch
    {
        0x00 => [0x80, 0x18, 0x00, 0x00],
        0x01 => [(byte)((TransmissionDtcs.Count > 0 ? 0x80 : 0x00) | TransmissionDtcs.Count), 0x00, 0x00, 0x00],
        0x0C => Word(d.Rpm * 4),
        0x0D => [Byte(d.Speed)],
        _ => null,
    };

    private byte[]? EngineMode09(byte pid) => pid switch
    {
        0x00 => [0x49, 0x00, 0x40, 0x00, 0x00, 0x00],
        0x02 => [0x49, 0x02, 0x01, .. System.Text.Encoding.ASCII.GetBytes(Vin)],
        _ => null,
    };

    // ------------------------------------------------------------------ encodage

    private static byte Byte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    private static byte[] Dword(double value)
    {
        var v = (uint)Math.Clamp(value, 0, uint.MaxValue);
        return [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
    }

    private static byte[] Word(double value)
    {
        var v = (int)Math.Clamp(Math.Round(value), 0, 65535);
        return [(byte)(v >> 8), (byte)(v & 0xFF)];
    }

    private static byte[] Percent(double percent) => [Byte(percent * 255 / 100)];

    private static byte[] Temp(double celsius) => [Byte(celsius + 40)];

    private static byte[] Trim(double percent) => [Byte(128 + percent * 128 / 100)];
}
