using System.Security.Cryptography;
using Dapper;
using Npgsql;

namespace OpenSite.Server.Api;

public sealed record CurrentUser(int Id, string UserName, string DisplayName, bool MustChangePassword, string[] Permissions, string[] Roles, bool IsDirectory,
    [property: System.Text.Json.Serialization.JsonIgnore] int[]? Scope = null, string[]? Limits = null);
public sealed record LoginRequest(string? UserName, string? Password, ConsoleProof? Console = null);
public sealed record ConsoleRef(int Id, bool Approved);
public sealed record PasswordChange(string? Current, string? New);

public static class Auth
{
    // __Host- prefix: browsers only accept it over HTTPS, for this exact host
    public const string Cookie = "__Host-opensite";
    const int IdleMinutes = 60, MaxHours = 12, MaxFailures = 10, LockMinutes = 15;

    public static CurrentUser User(this HttpContext c) => (CurrentUser)c.Items["user"]!;
    static byte[] HashToken(string token) => SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token));

    public static async Task<CurrentUser?> Load(HttpContext c, Database data)
    {
        if (c.Request.Cookies[Cookie] is not { Length: 64 } token) return null;
        await using var db = await data.Open(c.RequestAborted);
        var id = await db.ExecuteScalarAsync<int?>($"""
            update session s set last_seen = now() from admin_user u
            where (not (select approved_consoles_only from site) or exists (select 1 from console k where k.id = s.console_id and k.approved)) and s.token_hash = @hash and s.expires_at > now() and s.last_seen > now() - interval '{IdleMinutes} minutes' and u.id = s.user_id and u.enabled
            returning u.id
            """, new { hash = HashToken(token) });
        return id is null ? null : await LoadUser(db, id.Value);
    }

    /// <summary>The desktop console that this session belongs to. Null for a web browser.</summary>
    public static async Task<ConsoleRef?> ConsoleOf(HttpContext c, NpgsqlConnection db, NpgsqlTransaction? tx = null) =>
        c.Request.Cookies[Cookie] is { Length: 64 } token ? await db.QuerySingleOrDefaultAsync<ConsoleRef>("select k.id, k.approved from session s join console k on k.id = s.console_id where s.token_hash = @hash", new { hash = HashToken(token) }, tx) : null;

    /// <summary>Null if the account got its access from groups and is in none of them any more.</summary>
    public static async Task<CurrentUser?> LoadUser(NpgsqlConnection db, int id)
    {
        var u = await db.QuerySingleAsync<(string UserName, string DisplayName, bool Must, bool Directory, bool FromGroup)>("select user_name, display_name, must_change_password, directory_id is not null, from_group from admin_user where id = @id", new { id });
        if (u.FromGroup)
        {
            var groups = (await db.QueryAsync<(string Name, string[] Permissions, int[] Scope)>("""
                select g.name, coalesce((select array_agg(distinct p) from admin_group_role gr join security_role r on r.id = gr.role_id, unnest(r.permissions) p where gr.group_id = g.id), '{}'),
                    array(select s.collection_id from admin_group_scope s where s.group_id = g.id) from admin_group g join admin_user_group ug on ug.group_id = g.id where ug.user_id = @id order by g.name
                """, new { id })).ToList();
            if (groups.Count == 0) return null;
            var (all, scope) = GroupAccess.Combine(groups.Select(g => (g.Permissions, g.Scope)).ToList());
            var names = groups.Select(g => g.Name).ToArray();
            return scope.Length == 0 ? new(id, u.UserName, u.DisplayName, false, all, names, true)
                : new(id, u.UserName, u.DisplayName, false, Limits.Reduce(all), names, true, scope, (await db.QueryAsync<string>("select name from collection where id = any(@scope) order by name", new { scope })).ToArray());
        }
        var roles = (await db.QueryAsync<(string Name, string[] Permissions)>("select r.name, r.permissions from security_role r join admin_user_role ur on ur.role_id = r.id where ur.user_id = @id order by r.name", new { id })).ToList();
        var held = roles.SelectMany(r => r.Permissions).Distinct().ToArray();
        var limits = (await db.QueryAsync<(int Id, string Name)>("select c.id, c.name from admin_user_scope s join collection c on c.id = s.collection_id where s.user_id = @id order by c.name", new { id })).ToList();
        return limits.Count == 0 ? new(id, u.UserName, u.DisplayName, u.Must, held, roles.Select(r => r.Name).ToArray(), u.Directory)
            : new(id, u.UserName, u.DisplayName, u.Must, Limits.Reduce(held), roles.Select(r => r.Name).ToArray(), u.Directory, limits.Select(l => l.Id).ToArray(), limits.Select(l => l.Name).ToArray());
    }

    public static Task Audit(this HttpContext c, NpgsqlConnection db, string action, string type = "", string name = "", bool success = true, string detail = "", string? user = null, NpgsqlTransaction? tx = null) =>
        db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name, success, client_ip, detail) values (@user, @action, @type, @name, @success, @ip, @detail)",
            new { user = user ?? c.User().UserName, action, type, name, success, ip = c.Connection.RemoteIpAddress?.ToString() ?? "", detail }, tx);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/login", async (LoginRequest r, HttpContext c, Database data, Pki pki, ILogger<CurrentUser> log) =>
        {
            var name = (r.UserName ?? "").Trim();
            if (name.Length is 0 or > 320 || r.Password is not { Length: > 0 and <= 256 }) return Problem(400, "Enter your user name and password.");
            await using var db = await data.Open();
            var key = r.Console is null ? null : ConsoleAccess.Verify(r.Console);
            if (r.Console is not null && key is null) return Problem(400, "The console could not prove which one it is. Try again.");
            var only = await ConsoleAccess.ApprovedOnly(db);
            if (only && key is null)
            {
                await c.Audit(db, "Sign in", "User", name, false, "Web browser refused", user: name);
                return Problem(403, ConsoleAccess.BrowserRefused);
            }
            // user@domain means the same directory account as DOMAIN\user
            var at = name.LastIndexOf('@');
            var lookup = at > 0 ? await db.ExecuteScalarAsync<string?>("select netbios_name from directory where lower(dns_name) = lower(@dns)", new { dns = name[(at + 1)..] }) is { } nb ? $"{nb}\\{name[..at]}" : name : name;
            const string find = "select id, user_name, password_hash, enabled, coalesce(locked_until > now(), false) as locked, directory_id, ad_guid, from_group from admin_user where ";
            var u = await db.QuerySingleOrDefaultAsync<(int Id, string UserName, string? Hash, bool Enabled, bool Locked, int? Directory, Guid? Guid, bool FromGroup)?>(find + "lower(user_name) = lower(@lookup)", new { lookup });
            bool good;
            if (u is null or { FromGroup: true, Locked: false })
            {
                try { u = await GroupAccess.Admit(db, pki, lookup) is { } id ? await db.QuerySingleAsync<(int, string, string?, bool, bool, int?, Guid?, bool)>(find + "id = @id", new { id }) : null; }
                catch (Exception e) when (e is DirectoryException or UntrustedCertificateException or Novell.Directory.Ldap.LdapException) { return Unreachable(log, e); }
            }
            if (u is { Directory: { } directory, Guid: { } guid, Enabled: true, Locked: false })
            {
                try { good = await DirectorySignIn(db, pki, directory, guid, r.Password); }
                catch (Exception e) when (e is DirectoryException or UntrustedCertificateException or Novell.Directory.Ldap.LdapException)
                { return Unreachable(log, e); }
            }
            else good = Passwords.Verify(u?.Hash, r.Password);
            if (u is not { } user || !good || !user.Enabled || user.Locked)
            {
                if (u is { } f && !f.Locked && !good)
                    await db.ExecuteAsync($"""
                        update admin_user set locked_until = case when failed_count + 1 >= {MaxFailures} then now() + interval '{LockMinutes} minutes' end,
                            failed_count = case when failed_count + 1 >= {MaxFailures} then 0 else failed_count + 1 end where id = @Id
                        """, new { f.Id });
                await c.Audit(db, "Sign in", "User", name, false, u is null ? "Unknown user" : !good ? "Wrong password" : u.Value.Locked ? "Locked out" : "Disabled", user: name);
                // One message for every case, so the response never reveals which accounts exist.
                return Problem(401, "The user name or password is not correct, or the account is locked.");
            }
            int? console = null;
            if (key is not null)
            {
                var k = await ConsoleAccess.Register(db, key, r.Console!.Name, user.UserName, c.Connection.RemoteIpAddress?.ToString() ?? "");
                if (only && !k.Approved)
                {
                    await c.Audit(db, "Sign in", "User", user.UserName, false, "Console not approved", user: user.UserName);
                    return Problem(403, $"This console is waiting for approval. Ask an administrator to approve it under Administration > Security > Consoles. Its code is {ConsoleAccess.Code(key)}.");
                }
                console = k.Id;
            }
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await db.ExecuteAsync($"insert into session (token_hash, user_id, console_id, expires_at) values (@hash, @Id, @console, now() + interval '{MaxHours} hours')", new { hash = HashToken(token), user.Id, console });
            await db.ExecuteAsync("update admin_user set failed_count = 0, locked_until = null, last_login = now() where id = @Id", new { user.Id });
            var me = (await LoadUser(db, user.Id))!;
            await c.Audit(db, "Sign in", "User", user.UserName, detail: (console is null ? "Web browser" : "Desktop console") + (user.FromGroup ? ", through " + string.Join(", ", me.Roles) : ""), user: user.UserName);
            c.Response.Cookies.Append(Cookie, token, new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/" });
            return Results.Ok(me);
        }).WithMetadata(new AnonymousApi());

        api.MapPost("/logout", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            await db.ExecuteAsync("delete from session where token_hash = @hash", new { hash = HashToken(c.Request.Cookies[Cookie]!) });
            c.Response.Cookies.Delete(Cookie, new() { Secure = true, Path = "/" });
            return Results.NoContent();
        }).WithMetadata(new AllowPasswordExpired());

        api.MapGet("/me", (HttpContext c) => c.User()).WithMetadata(new AllowPasswordExpired());

        api.MapPost("/me/password", async (PasswordChange r, HttpContext c, Database data) =>
        {
            var me = c.User();
            await using var db = await data.Open();
            if (me.IsDirectory) return Problem(400, "Your account comes from Active Directory. Change the password in Windows.");
            if (!Passwords.Verify(await db.ExecuteScalarAsync<string>("select password_hash from admin_user where id = @Id", new { me.Id }), r.Current ?? ""))
            {
                await c.Audit(db, "Change password", "User", me.UserName, false);
                return Problem(400, "The current password is not correct.");
            }
            if (Passwords.Problem(r.New, me.UserName) is { } p) return Problem(400, p);
            if (r.New == r.Current) return Problem(400, "Choose a password you are not already using.");
            await db.ExecuteAsync("update admin_user set password_hash = @hash, must_change_password = false where id = @Id", new { hash = Passwords.Hash(r.New!), me.Id });
            await db.ExecuteAsync("delete from session where user_id = @Id and token_hash <> @hash", new { me.Id, hash = HashToken(c.Request.Cookies[Cookie]!) });
            await c.Audit(db, "Change password", "User", me.UserName);
            return Results.NoContent();
        }).WithMetadata(new AllowPasswordExpired());
    }

    static IResult Unreachable(ILogger log, Exception e)
    {
        log.LogWarning(e, "Directory sign-in could not be checked");
        return Problem(503, "The domain controller cannot be reached, so this sign-in cannot be checked. Use a local account, or try again later.");
    }

    static async Task<bool> DirectorySignIn(NpgsqlConnection db, Pki pki, int directory, Guid guid, string password)
    {
        if (await db.ExecuteScalarAsync<string?>("select base_dn from directory where id = @directory and sign_in", new { directory }) is not { } baseDn) return false;
        var settings = (await DirectorySync.Settings(db, pki, directory))!;
        string dn;
        using (var link = await DirectoryLink.Open(settings))
        {
            var user = await link.FindByGuid(baseDn, guid, ["userAccountControl"]);
            if (user is null || !DirectoryLink.Enabled(user)) return false;
            dn = user.Dn;
        }
        try { using var check = await DirectoryLink.Open(settings, dn, password); return true; }
        catch (DirectoryException e) when (e.InvalidCredentials) { return false; }
    }

    public static IResult Problem(int status, string message) => Results.Json(new { error = message }, statusCode: status);
}

public sealed class AnonymousApi;
public sealed class AllowPasswordExpired;
public sealed record Requires(string Permission);
