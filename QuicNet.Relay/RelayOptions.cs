// Configuración del relé: valores prudentes por defecto, después relay.json y por último las variables RELAY_*, que es lo
// cómodo en Docker.
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuicNet.Relay;

public sealed record RelayLimits
{
    /// <summary>Caudal de cada circuito y sentido al empezar, y el que le queda después de <see cref="BurstMegabytes"/>. 0 es sin límite.</summary>
    public double CircuitMbps { get; init; } = 20;
    public double SustainedMbps { get; init; } = 4;
    public double BurstMegabytes { get; init; } = 100;
    /// <summary>Todo lo que sale del relé, repartido entre los circuitos según lo que pide cada uno. 0 es sin límite.</summary>
    public double TotalMbps { get; init; }
    /// <summary>Al agotarse, los circuitos bajan a 128 kbit/s hasta el mes siguiente. 0 es sin límite.</summary>
    public double MonthlyGigabytes { get; init; }
    public int CircuitsPerAddress { get; init; } = 8;
    public int ChannelsPerAddress { get; init; } = 48;
    public int NewChannelsPerMinute { get; init; } = 90;
    public int ConnectionsPerAddress { get; init; } = 128;
    public int MaxConnections { get; init; } = 10_000;
    public int MaxCircuits { get; init; } = 1_000;
    public int CallsPerTagPerMinute { get; init; } = 12;
}

public sealed record RelayOptions
{
    public string Address { get; init; } = "";
    /// <summary>Puerto en el que escucha. Sin indicar, 443; o 7443 si hay un router al que pedirle que le mande su 443.</summary>
    public int? Port { get; init; }
    /// <summary>Puerto por el que se entra desde Internet.</summary>
    public int PublicPort { get; init; } = 443;
    /// <summary>Pide al router por UPnP que abra el puerto público cuando el equipo no tiene IP pública.</summary>
    public bool OpenPort { get; init; } = true;
    /// <summary>Estadísticas, solo en 127.0.0.1. 0 las desactiva.</summary>
    public int AdminPort { get; init; } = 9464;
    /// <summary>
    /// Nombre, dirección IP o "auto" (la IP pública detectada) para el que pedir un certificado gratuito y renovarlo.
    /// Indicarlo supone aceptar las condiciones de la autoridad, que por defecto es Let's Encrypt.
    /// </summary>
    public string Domain { get; init; } = "";
    public string AcmeDirectory { get; init; } = "https://acme-v02.api.letsencrypt.org/directory";
    /// <summary>Certificado propio, en PEM o PFX. Se vuelve a leer cuando cambia.</summary>
    public string Certificate { get; init; } = "";
    public string CertificateKey { get; init; } = "";
    /// <summary>Sin TLS, detrás de un proxy web que ya lo pone. Exige decir de qué proxies fiarse.</summary>
    public bool Http { get; init; }
    /// <summary>Direcciones o redes de los proxies cuya cabecera X-Forwarded-For se cree.</summary>
    public string[] TrustedProxies { get; init; } = [];
    public string DataDirectory { get; init; } = "";
    /// <summary>Si no está vacía, solo entra quien la conozca.</summary>
    public string AccessKey { get; init; } = "";
    /// <summary>Aparece en la página del relé, para quejas o dudas.</summary>
    public string Contact { get; init; } = "";
    public RelayLimits Limits { get; init; } = new();

    /// <summary>Nombres que se entienden. Un error al escribirlos se avisa; no se rechaza porque otros programas también los crean.</summary>
    internal static readonly string[] Variables = ["RELAY_CONFIG", "RELAY_PORT", "RELAY_PUBLIC_PORT", "RELAY_OPEN_PORT", "RELAY_ADMIN_PORT", "RELAY_DOMAIN", "RELAY_CERTIFICATE",
        "RELAY_CERTIFICATE_KEY", "RELAY_HTTP", "RELAY_TRUSTED_PROXIES", "RELAY_DATA", "RELAY_ACCESS_KEY", "RELAY_CONTACT", "RELAY_CIRCUIT_MBPS", "RELAY_SUSTAINED_MBPS",
        "RELAY_TOTAL_MBPS", "RELAY_MONTHLY_GB", "RELAY_IMAGE", "RELAY_IN_CONTAINER"];

