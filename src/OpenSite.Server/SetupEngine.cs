using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace OpenSite.Server;

public sealed record CheckResult(string Name, string Status, string Detail, string Fix = "");
public sealed record AdminAccount(string UserName, string Password);
public sealed record SetupRequest(string SiteCode, string SiteName, string HostName, string ContentPath, DatabaseSettings Database, AdminAccount Admin);

/// <summary>Used by both the browser wizard and the answer-file command, so the two cannot drift apart.</summary>
public sealed partial class SetupEngine(DataDirectory data, Pki pki)
{
    static readonly SemaphoreSlim Gate = new(1, 1);
    public static string DefaultContentPath => OperatingSystem.IsWindows() ? @"C:\OpenSiteContent" : "/var/lib/opensite/content";

    [GeneratedRegex("^[A-Z0-9]{3}$")] private static partial Regex CodePattern();
    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-]{0,251}[A-Za-z0-9])?$")] private static partial Regex HostPattern();
    [GeneratedRegex(@"^[A-Za-z0-9._\-]{1,64}$")] internal static partial Regex UserPattern();
    // Folder names and Windows device names SCCM-style site codes must avoid
    static readonly HashSet<string> Reserved = ["AUX", "CON", "NUL", "PRN", "SMS", "ENV"];

    public List<CheckResult> Prerequisites()
    {
        var list = new List<CheckResult>
        {
            new("Operating system", "Pass", $"{RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.OSArchitecture})")
        };
        var mem = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0;
        list.Add(new("Memory", mem >= 3.5 ? "Pass" : "Warning", $"{mem:0.0} GB available to the server", mem >= 3.5 ? "" : "4 GB or more is recommended."));
        var host = Dns.GetHostName();
        try
        {
            var ips = Dns.GetHostAddresses(host).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).ToList();
            list.Add(ips.Count > 0 ? new("Host name", "Pass", $"{host} resolves to {string.Join(", ", ips)}")
                : new("Host name", "Warning", $"{host} resolves only to this computer itself", "Clients need a DNS name or fixed IP address that they can reach."));
        }
        catch (SocketException) { list.Add(new("Host name", "Warning", $"{host} does not resolve", "Add a DNS record, or use a fixed IP address as the server address.")); }
        try
        {
            var probe = Path.Combine(data.Root, ".write-test");
            File.WriteAllText(probe, ""); File.Delete(probe);
            list.Add(new("Data folder", "Pass", data.Root));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { list.Add(new("Data folder", "Fail", e.Message, "Give the service account write access.")); }
        list.Add(new("Server clock", "Pass", $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm zzz}. Check that this is right; certificates depend on it."));
        return list;
    }

    public static CheckResult CheckContentPath(string path)
    {
        const string name = "Content folder";
        try
        {
            if (!Path.IsPathFullyQualified(path)) return new(name, "Fail", "The path is not absolute.", "Enter a full path.");
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, ".write-test");
            File.WriteAllText(probe, ""); File.Delete(probe);
            var free = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(path)! : path).AvailableFreeSpace / 1073741824.0;
            return new(name, free < 50 ? "Warning" : "Pass", $"{path}: {free:0} GB free", free < 50 ? "Operating system images are large. 50 GB or more is recommended." : "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { return new(name, "Fail", e.Message, "Choose a folder the server can create and write to."); }
    }

    public static async Task<CheckResult> CheckDatabase(DatabaseSettings s)
    {
        const string name = "Database";
        try
        {
            await using var db = new NpgsqlConnection(s.ConnectionString("postgres"));
            await db.OpenAsync();
            var v = db.PostgreSqlVersion;
            if (v.Major < 15) return new(name, "Fail", $"PostgreSQL {v} is too old.", "Use PostgreSQL 15 or later.");
            if (await db.ExecuteScalarAsync<bool>("select exists (select 1 from pg_database where datname = @Name)", new { s.Name }))
            {
                await using var target = new NpgsqlConnection(s.ConnectionString());
                await target.OpenAsync();
                return await target.ExecuteScalarAsync<long>("select count(*) from information_schema.tables where table_schema = 'public'") > 0
                    ? new(name, "Fail", $"Database \"{s.Name}\" already contains tables.", "Choose a new database name. Setup never overwrites data.")
                    : new(name, "Pass", $"PostgreSQL {v}. Setup will use the empty database \"{s.Name}\".");
            }
            return await db.ExecuteScalarAsync<bool>("select rolcreatedb or rolsuper from pg_roles where rolname = current_user")
                ? new(name, "Pass", $"PostgreSQL {v}. Setup will create the database \"{s.Name}\".")
                : new(name, "Fail", $"Database \"{s.Name}\" does not exist, and {s.User} may not create it.", "Create it first, or allow the login to create databases.");
        }
        catch (PostgresException e) { return new(name, "Fail", e.MessageText, "Check the login name, password and pg_hba.conf."); }
        catch (Exception e) when (e is NpgsqlException or SocketException or TimeoutException or ArgumentException)
        { return new(name, "Fail", $"Cannot connect to {s.Host}:{s.Port}. {(e.InnerException ?? e).Message}", "Check that PostgreSQL is running and reachable."); }
    }

    public static Dictionary<string, string> Validate(SetupRequest r)
    {
        var e = new Dictionary<string, string>();
        if (r.SiteCode is null || !CodePattern().IsMatch(r.SiteCode)) e["siteCode"] = "Use exactly three letters or digits.";
        else if (Reserved.Contains(r.SiteCode)) e["siteCode"] = "This code is reserved.";
        if (string.IsNullOrWhiteSpace(r.SiteName) || r.SiteName.Length > 100) e["siteName"] = "Enter a name of up to 100 characters.";
        if (r.HostName is null || !HostPattern().IsMatch(r.HostName)) e["hostName"] = "Enter a DNS name or IPv4 address.";
        if (string.IsNullOrWhiteSpace(r.ContentPath)) e["contentPath"] = "Enter a folder.";
        if (r.Database is not { } d || string.IsNullOrWhiteSpace(d.Host) || string.IsNullOrWhiteSpace(d.User) || d.Port is < 1 or > 65535) e["database"] = "Enter the server, port and login.";
        else if (d.Name is null || !Regex.IsMatch(d.Name, "^[a-z_][a-z0-9_]{0,62}$")) e["databaseName"] = "Use lower-case letters, digits and underscores.";
        if (r.Admin?.UserName is not { } u || !UserPattern().IsMatch(u)) e["userName"] = "Use letters, digits, dot, dash and underscore.";
        else if (Passwords.Problem(r.Admin.Password, u) is { } p) e["password"] = p;
        return e;
    }

    /// <summary>Adds or refreshes the built-in roles, so an upgraded site has the same ones as a new site. A custom role with the same name is left alone.</summary>
    public static async Task SyncRoles(NpgsqlConnection db, NpgsqlTransaction? tx = null)
    {
        foreach (var (name, description, permissions) in Permissions.BuiltInRoles)
            await db.ExecuteAsync("""
                insert into security_role (name, description, built_in, permissions) values (@name, @description, true, @permissions)
                on conflict (lower(name)) do update set description = excluded.description, permissions = excluded.permissions where security_role.built_in
                """, new { name, description, permissions }, tx);
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")] private static partial Regex DatabasePattern();
    static string Name(DatabaseSettings d) => DatabasePattern().IsMatch(d.Name) ? d.Name : throw new SetupException("The database name can have lower-case letters, digits and underscores.");

    /// <returns>Whether it was created now. Only then may it be dropped after a failure.</returns>
    public static async Task<bool> CreateDatabase(DatabaseSettings d)
    {
        await using var admin = new NpgsqlConnection(d.ConnectionString("postgres"));
        await admin.OpenAsync();
        if (await admin.ExecuteScalarAsync<bool>("select exists (select 1 from pg_database where datname = @Name)", new { d.Name })) return false;
        await admin.ExecuteAsync($"create database {Name(d)} encoding 'UTF8' template template0");
        return true;
    }

    public static async Task DropDatabase(DatabaseSettings d)
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(d.ConnectionString("postgres"));
        await admin.OpenAsync();
        await admin.ExecuteAsync($"drop database if exists {Name(d)}");
    }

    public async Task Install(SetupRequest r, Action<string> progress)
    {
        await Gate.WaitAsync();
        var created = false;
        try
        {
            if (data.LoadConfig() is not null) throw new SetupException("This server is already configured.");
            if (Validate(r) is { Count: > 0 } bad) throw new SetupException(string.Join(" ", bad.Select(b => $"{b.Key}: {b.Value}")));
            progress("Checking the content folder");
            if (CheckContentPath(r.ContentPath) is { Status: "Fail" } c) throw new SetupException($"{c.Detail} {c.Fix}");
            progress("Checking the database");
            if (await CheckDatabase(r.Database) is { Status: "Fail" } d) throw new SetupException($"{d.Detail} {d.Fix}");

            created = await CreateDatabase(r.Database);
            await using var db = new NpgsqlConnection(r.Database.ConnectionString());
            await db.OpenAsync();
            progress("Creating tables");
            await Database.Migrate(db);
            progress("Writing site settings and security roles");
            await using (var tx = await db.BeginTransactionAsync())
            {
                await db.ExecuteAsync("insert into site (code, name) values (@SiteCode, @SiteName)", r, tx);
                await SyncRoles(db, tx);
                var uid = await db.ExecuteScalarAsync<int>("insert into admin_user (user_name, display_name, password_hash) values (@UserName, @UserName, @hash) returning id",
                    new { r.Admin.UserName, hash = Passwords.Hash(r.Admin.Password) }, tx);
                await db.ExecuteAsync("insert into admin_user_role select @uid, id from security_role where name = 'Full Administrator'", new { uid }, tx);
                var sys = await db.ExecuteScalarAsync<int>("insert into site_system (host_name, platform, version) values (@HostName, @platform, @version) returning id",
                    new { r.HostName, platform = Info.Platform, version = Info.Version }, tx);
                foreach (var role in new[] { "Site server", "Management point" })
                    await db.ExecuteAsync("insert into site_system_role values (@sys, @role)", new { sys, role }, tx);
                await ContentLocator.AddBuiltIn(db, r.HostName, DataDirectory.DefaultPort, tx);
                await db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name) values ('setup', 'Install site', 'Site', @SiteCode)", r, tx);
                await tx.CommitAsync();
            }
            await Database.Status(db, "Information", "Setup", $"Site {r.SiteCode} was installed on {r.HostName}.");
            progress("Issuing the server certificate");
            pki.Ensure(r.HostName);
            data.SaveConfig(new(r.SiteCode, r.HostName, r.ContentPath, r.Database));
            File.Delete(data.TokenFile);
            progress("Finished");
        }
        catch when (created && data.LoadConfig() is null)
        {
            // Remove only the database this attempt created, so setup can simply be run again.
            await DropDatabase(r.Database);
            throw;
        }
        finally { Gate.Release(); }
    }
}

public sealed class SetupException(string message) : Exception(message);

public static class Info
{
    public static string Version { get; } = typeof(Info).Assembly.GetName().Version!.ToString(3);
    public static string Platform => $"{(OperatingSystem.IsWindows() ? "Windows" : "Linux")} {RuntimeInformation.OSArchitecture}";
}
