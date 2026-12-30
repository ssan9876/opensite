using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Npgsql;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

public sealed record DeviceIds(int[]? Ids);
public sealed record ActionInput(int[]? Ids, string? Type);
public sealed record BlockInput(int[]? Ids, bool Blocked);
public sealed record TokenInput(string? Name, int ValidDays, int? MaxUses, bool AllowReplace);
public sealed record ClientSettingsInput(int CheckInMinutes, int InventoryHours, int? RestartMinutes = null, int? UpgradeCollection = null);
public sealed record RuleInput(string? Kind, string? Name, int? DeviceId, int? OtherId, DeviceQuery? Query, int? UserId = null);
public sealed record CollectionInput(string? Name, string? Description, int LimitingId, RuleInput[]? Rules, bool Users = false);

public static class DeviceApi
{
    const string Status = """
        case when d.blocked then 'Blocked' when d.key_hash is null then 'No agent' when d.last_seen > now() - interval '3 minutes' then 'Online' else 'Offline' end
        """;
    const string Columns = $"""
        d.id, d.name, d.domain, {Status} as status, d.user_name as "userName", d.os_name as "osName", d.os_version as "osVersion", d.manufacturer, d.model, d.serial_number as "serialNumber",
        d.architecture, d.agent_version as "agentVersion", d.addresses, d.enrolled_at as "enrolledAt", d.last_seen as "lastSeen", d.last_inventory as "lastInventory", d.blocked, d.uid, d.macs, d.hardware_id as "hardwareId", (d.ad_guid is not null) as "inDirectory"
        """;

    public static void Map(RouteGroupBuilder api)
    {
        MapDevices(api);
        MapClientInstall(api);
        MapCollections(api);
    }

    static void MapDevices(RouteGroupBuilder api)
    {
        api.MapGet("/devices", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync($"select {Columns} from device d where device_in_scope(d.id, @Scope) order by d.name", new { c.User().Scope });
        }).Needs(Permissions.DeviceRead).Limited(Limit.Self);