    public static RelayOptions Load(string? path, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        path ??= environment("RELAY_CONFIG") is { Length: > 0 } chosen ? chosen : null;
        RelayOptions options = new();
        if (path != null)
            try { options = JsonSerializer.Deserialize(File.ReadAllBytes(path), RelayJson.Default.RelayOptions) ?? throw new InvalidDataException("The configuration is empty."); }
            catch (JsonException e) { throw new InvalidDataException($"{path}: {e.Message}", e); }

        string? Text(string name) => environment(name) is { Length: > 0 } value ? value.Trim() : null;
        double? Number(string name) => Text(name) is not { } value ? null
            : double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number) ? number : throw new InvalidDataException($"{name} must be a number.");
        int? Integer(string name) => Number(name) is not { } value ? null : value == Math.Floor(value) && value <= 65535 ? (int)value : throw new InvalidDataException($"{name} must be a port number.");
        bool? Flag(string name) => Text(name)?.ToLowerInvariant() switch { null => null, "true" or "1" or "yes" => true, "false" or "0" or "no" => false, _ => throw new InvalidDataException($"{name} must be true or false.") };
        var limits = options.Limits;
        return (options with
        {
            Port = Integer("RELAY_PORT") ?? options.Port,
            PublicPort = Integer("RELAY_PUBLIC_PORT") ?? options.PublicPort,
            OpenPort = Flag("RELAY_OPEN_PORT") ?? options.OpenPort,
            AdminPort = Integer("RELAY_ADMIN_PORT") ?? options.AdminPort,
            Domain = Text("RELAY_DOMAIN") ?? options.Domain,
            Certificate = Text("RELAY_CERTIFICATE") ?? options.Certificate,
            CertificateKey = Text("RELAY_CERTIFICATE_KEY") ?? options.CertificateKey,
            Http = Flag("RELAY_HTTP") ?? options.Http,
            TrustedProxies = Text("RELAY_TRUSTED_PROXIES")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? options.TrustedProxies,
            DataDirectory = Text("RELAY_DATA") ?? options.DataDirectory,
            AccessKey = Text("RELAY_ACCESS_KEY") ?? options.AccessKey,
            Contact = Text("RELAY_CONTACT") ?? options.Contact,
            Limits = limits with
            {
                CircuitMbps = Number("RELAY_CIRCUIT_MBPS") ?? limits.CircuitMbps,
                SustainedMbps = Number("RELAY_SUSTAINED_MBPS") ?? limits.SustainedMbps,
                TotalMbps = Number("RELAY_TOTAL_MBPS") ?? limits.TotalMbps,
                MonthlyGigabytes = Number("RELAY_MONTHLY_GB") ?? limits.MonthlyGigabytes
            }
        }).Checked();
    }

    internal RelayOptions Checked()
    {
        void Require(bool valid, string problem) { if (!valid) throw new InvalidDataException(problem); }
        Require(Port is null or (>= 0 and <= 65535) && PublicPort is > 0 and <= 65535 && AdminPort is >= 0 and <= 65535, "Ports must be between 1 and 65535.");
        Require(System.Text.Encoding.UTF8.GetByteCount(AccessKey) <= 128, "The access key is longer than 128 bytes.");
        Require(Address == "" || IPAddress.TryParse(Address, out _), "\"address\" must be an IP address.");
        Require(Domain == "" || Domain == "auto" || Uri.CheckHostName(Domain) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6, $"\"{Domain}\" is not a valid domain. Write only the name, without https://.");
        Require(Domain == "" || Certificate == "", "Use either \"domain\" or \"certificate\", not both.");
        Require(!Http || Domain == "" && Certificate == "", "With \"http\" the proxy provides the certificate: remove \"domain\" and \"certificate\".");
        Require(!Http || TrustedProxies.Length > 0, "With \"http\", list your proxy in \"trustedProxies\".");
        _ = Proxies;
        var l = Limits;
        Require(l.CircuitMbps >= 0 && l.SustainedMbps >= 0 && l.BurstMegabytes >= 0 && l.TotalMbps >= 0 && l.MonthlyGigabytes >= 0, "Limits cannot be negative.");
        Require(l.CircuitsPerAddress > 0 && l.ChannelsPerAddress > 0 && l.NewChannelsPerMinute > 0 && l.ConnectionsPerAddress > 0 &&
            l.MaxConnections > 0 && l.MaxCircuits > 0 && l.CallsPerTagPerMinute > 0, "Counts in \"limits\" must be at least 1.");
        return this;
    }

    internal IPNetwork[] Proxies => [.. TrustedProxies.Select(text =>
        IPNetwork.TryParse(text, out var network) ? network
        : IPAddress.TryParse(text, out var address) ? new IPNetwork(address, address.GetAddressBytes().Length * 8)
        : throw new InvalidDataException($"\"{text}\" in trustedProxies is not an address or network."))];

    internal string DataPath => DataDirectory != "" ? DataDirectory
        : Environment.GetEnvironmentVariable("STATE_DIRECTORY") is { Length: > 0 } service ? service.Split(':')[0]
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuicNet", "relay");
}

/// <param name="Problems">Lo que el administrador debería arreglar, con lo que puede hacer. Vacío si todo va bien.</param>
public sealed record RelayStatus(string Id, string Version, long UptimeSeconds, string[] Problems, string Certificate, int Port, int Controls, int Listening,
    int Circuits, long CircuitsTotal, long BytesRelayed, long PacketsDropped, double MonthGigabytes, double MonthlyLimitGigabytes, string CongestionControl,
    SortedDictionary<string, long> Channels, SortedDictionary<string, long> Refused);

internal sealed record RelayTraffic(string Month, long Bytes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(RelayOptions))]
[JsonSerializable(typeof(RelayStatus))]
[JsonSerializable(typeof(RelayTraffic))]
internal sealed partial class RelayJson : JsonSerializerContext;
