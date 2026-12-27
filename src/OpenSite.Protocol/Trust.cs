using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace OpenSite.Protocol;

/// <summary>Checks certificates and policies against the one site authority that a machine was enrolled with.</summary>
public static class Trust
{
    public const string ServerAuth = "1.3.6.1.5.5.7.3.1", ClientAuth = "1.3.6.1.5.5.7.3.2", PolicySigning = "1.3.6.1.5.5.7.3.3";
    const string PolicyContext = "opensite-policy-v1\n", DpPolicyContext = "opensite-dp-policy-v1\n", TicketContext = "opensite-ticket-v1\n", JobContext = "opensite-osd-v1\n", UpdateContext = "opensite-program-v1\n";
    /// <summary>Distribution points are known by ID, not by host name, so their certificates can never pass for the site server's.</summary>
    public static string DpHost(Guid id) => $"{id:N}.dp.opensite";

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

    // The context keeps a signature made for one purpose from being accepted for another
    static byte[] Signed(string context, byte[] payload) => [.. System.Text.Encoding.ASCII.GetBytes(context), .. payload];

    static SignedPolicy SignAs<T>(T value, JsonTypeInfo<T> type, string context, X509Certificate2 signer)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, type);
        using var key = signer.GetECDsaPrivateKey()!;
        return new(payload, key.SignData(Signed(context, payload), HashAlgorithmName.SHA256), signer.RawData);
    }

    static T OpenAs<T>(SignedPolicy signed, JsonTypeInfo<T> type, string context, X509Certificate2 ca) where T : class
    {
        if (signed.Payload is null || signed.Signature is null || signed.Certificate is null) throw new CryptographicException("The signed message is not complete.");
        using var signer = X509CertificateLoader.LoadCertificate(signed.Certificate);
        if (!IssuedBy(signer, ca, PolicySigning)) throw new CryptographicException("The policy was not signed by this site.");
        using var key = signer.GetECDsaPublicKey() ?? throw new CryptographicException("The policy signer uses an unexpected key type.");
        if (!key.VerifyData(Signed(context, signed.Payload), signed.Signature, HashAlgorithmName.SHA256)) throw new CryptographicException("The policy signature is not valid.");
        return JsonSerializer.Deserialize(signed.Payload, type) ?? throw new CryptographicException("The policy is empty.");
    }

    public static SignedPolicy Sign(Policy policy, X509Certificate2 signer) => SignAs(policy, ProtocolJson.Default.Policy, PolicyContext, signer);
    public static Policy Open(SignedPolicy signed, X509Certificate2 ca, Guid device, string nonce)
    {
        var policy = OpenAs(signed, ProtocolJson.Default.Policy, PolicyContext, ca);
        return policy.DeviceId == device && policy.Nonce == nonce ? policy : throw new CryptographicException("The policy was made for another device or an earlier request.");
    }

    public static SignedPolicy SignDp(DpPolicy policy, X509Certificate2 signer) => SignAs(policy, ProtocolJson.Default.DpPolicy, DpPolicyContext, signer);
    public static DpPolicy OpenDp(SignedPolicy signed, X509Certificate2 ca, Guid dp, string nonce)
    {
        var policy = OpenAs(signed, ProtocolJson.Default.DpPolicy, DpPolicyContext, ca);
        return policy.DpId == dp && policy.Nonce == nonce ? policy : throw new CryptographicException("The policy was made for another distribution point or an earlier request.");
    }

    public static SignedPolicy SignJob(OsdJob job, X509Certificate2 signer) => SignAs(job, ProtocolJson.Default.OsdJob, JobContext, signer);
    public static OsdJob OpenJob(SignedPolicy signed, X509Certificate2 ca, string nonce)
    {
        var job = OpenAs(signed, ProtocolJson.Default.OsdJob, JobContext, ca);
        return job.Nonce == nonce ? job : throw new CryptographicException("The task sequence was made for an earlier request.");
    }

    /// <summary>Has no nonce, because it is also checked later by a process that did not ask for it. Versions only go up, so repeating an old one is useless.</summary>
    public static SignedPolicy SignUpdate(ProgramUpdate update, X509Certificate2 signer) => SignAs(update, ProtocolJson.Default.ProgramUpdate, UpdateContext, signer);
    public static ProgramUpdate OpenUpdate(SignedPolicy signed, X509Certificate2 ca) => OpenAs(signed, ProtocolJson.Default.ProgramUpdate, UpdateContext, ca);

    public static SignedPolicy SignTicket(ContentTicket ticket, X509Certificate2 signer) => SignAs(ticket, ProtocolJson.Default.ContentTicket, TicketContext, signer);
    public static ContentTicket OpenTicket(SignedPolicy signed, X509Certificate2 ca) => OpenAs(signed, ProtocolJson.Default.ContentTicket, TicketContext, ca);
}
