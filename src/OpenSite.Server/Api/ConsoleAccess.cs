using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace OpenSite.Server.Api;

/// <summary>Sent by the desktop console with a sign-in: its public key, and its signature over the server's challenge.</summary>
public sealed record ConsoleProof(string? Name, string? Key, string? Challenge, string? Signature);
public sealed record AccessInput(bool ApprovedOnly, string[]? Networks);
public sealed record ConsoleInput(bool Approved);

/// <summary>Decides from which programs and addresses the console may be used.</summary>
public static class ConsoleAccess
{
    // Lives as long as the process: after a restart a console simply asks for a new challenge
    static readonly byte[] Secret = RandomNumberGenerator.GetBytes(32);
    const int ChallengeSeconds = 120;
    public const string Prefix = "OpenSite console sign-in\n";
    public const string BrowserRefused = "Sign-in from web browsers is turned off for this site. Use the OpenSite Console app.";

    static string Challenge()
    {
        var b = new byte[24 + 32];
        BitConverter.TryWriteBytes(b, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        RandomNumberGenerator.Fill(b.AsSpan(8, 16));
        HMACSHA256.HashData(Secret, b.AsSpan(0, 24), b.AsSpan(24));
        return Convert.ToBase64String(b);
    }
    static bool Fresh(string challenge)
    {
        var b = new byte[57];
        if (!Convert.TryFromBase64String(challenge, b, out var n) || n != 56) return false;
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(Secret, b.AsSpan(0, 24)), b.AsSpan(24, 32))
            && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - BitConverter.ToInt64(b) is >= 0 and <= ChallengeSeconds;
    }

