using System.Security.Cryptography;
using Dapper;
using Npgsql;

namespace OpenSite.Server.Api;

public sealed record CurrentUser(int Id, string UserName, string DisplayName, bool MustChangePassword, string[] Permissions, string[] Roles);
public sealed record LoginRequest(string? UserName, string? Password);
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
            where s.token_hash = @hash and s.expires_at > now() and s.last_seen > now() - interval '{IdleMinutes} minutes' and u.id = s.user_id and u.enabled
            returning u.id
            """, new { hash = HashToken(token) });
        return id is null ? null : await LoadUser(db, id.Value);
    }

    public static async Task<CurrentUser> LoadUser(NpgsqlConnection db, int id)
    {
        var u = await db.QuerySingleAsync<(string UserName, string DisplayName, bool Must)>("select user_name, display_name, must_change_password from admin_user where id = @id", new { id });
        var roles = (await db.QueryAsync<(string Name, string[] Permissions)>("select r.name, r.permissions from security_role r join admin_user_role ur on ur.role_id = r.id where ur.user_id = @id order by r.name", new { id })).ToList();
        return new(id, u.UserName, u.DisplayName, u.Must, roles.SelectMany(r => r.Permissions).Distinct().ToArray(), roles.Select(r => r.Name).ToArray());
    }

    public static Task Audit(this HttpContext c, NpgsqlConnection db, string action, string type = "", string name = "", bool success = true, string detail = "", string? user = null, NpgsqlTransaction? tx = null) =>
        db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name, success, client_ip, detail) values (@user, @action, @type, @name, @success, @ip, @detail)",
            new { user = user ?? c.User().UserName, action, type, name, success, ip = c.Connection.RemoteIpAddress?.ToString() ?? "", detail }, tx);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/login", async (LoginRequest r, HttpContext c, Database data) =>
        {
            var name = (r.UserName ?? "").Trim();
            if (name.Length is 0 or > 64 || r.Password is not { Length: > 0 and <= 256 }) return Problem(400, "Enter your user name and password.");
            await using var db = await data.Open();
            var u = await db.QuerySingleOrDefaultAsync<(int Id, string UserName, string Hash, bool Enabled, bool Locked)?>(
                "select id, user_name, password_hash, enabled, coalesce(locked_until > now(), false) from admin_user where lower(user_name) = lower(@name)", new { name });
            var good = Passwords.Verify(u?.Hash, r.Password);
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
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await db.ExecuteAsync($"insert into session (token_hash, user_id, expires_at) values (@hash, @Id, now() + interval '{MaxHours} hours')", new { hash = HashToken(token), user.Id });
            await db.ExecuteAsync("update admin_user set failed_count = 0, locked_until = null, last_login = now() where id = @Id", new { user.Id });
            await c.Audit(db, "Sign in", "User", user.UserName, user: user.UserName);
            c.Response.Cookies.Append(Cookie, token, new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/" });
            return Results.Ok(await LoadUser(db, user.Id));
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

    public static IResult Problem(int status, string message) => Results.Json(new { error = message }, statusCode: status);
}

public sealed class AnonymousApi;
public sealed class AllowPasswordExpired;
public sealed record Requires(string Permission);
