using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Novell.Directory.Ldap;
using Novell.Directory.Ldap.Controls;
using Npgsql;

namespace OpenSite.Server;

public sealed record DirectorySettings(string Server, int Port, string Security, string Fingerprint, string BindUser, string BindPassword);
public sealed record DomainInfo(string DnsName, string NetbiosName, string BaseDn);
public sealed class DirectoryException(string message, bool invalidCredentials = false) : Exception(message) { public bool InvalidCredentials => invalidCredentials; }
/// <summary>The domain controller answered with a certificate that this server does not trust yet.</summary>
public sealed class UntrustedCertificateException(string fingerprint, string subject, DateTime expires) : Exception("The domain controller's certificate is not trusted.")
{
    public string Fingerprint => fingerprint;
    public string Subject => subject;
    public DateTime Expires => expires;
}

/// <summary>An encrypted connection to a domain controller. There is deliberately no unencrypted mode, because passwords are sent through it.</summary>
public sealed class DirectoryLink : IDisposable
{
    internal static int PageSize = 500;
    readonly LdapConnection _c;
    DirectoryLink(LdapConnection c) => _c = c;
    public void Dispose() => _c.Dispose();

    public static async Task<DirectoryLink> Open(DirectorySettings s, string? user = null, string? password = null, CancellationToken ct = default)
    {
        X509Certificate2? refused = null;
        bool Accept(object? _, X509Certificate? cert, X509Chain? __, SslPolicyErrors errors)
        {
            if (cert is null) return false;
            var hash = cert.GetCertHashString(HashAlgorithmName.SHA256);
            if (s.Fingerprint.Length > 0 ? string.Equals(hash, s.Fingerprint, StringComparison.OrdinalIgnoreCase) : errors == SslPolicyErrors.None) return true;
            refused = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
            return false;
        }
        var options = new LdapConnectionOptions().ConfigureRemoteCertificateValidationCallback(Accept);
        if (s.Security == "ldaps") options.UseSsl();
        var c = new LdapConnection(options) { ConnectionTimeout = 10000 };
        c.Constraints.TimeLimit = 60000;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            await c.ConnectAsync(s.Server, s.Port, limit.Token);
            if (s.Security == "starttls") await c.StartTlsAsync(limit.Token);
            password ??= s.BindPassword;
            // Directory servers treat an empty password as an anonymous sign-in that succeeds
            if (password.Length == 0) throw new DirectoryException("Enter a password.");
            await c.BindAsync(user ?? s.BindUser, password, limit.Token);
            return new(c);
        }
        catch (Exception e)
        {
            c.Dispose();
            if (refused is not null) throw new UntrustedCertificateException(refused.GetCertHashString(HashAlgorithmName.SHA256), refused.Subject, refused.NotAfter.ToUniversalTime());
            if (e is LdapException { ResultCode: LdapException.InvalidCredentials }) throw new DirectoryException("The domain controller refused the user name or password.", true);
            if (e is OperationCanceledException && !ct.IsCancellationRequested) throw new DirectoryException($"{s.Server}:{s.Port} did not answer in time.");
            if (e is DirectoryException || ct.IsCancellationRequested) throw;
            throw new DirectoryException($"Cannot connect to {s.Server}:{s.Port}. {(e.InnerException ?? e).Message}");
        }
    }

    public async Task<DomainInfo> Describe(CancellationToken ct = default)
    {
        var root = await _c.ReadAsync("", ["defaultNamingContext", "configurationNamingContext"], ct);
        var baseDn = Get(root, "defaultNamingContext");
        if (baseDn.Length == 0) throw new DirectoryException("This server is not an Active Directory domain controller.");
        var dns = string.Join(".", SplitDn(baseDn).Where(p => p.StartsWith("DC=", StringComparison.OrdinalIgnoreCase)).Select(p => p[3..])).ToLowerInvariant();
        var netbios = "";
        await foreach (var e in Search("CN=Partitions," + Get(root, "configurationNamingContext"), $"(&(objectClass=crossRef)(nCName={Escape(baseDn)}))", ["nETBIOSName"], ct)) netbios = Get(e, "nETBIOSName");
        return new(dns, netbios.Length > 0 ? netbios : dns.Split('.')[0].ToUpperInvariant(), baseDn);
    }

    public async IAsyncEnumerable<LdapEntry> Search(string baseDn, string filter, string[] attributes, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        byte[]? cookie = [];
        do
        {
            var limits = new LdapSearchConstraints(_c.SearchConstraints) { MaxResults = 0, ReferralFollowing = false };
            limits.SetControls(new SimplePagedResultsControl(PageSize, cookie));
            var results = await _c.SearchAsync(baseDn, LdapConnection.ScopeSub, filter, attributes, false, limits, ct);
            while (await results.HasMoreAsync(ct))
            {
                LdapEntry e;
                // Active Directory points to its other partitions from the domain root; they are not needed here
                try { e = await results.NextAsync(ct); } catch (LdapReferralException) { continue; }
                yield return e;
            }
            cookie = results.ResponseControls?.OfType<SimplePagedResultsControl>().FirstOrDefault()?.Cookie;
        } while (cookie is { Length: > 0 });
    }

    public async Task<LdapEntry?> FindByGuid(string baseDn, Guid guid, string[] attributes, CancellationToken ct = default)
    {
        await foreach (var e in Search(baseDn, $"(objectGUID={string.Concat(guid.ToByteArray().Select(b => $"\\{b:x2}"))})", attributes, ct)) return e;
        return null;
    }

    public static string Get(LdapEntry e, string name) => e.GetAttributeSet().TryGetAttribute(name, out var a) ? a.StringValue ?? "" : "";
    public static string[] All(LdapEntry e, string name) => e.GetAttributeSet().TryGetAttribute(name, out var a) ? a.StringValueArray : [];
    public static Guid Guid(LdapEntry e) => new(e.GetAttributeSet().GetAttribute("objectGUID").ByteValue);
    public static bool Enabled(LdapEntry e) => long.TryParse(Get(e, "userAccountControl"), out var f) && (f & 2) == 0;
    internal static string Escape(string s) => string.Concat(s.Select(c => c is '*' or '(' or ')' or '\\' or '\0' ? $"\\{(int)c:x2}" : c.ToString()));

    /// <summary>Splits on commas that are not escaped.</summary>
    public static List<string> SplitDn(string dn)
    {
        var list = new List<string>();
        var b = new StringBuilder();
        for (var i = 0; i < dn.Length; i++)
        {
            if (dn[i] == '\\' && i + 1 < dn.Length) { b.Append(dn[i]).Append(dn[++i]); }
            else if (dn[i] == ',') { list.Add(b.ToString()); b.Clear(); }
            else b.Append(dn[i]);
        }
        list.Add(b.ToString());
        return list;
    }
    static string Plain(string rdn) => rdn[(rdn.IndexOf('=') + 1)..].Replace("\\", "");
    /// <summary>"CN=PC1,OU=Lab,OU=Sites,DC=x,DC=y" becomes "Sites/Lab".</summary>
    public static string Folder(string dn) => string.Join("/", SplitDn(dn).Skip(1).Where(p => !p.StartsWith("DC=", StringComparison.OrdinalIgnoreCase)).Reverse().Select(Plain));
    public static string CommonName(string dn) => Plain(SplitDn(dn)[0]);
}