        api.MapGet("/devices/{id:int}/inventory", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            var rows = (await db.QueryAsync<(string Class, string Data)>("select class, data::text from device_inventory where device_id = @id", new { id })).ToLookup(r => r.Class, r => r.Data);
            return Inventory.Catalog.Where(c => c.Id != "device").Select(c => new { c.Id, c.Label, Fields = c.Fields.Select(Describe), Rows = rows[c.Id].Select(r => JsonDocument.Parse(r).RootElement) });
        }).Needs(Permissions.DeviceRead).Limited(Limit.Device);

        api.MapGet("/devices/{id:int}/collections", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""select c.id, c.name, m.added_at as "addedAt" from collection_member m join collection c on c.id = m.collection_id where m.device_id = @id and collection_in_scope(c.id, @Scope) order by c.name""", new { id, c.User().Scope });
        }).Needs(Permissions.DeviceRead).Limited(Limit.Device);

        // The list says which passwords there are. Reading one is a separate step that goes into the audit log.
        const string own = "(case when k.device_id is null then @Scope::int[] is null else device_in_scope(k.device_id, @Scope) end)"; // what is left of a deleted device is for unlimited accounts
        api.MapGet("/recovery-keys", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync($"""select k.id, coalesce(d.name, k.device_name) as device, d.id is null as gone, k.drive, upper(k.key_id::text) as "keyId", k.saved_at as "savedAt" from recovery_key k left join device d on d.id = k.device_id where {own} order by 2, k.saved_at desc""", new { c.User().Scope });
        }).Needs(Permissions.DeviceRead).Limited(Limit.Self);
        api.MapPost("/recovery-keys/{id:int}/read", async (int id, HttpContext c, Database data, Pki pki) =>
        {
            await using var db = await data.Open();
            if (await db.QuerySingleOrDefaultAsync<(string Name, Guid Key, byte[] Box)?>($"select coalesce(d.name, k.device_name), k.key_id, k.box from recovery_key k left join device d on d.id = k.device_id where k.id = @id and {own}", new { id, c.User().Scope }) is not { } k) return Auth.Problem(404, "This recovery password does not exist any more.");
            await c.Audit(db, "Read recovery password", "Device", k.Name, detail: k.Key.ToString().ToUpperInvariant());
            return Results.Ok(new { password = pki.Unprotect(k.Box) });
        }).Needs(Permissions.DeviceKeys).Limited(Limit.Self);

        api.MapPost("/devices/actions", async (ActionInput r, HttpContext c, Database data, Notifier notifier) =>
        {
            if (r.Ids is not { Length: > 0 and <= 10000 } ids || r.Type is not (ActionTypes.Policy or ActionTypes.Inventory or ActionTypes.Updates)) return Auth.Problem(400, "Choose a device and an action.");
            await using var db = await data.Open();
            if (await c.Outside(db, ids) is { } no) return no;
            var sent = (await db.QueryAsync<int>("select id from device where id = any(@ids) and key_hash is not null and not blocked", new { ids })).ToArray();
            if (sent.Length == 0) return Auth.Problem(400, "None of these devices has an active agent.");
            // Asking again while a request is open sends that one again instead of queueing a second
            await db.ExecuteAsync("insert into device_action (device_id, type, requested_by) select unnest(@sent), @Type, @user on conflict (device_id, type) where completed_at is null do update set delivered_at = null, requested_at = now(), requested_by = excluded.requested_by",
                new { sent, r.Type, user = c.User().UserName });
            await c.Audit(db, r.Type == ActionTypes.Inventory ? "Request inventory" : r.Type == ActionTypes.Updates ? "Request search for updates" : "Request policy check", "Device", await Names(db, sent));
            foreach (var id in sent) notifier.Wake(id);
            return Results.Ok(new { sent = sent.Length });
        }).Needs(Permissions.DeviceManage).Limited(Limit.Self);

        api.MapPost("/devices/block", async (BlockInput r, HttpContext c, Database data, Notifier notifier) =>
        {
            await using var db = await data.Open();
            var ids = r.Ids ?? [];
            var names = await Names(db, ids);
            if (await c.Outside(db, ids) is { } no) return no;
            if (await db.ExecuteAsync("update device set blocked = @Blocked where id = any(@ids) and key_hash is not null", new { r.Blocked, ids }) == 0) return Auth.Problem(400, "Only devices with an agent can be blocked.");
            await c.Audit(db, r.Blocked ? "Block device" : "Unblock device", "Device", names);
            foreach (var id in ids) notifier.Wake(id);
            return Results.NoContent();
        }).Needs(Permissions.DeviceManage).Limited(Limit.Self);

        api.MapPost("/devices/delete", async (DeviceIds r, HttpContext c, Database data, Notifier notifier, CollectionEvaluator collections) =>
        {
            await using var db = await data.Open();
            var ids = r.Ids ?? [];
            var names = await Names(db, ids);
            if (await c.Outside(db, ids) is { } no) return no;
            if (await db.ExecuteAsync("delete from device where id = any(@ids)", new { ids }) == 0) return Auth.Problem(404, "The device no longer exists.");
            await c.Audit(db, "Delete device", "Device", names);
            foreach (var id in ids) notifier.Wake(id);
            collections.Signal();
            return Results.NoContent();
        }).Needs(Permissions.DeviceManage).Limited(Limit.Self);

        api.MapGet("/users", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select u.id, d.netbios_name || '\' || u.user_name as "userName", u.display_name as "displayName", u.mail, u.department, u.title, u.ou, u.groups, d.dns_name as domain, u.ad_guid as guid,
                    case when u.enabled then 'Enabled' else 'Disabled' end as status from directory_user u join directory d on d.id = u.directory_id order by 2
                """);
        }).Needs(Permissions.DeviceRead);

        api.MapGet("/inventory-classes", (bool? users) => (users == true ? Inventory.UserCatalog : Inventory.Catalog).Select(c => new { c.Id, c.Label, Fields = c.Fields.Select(Describe) })).Needs(Permissions.DeviceRead).Limited(Limit.Open);
    }

    static object Describe(InventoryField f) => new { f.Id, f.Label, Type = f.Type.ToString().ToLowerInvariant() };
    static async Task<string> Names(NpgsqlConnection db, int[] ids)
    {
        var names = (await db.QueryAsync<string>("select name from device where id = any(@ids) order by name limit 21", new { ids })).ToList();
        return names.Count > 20 ? string.Join(", ", names.Take(20)) + $" and {ids.Length - 20} more" : string.Join(", ", names);
    }

    static void MapClientInstall(RouteGroupBuilder api)
    {
        api.MapGet("/client-settings", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""select id, 'Default Client Settings' as name, check_in_minutes as "checkInMinutes", inventory_hours as "inventoryHours", restart_minutes as "restartMinutes", upgrade_collection as "upgradeCollection", (select name from collection where id = upgrade_collection and collection_in_scope(id, @Scope)) as "upgradeName" from client_settings""", new { c.User().Scope });
        }).Needs(Permissions.SiteRead).Limited(Limit.Open);

        api.MapPut("/client-settings", async (ClientSettingsInput r, HttpContext c, Database data) =>
        {
            if (r.CheckInMinutes is < 1 or > 1440) return Auth.Problem(400, "Check in every 1 to 1440 minutes.");
            if (r.InventoryHours is < 1 or > 720) return Auth.Problem(400, "Collect inventory every 1 to 720 hours.");
            if (r.RestartMinutes is < 5 or > 1440) return Auth.Problem(400, "Announce a restart 5 to 1440 minutes ahead.");
            await using var db = await data.Open();
            if (r.UpgradeCollection is not null && !await db.ExecuteScalarAsync<bool>("select exists (select 1 from collection where id = @UpgradeCollection and not users and not unknown)", r)) return Auth.Problem(400, "Choose a device collection for agent upgrades.");
            await db.ExecuteAsync("update client_settings set check_in_minutes = @CheckInMinutes, inventory_hours = @InventoryHours, restart_minutes = coalesce(@RestartMinutes, restart_minutes), upgrade_collection = @UpgradeCollection", r);
            await c.Audit(db, "Change client settings", "Client settings", "Default Client Settings", detail: $"Check-in {r.CheckInMinutes} min, inventory {r.InventoryHours} h");
            return Results.NoContent();
        }).Needs(Permissions.SiteManage);

        api.MapGet("/install-commands", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select id, name, created_by as "createdBy", created_at as "createdAt", expires_at as "expiresAt", max_uses as "maxUses", uses, allow_replace as "allowReplace",
                    case when expires_at < now() then 'Expired' when uses >= max_uses then 'Used up' else 'Active' end as status from enrollment_token where device_id is null order by id desc
                """);
        }).Needs(Permissions.DeviceRead);

        api.MapPost("/install-commands", async (TokenInput r, HttpContext c, Database data, Pki pki, Listener listener) =>
        {
            if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 100) return Auth.Problem(400, "Enter a name of up to 100 characters.");
            if (r.ValidDays is < 1 or > 365) return Auth.Problem(400, "The command can be valid for 1 to 365 days.");
            if (r.MaxUses is < 1 or > 100000) return Auth.Problem(400, "Enter a limit from 1 to 100000 computers, or leave it empty.");
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
            if (InstallCommands.Agent($"{data.Config!.HostName}:{listener.Port}", Trust.Fingerprint(pki.CaPublic), token) is not { } command) return Auth.Problem(400, "This server build does not include the agent. Build it with packaging/build.sh.");
            await using var db = await data.Open();
            var id = await db.ExecuteScalarAsync<int>("""
                insert into enrollment_token (name, token_hash, created_by, expires_at, max_uses, allow_replace) values (@name, @hash, @user, now() + make_interval(days => @ValidDays), @MaxUses, @AllowReplace) returning id
                """, new { name = r.Name.Trim(), hash = ClientApi.HashToken(token), user = c.User().UserName, r.ValidDays, r.MaxUses, r.AllowReplace });
            await c.Audit(db, "Create install command", "Install command", r.Name.Trim(), detail: $"{r.ValidDays} days, {(r.MaxUses is { } m ? $"{m} computers" : "no limit")}{(r.AllowReplace ? ", may replace devices" : "")}");
            return Results.Ok(new { id, command, token });
        }).Needs(Permissions.DeviceManage);

        api.MapDelete("/install-commands/{id:int}", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            if (await db.ExecuteScalarAsync<string?>("delete from enrollment_token where id = @id returning name", new { id }) is not { } name) return Auth.Problem(404, "The install command no longer exists.");
            await c.Audit(db, "Delete install command", "Install command", name);
            return Results.NoContent();
        }).Needs(Permissions.DeviceManage);
    }

    static void MapCollections(RouteGroupBuilder api)
    {
        api.MapGet("/collections", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select c.id, c.name, c.description, c.limiting_id as "limitingId", case when collection_in_scope(c.limiting_id, @Scope) then l.name end as "limitingName", c.built_in as "builtIn", c.unknown, c.users, c.protected, c.evaluated_at as "evaluatedAt", c.changed_at as "changedAt", c.last_error as "lastError",
                    case when c.last_error = '' then 'OK' else 'Error' end as status, case when c.users then (select count(*)::int from collection_user m where m.collection_id = c.id) else (select count(*)::int from collection_member m where m.collection_id = c.id) end as members,
                    (@Scope::int[] is not null and c.id = any(@Scope)) as "isLimit",
                    (select count(*)::int from collection_rule r where r.collection_id = c.id) as rules from collection c left join collection l on l.id = c.limiting_id where @Scope::int[] is null or c.id in (select scope_collections(@Scope)) order by c.name
                """, new { c.User().Scope });
        }).Needs(Permissions.DeviceRead).Limited(Limit.Self);

        api.MapGet("/collections/{id:int}/members", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync($"select {Columns} from device d join collection_member m on m.device_id = d.id where m.collection_id = @id order by d.name", new { id });
        }).Needs(Permissions.DeviceRead).Limited(Limit.Collection);

        api.MapGet("/collections/{id:int}/users", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select u.id, d.netbios_name || '\' || u.user_name as "userName", u.display_name as "displayName", case when u.enabled then 'Enabled' else 'Disabled' end as status,
                    (select string_agg(v.name, ', ' order by v.name) from device v where lower(v.user_name) = lower(d.netbios_name || '\' || u.user_name)) as devices
                from collection_user m join directory_user u on u.id = m.user_id join directory d on d.id = u.directory_id where m.collection_id = @id order by 2
                """, new { id });
        }).Needs(Permissions.DeviceRead);

        api.MapGet("/collections/{id:int}/rules", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return (await db.QueryAsync<(string Kind, string Name, int? DeviceId, int? OtherId, string? Query, int? UserId)>("""
                select r.kind, case when s.ok then coalesce(d.name, c.name, u.user_name, r.name) else '(outside your limit)' end, case when s.ok then r.device_id end, case when s.ok then r.other_id end, r.query::text, r.user_id from collection_rule r left join device d on d.id = r.device_id left join directory_user u on u.id = r.user_id left join collection c on c.id = r.other_id
                    cross join lateral (select (r.device_id is null or device_in_scope(r.device_id, @Scope)) and (r.other_id is null or collection_in_scope(r.other_id, @Scope)) as ok) s where r.collection_id = @id order by r.id
                """, new { id, c.User().Scope })).Select(r => new RuleInput(r.Kind, r.Name, r.DeviceId, r.OtherId, r.Query is null ? null : DeviceQuery.Parse(r.Query), r.UserId));
        }).Needs(Permissions.DeviceRead).Limited(Limit.Collection);

        api.MapPost("/collections/test-query", async (DeviceQuery q, HttpContext c, Database data, bool? users) =>
        {
            var p = new DynamicParameters();
            string sql;
            try { sql = q.ToSql(p, "q", users == true); } catch (QueryException e) { return Auth.Problem(400, e.Message); }
            await using var db = await data.Open();
            if (users == true && c.User().Scope is not null) return Auth.Problem(403, "Your account is limited to certain device collections.");
            p.Add("scope", c.User().Scope);
            var names = (await db.QueryAsync<string>(users == true ? $"select user_name from directory_user where id in ({sql}) order by user_name" : $"select name from device where id in ({sql}) and device_in_scope(id, @scope) order by name", p)).ToList();
            return Results.Ok(new { count = names.Count, names = names.Take(10) });
        }).Needs(Permissions.DeviceRead).Limited(Limit.Self);

        api.MapPost("/collections", (CollectionInput r, HttpContext c, Database data) => Save(null, r, c, data)).Needs(Permissions.DeviceManage).Limited(Limit.Self);
        api.MapPut("/collections/{id:int}", (int id, CollectionInput r, HttpContext c, Database data) => Save(id, r, c, data)).Needs(Permissions.DeviceManage).Limited(Limit.Below);

        api.MapPost("/collections/update-membership", async (Database data) =>
        {
            await using var db = await data.Open();
            await CollectionEvaluator.Run(db);
            return Results.NoContent();
        }).Needs(Permissions.DeviceManage).Limited(Limit.Open);

        api.MapPost("/collections/{id:int}/devices", async (int id, DeviceIds r, HttpContext c, Database data) =>
        {
            if (r.Ids is not { Length: > 0 and <= 10000 } ids) return Auth.Problem(400, "Choose at least one device.");
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            await CollectionEvaluator.Hold(db, tx);
            if (await db.ExecuteScalarAsync<string?>("select name from collection where id = @id and not built_in and not users", new { id }, tx) is not { } name) return Auth.Problem(400, "Devices cannot be added to this collection.");
            if (await c.Outside(db, ids, tx: tx) is { } no) return no;
            var before = await Exposure.Look(db, tx);
            await db.ExecuteAsync("insert into collection_rule (collection_id, kind, device_id) select @id, 'direct', d.id from device d where d.id = any(@ids) and not exists (select 1 from collection_rule r where r.collection_id = @id and r.device_id = d.id)", new { id, ids }, tx);
            await CollectionEvaluator.Run(db, tx);
            if (await before.Refused(c, db, tx) is { } bad) return bad;
            var outside = await db.ExecuteScalarAsync<int>("select count(*)::int from device d where d.id = any(@ids) and not exists (select 1 from collection_member m where m.collection_id = @id and m.device_id = d.id)", new { id, ids }, tx);
            await c.Audit(db, "Add devices to collection", "Collection", name, detail: await Names(db, ids), tx: tx);
            await tx.CommitAsync();
            return Results.Ok(new { outside });
        }).Needs(Permissions.DeviceManage).Limited(Limit.Below);

        api.MapDelete("/collections/{id:int}", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            if (await db.QuerySingleOrDefaultAsync<(string Name, bool BuiltIn, bool Protected)?>("select name, built_in, protected from collection where id = @id", new { id }) is not { } old) return Auth.Problem(404, "The collection no longer exists.");
            if (old.BuiltIn) return Auth.Problem(400, "Built-in collections cannot be deleted.");
            if (old.Protected && !Permissions.Has(c.User().Permissions, Permissions.OsdDeploy)) return Auth.Problem(403, "This collection protects its computers from operating system deployment. Deleting it needs the permission to deploy operating systems.");
            var limited = c.User().Scope is not null;
            var users = (await db.QueryAsync<string>("select distinct c.name from collection c left join collection_rule r on r.collection_id = c.id where c.limiting_id = @id or r.other_id = @id order by 1", new { id })).ToList();
            if (users.Count > 0) return Auth.Problem(400, limited ? "Other collections depend on this one." : $"Other collections depend on this one: {string.Join(", ", users)}.");
            var deployed = await db.ExecuteScalarAsync<int>("select count(*)::int from deployment where collection_id = @id", new { id });
            if (deployed > 0) return Auth.Problem(409, "Software is deployed to this collection. Delete its deployments first.");
            if (await db.ExecuteScalarAsync<bool>("select exists (select 1 from update_ring where collection_id = @id)", new { id })) return Auth.Problem(409, "An update ring uses this collection. Change or delete the ring first.");
            var limits = (await db.QueryAsync<string>("select u.user_name from admin_user_scope s join admin_user u on u.id = s.user_id where s.collection_id = @id union select g.name from admin_group_scope s join admin_group g on g.id = s.group_id where s.collection_id = @id order by 1", new { id })).ToList();
            if (limits.Count > 0) return Auth.Problem(409, limited ? "This collection limits what other administrative users can do." : $"This collection limits what these administrative users can do: {string.Join(", ", limits)}. Change that first.");
            await db.ExecuteAsync("delete from collection where id = @id", new { id });
            await c.Audit(db, "Delete collection", "Collection", old.Name);
            return Results.NoContent();
        }).Needs(Permissions.DeviceManage).Limited(Limit.Below);
    }

    static async Task<IResult> Save(int? id, CollectionInput r, HttpContext c, Database data)
    {
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 200) return Auth.Problem(400, "Enter a name of up to 200 characters.");
        var rules = r.Rules ?? [];
        if (rules.Length > 1000) return Auth.Problem(400, "A collection can have up to 1000 rules.");
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        await CollectionEvaluator.Hold(db, tx);
        // A collection keeps its type: the users or the devices in it would otherwise disappear at once
        var users = id is null ? r.Users : await db.ExecuteScalarAsync<bool>("select users from collection where id = @id", new { id }, tx);
        var others = rules.Where(x => x.Kind is "include" or "exclude").Select(x => x.OtherId).OfType<int>().Append(r.LimitingId).Distinct().ToArray();
        if (await db.ExecuteScalarAsync<bool>("select exists (select 1 from collection where id = any(@others) and users <> @users)", new { others, users }, tx)) return Auth.Problem(400, "A collection of users can only use other collections of users, and one of devices only those of devices.");
        if (await c.Outside(db, rules.Where(x => x.Kind == "direct").Select(x => x.DeviceId).OfType<int>(), others, tx) is { } no) return no;
        try
        {
            foreach (var x in rules)
            {
                if (x.Kind == "query") (x.Query ?? throw new QueryException("A query rule has no conditions.")).ToSql(new(), "q", users);
                else if (!(x.Kind == "direct" && (users ? x.UserId : x.DeviceId) is not null || x.Kind is "include" or "exclude" && x.OtherId is not null)) throw new QueryException("A rule is not complete.");
            }
            var before = await Exposure.Look(db, tx);
            if (id is not null)
            {
                var builtIn = await db.ExecuteScalarAsync<bool?>("select built_in from collection where id = @id", new { id }, tx);
                if (builtIn is null) return Auth.Problem(404, "The collection no longer exists.");
                if (builtIn.Value) return Auth.Problem(400, "Built-in collections cannot be changed.");
                await db.ExecuteAsync("update collection set name = @name, description = @description, limiting_id = @LimitingId where id = @id; delete from collection_rule where collection_id = @id",
                    new { id, name = r.Name.Trim(), description = r.Description?.Trim() ?? "", r.LimitingId }, tx);
            }
            else
                id = await db.ExecuteScalarAsync<int>("insert into collection (name, description, limiting_id, users) values (@name, @description, @LimitingId, @users) returning id",
                    new { users, name = r.Name.Trim(), description = r.Description?.Trim() ?? "", r.LimitingId }, tx);
            foreach (var x in rules)
                await db.ExecuteAsync("insert into collection_rule (collection_id, kind, name, device_id, user_id, other_id, query) values (@id, @Kind, @name, @device, @user, @other, @query::jsonb)", new
                {
                    id, x.Kind, name = Inventory.Text(x.Name, 200), device = x.Kind == "direct" && !users ? x.DeviceId : null, user = x.Kind == "direct" && users ? x.UserId : null, other = x.Kind is "include" or "exclude" ? x.OtherId : null,
                    query = x.Kind == "query" ? JsonSerializer.Serialize(x.Query, JsonSerializerOptions.Web) : null
                }, tx);
            await CollectionEvaluator.Run(db, tx); // also refuses circles
            if (await before.Refused(c, db, tx) is { } bad) return bad;
            await c.Audit(db, c.Request.Method == "POST" ? "Create collection" : "Change collection", "Collection", r.Name.Trim(), detail: $"{rules.Length} rules", tx: tx);
            await tx.CommitAsync();
            return Results.Ok(new { id });
        }
        catch (QueryException e) { return Auth.Problem(400, e.Message); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "A collection with this name already exists."); }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation) { return Auth.Problem(400, "A device or collection used here no longer exists."); }
    }
}

static class ExposureResult
{
    public static async Task<IResult?> Refused(this Exposure before, HttpContext c, Npgsql.NpgsqlConnection db, Npgsql.NpgsqlTransaction tx) =>
        await before.Problem(db, tx, Permissions.Has(c.User().Permissions, Permissions.OsdDeploy), c.User().Scope is not null) is { } p ? Auth.Problem(p.Status, p.Text) : null;
}
