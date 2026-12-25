using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSite.Protocol;

namespace OpenSite.DistributionPoint;

public sealed record DpConfig(string Server, int Port, byte[] Authority, Guid DpId, string SiteCode, int ListenPort, string Content);
/// <summary>What is stored for one package. Manifest is null while the data is missing or being repaired.</summary>
public sealed record Held(string? Manifest, DateTimeOffset? Validated, int ValidateNo, string? Note = null);

[JsonSourceGenerationOptions(WriteIndented = true), JsonSerializable(typeof(DpConfig)), JsonSerializable(typeof(Dictionary<int, Held>))]
sealed partial class DpJson : JsonSerializerContext;

/// <summary>Enrolment data and key, in a folder that only administrators and the service can read.</summary>
public sealed class DpState(string dir)
{
    public const int DefaultPort = 8644;
    public static string Version { get; } = typeof(DpState).Assembly.GetName().Version!.ToString(3);
    public static string Platform => $"{(OperatingSystem.IsWindows() ? "Windows" : "Linux")} {RuntimeInformation.OSArchitecture}";
    public static string DefaultDir => Environment.GetEnvironmentVariable("OPENSITE_DP_DATA") ?? (OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenSite Distribution Point", "data") : "/var/lib/opensite-dp");
    public static string DefaultContent => OperatingSystem.IsWindows() ? @"C:\OpenSiteDP" : "/var/lib/opensite-dp/content";

    string ConfigFile => Path.Combine(dir, "dp.json");
    string KeyFile => Path.Combine(dir, "identity.pfx");
    string HeldFile => Path.Combine(dir, "content.json");
    X509Certificate2? _identity;
    public required DpConfig Config { get; init; }
    public X509Certificate2 Authority => field ??= X509CertificateLoader.LoadCertificate(Config.Authority);
    public X509Certificate2 Identity => _identity ??= X509CertificateLoader.LoadPkcs12FromFile(KeyFile, null);

    public static DpState? Load(string dir)
    {
        var file = Path.Combine(dir, "dp.json");
        return File.Exists(file) ? new(dir) { Config = JsonSerializer.Deserialize(File.ReadAllBytes(file), DpJson.Default.DpConfig)! } : null;
    }

    public Dictionary<int, Held> LoadHeld() => File.Exists(HeldFile) ? JsonSerializer.Deserialize(File.ReadAllBytes(HeldFile), DpJson.Default.DictionaryInt32Held)! : [];
    public void SaveHeld(Dictionary<int, Held> held) => PrivateFiles.Write(HeldFile, JsonSerializer.SerializeToUtf8Bytes(held, DpJson.Default.DictionaryInt32Held));

    public SiteClient Connect() => new(Config.Server, Config.Port, Authority, Identity);

    static byte[] Request(ECDsa key) => new CertificateRequest("CN=OpenSite Distribution Point", key, HashAlgorithmName.SHA256).CreateSigningRequest();

    void SaveKey(byte[] certificate, ECDsa key)
    {
        using var c = X509CertificateLoader.LoadCertificate(certificate);
        using var full = c.CopyWithPrivateKey(key);
        PrivateFiles.Write(KeyFile, full.Export(X509ContentType.Pfx));
        _identity = null;
    }

    public static async Task<DpState> Enroll(string dir, string server, int port, string authority, string token, int listen, string content, CancellationToken ct = default)
    {
        using var ca = await SiteClient.FetchAuthority(server, port, authority, ct);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = new SiteClient(server, port, ca);
        PrivateFiles.CreateFolder(dir);
        var a = await client.EnrollDp(new(token, Request(key), Platform, Version), ct);
        var state = new DpState(dir) { Config = new(server, port, ca.RawData, a.DeviceId, a.SiteCode, listen, content) };
        state.SaveKey(a.Certificate, key);
        state.SaveConfig();
        return state;
    }

    public void SaveConfig() => PrivateFiles.Write(ConfigFile, JsonSerializer.SerializeToUtf8Bytes(Config, DpJson.Default.DpConfig));

    public async Task RenewIfDue(CancellationToken ct)
    {
        if (Identity.NotAfter > DateTime.Now.AddDays(60)) return;
        using var key = Identity.GetECDsaPrivateKey()!;
        using var client = Connect();
        SaveKey((await client.RenewDp(new(Request(key)), ct)).Certificate, key);
    }
}
