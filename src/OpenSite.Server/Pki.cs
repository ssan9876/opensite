using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OpenSite.Server;

/// <summary>The site's own certificate authority and the HTTPS certificate it issues to this server.</summary>
public sealed class Pki(DataDirectory data)
{
    readonly object _gate = new();
    X509Certificate2? _server;
    string CaFile => Path.Combine(data.PkiDir, "site-ca.pfx");
    string ServerFile => Path.Combine(data.PkiDir, "server.pfx");
    public string CustomFile => Path.Combine(data.PkiDir, "custom.pfx");

    public X509Certificate2 ServerCertificate { get { lock (_gate) return _server ??= LoadOrIssue(null); } }
    public X509Certificate2 CaPublic { get { using var ca = LoadCa(); return X509CertificateLoader.LoadCertificate(ca.RawData); } }

    /// <summary>Reissues the HTTPS certificate if it is close to expiry or does not cover the host name.</summary>
    public void Ensure(string? hostName) { lock (_gate) _server = LoadOrIssue(hostName); }

    X509Certificate2 LoadOrIssue(string? hostName)
    {
        // An administrator can replace the generated certificate by placing custom.pfx (no password) here.
        if (File.Exists(CustomFile)) return X509CertificateLoader.LoadPkcs12FromFile(CustomFile, null);
        if (File.Exists(ServerFile))
        {
            var c = X509CertificateLoader.LoadPkcs12FromFile(ServerFile, null);
            if (c.NotAfter > DateTime.Now.AddDays(30) && (hostName is null || c.MatchesHostname(hostName))) return c;
            c.Dispose();
        }
        using var ca = LoadCa();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = hostName ?? Dns.GetHostName();
        var req = new CertificateRequest(new X500DistinguishedName($"CN={Escape(name)}"), key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in new[] { name, Dns.GetHostName(), "localhost" }.Distinct(StringComparer.OrdinalIgnoreCase))
            if (IPAddress.TryParse(n, out var ip)) san.AddIpAddress(ip); else san.AddDnsName(n);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7f;
        using var signed = req.Create(ca, DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now.AddDays(397), serial);
        using var full = signed.CopyWithPrivateKey(key);
        DataDirectory.WritePrivate(ServerFile, full.Export(X509ContentType.Pfx));
        return X509CertificateLoader.LoadPkcs12FromFile(ServerFile, null);
    }

    X509Certificate2 LoadCa()
    {
        lock (_gate)
        {
            if (!File.Exists(CaFile))
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
                var req = new CertificateRequest($"CN=OpenSite Site CA {id}", key, HashAlgorithmName.SHA256);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
                req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
                using var ca = req.CreateSelfSigned(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now.AddYears(15));
                DataDirectory.WritePrivate(CaFile, ca.Export(X509ContentType.Pfx));
            }
            return X509CertificateLoader.LoadPkcs12FromFile(CaFile, null);
        }
    }

    static string Escape(string s) => "\"" + s.Replace("\"", "") + "\"";
}