/// <summary>Discovers computers and users from Active Directory on a schedule.</summary>
public sealed class DirectorySync(Database data, Pki pki, CollectionEvaluator collections, ILogger<DirectorySync> log) : BackgroundService
{
    const long Lock = 0x4F5344495253;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await data.Upgraded.WaitAsync(stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (data.IsConfigured)
                {
                    int[] due;
                    await using (var db = await data.Open(stop))
                        due = (await db.QueryAsync<int>("select id from directory where (find_computers or find_users or sign_in) and (last_attempt is null or last_attempt < now() - make_interval(mins => sync_minutes))")).ToArray();
                    foreach (var id in due) await Sync(id, stop);
                    await using (var db = await data.Open(stop))
                        try { await GroupAccess.Recheck(db, pki, 15, stop); }
                        catch (Exception e) when (e is DirectoryException or UntrustedCertificateException or LdapException) { log.LogWarning(e, "Group membership could not be checked; will retry"); }
                }
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError(e, "Directory schedule failed; will retry"); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stop); } catch (OperationCanceledException) { }
        }
    }

    public static async Task<DirectorySettings?> Settings(NpgsqlConnection db, Pki pki, int id) =>
        await db.QuerySingleOrDefaultAsync<(string Server, int Port, string Security, string Fingerprint, string User, byte[] Password)?>("select server, port, security, fingerprint, bind_user, bind_password from directory where id = @id", new { id }) is { } d
            ? new(d.Server, d.Port, d.Security, d.Fingerprint, d.User, pki.Unprotect(d.Password)) : null;

    /// <summary>Returns the problem, or null. Nothing is changed unless the whole directory could be read.</summary>
    public async Task<string?> Sync(int id, CancellationToken ct = default)
    {
        await using var db = await data.Open(ct);
        string? problem = null;
        var name = "";
        try
        {
            await db.ExecuteAsync("update directory set last_attempt = now() where id = @id", new { id });
            var d = await db.QuerySingleAsync<(string Dns, string Netbios, string BaseDn, bool Computers, bool Users)>("select dns_name, netbios_name, base_dn, find_computers, find_users from directory where id = @id", new { id });
            name = d.Dns;
            using var link = await DirectoryLink.Open((await Settings(db, pki, id))!, ct: ct);
            var computers = new List<LdapEntry>();
            var users = new List<LdapEntry>();
            if (d.Computers) await foreach (var e in link.Search(d.BaseDn, "(objectCategory=computer)", ["objectGUID", "sAMAccountName", "description", "operatingSystem", "userAccountControl", "lastLogonTimestamp", "memberOf"], ct)) computers.Add(e);
            await foreach (var e in link.Search(d.BaseDn, "(&(objectCategory=person)(objectClass=user))", ["objectGUID", "sAMAccountName", "displayName", "mail", "department", "title", "userAccountControl", "memberOf"], ct)) users.Add(e);
            var groups = new List<(int Id, string Name)>();
            foreach (var g in (await db.QueryAsync<(int Id, Guid Guid)>("select id, ad_guid from admin_group where directory_id = @id", new { id })).ToList())
                if (await GroupAccess.NameOf(link, d.BaseDn, d.Netbios, g.Guid, ct) is { } now) groups.Add((g.Id, now));
            await using var tx = await db.BeginTransactionAsync(ct);
            foreach (var g in groups) await db.ExecuteAsync("update admin_group set name = @Name where id = @Id", new { g.Id, g.Name }, tx);
            await db.ExecuteAsync($"select pg_advisory_xact_lock({Lock})", transaction: tx);
            await SaveComputers(db, tx, id, d.Dns, computers);
            await SaveUsers(db, tx, id, d.Users ? users : []);
            // People disabled or deleted in the directory lose their console session as well
            await db.ExecuteAsync("delete from session s using admin_user u where u.id = s.user_id and u.directory_id = @id and not (u.ad_guid = any(@active))", new { id, active = users.Where(DirectoryLink.Enabled).Select(DirectoryLink.Guid).ToArray() }, tx);
            await db.ExecuteAsync("update directory set last_success = now(), last_error = '' where id = @id", new { id }, tx);
            await tx.CommitAsync(ct);
            collections.Signal();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            problem = e is DirectoryException or UntrustedCertificateException ? e.Message : "The directory could not be read. See the server log.";
            log.LogWarning(e, "Directory sync of {Name} failed", name);
            var before = await db.ExecuteScalarAsync<string?>("select last_error from directory where id = @id", new { id });
            await db.ExecuteAsync("update directory set last_error = @problem where id = @id", new { id, problem });
            if (before != problem) await Database.Status(db, "Error", "Active Directory", $"Discovery of {name} failed: {problem}");
        }
        return problem;
    }

    static async Task SaveComputers(NpgsqlConnection db, NpgsqlTransaction tx, int id, string dns, List<LdapEntry> found)
    {
        await db.ExecuteAsync("lock table device in share row exclusive mode", transaction: tx);
        foreach (var e in found)
        {
            var guid = DirectoryLink.Guid(e);
            var name = Inventory.Text(DirectoryLink.Get(e, "sAMAccountName").TrimEnd('$'), 63);
            var p = new { id, guid, name, dns, os = Inventory.Text(DirectoryLink.Get(e, "operatingSystem")) };
            var device = await db.ExecuteScalarAsync<int?>("select id from device where ad_guid = @guid", p, tx)
                ?? await db.ExecuteScalarAsync<int?>("select id from device where ad_guid is null and lower(name) = lower(@name) and domain = @dns order by key_hash is null, last_seen desc limit 1", p, tx);
            // An agent reports its own name and operating system, which is more current than the directory
            device = device is null
                ? await db.ExecuteScalarAsync<int>("insert into device (name, domain, os_name, directory_id, ad_guid) values (@name, @dns, @os, @id, @guid) returning id", p, tx)
                : await db.ExecuteScalarAsync<int>("update device set directory_id = @id, ad_guid = @guid, name = case when key_hash is null then @name else name end, os_name = case when last_inventory is null then @os else os_name end where id = @device returning id", new { p.id, p.guid, p.name, p.os, device }, tx);
            var row = new JsonObject { ["ou"] = DirectoryLink.Folder(e.Dn), ["description"] = DirectoryLink.Get(e, "description"), ["operatingSystem"] = p.os, ["enabled"] = DirectoryLink.Enabled(e) };
            if (long.TryParse(DirectoryLink.Get(e, "lastLogonTimestamp"), out var ticks) && ticks is > 0 and < 2650467743990000000) row["lastLogon"] = DateTime.FromFileTimeUtc(ticks).ToString("O");
            await Inventory.Replace(db, tx, device.Value, "directory", Inventory.Clean(Inventory.Find("directory")!, [row]));
            await Inventory.Replace(db, tx, device.Value, "directoryGroup", Inventory.Clean(Inventory.Find("directoryGroup")!, new JsonArray(DirectoryLink.All(e, "memberOf").Select(g => (JsonNode)new JsonObject { ["name"] = DirectoryLink.CommonName(g) }).ToArray())));
        }
        var seen = new { id, seen = found.Select(DirectoryLink.Guid).ToArray() };
        await db.ExecuteAsync("""
            delete from device where directory_id = @id and key_hash is null and not (ad_guid = any(@seen));
            delete from device_inventory i using device d where d.id = i.device_id and i.class in ('directory', 'directoryGroup') and d.directory_id = @id and not (d.ad_guid = any(@seen));
            update device set directory_id = null, ad_guid = null where directory_id = @id and not (ad_guid = any(@seen));
            """, seen, tx);
    }

    static async Task SaveUsers(NpgsqlConnection db, NpgsqlTransaction tx, int id, List<LdapEntry> found)
    {
        foreach (var e in found)
            await db.ExecuteAsync("""
                insert into directory_user (directory_id, ad_guid, user_name, display_name, mail, department, title, ou, enabled, groups) values (@id, @guid, @user, @display, @mail, @department, @title, @ou, @enabled, @groups)
                on conflict (ad_guid) do update set directory_id = excluded.directory_id, user_name = excluded.user_name, display_name = excluded.display_name, mail = excluded.mail, department = excluded.department, title = excluded.title, ou = excluded.ou, enabled = excluded.enabled, groups = excluded.groups
                """, new
            {
                id, guid = DirectoryLink.Guid(e), user = Inventory.Text(DirectoryLink.Get(e, "sAMAccountName")), display = Inventory.Text(DirectoryLink.Get(e, "displayName")), mail = Inventory.Text(DirectoryLink.Get(e, "mail")),
                department = Inventory.Text(DirectoryLink.Get(e, "department")), title = Inventory.Text(DirectoryLink.Get(e, "title")), ou = DirectoryLink.Folder(e.Dn), enabled = DirectoryLink.Enabled(e),
                groups = DirectoryLink.All(e, "memberOf").Select(DirectoryLink.CommonName).Order().ToArray()
            }, tx);
        await db.ExecuteAsync("delete from directory_user where directory_id = @id and not (ad_guid = any(@seen))", new { id, seen = found.Select(DirectoryLink.Guid).ToArray() }, tx);
    }
}
