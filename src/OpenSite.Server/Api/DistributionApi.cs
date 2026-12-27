using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

public sealed record DpInput(string? HostName, int Port, int? LimitMbps, int? HoursStart, int? HoursEnd, int ValidateDays, int[]? GroupIds, int[]? BoundaryGroupIds, bool Pxe = false, int PxeDelay = 0, bool AutoUpgrade = true);
public sealed record DpInstallInput(string? Platform, string? Content, RemoteLogin? Login);
public sealed record RemoteCheckInput(string? Platform, string? Host, RemoteLogin? Login);
public sealed record AgentPushInput(string[]? Hosts, bool AllowReplace, RemoteLogin? Login);
public sealed record DpGroupInput(string? Name, string? Description, int[]? DpIds);
public sealed record BoundaryInput(string? Kind, string? Value);
public sealed record BoundaryGroupInput(string? Name, string? Description, bool UseDefault, BoundaryInput[]? Boundaries, int[]? DpIds);
public sealed record LocateInput(string? Address, string? AdSite, int? PackageId);

/// <summary>Distribution points, their groups, boundary groups and remote installation.</summary>
public static partial class DistributionApi
{
    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-]{0,251}[A-Za-z0-9])?$")] private static partial Regex HostPattern();
    static async Task<IResult> Guarded(string duplicate, Func<Task<IResult>> work)
    {
        try { return await work(); } catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, duplicate); }
    }

    public static void Map(RouteGroupBuilder api)
    {
        MapPoints(api);
        MapGroups(api);
        MapBoundaries(api);

        api.MapGet("/remote-installs", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""select id, kind, host, state as status, log, created_by as "createdBy", created_at as "createdAt", finished_at as "finishedAt" from remote_install order by id desc limit 500""");
        }).Needs(Permissions.MonitoringRead);

        api.MapPost("/remote/check", async (RemoteCheckInput r, HttpContext c) =>
        {
            var need = Permissions.Has(c.User().Permissions, Permissions.ContentManage) || Permissions.Has(c.User().Permissions, Permissions.DeviceManage);
            if (!need) return Auth.Problem(403, "You do not have permission to do this.");
            if (HostProblem(r.Host) is { } bad) return Auth.Problem(400, bad);
            if (LoginProblem(r.Login) is { } no) return Auth.Problem(400, no);
            try { return Results.Ok(new { system = await RemoteInstaller.Check(r.Platform != "linux", r.Host!, r.Login!, c.RequestAborted) }); }
            catch (UntrustedHostKeyException e) { return Results.Json(new { error = e.Message, hostKey = new { e.Type, e.Fingerprint } }, statusCode: 409); }
            catch (RemoteException e) { return Auth.Problem(400, e.Message); }
        }).Needs(Permissions.SiteRead);

        api.MapPost("/devices/push", async (AgentPushInput r, HttpContext c, Database data, Pki pki, Listener listener, RemoteInstaller installer) =>
        {
            var hosts = (r.Hosts ?? []).Select(h => h.Trim()).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (hosts.Length is 0 or > 500) return Auth.Problem(400, "Enter 1 to 500 computer names.");
            foreach (var h in hosts) if (HostProblem(h) is { } bad) return Auth.Problem(400, $"{h}: {bad}");
            if (LoginProblem(r.Login) is { } no) return Auth.Problem(400, no);
            var token = NewToken();
            if (InstallCommands.Agent($"{data.Config!.HostName}:{listener.Port}", Trust.Fingerprint(pki.CaPublic), token) is not { } script) return Auth.Problem(400, "This server build does not include the agent. Build it with packaging/build.sh.");
            await using var db = await data.Open();
            await db.ExecuteAsync("insert into enrollment_token (name, token_hash, created_by, expires_at, max_uses, allow_replace) values (@name, @hash, @user, now() + interval '1 day', @uses, @AllowReplace)",
                new { name = $"Remote installation, {hosts.Length} computers", hash = ClientApi.HashToken(token), user = c.User().UserName, uses = hosts.Length, r.AllowReplace });
            await c.Audit(db, "Install agent remotely", "Device", string.Join(", ", hosts.Take(20)) + (hosts.Length > 20 ? $" and {hosts.Length - 20} more" : ""), detail: $"As {r.Login!.User}");
            foreach (var host in hosts)
                installer.Start(await db.ExecuteScalarAsync<int>("insert into remote_install (kind, host, created_by) values ('Agent', @host, @user) returning id", new { host, user = c.User().UserName }), true, host, r.Login, script, null);
            return Results.Ok(new { started = hosts.Length });
        }).Needs(Permissions.DeviceManage);
    }

    static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));
    static string? HostProblem(string? h) => h is not null && (HostPattern().IsMatch(h) || IPAddress.TryParse(h, out _)) ? null : "Enter a computer name or IP address.";
    static string? LoginProblem(RemoteLogin? l) => string.IsNullOrWhiteSpace(l?.User) || l.User.Length > 256 ? "Enter a user name." : string.IsNullOrEmpty(l.Password) && string.IsNullOrWhiteSpace(l.PrivateKey) ? "Enter a password." : l.Port is < 1 or > 65535 ? "The port is not valid." : null;

    static string? Check(DpInput r) => r.LimitMbps is < 1 or > 100000 ? "The speed limit must be 1 to 100000 Mbit/s, or empty." : r.HoursStart is null != r.HoursEnd is null || r.HoursStart is < 0 or > 23 || r.HoursEnd is < 0 or > 23 ? "Choose both transfer hours, or neither."
        : r.HoursStart is { } h && h == r.HoursEnd ? "The transfer hours must start and end at different times." : r.ValidateDays is < 1 or > 365 ? "Check content every 1 to 365 days." : r.PxeDelay is < 0 or > 30 ? "The network boot delay must be 0 to 30 seconds." : null;

    static async Task Link(NpgsqlConnection db, NpgsqlTransaction tx, int id, DpInput r) => await db.ExecuteAsync("""
        delete from dp_group_member where dp_id = @id; delete from boundary_group_dp where dp_id = @id;
        insert into dp_group_member select id, @id from dp_group where id = any(@groups); insert into boundary_group_dp select id, @id from boundary_group where id = any(@boundaries);
        delete from dp_content s where dp_id = @id and not exists (select 1 from package_target t where t.package_id = s.package_id and t.dp_id = s.dp_id)
        """, new { id, groups = r.GroupIds ?? [], boundaries = r.BoundaryGroupIds ?? [] }, tx);

    static void MapPoints(RouteGroupBuilder api)
    {
        api.MapGet("/distribution-points", async (Database data, ContentLibrary library) =>
        {
            await using var db = await data.Open();
            var free = ContentDownload.FreeSpace(library.Store.Root) ?? (0, 0);
            return await db.QueryAsync("""
                select d.id, s.host_name as "hostName", d.port, d.built_in as "builtIn", s.platform, s.version, d.limit_mbps as "limitMbps", d.hours_start as "hoursStart", d.hours_end as "hoursEnd", d.validate_days as "validateDays", d.uid, d.pxe, d.pxe_delay as "pxeDelay", d.pxe_status as "pxeStatus", d.auto_upgrade as "autoUpgrade", d.upgrade_error as "upgradeError",
                    case when d.built_in then @free else d.free_bytes end as "freeBytes", case when d.built_in then @total else d.total_bytes end as "totalBytes", case when d.built_in then s.last_seen else d.last_seen end as "lastSeen",
                    case when d.built_in then 'Online' when i.state = 'Running' then 'Installing' when d.key_hash is null then case when i.state = 'Failed' then 'Install failed' else 'Not installed' end when d.last_seen > now() - interval '3 minutes' then 'Online' else 'Offline' end as status,
                    coalesce(p.targets, 0) as targets, coalesce(p.complete, 0) as complete, coalesce(p.failed, 0) as failed, coalesce(i.log, '') as "installLog",
                    array(select g.name from dp_group g join dp_group_member m on m.group_id = g.id where m.dp_id = d.id order by 1) as groups, array(select m.group_id from dp_group_member m where m.dp_id = d.id) as "groupIds",
                    array(select b.name from boundary_group b join boundary_group_dp m on m.group_id = b.id where m.dp_id = d.id order by 1) as boundaries, array(select m.group_id from boundary_group_dp m where m.dp_id = d.id) as "boundaryGroupIds"
                from distribution_point d join site_system s on s.id = d.system_id left join lateral (select state, log from remote_install i where i.dp_id = d.id order by i.id desc limit 1) i on true
                    left join (select dp_id, count(*)::int as targets, (count(*) filter (where state in ('Complete', 'Validating')))::int as complete, (count(*) filter (where state = 'Failed'))::int as failed from package_status group by 1) p on p.dp_id = d.id order by s.host_name
                """, new { free = free.Free, total = free.Total });
        }).Needs(Permissions.SiteRead).Limited(Limit.Open);

        api.MapGet("/distribution-points/{id:int}/content", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select p.id, trim(p.name || ' ' || p.version) as name, s.state, s.done_bytes as "doneBytes", s.size, s.message, s.changed_at as "changedAt", s.validated_at as "validatedAt" from package_status s join package p on p.id = s.package_id where s.dp_id = @id order by 2
                """, new { id });
        }).Needs(Permissions.SiteRead).Limited(Limit.Open);

        api.MapPost("/distribution-points", async (DpInput r, HttpContext c, Database data) =>
        {
            if (HostProblem(r.HostName) is { } bad) return Auth.Problem(400, bad);
            if (r.Port is < 1 or > 65535) return Auth.Problem(400, "The port must be a number from 1 to 65535.");
            if (Check(r) is { } no) return Auth.Problem(400, no);
            await using var db = await data.Open();
            return await Guarded("This server already is a distribution point.", async () =>
            {
                await using var tx = await db.BeginTransactionAsync();
                if (await db.ExecuteScalarAsync<bool>("select exists (select 1 from distribution_point d join site_system s on s.id = d.system_id where d.built_in and lower(s.host_name) = lower(@HostName))", r, tx)) return Auth.Problem(409, "The site server already is a distribution point.");
                var system = await db.ExecuteScalarAsync<int>("insert into site_system as s (host_name, platform, version, last_seen) values (@HostName, '', '', '-infinity') on conflict (lower(host_name)) do update set host_name = s.host_name returning id", r, tx);
                await db.ExecuteAsync("insert into site_system_role values (@system, 'Distribution point') on conflict do nothing", new { system }, tx);
                var id = await db.ExecuteScalarAsync<int>("insert into distribution_point (system_id, port, limit_mbps, hours_start, hours_end, validate_days, pxe, pxe_delay, auto_upgrade) values (@system, @Port, @LimitMbps, @HoursStart, @HoursEnd, @ValidateDays, @Pxe, @PxeDelay, @AutoUpgrade) returning id", new { system, r.AutoUpgrade, r.Port, r.LimitMbps, r.HoursStart, r.HoursEnd, r.ValidateDays, r.Pxe, r.PxeDelay }, tx);
                await Link(db, tx, id, r);
                await c.Audit(db, "Add distribution point", "Distribution point", r.HostName!, tx: tx);
                await tx.CommitAsync();
                return Results.Ok(new { id });
            });
        }).Needs(Permissions.ContentManage);

        api.MapPut("/distribution-points/{id:int}", async (int id, DpInput r, HttpContext c, Database data, DpNotifier notifier) =>
        {
            if (Check(r) is { } no) return Auth.Problem(400, no);
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            if (await db.ExecuteScalarAsync<string?>("update distribution_point d set limit_mbps = @LimitMbps, hours_start = @HoursStart, hours_end = @HoursEnd, validate_days = @ValidateDays, pxe = @Pxe, pxe_delay = @PxeDelay, auto_upgrade = @AutoUpgrade from site_system s where s.id = d.system_id and d.id = @id returning s.host_name", new { id, r.AutoUpgrade, r.LimitMbps, r.HoursStart, r.HoursEnd, r.ValidateDays, r.Pxe, r.PxeDelay }, tx) is not { } name) return Auth.Problem(404, "The distribution point no longer exists.");
            await Link(db, tx, id, r);
            await c.Audit(db, "Change distribution point", "Distribution point", name, tx: tx);
            await tx.CommitAsync();
            notifier.Wake(id);
            return Results.NoContent();
        }).Needs(Permissions.ContentManage);

        api.MapDelete("/distribution-points/{id:int}", async (int id, HttpContext c, Database data, DpNotifier notifier) =>
        {
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            if (await db.QuerySingleOrDefaultAsync<(int System, bool BuiltIn, string Name)?>("select d.system_id, d.built_in, s.host_name from distribution_point d join site_system s on s.id = d.system_id where d.id = @id", new { id }, tx) is not { } d) return Auth.Problem(404, "The distribution point no longer exists.");
            if (d.BuiltIn) return Auth.Problem(400, "The site server cannot be removed as a distribution point. Take it out of its boundary groups if computers should not use it.");
            await db.ExecuteAsync("""
                delete from distribution_point where id = @id; delete from site_system_role where system_id = @System and role = 'Distribution point';
                delete from site_system s where s.id = @System and not exists (select 1 from site_system_role r where r.system_id = s.id)
                """, new { id, d.System }, tx);
            await c.Audit(db, "Delete distribution point", "Distribution point", d.Name, tx: tx);
            await tx.CommitAsync();
            notifier.Wake(id);
            return Results.NoContent();
        }).Needs(Permissions.ContentManage);

        // Gives a one-time install command; with a sign-in, also runs it on the machine
        api.MapPost("/distribution-points/{id:int}/install", async (int id, DpInstallInput r, HttpContext c, Database data, Pki pki, Listener listener, RemoteInstaller installer) =>
        {
            var windows = r.Platform != "linux";
            var content = string.IsNullOrWhiteSpace(r.Content) ? null : r.Content.Trim().TrimEnd('/', '\\') + (Regex.IsMatch(r.Content.Trim(), @"^[A-Za-z]:\\?$") ? "\\OpenSiteDP" : "");
            if (content is not null && !InstallCommands.FolderOk(content, windows)) return Auth.Problem(400, windows ? "Enter a full folder path such as D:\\OpenSiteDP, without quotes or special characters." : "Enter a full folder path such as /srv/opensite-dp, without quotes or special characters.");
            if (r.Login is not null && LoginProblem(r.Login) is { } no) return Auth.Problem(400, no);
            var token = NewToken();
            await using var db = await data.Open();
            if (await db.QuerySingleOrDefaultAsync<(string Host, int Port, bool BuiltIn)?>("select s.host_name, d.port, d.built_in from distribution_point d join site_system s on s.id = d.system_id where d.id = @id", new { id }) is not { } d) return Auth.Problem(404, "The distribution point no longer exists.");
            if (d.BuiltIn) return Auth.Problem(400, "The site server needs no installation.");
            if (InstallCommands.DistributionPoint($"{data.Config!.HostName}:{listener.Port}", Trust.Fingerprint(pki.CaPublic), token, d.Port, content) is not { } command) return Auth.Problem(400, "This server build does not include the distribution point. Build it with packaging/build.sh.");
            await db.ExecuteAsync("update distribution_point set token_hash = @hash, token_expires = now() + interval '1 day' where id = @id", new { id, hash = ClientApi.HashToken(token) });
            await c.Audit(db, r.Login is null ? "Create install command" : "Install distribution point remotely", "Distribution point", d.Host, detail: r.Login is null ? "" : $"As {r.Login.User}");
            if (r.Login is not null)
            {
                installer.Start(await db.ExecuteScalarAsync<int>("insert into remote_install (kind, host, dp_id, created_by) values ('Distribution point', @Host, @id, @user) returning id", new { d.Host, id, user = c.User().UserName }), windows, d.Host, r.Login, windows ? command.Windows : command.Linux, id);
                return Results.Ok(new { started = true });
            }
            return Results.Ok(new { command = windows ? command.Windows : $"sudo sh -c '{command.Linux}'" });
        }).Needs(Permissions.ContentManage);

        api.MapPost("/distribution-points/{id:int}/test", async (int id, HttpContext c, RemoteInstaller installer) => await installer.Test(id, c.RequestAborted) is { } bad ? Auth.Problem(400, bad) : Results.NoContent()).Needs(Permissions.ContentManage);

        api.MapPost("/distribution-points/{id:int}/validate", async (int id, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) =>
        {
            await using var db = await data.Open();
            if (await ContentApi.Validate(db, "t.dp_id = @id", new { id }, library, notifier) == 0) return Auth.Problem(400, "This distribution point has no content.");
            await c.Audit(db, "Validate content", "Distribution point", await db.ExecuteScalarAsync<string>("select s.host_name from distribution_point d join site_system s on s.id = d.system_id where d.id = @id", new { id }) ?? "");
            return Results.NoContent();
        }).Needs(Permissions.ContentManage);
    }

    static void MapGroups(RouteGroupBuilder api)
    {
        api.MapGet("/dp-groups", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select g.id, g.name, g.description, array(select m.dp_id from dp_group_member m where m.group_id = g.id) as "dpIds", array(select s.host_name from dp_group_member m join distribution_point d on d.id = m.dp_id join site_system s on s.id = d.system_id where m.group_id = g.id order by 1) as members,
                    array(select trim(p.name || ' ' || p.version) from package_dp_group t join package p on p.id = t.package_id where t.group_id = g.id order by 1) as packages from dp_group g order by g.name
                """);
        }).Needs(Permissions.SiteRead).Limited(Limit.Open);

        api.MapPost("/dp-groups", (DpGroupInput r, HttpContext c, Database data, DpNotifier notifier) => SaveGroup(null, r, c, data, notifier)).Needs(Permissions.ContentManage);
        api.MapPut("/dp-groups/{id:int}", (int id, DpGroupInput r, HttpContext c, Database data, DpNotifier notifier) => SaveGroup(id, r, c, data, notifier)).Needs(Permissions.ContentManage);
        api.MapDelete("/dp-groups/{id:int}", async (int id, HttpContext c, Database data, DpNotifier notifier) =>
        {
            await using var db = await data.Open();
            var members = (await db.QueryAsync<int>("select dp_id from dp_group_member where group_id = @id", new { id })).ToList();
            if (await db.ExecuteScalarAsync<string?>("delete from dp_group where id = @id returning name", new { id }) is not { } name) return Auth.Problem(404, "The group no longer exists.");
            await c.Audit(db, "Delete distribution point group", "Distribution point group", name);
            foreach (var m in members) notifier.Wake(m);
            return Results.NoContent();
        }).Needs(Permissions.ContentManage);
    }

    static Task<IResult> SaveGroup(int? id, DpGroupInput r, HttpContext c, Database data, DpNotifier notifier) => Guarded("A group with this name already exists.", async () =>
    {
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 100) return Auth.Problem(400, "Enter a name of up to 100 characters.");
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        var p = new { id, name = r.Name.Trim(), description = r.Description?.Trim() ?? "" };
        var created = id is null;
        id = await db.ExecuteScalarAsync<int?>(created ? "insert into dp_group (name, description) values (@name, @description) returning id" : "update dp_group set name = @name, description = @description where id = @id returning id", p, tx);
        if (id is null) return Auth.Problem(404, "The group no longer exists.");
        var before = (await db.QueryAsync<int>("select dp_id from dp_group_member where group_id = @id", new { id }, tx)).ToList();
        await db.ExecuteAsync("delete from dp_group_member where group_id = @id; insert into dp_group_member select @id, id from distribution_point where id = any(@dps); delete from dp_content s where not exists (select 1 from package_target t where t.package_id = s.package_id and t.dp_id = s.dp_id)", new { id, dps = r.DpIds ?? [] }, tx);
        await c.Audit(db, created ? "Create distribution point group" : "Change distribution point group", "Distribution point group", p.name, detail: $"{r.DpIds?.Length ?? 0} members", tx: tx);
        await tx.CommitAsync();
        foreach (var d in before.Union(r.DpIds ?? [])) notifier.Wake(d);
        return Results.Ok(new { id });
    });

    /// <summary>Accepts a subnet (10.1.0.0/16), a range (10.1.0.5-10.1.0.90) or one address.</summary>
    static (string First, string Last)? Range(string value)
    {
        var parts = value.Split('-', StringSplitOptions.TrimEntries);
        if (parts.Length == 2 || parts.Length == 1 && !value.Contains('/'))
        {
            if (!IPAddress.TryParse(parts[0], out var a) || !IPAddress.TryParse(parts[^1], out var b) || a.AddressFamily != b.AddressFamily || a.AddressFamily == AddressFamily.InterNetwork && parts.Any(p => p.Count(x => x == '.') != 3)) return null;
            return a.GetAddressBytes().AsSpan().SequenceCompareTo(b.GetAddressBytes()) <= 0 ? (a.ToString(), b.ToString()) : null;
        }
        var slash = value.IndexOf('/');
        if (parts.Length != 1 || !IPAddress.TryParse(value[..slash], out var ip) || ip.AddressFamily == AddressFamily.InterNetwork && value.Count(x => x == '.') != 3 || !int.TryParse(value[(slash + 1)..], out var bits)) return null;
        var first = ip.GetAddressBytes();
        if (bits < 0 || bits > first.Length * 8) return null;
        var last = (byte[])first.Clone();
        for (var i = bits; i < first.Length * 8; i++) { first[i / 8] &= (byte)~(0x80 >> (i % 8)); last[i / 8] |= (byte)(0x80 >> (i % 8)); }
        return (new IPAddress(first).ToString(), new IPAddress(last).ToString());
    }

    static void MapBoundaries(RouteGroupBuilder api)
    {
        api.MapGet("/boundary-groups", async (Database data) =>
        {
            await using var db = await data.Open();
            var boundaries = (await db.QueryAsync<(int Group, string Kind, string Value)>("select group_id, kind, value from boundary order by id")).ToLookup(b => b.Group, b => new { b.Kind, b.Value });
            return (await db.QueryAsync<(int Id, string Name, string Description, bool BuiltIn, bool UseDefault, int[] DpIds, string[] Points)>("""
                select g.id, g.name, g.description, g.built_in, g.use_default, array(select m.dp_id from boundary_group_dp m where m.group_id = g.id), array(select s.host_name from boundary_group_dp m join distribution_point d on d.id = m.dp_id join site_system s on s.id = d.system_id where m.group_id = g.id order by 1)
                from boundary_group g order by g.built_in desc, g.name
                """)).Select(g => new { g.Id, g.Name, g.Description, g.BuiltIn, g.UseDefault, g.DpIds, g.Points, Boundaries = boundaries[g.Id] });
        }).Needs(Permissions.SiteRead).Limited(Limit.Open);

        api.MapPost("/boundary-groups", (BoundaryGroupInput r, HttpContext c, Database data) => SaveBoundaries(null, r, c, data)).Needs(Permissions.ContentManage);
        api.MapPut("/boundary-groups/{id:int}", (int id, BoundaryGroupInput r, HttpContext c, Database data) => SaveBoundaries(id, r, c, data)).Needs(Permissions.ContentManage);
        api.MapDelete("/boundary-groups/{id:int}", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            if (await db.ExecuteScalarAsync<string?>("delete from boundary_group where id = @id and not built_in returning name", new { id }) is not { } name) return Auth.Problem(400, "The group no longer exists, or it is built in and cannot be deleted.");
            await c.Audit(db, "Delete boundary group", "Boundary group", name);
            return Results.NoContent();
        }).Needs(Permissions.ContentManage);

        api.MapPost("/boundary-groups/locate", async (LocateInput r, Database data) =>
        {
            if (string.IsNullOrWhiteSpace(r.Address) && string.IsNullOrWhiteSpace(r.AdSite) || !string.IsNullOrWhiteSpace(r.Address) && !IPAddress.TryParse(r.Address, out _)) return Auth.Problem(400, "Enter the IP address of a computer.");
            await using var db = await data.Open();
            return Results.Ok((await ContentLocator.Find(db, [r.Address ?? ""], r.AdSite, r.PackageId)).Select(x => new { x.Id, x.Host, x.Port, x.Groups }));
        }).Needs(Permissions.SiteRead).Limited(Limit.Open);
    }

    static Task<IResult> SaveBoundaries(int? id, BoundaryGroupInput r, HttpContext c, Database data) => Guarded("A boundary group with this name already exists.", async () =>
    {
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 100) return Auth.Problem(400, "Enter a name of up to 100 characters.");
        var rows = new List<(string Kind, string Value, string? First, string? Last)>();
        foreach (var b in (r.Boundaries ?? []).Take(1000))
        {
            var value = b.Value?.Trim() ?? "";
            if (value.Length is 0 or > 100) return Auth.Problem(400, "A boundary is empty.");
            if (b.Kind == "site") { rows.Add(("site", value, null, null)); continue; }
            if (Range(value) is not { } range) return Auth.Problem(400, $"\"{value}\" is not a subnet like 192.168.1.0/24 or a range like 192.168.1.10-192.168.1.99.");
            rows.Add(("range", value, range.First, range.Last));
        }
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        var created = id is null;
        id = await db.ExecuteScalarAsync<int?>(created ? "insert into boundary_group (name, description, use_default) values (@name, @description, @UseDefault) returning id" : "update boundary_group set name = @name, description = @description, use_default = @UseDefault where id = @id returning id",
            new { id, name = r.Name.Trim(), description = r.Description?.Trim() ?? "", r.UseDefault }, tx);
        if (id is null) return Auth.Problem(404, "The group no longer exists.");
        if (rows.Count > 0 && await db.ExecuteScalarAsync<bool>("select built_in from boundary_group where id = @id", new { id }, tx)) return Auth.Problem(400, "The default group has no boundaries. It is used for every computer that is in no other group.");
        await db.ExecuteAsync("delete from boundary where group_id = @id; delete from boundary_group_dp where group_id = @id; insert into boundary_group_dp select @id, id from distribution_point where id = any(@dps)", new { id, dps = r.DpIds ?? [] }, tx);
        foreach (var b in rows) await db.ExecuteAsync("insert into boundary (group_id, kind, value, first, last) values (@id, @Kind, @Value, @First::inet, @Last::inet)", new { id, b.Kind, b.Value, b.First, b.Last }, tx);
        await c.Audit(db, created ? "Create boundary group" : "Change boundary group", "Boundary group", r.Name.Trim(), detail: $"{rows.Count} boundaries, {r.DpIds?.Length ?? 0} distribution points", tx: tx);
        await tx.CommitAsync();
        return Results.Ok(new { id });
    });
}
