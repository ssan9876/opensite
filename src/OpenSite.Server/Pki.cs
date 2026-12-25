using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OpenSite.Protocol;

namespace OpenSite.Server;

/// <summary>The site's own certificate authority and the certificates it issues: HTTPS, policy signing and one per device.</summary>
public sealed class Pki(DataDirectory data)
{
    readonly object _gate = new();
    X509Certificate2? _site, _custom, _signer, _ca;
    byte[]? _secretKey;
    string CaFile => Path.Combine(data.PkiDir, "site-ca.pfx");
    string ServerFile => Path.Combine(data.PkiDir, "server.pfx");
    string SignerFile => Path.Combine(data.PkiDir, "policy-signing.pfx");
    string SecretFile => Path.Combine(data.PkiDir, "secrets.key");
    public string CustomFile => Path.Combine(data.PkiDir, "custom.pfx");

    /// <summary>Shown to browsers. An administrator can replace it by placing custom.pfx (no password) in the pki folder.</summary>
    public X509Certificate2 ServerCertificate { get { lock (_gate) return File.Exists(CustomFile) ? _custom ??= X509CertificateLoader.LoadPkcs12FromFile(CustomFile, null) : SiteCertificate; } }
    /// <summary>Shown to agents, which trust only this site's authority, so it is never the custom one.</summary>
    public X509Certificate2 SiteCertificate { get { lock (_gate) return _site ??= LoadOrIssueServer(null); } }
    public X509Certificate2 SigningCertificate { get { lock (_gate) return _signer is { } s && s.NotAfter > DateTime.Now.AddDays(30) ? s : _signer = LoadOrIssueSigner(); } }
    public X509Certificate2 CaPublic { get { lock (_gate) { if (_ca is null) { using var ca = LoadCa(); _ca = X509CertificateLoader.LoadCertificate(ca.RawData); } return _ca; } } }

    /// <summary>Reissues the site certificate if it is close to expiry or does not cover the host name.</summary>
    public void Ensure(string? hostName) { lock (_gate) _site = LoadOrIssueServer(hostName); }

    static X509Certificate2? LoadValid(string file)
    {
        if (!File.Exists(file)) return null;
        var c = X509CertificateLoader.LoadPkcs12FromFile(file, null);
        if (c.NotAfter > DateTime.Now.AddDays(30)) return c;
        c.Dispose();
        return null;
    }

    X509Certificate2 LoadOrIssueServer(string? hostName)
    {
        if (LoadValid(ServerFile) is { } c)
        {
            if (hostName is null || c.MatchesHostname(hostName)) return c;
            c.Dispose();
        }
        var name = hostName ?? Dns.GetHostName();
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in new[] { name, Dns.GetHostName(), "localhost" }.Distinct(StringComparer.OrdinalIgnoreCase))
            if (IPAddress.TryParse(n, out var ip)) san.AddIpAddress(ip); else san.AddDnsName(n);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        return IssueToFile(ServerFile, name, Trust.ServerAuth, san.Build());
    }

    X509Certificate2 LoadOrIssueSigner() => LoadValid(SignerFile) ?? IssueToFile(SignerFile, "OpenSite Policy Signing", Trust.PolicySigning);

    X509Certificate2 IssueToFile(string file, string name, string purpose, X509Extension? extra = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var signed = Issue(name, new PublicKey(key), [purpose], extra);
        using var full = signed.CopyWithPrivateKey(key);
        DataDirectory.WritePrivate(file, full.Export(X509ContentType.Pfx));
        return X509CertificateLoader.LoadPkcs12FromFile(file, null);
    }

    X509Certificate2 Issue(string name, PublicKey key, string[] purposes, X509Extension? extra = null)
    {
        using var ca = LoadCa();
        var req = new CertificateRequest(new X500DistinguishedName($"CN={Escape(name)}"), key, HashAlgorithmName.SHA256);
        if (extra is not null) req.CertificateExtensions.Add(extra);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([.. purposes.Select(p => new Oid(p))], false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] = (byte)(serial[0] & 0x7f | 0x01);
        return req.Create(ca, DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now.AddDays(397), serial);
    }

    /// <summary>Reads the public key from a request. Only the key is used; names and extensions in the request are ignored.</summary>
    public static PublicKey ReadRequest(byte[] csr)
    {
        var key = CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256).PublicKey; // also checks proof of possession
        using var ec = key.GetECDsaPublicKey();
        return ec is { KeySize: 256 } ? key : throw new CryptographicException("Device keys must be ECDSA P-256.");
    }

    public byte[] IssueDevice(PublicKey key, Guid device)
    {
        lock (_gate) { using var c = Issue(device.ToString(), key, [Trust.ClientAuth]); return c.RawData; }
    }

    /// <summary>A distribution point is both a client of the site and a server for devices.</summary>
    public byte[] IssueDistributionPoint(PublicKey key, Guid dp)
    {
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Trust.DpHost(dp));
        lock (_gate) { using var c = Issue(dp.ToString(), key, [Trust.ClientAuth, Trust.ServerAuth], san.Build()); return c.RawData; }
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

    // Stored passwords are encrypted with a key that is kept outside the database, so a database backup alone does not reveal them.
    byte[] SecretKey()
    {
        lock (_gate)
        {
            if (_secretKey is not null) return _secretKey;
            if (!File.Exists(SecretFile)) DataDirectory.WritePrivate(SecretFile, RandomNumberGenerator.GetBytes(32));
            return _secretKey = File.ReadAllBytes(SecretFile);
        }
    }

    public byte[] Protect(string secret)
    {
        var plain = System.Text.Encoding.UTF8.GetBytes(secret);
        var box = new byte[12 + 16 + plain.Length];
        RandomNumberGenerator.Fill(box.AsSpan(0, 12));
        using var aes = new AesGcm(SecretKey(), 16);
        aes.Encrypt(box.AsSpan(0, 12), plain, box.AsSpan(28), box.AsSpan(12, 16));
        return box;
    }

    public string Unprotect(byte[] box)
    {
        var plain = new byte[box.Length - 28];
        using var aes = new AesGcm(SecretKey(), 16);
        aes.Decrypt(box.AsSpan(0, 12), box.AsSpan(28), box.AsSpan(12, 16), plain);
        return System.Text.Encoding.UTF8.GetString(plain);
    }
}
