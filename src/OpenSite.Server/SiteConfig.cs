using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Npgsql;

namespace OpenSite.Server;

public sealed record DatabaseSettings(string Host, int Port, string Name, string User, string Password)
{
    public string ConnectionString(string? database = null) => new NpgsqlConnectionStringBuilder
    {
        Host = Host, Port = Port, Username = User, Password = Password, Database = database ?? Name,
        Timeout = 8, ApplicationName = "OpenSite", IncludeErrorDetail = false
    }.ConnectionString;
}

/// <summary>Machine-level settings written by setup. Contains the database password, so the file is access-restricted.</summary>
public sealed record SiteConfig(string SiteCode, string HostName, string ContentPath, DatabaseSettings Database);

public sealed class DataDirectory
{
    public const int DefaultPort = 8643;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Root { get; }
    public string ConfigFile => Path.Combine(Root, "server.json");
    public string TokenFile => Path.Combine(Root, "setup-token.txt");
    public string PkiDir => Path.Combine(Root, "pki");

    public DataDirectory(string? root = null)
    {
        Root = root ?? Environment.GetEnvironmentVariable("OPENSITE_DATA") ?? (OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenSite")
            : "/var/lib/opensite");
        var isNew = !Directory.Exists(Root);
        Directory.CreateDirectory(Root);
        if (isNew) Restrict(Root);
        Directory.CreateDirectory(PkiDir);
    }

    /// <summary>Only administrators, the service account and the creating user may read this folder.</summary>
    static void Restrict(string dir)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return;
        }
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new IdentityReference[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            WindowsIdentity.GetCurrent().User!
        })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(dir).SetAccessControl(acl);
    }

    public static void WritePrivate(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        File.Delete(tmp);
        var o = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) o.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var f = new FileStream(tmp, o)) { f.Write(data); f.Flush(true); }
        File.Move(tmp, path, overwrite: true);
    }

    public SiteConfig? LoadConfig() =>
        File.Exists(ConfigFile) ? JsonSerializer.Deserialize<SiteConfig>(File.ReadAllBytes(ConfigFile), Json) : null;

    public void SaveConfig(SiteConfig c) => WritePrivate(ConfigFile, JsonSerializer.SerializeToUtf8Bytes(c, Json));

    /// <summary>One-time code that proves the person running setup has access to the server itself.</summary>
    public string SetupToken()
    {
        if (File.Exists(TokenFile)) return File.ReadAllText(TokenFile).Trim();
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        WritePrivate(TokenFile, System.Text.Encoding.ASCII.GetBytes(token + "\n"));
        return token;
    }
}
