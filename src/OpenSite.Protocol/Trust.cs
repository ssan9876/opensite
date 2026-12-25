using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace OpenSite.Protocol;

/// <summary>Checks certificates and policies against the one site authority that a machine was enrolled with.</summary>
public static class Trust
{
    public const string ServerAuth = "1.3.6.1.5.5.7.3.1", ClientAuth = "1.3.6.1.5.5.7.3.2", PolicySigning = "1.3.6.1.5.5.7.3.3";
    static ReadOnlySpan<byte> PolicyContext => "opensite-policy-v1\n"u8;

    public static bool IssuedBy(X509Certificate2 cert, X509Certificate2 ca, string purpose)
    {
        using var chain = new X509Chain();
        var p = chain.ChainPolicy;
        p.TrustMode = X509ChainTrustMode.CustomRootTrust;
        p.CustomTrustStore.Add(ca);
        p.RevocationMode = X509RevocationMode.NoCheck; // the site refuses blocked devices itself
        p.DisableCertificateDownloads = true;
        p.ApplicationPolicy.Add(new Oid(purpose));
        // A certificate without any stated purpose would pass the policy check above
        return cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(e => e.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == purpose)) && chain.Build(cert);
    }

    public static string Fingerprint(X509Certificate2 c) => c.GetCertHashString(HashAlgorithmName.SHA256);
    public static byte[] KeyHash(PublicKey key) => SHA256.HashData(key.ExportSubjectPublicKeyInfo());

    static byte[] Signed(byte[] payload) => [.. PolicyContext, .. payload];

    public static SignedPolicy Sign(Policy policy, X509Certificate2 signer)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(policy, ProtocolJson.Default.Policy);
        using var key = signer.GetECDsaPrivateKey()!;
        return new(payload, key.SignData(Signed(payload), HashAlgorithmName.SHA256), signer.RawData);
    }

    public static Policy Open(SignedPolicy signed, X509Certificate2 ca, Guid device, string nonce)
    {
        using var signer = X509CertificateLoader.LoadCertificate(signed.Certificate);
        if (!IssuedBy(signer, ca, PolicySigning)) throw new CryptographicException("The policy was not signed by this site.");
        using var key = signer.GetECDsaPublicKey() ?? throw new CryptographicException("The policy signer uses an unexpected key type.");
        if (!key.VerifyData(Signed(signed.Payload), signed.Signature, HashAlgorithmName.SHA256)) throw new CryptographicException("The policy signature is not valid.");
        var policy = JsonSerializer.Deserialize(signed.Payload, ProtocolJson.Default.Policy) ?? throw new CryptographicException("The policy is empty.");
        if (policy.DeviceId != device || policy.Nonce != nonce) throw new CryptographicException("The policy was made for another device or an earlier request.");
        return policy;
    }
}
