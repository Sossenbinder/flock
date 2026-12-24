using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using StackExchange.Redis;

namespace Flock.Fleet;

/// <summary>A silo as Redis membership records it, for any fleet protocol (also ones this build cannot talk to).</summary>
public sealed record MemberInfo(int Protocol, string SiloName, string Address, int Status, DateTimeOffset? IAmAlive)
{
    /// <summary>Orleans' SiloStatus.Active.</summary>
    public const int ActiveStatus = 3;

    /// <summary>Active and seen in the last two minutes: a silo that died alone is never marked dead by anyone.</summary>
    public bool Live(DateTimeOffset now) => Status == ActiveStatus && IAmAlive is { } t && now - t < TimeSpan.FromMinutes(2);
}

/// <summary>
/// Why a client finds no agent: reads the membership tables of every fleet protocol straight from Redis (the Orleans
/// cluster id is <c>&lt;clusterId&gt;-p&lt;protocol&gt;</c>, the table key <c>flock/members/&lt;cluster id&gt;</c>), and
/// tells a store it cannot reach from one that rejects its certificate.
/// </summary>
public static class FleetDiagnostics
{
    public sealed record Report(string? StoreProblem, IReadOnlyList<MemberInfo> Members)
    {
        /// <summary>The store refused this machine's certificate: waiting does not fix that.</summary>
        public bool Rejected => StoreProblem == CertificateRejected;

        /// <summary>When the store's own certificate ends; null when it showed none.</summary>
        public DateTimeOffset? StoreCertificateEnd { get; init; }
    }

    /// <summary>Why no agent is there, and whether the store itself is the problem (and if that one is permanent).</summary>
    public sealed record Diagnosis(string Text, bool StoreProblem, bool Permanent);

    public const string CertificateRejected = "the store rejected this machine's certificate (it is not from this fleet's CA, or it expired)";
    public const string Unreachable = "the store is unreachable (is Redis running, is the address in fleet.json right, and does no firewall block its port?)";

    public static async Task<Report> ReadAsync(FleetConfig cfg, FleetTls tls, CancellationToken ct)
    {
        var options = cfg.RedisOptions(tls);
        options.AbortOnConnectFail = true;
        options.ConnectRetry = 1;
        DateTimeOffset? certificateEnd = null;
        options.CertificateValidation += (_, cert, _, errors) => // the last handler's answer counts
        {
            certificateEnd = cert is X509Certificate2 c ? c.NotAfter : null;
            return tls.ValidateRemote(cert, errors);
        };
        ConnectionMultiplexer redis;
        var log = new StringWriter();
        try
        {
            redis = await ConnectionMultiplexer.ConnectAsync(options, log);
        }
        catch (Exception ex) when (ex is RedisConnectionException or RedisTimeoutException)
        {
            return new Report(ClassifyStoreError(ex.Message + "\n" + log), []);
        }
        await using (redis)
        {
            var members = new List<MemberInfo>();
            var prefix = $"{FleetConfig.ServiceId}/members/{cfg.ClusterId}-p";
            try
            {
                foreach (var endpoint in redis.GetEndPoints())
                {
                    var server = redis.GetServer(endpoint);
                    await foreach (var key in server.KeysAsync(pattern: prefix + "*").WithCancellation(ct))
                    {
                        if (!int.TryParse(((string)key!)[prefix.Length..], out var protocol))
                            continue;
                        foreach (var entry in await redis.GetDatabase().HashGetAllAsync(key))
                            if (ParseEntry(protocol, entry.Value!) is { } m)
                                members.Add(m);
                    }
                }
            }
            catch (RedisException ex)
            {
                return new Report($"the store answered, but listing the fleet's members failed ({ex.Message})", members);
            }
            return new Report(null, members) { StoreCertificateEnd = certificateEnd };
        }
    }

    /// <summary>Whether something listens at the store's address (3 s): enough to tell a network without it.</summary>
    public static async Task<bool> StoreAnswersAsync(FleetConfig cfg, CancellationToken ct)
    {
        var at = cfg.Redis.LastIndexOf(':');
        return at < 0 || !int.TryParse(cfg.Redis[(at + 1)..], out var port) || await FleetDoctor.CanConnectAsync(cfg.Redis[..at].Trim('[', ']'), port, ct);
    }

    public static MemberInfo? ParseEntry(int protocol, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("Status", out var status))
                return null; // the table's Version field
            var address = r.TryGetProperty("SiloAddress", out var sa) && sa.TryGetProperty("SiloAddress", out var inner) ? inner.GetString() ?? "?" : "?";
            DateTimeOffset? alive = r.TryGetProperty("IAmAliveTime", out var t) && t.TryGetDateTimeOffset(out var at) ? at : null;
            return new MemberInfo(protocol, r.TryGetProperty("SiloName", out var n) ? n.GetString() ?? "?" : "?", address, status.GetInt32(), alive);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public static string ClassifyStoreError(string message) =>
        message.Contains("AuthenticationFailure", StringComparison.OrdinalIgnoreCase)
        || message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
            ? CertificateRejected
            : Unreachable;

    /// <summary>
    /// Why no agent is there, or null when agents of this protocol are online. Never throws.
    /// </summary>
    public static async Task<Diagnosis?> DiagnoseAsync(FleetConfig cfg, FleetTls tls, CancellationToken ct)
    {
        Report report;
        try { report = await ReadAsync(cfg, tls, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new($"could not read the fleet's membership: {ex.Message}", true, false); }
        if (report.StoreProblem is { } problem)
            return new($"{problem}: {cfg.Redis}", true, report.Rejected);
        return Explain(report.Members, FleetProtocol.Version, DateTimeOffset.UtcNow) is { } why ? new(why, false, false) : null;
    }

    /// <summary>One sentence on why no agent is there, or null when agents of this protocol are online. Never throws.</summary>
    public static async Task<string?> ExplainNoAgentsAsync(FleetConfig cfg, FleetTls tls, CancellationToken ct) =>
        (await DiagnoseAsync(cfg, tls, ct))?.Text;

    public static string? Explain(IReadOnlyList<MemberInfo> members, int protocol, DateTimeOffset now)
    {
        var live = members.Where(m => m.Live(now)).ToList();
        if (live.Any(m => m.Protocol == protocol))
            return null;
        var others = live.Where(m => m.Protocol != protocol).GroupBy(m => m.Protocol).OrderBy(g => g.Key)
            .Select(g => $"protocol {g.Key}: {string.Join(", ", g.Select(m => m.SiloName).Distinct().Order(StringComparer.Ordinal))}").ToList();
        if (others.Count > 0)
            return $"no agent online speaks fleet protocol {protocol} (this flock's); agents of other protocols are online ({string.Join("; ", others)}): " +
                   "update flock there, e.g. `flock fleet add-machine` again, or use a matching flock here";
        var seen = members.Where(m => m.Protocol == protocol).OrderByDescending(m => m.IAmAlive).FirstOrDefault();
        return seen is null
            ? "no agent has ever joined this fleet on this protocol (is `flock agent` running on the machines, with this clusterId?)"
            : $"no agent online; the last one seen was {seen.SiloName} at {seen.IAmAlive?.ToLocalTime():HH:mm}";
    }
}
