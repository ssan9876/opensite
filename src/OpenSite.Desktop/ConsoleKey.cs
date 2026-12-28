using System.Security.Cryptography;
using System.Text;

namespace OpenSite.Desktop;

/// <summary>
/// The key that proves to a site which console this is. Windows keeps it for this user and does not hand it out again.
/// Every site gets another key, so that one site cannot pass a signature on to a second one.
/// </summary>
static class ConsoleKey
{
    const string Prefix = "OpenSite console sign-in\n"; // the same text as in the server's ConsoleAccess

    static ECDsaCng Open(Uri site)
    {
        var name = "OpenSite Console " + site.Authority.ToLowerInvariant();
        var key = CngKey.Exists(name) ? CngKey.Open(name) : CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing });
        return new ECDsaCng(key);
    }

    /// <summary>Signs only what a site can really ask for: 56 bytes in Base64.</summary>
    public static object? Prove(Uri site, string challenge)
    {
        var bytes = new byte[57];
        if (challenge.Length > 100 || !Convert.TryFromBase64String(challenge, bytes, out var n) || n != 56) return null;
        using var key = Open(site);
        return new
        {
            type = "proof", challenge, name = $"{Environment.MachineName} ({Environment.UserName})", key = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
            signature = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(Prefix + challenge), HashAlgorithmName.SHA256))
        };
    }

    public static string Code(Uri site)
    {
        using var key = Open(site);
        return string.Join("-", Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))[..16].Chunk(4).Select(c => new string(c)));
    }
}
