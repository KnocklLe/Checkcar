using System.IO.Ports;
using System.Management;
using System.Text.RegularExpressions;
using CheckCar.Core.Elm327;

namespace CheckCar.Transport;

/// <summary>Un port COM présent sur le PC, avec son nom lisible (ex. « USB-SERIAL CH340 (COM3) »).</summary>
public sealed record SerialPortInfo(string PortName, string FriendlyName)
{
    public override string ToString() => FriendlyName;
}

/// <summary>Résultat d'une détection automatique d'adaptateur.</summary>
public sealed record DetectedAdapter(string PortName, int BaudRate, string Version);

public static partial class SerialPortDiscovery
{
    [GeneratedRegex(@"\((COM\d+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex ComInNameRegex();

    /// <summary>Liste les ports COM, avec leur nom Windows quand il est disponible.</summary>
    public static IReadOnlyList<SerialPortInfo> ListPorts()
    {
        var friendly = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'");
            foreach (var obj in searcher.Get())
            {
                var name = obj["Name"] as string;
                if (name is null)
                    continue;
                var match = ComInNameRegex().Match(name);
                if (match.Success)
                    friendly[match.Groups[1].Value] = name;
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // WMI indisponible : on se contente des noms bruts.
        }

        return SerialPort.GetPortNames()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => int.TryParse(p.AsSpan(3), out var n) ? n : int.MaxValue)
            .Select(p => new SerialPortInfo(p, friendly.TryGetValue(p, out var f) ? f : p))
            .ToList();
    }

    /// <summary>
    /// Cherche un ELM327 sur les ports donnés, en essayant les vitesses courantes.
    /// Renvoie le premier adaptateur qui répond à « AT I ».
    /// </summary>
    public static async Task<DetectedAdapter?> DetectAsync(
        IEnumerable<string> portNames, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        foreach (var port in portNames)
        {
            foreach (var baud in SerialTransport.CommonBaudRates)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"Recherche de l'adaptateur sur {port} à {baud} bauds…");

                var version = await ProbeAsync(port, baud, ct).ConfigureAwait(false);
                if (version is not null)
                    return new DetectedAdapter(port, baud, version);
            }
        }

        return null;
    }

    /// <summary>Teste un port à une vitesse donnée ; renvoie la version de l'ELM327 ou null.</summary>
    public static async Task<string?> ProbeAsync(string portName, int baudRate, CancellationToken ct = default)
    {
        await using var transport = new SerialTransport(portName, baudRate);
        try
        {
            await transport.OpenAsync(ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null; // port occupé ou inexistant : inutile d'essayer d'autres vitesses… mais sans planter
        }

        // Deux essais : le premier peut être pollué par des caractères résiduels.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var raw = await transport.SendAsync("ATI", TimeSpan.FromMilliseconds(800), ct).ConfigureAwait(false);
                var version = ElmResponseParser.CleanLines(raw, "ATI")
                    .FirstOrDefault(l => l.Contains("ELM", StringComparison.OrdinalIgnoreCase)
                                      || l.Contains("STN", StringComparison.OrdinalIgnoreCase));
                if (version is not null)
                    return version;
            }
            catch (TimeoutException)
            {
                // mauvaise vitesse ou pas un ELM327
            }
        }

        return null;
    }
}
