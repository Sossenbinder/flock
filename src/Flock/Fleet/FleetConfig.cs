using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Configuration;
using Orleans.Connections.Security;
using Orleans.Placement;
using Orleans.Runtime.MembershipService.SiloMetadata;
using StackExchange.Redis;

namespace Flock.Fleet;

public sealed class FleetConfigException(string message) : Exception(message);

/// <summary>
/// <c>~/.config/flock/fleet.json</c> (or <c>--fleet-file</c>, or <c>$FLOCK_FLEET_FILE</c>): how this machine reaches
/// the fleet. The same file serves <c>flock agent</c> and <c>flock test --fleet</c>; see docs/fleet.md.
/// </summary>
/// <param name="ClusterId">Names the fleet. The Orleans cluster id is <c>&lt;clusterId&gt;-p&lt;protocol&gt;</c>, so builds that cannot talk to each other never share a cluster.</param>
/// <param name="Redis">Membership and run-state store, <c>host:port</c> (TLS).</param>
/// <param name="TlsDir">Holds <c>ca.crt</c>, <c>node.crt</c>, <c>node.key</c>.</param>
/// <param name="Advertise">The address other machines reach this one at (its silo endpoint).</param>
/// <param name="Name">Machine name (default: the node certificate's common name).</param>
/// <param name="WakeOnRun">For flock test: send a Wake-on-LAN packet to registered machines that are offline when a
/// run starts (off by default; <see cref="WakeOnLan"/>).</param>
public sealed record FleetConfig(
    string ClusterId,
    string Redis,
    string TlsDir,
    string Advertise,
    string? Name = null,
    int Slots = 1,
    int SiloPort = FleetConfig.DefaultSiloPort,
    int GatewayPort = FleetConfig.DefaultGatewayPort,
    string? Dotnet = null,
    string? FlockHome = null,
    double ProbeTimeoutSeconds = 3,
    bool Transient = false,
    bool WakeOnRun = false)
{
    /// <summary>
    /// Not Orleans' own defaults (11111, 30000): those are what <c>UseLocalhostClustering()</c> binds, so a repository
    /// whose tests start an Orleans silo that way would fail on every machine running an agent.
    /// </summary>
    public const int DefaultSiloPort = 11311;
    public const int DefaultGatewayPort = 30311;

    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("FLOCK_FLEET_FILE") is { Length: > 0 } p
            ? p
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "flock", "fleet.json");

    public static string DefaultTlsDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "flock", "fleet");

    public string OrleansClusterId => $"{ClusterId}-p{FleetProtocol.Version}";

    public const string ServiceId = "flock";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    public static FleetConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
            throw new FleetConfigException($"fleet config not found: {path} (this machine is in no fleet yet; flock fleet add-machine sets one up, see docs/fleet.md)");
        FleetConfig? c;
        try
        {
            c = JsonSerializer.Deserialize<FleetConfig>(File.ReadAllText(path), Options);
        }
        catch (JsonException ex)
        {
            throw new FleetConfigException($"{path} is not valid: {ex.Message}");
        }
        if (c is null || string.IsNullOrWhiteSpace(c.ClusterId) || string.IsNullOrWhiteSpace(c.Redis))
            throw new FleetConfigException($"{path}: clusterId and redis are required");
        if (!PlanParser.SafeName().IsMatch(c.ClusterId))
            throw new FleetConfigException($"{path}: clusterId may only contain letters, digits, '.', '_' and '-'");
        if (c.Slots < 1)
            throw new FleetConfigException($"{path}: slots must be >= 1");
        return c with
        {
            TlsDir = ExpandHome(string.IsNullOrWhiteSpace(c.TlsDir) ? DefaultTlsDir : c.TlsDir),
            Advertise = string.IsNullOrWhiteSpace(c.Advertise) ? "127.0.0.1" : c.Advertise,
            FlockHome = c.FlockHome is null ? null : ExpandHome(c.FlockHome),
        };
    }

    public static string ExpandHome(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;

    /// <summary>A fresh Redis configuration (each Orleans provider makes its own multiplexer) with mutual TLS.</summary>
    public ConfigurationOptions RedisOptions(FleetTls tls)
    {
        var o = ConfigurationOptions.Parse(Redis);
        o.Ssl = true;
        o.AbortOnConnectFail = false;
        o.ConnectTimeout = 5000;
        o.SyncTimeout = 5000;
        o.AsyncTimeout = 5000;
        o.ClientName = Name ?? tls.Name;
        o.CertificateSelection += (_, _, _, _, _) => tls.Node;
        o.CertificateValidation += (_, cert, _, errors) => tls.ValidateRemote(cert, errors);
        return o;
    }

    /// <summary>Orleans TLS for silos and clients: our certificate, the peer's required and checked against the fleet CA.</summary>
    public static void ConfigureTls(TlsOptions o, FleetTls tls)
    {
        o.LocalCertificate = tls.Node;
        o.RemoteCertificateMode = RemoteCertificateMode.RequireCertificate;
        o.ClientCertificateMode = RemoteCertificateMode.RequireCertificate;
        o.RemoteCertificateValidation = (cert, _, errors) => tls.ValidateRemote(cert, errors);
        o.OnAuthenticateAsClient = (_, options) => options.TargetHost = FleetCerts.Organization;
    }

    public void ConfigureSilo(ISiloBuilder silo, FleetTls tls, string name, IPAddress advertise)
    {
        silo.Configure<ClusterOptions>(o =>
        {
            o.ClusterId = OrleansClusterId;
            o.ServiceId = ServiceId;
        });
        silo.Configure<SiloOptions>(o => o.SiloName = name);
        silo.Services.AddSingleton<TimeProvider>(new SteadyTime());
        AddFleetPlacement(silo, Transient);
        silo.UseRedisClustering(o => o.ConfigurationOptions = RedisOptions(tls));
        silo.AddRedisGrainStorage(FleetStorage.Name, o =>
        {
            o.ConfigurationOptions = RedisOptions(tls);
            // Runs are short-lived; a week after its last write a run's state goes away by itself.
            o.EntryExpiry = TimeSpan.FromDays(7);
        });
        silo.ConfigureEndpoints(advertise, SiloPort, GatewayPort, listenOnAnyHostAddress: true);
        silo.UseTls(tls.Node, o => ConfigureTls(o, tls));
        silo.Configure<ClusterMembershipOptions>(o =>
        {
            // Declare a silent machine dead after about 3 missed probes; defaults suit data centres, not laptops.
            o.ProbeTimeout = TimeSpan.FromSeconds(ProbeTimeoutSeconds);
            o.NumMissedProbesLimit = 3;
            o.TableRefreshTimeout = TimeSpan.FromSeconds(10);
            o.IAmAliveTablePublishTimeout = TimeSpan.FromSeconds(30);
            o.DefunctSiloExpiration = TimeSpan.FromHours(1);
            // Orleans 10 holds back a death vote while the connection to the suspect saw a message within
            // probe cycle × missed probes (36 s here). That guards against GC pauses on busy servers; in a home fleet a
            // machine that stops answering is far more likely asleep, and a paused machine would stay "alive" for
            // that whole window with the run's shards stuck on it (docs/architecture.md).
            o.EnableConnectionLivenessCheck = false;
        });
        silo.Services.Configure<GrainCollectionOptions>(o => o.CollectionAge = TimeSpan.FromMinutes(30));
        // Every fleet grain call is short; a call to a silo that just died should fail fast rather than after 30 s.
        silo.Services.Configure<SiloMessagingOptions>(o => o.ResponseTimeout = TimeSpan.FromSeconds(15));
    }

    /// <summary>
    /// What every silo that hosts fleet grains needs for their placement: its transient flag as silo metadata, the
    /// filter that keeps coordinators on machines that stay (<see cref="StablePlacement"/>), and the one that keeps a
    /// machine's content grain on that machine (<see cref="OnMachineAttribute"/>).
    /// </summary>
    public static void AddFleetPlacement(ISiloBuilder silo, bool transient)
    {
        silo.UseSiloMetadata(new Dictionary<string, string> { [StablePlacement.TransientKey] = transient ? "true" : "false" });
        silo.Services.AddPlacementFilter<PreferStableSilosStrategy, PreferStableSilosDirector>(ServiceLifetime.Singleton);
        silo.Services.AddPlacementFilter<OnMachineStrategy, OnMachineDirector>(ServiceLifetime.Singleton);
    }

    public void ConfigureClient(IClientBuilder client, FleetTls tls)
    {
        client.Configure<ClusterOptions>(o =>
        {
            o.ClusterId = OrleansClusterId;
            o.ServiceId = ServiceId;
        });
        client.Services.AddSingleton<TimeProvider>(new SteadyTime());
        client.UseRedisClustering(o => o.ConfigurationOptions = RedisOptions(tls));
        client.UseTls(tls.Node, o => ConfigureTls(o, tls));
        client.Services.Configure<GatewayOptions>(o => o.GatewayListRefreshPeriod = TimeSpan.FromSeconds(10));
        // The longest client call is the 5 s event long poll.
        client.Services.Configure<ClientMessagingOptions>(o => o.ResponseTimeout = TimeSpan.FromSeconds(10));
    }

    public static IPAddress ResolveAdvertise(string advertise)
    {
        if (IPAddress.TryParse(advertise, out var ip))
            return ip;
        IPAddress[] addresses;
        try { addresses = Dns.GetHostAddresses(advertise); }
        catch (System.Net.Sockets.SocketException) { throw new FleetConfigException($"cannot resolve the advertise address '{advertise}'; use this machine's LAN address"); }
        // Debian and Ubuntu map a machine's own name to 127.0.1.1: nobody else could reach that.
        if (!advertise.Equals("localhost", StringComparison.OrdinalIgnoreCase) && addresses.Length > 0 && addresses.All(IPAddress.IsLoopback))
            throw new FleetConfigException($"the advertise address '{advertise}' is {addresses[0]} on this machine itself; use its LAN address");
        return addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault()
            ?? throw new FleetConfigException($"cannot resolve advertise address '{advertise}'");
    }
}