    /// <summary>The public key if the proof is right, or null.</summary>
    public static byte[]? Verify(ConsoleProof p)
    {
        if (p.Key is not { Length: > 0 and < 400 } || p.Signature is not { Length: > 0 and < 400 } || p.Challenge is not { Length: < 100 } || !Fresh(p.Challenge)) return null;
        try
        {
            using var key = ECDsa.Create();
            var bytes = Convert.FromBase64String(p.Key);
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || key.KeySize != 256) return null;
            return key.VerifyData(Encoding.UTF8.GetBytes(Prefix + p.Challenge), Convert.FromBase64String(p.Signature), HashAlgorithmName.SHA256) ? key.ExportSubjectPublicKeyInfo() : null;
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return null; }
    }

    /// <summary>A short code to compare, so that a console with a borrowed name is not approved by mistake.</summary>
    public static string Code(byte[] key) => string.Join("-", Convert.ToHexString(SHA256.HashData(key))[..16].Chunk(4).Select(c => new string(c)));

    public static Task<bool> ApprovedOnly(NpgsqlConnection db) => db.ExecuteScalarAsync<bool>("select approved_consoles_only from site");

    /// <summary>The server itself is always allowed, so that a mistake in the list can be repaired there.</summary>
    public static async Task<bool> AddressAllowed(NpgsqlConnection db, IPAddress? from) => Matches(await db.ExecuteScalarAsync<string[]>("select console_networks from site") ?? [], from);
    public static bool Matches(string[] networks, IPAddress? from)
    {
        if (networks.Length == 0) return true;
        if (from is null) return false;
        if (from.IsIPv4MappedToIPv6) from = from.MapToIPv4();
        return IPAddress.IsLoopback(from) || networks.Any(n => IPNetwork.TryParse(n, out var net) && net.Contains(from));
    }

    /// <summary>"192.168.1.7" and "192.168.1.7/24" are accepted as well; null if it is not an address.</summary>
    public static string? Network(string text)
    {
        var parts = text.Trim().Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var a) || (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && parts[0].Count(c => c == '.') != 3)) return null;
        if (a.IsIPv4MappedToIPv6) return null;
        var bytes = a.GetAddressBytes();
        var bits = bytes.Length * 8;
        if (parts.Length == 2 && (!int.TryParse(parts[1], System.Globalization.NumberStyles.None, null, out bits) || bits > bytes.Length * 8)) return null;
        for (var i = 0; i < bytes.Length; i++) bytes[i] &= (byte)(0xFF00 >> Math.Clamp(bits - i * 8, 0, 8));
        return new IPNetwork(new IPAddress(bytes), bits).ToString();
    }

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/console/challenge", async (Database data) =>
        {
            await using var db = await data.Open();
            return new { challenge = Challenge(), approvedOnly = await ApprovedOnly(db) };
        }).WithMetadata(new AnonymousApi());

        api.MapGet("/console-access", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            var s = await db.QuerySingleAsync<(bool Only, string[] Networks)>("select approved_consoles_only, console_networks from site");
            return new { approvedOnly = s.Only, networks = s.Networks, thisConsole = await Auth.ConsoleOf(c, db) is { Approved: true }, address = Address(c) };
        }).Needs(Permissions.SecurityRead);

        api.MapPut("/console-access", async (AccessInput r, HttpContext c, Database data) =>
        {
            var given = (r.Networks ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
            if (given.Length > 100) return Auth.Problem(400, "Enter at most 100 addresses.");
            if (given.FirstOrDefault(n => Network(n) is null) is { } wrong) return Auth.Problem(400, $"\"{wrong.Trim()}\" is not an address or network. Use for example 192.168.1.20 or 192.168.1.0/24.");
            var networks = given.Select(n => Network(n)!).Distinct().ToArray();
            if (!Matches(networks, c.Connection.RemoteIpAddress)) return Auth.Problem(400, $"Your own address, {Address(c)}, is not in the list. Saving this would lock you out.");
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            // Locks the site row, so that a console cannot lose its approval at the same moment
            var before = await db.ExecuteScalarAsync<bool>("select approved_consoles_only from site for update", transaction: tx);
            if (r.ApprovedOnly && !before && await Auth.ConsoleOf(c, db, tx) is not { Approved: true }) return Auth.Problem(400, "Turn this on from an approved OpenSite Console app. From anywhere else it would lock you out.");
            await db.ExecuteAsync("update site set approved_consoles_only = @ApprovedOnly, console_networks = @networks", new { r.ApprovedOnly, networks }, tx);
            if (r.ApprovedOnly) await db.ExecuteAsync("delete from session where console_id is null or console_id in (select id from console where not approved)", transaction: tx);
            await c.Audit(db, "Change console access", "Site", detail: $"{(r.ApprovedOnly ? "Approved consoles only" : "Web browsers allowed")}; from {(networks.Length == 0 ? "any address" : string.Join(", ", networks))}", tx: tx);
            await tx.CommitAsync();
            return Results.NoContent();
        }).Needs(Permissions.SecurityManage);

        api.MapGet("/consoles", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            var mine = (await Auth.ConsoleOf(c, db))?.Id;
            return (await db.QueryAsync<(int Id, byte[] Key, string Name, bool Approved, string First, string Last, string Ip, DateTime Created, DateTime Seen, string By, DateTime? At)>(
                "select id, public_key, name, approved, first_user, last_user, last_ip, created_at, last_seen, approved_by, approved_at from console order by approved, name"))
                .Select(x => new { x.Id, x.Name, code = Code(x.Key), x.Approved, status = x.Approved ? "Approved" : "Waiting", firstUser = x.First, lastUser = x.Last, lastIp = x.Ip, createdAt = x.Created, lastSeen = x.Seen, approvedBy = x.By, approvedAt = x.At, current = x.Id == mine });
        }).Needs(Permissions.SecurityRead);

        api.MapPut("/consoles/{id:int}", (int id, ConsoleInput r, HttpContext c, Database data) => Change(id, c, data, r.Approved ? "Approve console" : "Withdraw console approval", r.Approved, (db, tx, only) =>
            db.ExecuteAsync("update console set approved = @Approved, approved_by = case when @Approved then @user else '' end, approved_at = case when @Approved then now() end where id = @id; delete from session where console_id = @id and @only and not @Approved",
                new { id, r.Approved, only, user = c.User().UserName }, tx))).Needs(Permissions.SecurityManage);
        api.MapDelete("/consoles/{id:int}", (int id, HttpContext c, Database data) => Change(id, c, data, "Delete console", false, (db, tx, _) => db.ExecuteAsync("delete from console where id = @id", new { id }, tx))).Needs(Permissions.SecurityManage);
    }

    static string Address(HttpContext c) => c.Connection.RemoteIpAddress is { } a ? (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString() : "";

    static async Task<IResult> Change(int id, HttpContext c, Database data, string action, bool keeps, Func<NpgsqlConnection, NpgsqlTransaction, bool, Task> change)
    {
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        var only = await db.ExecuteScalarAsync<bool>("select approved_consoles_only from site for update", transaction: tx);
        if (await db.QuerySingleOrDefaultAsync<(string Name, byte[] Key)?>("select name, public_key from console where id = @id for update", new { id }, tx) is not { } x) return Auth.Problem(404, "The console no longer exists.");
        if (only && !keeps && (await Auth.ConsoleOf(c, db, tx))?.Id == id) return Auth.Problem(400, "This is the console you are using. Do this from another approved console, or allow web browsers first.");
        await change(db, tx, only);
        await c.Audit(db, action, "Console", x.Name, detail: Code(x.Key), tx: tx);
        await tx.CommitAsync();
        return Results.NoContent();
    }

    /// <summary>Remembers a console after a correct password. A new one waits for approval.</summary>
    public static async Task<(int Id, bool Approved)> Register(NpgsqlConnection db, byte[] key, string? name, string user, string ip)
    {
        await db.ExecuteAsync("delete from console where not approved and last_seen < now() - interval '30 days'");
        return await db.QuerySingleAsync<(int, bool)>("""
            insert into console (public_key, name, first_user, last_user, last_ip) values (@key, @name, @user, @user, @ip)
            on conflict (public_key) do update set name = excluded.name, last_user = excluded.last_user, last_ip = excluded.last_ip, last_seen = now() returning id, approved
            """, new { key, name = Inventory.Text(name ?? "", 100) is { Length: > 0 } n ? n : "Unnamed", user, ip });
    }
}
