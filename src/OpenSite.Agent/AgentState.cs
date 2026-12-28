using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSite.Protocol;

namespace OpenSite.Agent;

sealed record StateFile(string Server, int Port, byte[] Authority, Guid DeviceId, string SiteCode, byte[] Certificate, string KeyName, DateTimeOffset? LastInventory);

[JsonSourceGenerationOptions(WriteIndented = true), JsonSerializable(typeof(StateFile)), JsonSerializable(typeof(InventoryReport))]
sealed partial class AgentJson : JsonSerializerContext;

/// <summary>
/// Enrolment data beside the program in Program Files, where only administrators can change it. It holds no secret:
/// the private key is in Windows' key store and cannot be exported.
/// </summary>
sealed class AgentState
{
    public static string Dir => Environment.GetEnvironmentVariable("OPENSITE_AGENT_DATA") ?? AppContext.BaseDirectory;
    static string PathName => Path.Combine(Dir, "agent.json");
    public static string Version { get; } = typeof(AgentState).Assembly.GetName().Version!.ToString(3);

    public required StateFile File { get; set; }
    X509Certificate2? _identity;
    public X509Certificate2 Authority => field ??= X509CertificateLoader.LoadCertificate(File.Authority);

    static bool Elevated() { using var id = WindowsIdentity.GetCurrent(); return id.IsSystem || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
    static CngKeyOpenOptions Scope => Elevated() ? CngKeyOpenOptions.MachineKey : CngKeyOpenOptions.None;

    public static AgentState? Load() => System.IO.File.Exists(PathName) ? new() { File = JsonSerializer.Deserialize(System.IO.File.ReadAllBytes(PathName), AgentJson.Default.StateFile)! } : null;

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        PrivateFiles.Write(PathName, JsonSerializer.SerializeToUtf8Bytes(File, AgentJson.Default.StateFile)); // without this file the computer is no longer managed, so it must survive a power cut
    }

    ECDsaCng Key() => new(CngKey.Open(File.KeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, Scope));

    public X509Certificate2 Identity
    {
        get
        {
            if (_identity is not null) return _identity;
            using var c = X509CertificateLoader.LoadCertificate(File.Certificate);
            using var key = Key();
            return _identity = c.CopyWithPrivateKey(key);
        }
    }

    public SiteClient Connect() => new(File.Server, File.Port, Authority, Identity);

    static byte[] Request(ECDsaCng key) => new CertificateRequest("CN=OpenSite Agent", key, HashAlgorithmName.SHA256).CreateSigningRequest();

    public static async Task<AgentState> Enroll(string server, int port, string authority, string token, CancellationToken ct = default)
    {
        using var ca = await SiteClient.FetchAuthority(server, port, authority, ct);
        var name = "OpenSite Agent " + Guid.NewGuid().ToString("N");
        var key = CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider, ExportPolicy = CngExportPolicies.None, KeyCreationOptions = Elevated() ? CngKeyCreationOptions.MachineKey : CngKeyCreationOptions.None
        });
        try
        {
            using var ec = new ECDsaCng(key);
            using var client = new SiteClient(server, port, ca);
            var a = await client.Enroll(new(token, Request(ec), InventoryCollector.Identity(), Version), ct);
            var old = Load();
            var state = new AgentState { File = new(server, port, ca.RawData, a.DeviceId, a.SiteCode, a.Certificate, name, null) };
            state.Save();
            old?.DeleteKey();
            return state;
        }
        catch { try { key.Delete(); } catch (CryptographicException) { } throw; }
    }

    public async Task RenewIfDue(CancellationToken ct)
    {
        if (Identity.NotAfter > DateTime.Now.AddDays(60)) return;
        using var key = Key();
        using var client = Connect();
        var a = await client.Renew(new(Request(key)), ct);
        File = File with { Certificate = a.Certificate };
        _identity = null;
        Save();
    }

    public void DeleteKey() { try { CngKey.Open(File.KeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, Scope).Delete(); } catch (CryptographicException) { } }
}

static class Log
{
    static readonly Lock Gate = new();
    static string PathName => Path.Combine(AgentState.Dir, "agent.log");
    public static void Write(string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {message}";
        lock (Gate)
        {
            Console.WriteLine(line);
            try
            {
                if (new FileInfo(PathName) is { Exists: true, Length: > 2_000_000 }) File.Move(PathName, PathName + ".old", true);
                File.AppendAllText(PathName, line + Environment.NewLine);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
