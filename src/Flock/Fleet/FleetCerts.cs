using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Flock.Fleet;

public sealed class FleetCertException(string message) : Exception(message);

/// <summary>
/// The fleet's private certificate authority. Every connection in a fleet (silo to silo, client to gateway, agent to
/// the client's git/results endpoint, everyone to Redis) is mutual TLS, and a peer is trusted when its certificate
/// chains to this CA, and only this CA: the system trust store plays no part. Host names are not checked between
/// silos (machines are dialled by IP and home IPs change); git's HTTPS client does check them, so the client's
/// certificate lists the names and addresses agents use to reach it (<c>--san</c>).
/// </summary>
public static class FleetCerts
{
    public const string CaCert = "ca.crt";
    public const string CaKey = "ca.key";
    public const string NodeCert = "node.crt";
    public const string NodeKey = "node.key";

    /// <summary>Every node certificate carries this organisation; with the CA check it marks a fleet member.</summary>
    public const string Organization = "flock-fleet";

    /// <summary>Creates <c>ca.crt</c> and <c>ca.key</c> (0600) in <paramref name="dir"/>. Refuses to overwrite.</summary>
    public static void CreateCa(string dir, string clusterId, int years = 10)
    {
        Directory.CreateDirectory(dir);
        var certPath = Path.Combine(dir, CaCert);
        if (File.Exists(certPath))
            throw new FleetCertException($"{certPath} already exists; remove it to start a new fleet CA (every node certificate must then be issued again)");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=flock fleet CA {clusterId}, O={Organization}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        using var ca = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(years));
        WritePrivate(Path.Combine(dir, CaKey), key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(certPath, ca.ExportCertificatePem() + "\n");
    }

    /// <summary>
    /// Issues a node certificate signed by the CA in <paramref name="caDir"/> into <paramref name="outDir"/>
    /// (<c>ca.crt</c>, <c>node.crt</c>, <c>node.key</c>): the directory to copy to that machine as
    /// <c>~/.config/flock/fleet/</c>.
    /// </summary>
    public static void Issue(string caDir, string outDir, string name, IReadOnlyList<string> sans, int years = 2)
    {
        using var ca = LoadCaWithKey(caDir);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={name}, O={Organization}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false)); // serverAuth, clientAuth
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        var san = new SubjectAlternativeNameBuilder();
        foreach (var s in sans.Prepend(name).Append("localhost").Append("127.0.0.1").Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IPAddress.TryParse(s, out var ip))
                san.AddIpAddress(ip);
            else
                san.AddDnsName(s);
        }
        req.CertificateExtensions.Add(san.Build());

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7f;
        var notAfter = DateTimeOffset.UtcNow.AddYears(years);
        if (notAfter > ca.NotAfter)
            notAfter = ca.NotAfter;
        // Backdated a day: machines at home do not all keep perfect time.
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        if (notBefore < ca.NotBefore)
            notBefore = ca.NotBefore;
        using var cert = req.Create(ca, notBefore, notAfter, serial);

        Directory.CreateDirectory(outDir);
        File.Copy(Path.Combine(caDir, CaCert), Path.Combine(outDir, CaCert), overwrite: true);
        File.WriteAllText(Path.Combine(outDir, NodeCert), cert.ExportCertificatePem() + "\n");
        WritePrivate(Path.Combine(outDir, NodeKey), key.ExportPkcs8PrivateKeyPem());
    }

    private static X509Certificate2 LoadCaWithKey(string dir)
    {
        var cert = Path.Combine(dir, CaCert);
        var key = Path.Combine(dir, CaKey);
        if (!File.Exists(cert) || !File.Exists(key))
            throw new FleetCertException($"no fleet CA in {dir} (run: flock fleet init --dir {dir})");
        return X509Certificate2.CreateFromPemFile(cert, key);
    }

    private static void WritePrivate(string path, string pem)
    {
        File.Delete(path);
        using (File.Create(path, 1, FileOptions.None)) { }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(path, pem + "\n");
    }

    /// <summary>
    /// True when <paramref name="cert"/> chains to <paramref name="ca"/> alone (custom root trust, no system store),
    /// is within its validity period, and is a fleet node certificate.
    /// </summary>
    public static bool Validate(X509Certificate? cert, X509Certificate2 ca, out string? error)
    {
        error = null;
        if (cert is null)
        {
            error = "no certificate";
            return false;
        }
        using var leaf = cert as X509Certificate2 is { } c2 ? X509CertificateLoader.LoadCertificate(c2.RawData) : X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        if (!chain.Build(leaf))
        {
            error = string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation.Trim()).Distinct());
            return false;
        }
        var root = chain.ChainElements[^1].Certificate;
        if (!root.RawDataMemory.Span.SequenceEqual(ca.RawDataMemory.Span))
        {
            error = "not issued by this fleet's CA";
            return false;
        }
        if (!leaf.SubjectName.Name.Contains($"O={Organization}", StringComparison.Ordinal))
        {
            error = $"not a flock fleet certificate ({leaf.Subject})";
            return false;
        }
        return true;
    }

    public static bool Validate(X509Certificate? cert, X509Certificate2 ca) => Validate(cert, ca, out _);

    /// <summary>The certificate's common name (the machine name it was issued for).</summary>
    public static string? CommonName(X509Certificate? cert) =>
        cert is null ? null : X509CertificateLoader.LoadCertificate(cert.GetRawCertData()).GetNameInfo(X509NameType.SimpleName, false);
}

/// <summary>The TLS material of one machine: the fleet CA and this machine's certificate with its key.</summary>
public sealed class FleetTls : IDisposable
{
    private FleetTls(string dir, X509Certificate2 ca, X509Certificate2 node)
    {
        Dir = dir;
        Ca = ca;
        Node = node;
    }

    public string Dir { get; }
    public X509Certificate2 Ca { get; }
    public X509Certificate2 Node { get; }
    public string CaPath => Path.Combine(Dir, FleetCerts.CaCert);
    public string CertPath => Path.Combine(Dir, FleetCerts.NodeCert);
    public string KeyPath => Path.Combine(Dir, FleetCerts.NodeKey);
    public string Name => Node.GetNameInfo(X509NameType.SimpleName, false);

    public static FleetTls Load(string dir)
    {
        foreach (var f in new[] { FleetCerts.CaCert, FleetCerts.NodeCert, FleetCerts.NodeKey })
            if (!File.Exists(Path.Combine(dir, f)))
                throw new FleetCertException($"{Path.Combine(dir, f)} is missing (issue one with: flock fleet cert <name> on the machine that holds the fleet CA)");
        var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(dir, FleetCerts.CaCert));
        var pem = X509Certificate2.CreateFromPemFile(Path.Combine(dir, FleetCerts.NodeCert), Path.Combine(dir, FleetCerts.NodeKey));
        // Round-trip through PKCS#12 so SslStream can use the key on every platform.
        var node = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        pem.Dispose();
        if (!FleetCerts.Validate(node, ca, out var error))
            throw new FleetCertException($"{Path.Combine(dir, FleetCerts.NodeCert)} does not belong to the fleet CA in {dir}: {error}");
        return new FleetTls(dir, ca, node);
    }

    /// <summary>For <see cref="SslStream"/> callbacks: chain to the fleet CA; host name mismatches are fine.</summary>
    public bool ValidateRemote(X509Certificate? cert, SslPolicyErrors errors) =>
        cert is not null && FleetCerts.Validate(cert, Ca);

    public void Dispose()
    {
        Ca.Dispose();
        Node.Dispose();
    }
}
