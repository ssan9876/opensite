using Dapper;
using Npgsql;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

public sealed record DecisionInput(int[]? Ids, string? Decision);
/// <summary>Position 1 is the first ring. A device that is in several rings follows the first one.</summary>
public sealed record RingInput(string? Name, string? Description, int CollectionId, int? Position, bool Enabled, string[]? Kinds, bool ApprovedOnly, int DelayDays, int DeadlineDays, bool AnyTime, bool Restart, bool Quiet, int? Minutes, bool Control);

/// <summary>Works out which Windows updates a device should install, and keeps what it reports.</summary>
public static class UpdateCatalog
{
    /// <summary>When an update may be installed on a device that follows ring r, or null.</summary>
    const string Allowed = """
        case when u.decision = 'Declined' then null when u.decision in ('Approved', 'Urgent') then greatest(u.decided_at, d.needed_since)
            when not r.approved_only and not u.optional and u.kind = any(r.kinds) then greatest(u.released + make_interval(days => r.delay_days), d.needed_since) end
        """;

    public static async Task<UpdatePolicy> For(NpgsqlConnection db, int device, MaintenanceWindow[] windows, int restartMinutes)
    {
        var ring = await db.QuerySingleOrDefaultAsync<(int Id, string Name, bool AnyTime, bool Restart, bool Quiet, int Minutes, bool Control)?>("select r.id, r.name, r.any_time, r.restart, r.quiet, r.minutes, r.control from device_ring x join update_ring r on r.id = x.ring_id where x.device_id = @device", new { device });
        if (ring is not { } r) return new("", 12, [], false, false, false, 60, false, windows, restartMinutes);
        var orders = await db.QueryAsync<(Guid Id, DateTime Available, DateTime Deadline)>($"""
            select uid, at, case when urgent then at else at + make_interval(days => days) end from (
                select u.uid, {Allowed} as at, coalesce(u.decision = 'Urgent', false) as urgent, r.deadline_days as days from device_update d join update_item u on u.id = d.update_id join update_ring r on r.id = @ring where d.device_id = @device and d.state <> 'Installed') x
            where at is not null order by uid
            """, new { device, ring = r.Id });
        return new(r.Name, 12, orders.Select(o => new UpdateOrder(o.Id.ToString(), Utc(o.Available), Utc(o.Deadline))).ToArray(), r.AnyTime, r.Restart, r.Quiet, r.Minutes, r.Control, windows, restartMinutes);
    }
    static DateTimeOffset Utc(DateTime t) => new(DateTime.SpecifyKind(t, DateTimeKind.Utc));

    /// <summary>Returns whether the device should fetch its policy again, because it told the site about updates that it has no orders for.</summary>
    public static async Task<bool> Report(NpgsqlConnection db, int device, UpdateReport r)
    {
        var results = r.Results.Where(x => x is not null && Guid.TryParse(x.Id, out _) && UpdateStates.All.Contains(x.State)).DistinctBy(x => Guid.Parse(x.Id)).ToDictionary(x => Guid.Parse(x.Id));
        var needed = r.Needed.Where(x => x is not null && Guid.TryParse(x.Id, out _)).DistinctBy(x => Guid.Parse(x.Id)).ToList();
        await using var tx = await db.BeginTransactionAsync();
        await db.ExecuteAsync("""
            insert into device_update_scan (device_id, scanned_at, error, reported_at) values (@device, least(@at, now()), @error, now())
            on conflict (device_id) do update set scanned_at = coalesce(excluded.scanned_at, device_update_scan.scanned_at), error = excluded.error, reported_at = now()
            """, new { device, at = r.ScannedAt?.UtcDateTime, error = Inventory.Text(r.Error, 1000) }, tx);
        var news = false;
        foreach (var u in needed.OrderBy(u => u.Id, StringComparer.Ordinal)) // the same order everywhere, so that two reports cannot wait for each other
        {
            var uid = Guid.Parse(u.Id);
            await db.ExecuteAsync("""
                insert into update_item (uid, title, kb, kind, severity, size, released, optional) values (@uid, @title, @kb, @kind, @severity, @size, least(@released, now()), @Optional) on conflict (uid) do nothing
                """, new { uid, title = Inventory.Text(u.Title, 500), kb = Inventory.Text(u.Kb, 100), kind = UpdateKinds.All.Contains(u.Kind) ? u.Kind : UpdateKinds.Other, severity = Inventory.Text(u.Severity, 30), size = Math.Max(0, u.Size), released = u.Released.UtcDateTime, u.Optional }, tx);
            var did = results.GetValueOrDefault(uid);
            news |= await db.ExecuteScalarAsync<bool>("""
                insert into device_update as d (device_id, update_id, state, code, message) select @device, id, @state, @code, @message from update_item where uid = @uid
                on conflict (device_id, update_id) do update set state = excluded.state, code = excluded.code, message = excluded.message, changed_at = case when (d.state, d.message) is distinct from (excluded.state, excluded.message) then now() else d.changed_at end,
                    needed_since = case when d.state = 'Installed' and excluded.state <> 'Installed' then now() else d.needed_since end
                returning xmax = 0
                """, new { device, uid, state = did?.State ?? UpdateStates.Needed, code = did?.Code, message = Inventory.Text(did?.Message, 1000) }, tx);
        }
        // Windows does not offer it any more: it was installed, or something newer replaced it
        await db.ExecuteAsync("""
            update device_update d set state = 'Installed', code = null, message = '', changed_at = now() from update_item u where u.id = d.update_id and d.device_id = @device and u.uid <> all(@ids) and d.state in ('Restart needed', 'Installing');
            delete from device_update d using update_item u where u.id = d.update_id and d.device_id = @device and u.uid <> all(@ids) and d.state <> 'Installed'
            """, new { device, ids = needed.Select(u => Guid.Parse(u.Id)).ToArray() }, tx);
        await tx.CommitAsync();
        return news;
    }

    /// <summary>Forgets updates that no computer has needed for a long time. New virus definitions alone would add several every day.</summary>
    public static Task Clean(NpgsqlConnection db) => db.ExecuteAsync("""
        delete from device_update d using update_item u where u.id = d.update_id and d.state = 'Installed' and d.changed_at < now() - case when u.kind = 'definition' then interval '7 days' else interval '400 days' end;
        delete from update_item u where first_seen < now() - interval '30 days' and not exists (select 1 from device_update d where d.update_id = u.id) and (decision is null or decided_at < now() - interval '400 days')
        """);
}

public static class UpdateApi
{
    const string RingColumns = """
        r.id, r.name, r.description, r.collection_id as "collectionId", l.name as collection, r.position, r.enabled, r.kinds, r.approved_only as "approvedOnly", r.delay_days as "delayDays", r.deadline_days as "deadlineDays",
        r.any_time as "anyTime", r.restart, r.quiet, r.minutes, r.control, r.created_by as "createdBy", r.created_at as "createdAt"
        """;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/updates", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select u.id, u.uid, u.title, u.kb, u.kind, u.severity, u.size, u.released, u.optional, u.first_seen as "firstSeen", u.decision, u.decided_by as "decidedBy", u.decided_at as "decidedAt",
                    coalesce(x.needed, 0) as needed, coalesce(x.installed, 0) as installed, coalesce(x.failed, 0) as failed, coalesce(x.restart, 0) as restart
                from update_item u left join (select update_id, (count(*) filter (where state in ('Needed', 'Downloaded', 'Installing')))::int as needed, (count(*) filter (where state = 'Installed'))::int as installed,
                    (count(*) filter (where state = 'Failed'))::int as failed, (count(*) filter (where state = 'Restart needed'))::int as restart from device_update where device_in_scope(device_id, @Scope) group by 1) x on x.update_id = u.id
                where @Scope::int[] is null or x.update_id is not null order by u.released desc, u.title
                """, new { c.User().Scope });
        }).Needs(Permissions.UpdateRead).Limited(Limit.Self);

        api.MapGet("/updates/{id:int}/devices", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select d.id, d.name, x.state, x.code, x.message, x.changed_at as "changedAt" from device_update x join device d on d.id = x.device_id where x.update_id = @id and device_in_scope(d.id, @Scope) order by d.name
                """, new { id, c.User().Scope });
        }).Needs(Permissions.UpdateRead).Limited(Limit.Self);

        api.MapGet("/devices/{id:int}/updates", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            var scan = await db.QuerySingleOrDefaultAsync<(DateTime? At, string Error)?>("select scanned_at, error from device_update_scan where device_id = @id", new { id });
            return new
            {
                scannedAt = scan?.At, error = scan?.Error ?? "", ring = await db.ExecuteScalarAsync<string?>("select r.name from device_ring x join update_ring r on r.id = x.ring_id where x.device_id = @id", new { id }),
                items = await db.QueryAsync("""select u.id, u.title, u.kind, u.released, u.decision, x.state, x.code, x.message, x.changed_at as "changedAt" from device_update x join update_item u on u.id = x.update_id where x.device_id = @id order by x.state = 'Installed', u.released desc, u.title""", new { id })
            };
        }).Needs(Permissions.DeviceRead).Limited(Limit.Device);

        // A decision counts for every ring, so it is not for administrators who are limited to some computers
        api.MapPost("/updates/decide", async (DecisionInput r, HttpContext c, Database data, Notifier notifier) =>
        {
            if (r.Ids is not { Length: > 0 and <= 5000 } ids || r.Decision is not (null or "Approved" or "Urgent" or "Declined")) return Auth.Problem(400, "Choose updates and what to do with them.");
            await using var db = await data.Open();
            var titles = (await db.QueryAsync<string>("update update_item set decision = @Decision, decided_by = case when @Decision::text is null then null else @user end, decided_at = case when @Decision::text is null then null else now() end where id = any(@ids) returning title", new { ids, r.Decision, user = c.User().UserName })).ToList();
            if (titles.Count == 0) return Auth.Problem(404, "These updates no longer exist.");
            await c.Audit(db, r.Decision switch { "Approved" => "Approve update", "Urgent" => "Approve update as urgent", "Declined" => "Decline update", _ => "Leave update to the rings" }, "Windows update", string.Join(", ", titles.Take(5)) + (titles.Count > 5 ? $" and {titles.Count - 5} more" : ""));
            foreach (var d in await db.QueryAsync<int>("select distinct x.device_id from device_update x join device_ring g on g.device_id = x.device_id where x.update_id = any(@ids) and x.state <> 'Installed'", new { ids })) notifier.Wake(d);
            return Results.NoContent();
        }).Needs(Permissions.UpdateManage);

        api.MapGet("/update-rings", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync($"""
                select {RingColumns}, coalesce(x.devices, 0) as devices, coalesce(x.current, 0) as current, coalesce(x.waiting, 0) as waiting, coalesce(x.failed, 0) as failed, coalesce(x.unknown, 0) as unknown from update_ring r join collection l on l.id = r.collection_id
                    left join (select ring_id, count(*)::int as devices, (count(*) filter (where status = 'Up to date'))::int as current, (count(*) filter (where status in ('Updates needed', 'Restart needed')))::int as waiting, (count(*) filter (where status = 'Failed'))::int as failed, (count(*) filter (where status = 'Unknown'))::int as unknown
                        from ({RingDevices}) s group by 1) x on x.ring_id = r.id
                where collection_in_scope(r.collection_id, @Scope) order by r.position, r.id
                """, new { c.User().Scope });
        }).Needs(Permissions.UpdateRead).Limited(Limit.Self);

        api.MapGet("/update-rings/{id:int}/devices", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync($"select * from ({RingDevices}) s where ring_id = @id order by name", new { id, c.User().Scope });
        }).Needs(Permissions.UpdateRead).Limited(Limit.Self);

        api.MapPost("/update-rings", (RingInput r, HttpContext c, Database data, Notifier notifier) => Save(null, r, c, data, notifier)).Needs(Permissions.UpdateManage);
        api.MapPut("/update-rings/{id:int}", (int id, RingInput r, HttpContext c, Database data, Notifier notifier) => Save(id, r, c, data, notifier)).Needs(Permissions.UpdateManage);
        api.MapDelete("/update-rings/{id:int}", async (int id, HttpContext c, Database data, Notifier notifier) =>
        {
            await using var db = await data.Open();
            if (await db.QuerySingleOrDefaultAsync<(string Name, int Collection)?>("delete from update_ring where id = @id returning name, collection_id", new { id }) is not { } old) return Auth.Problem(404, "The update ring no longer exists.");
            await c.Audit(db, "Delete update ring", "Update ring", old.Name);
            await SoftwareCatalog.Wake(db, notifier, c.User().UserName, old.Collection);
            return Results.NoContent();
        }).Needs(Permissions.UpdateManage);
    }

    /// <summary>One line for each device that follows a ring. Only updates that the ring wants count against it.</summary>
    const string RingDevices = """
        select g.ring_id, d.id, d.name, s.scanned_at as "scannedAt", coalesce(s.error, '') as error, coalesce(u.waiting, 0) as waiting, coalesce(u.failed, 0) as failed, coalesce(u.installed, 0) as installed,
            case when s.scanned_at is null or s.error <> '' then 'Unknown' when u.failed > 0 then 'Failed' when u.restart > 0 then 'Restart needed' when u.waiting > 0 then 'Updates needed' else 'Up to date' end as status
        from device_ring g join device d on d.id = g.device_id and d.key_hash is not null join update_ring r on r.id = g.ring_id left join device_update_scan s on s.device_id = d.id
            left join lateral (select (count(*) filter (where x.state in ('Needed', 'Downloaded', 'Installing') and wanted))::int as waiting, (count(*) filter (where x.state = 'Failed' and wanted))::int as failed,
                (count(*) filter (where x.state = 'Restart needed'))::int as restart, (count(*) filter (where x.state = 'Installed'))::int as installed
                from (select x.state, coalesce(i.decision in ('Approved', 'Urgent') or i.decision is null and not r.approved_only and not i.optional and i.kind = any(r.kinds), false) as wanted from device_update x join update_item i on i.id = x.update_id where x.device_id = d.id) x) u on true
        where device_in_scope(d.id, @Scope)
        """;

    static async Task<IResult> Save(int? id, RingInput r, HttpContext c, Database data, Notifier notifier)
    {
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 100 || r.Description?.Length > 2000) return Auth.Problem(400, "Enter a name of up to 100 characters.");
        var kinds = (r.Kinds ?? []).Distinct().ToArray();
        if (kinds.Any(k => !UpdateKinds.All.Contains(k) || k == UpdateKinds.Other)) return Auth.Problem(400, "One of the kinds of update does not exist.");
        if (!r.ApprovedOnly && kinds.Length == 0) return Auth.Problem(400, "Choose at least one kind of update, or install only approved updates.");
        if (r.DelayDays is < 0 or > 365 || r.DeadlineDays is < 0 or > 90) return Auth.Problem(400, "Wait 0 to 365 days after the release, and give people 0 to 90 days.");
        if (r.Minutes is < 15 or > 720) return Auth.Problem(400, "Installing takes 15 to 720 minutes.");
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        await db.ExecuteAsync("lock table update_ring in share row exclusive mode", transaction: tx);
        if (await db.ExecuteScalarAsync<string?>("select name from collection where id = @CollectionId and not unknown", new { r.CollectionId }, tx) is not { } collection) return Auth.Problem(400, "Choose a collection.");
        var before = await db.ExecuteScalarAsync<int?>("select collection_id from update_ring where id = @id", new { id }, tx);
        if (id is not null && before is null) return Auth.Problem(404, "The update ring no longer exists.");
        var created = id is null;
        try
        {
            id = await db.ExecuteScalarAsync<int>(created ? """
                insert into update_ring (name, description, collection_id, position, enabled, kinds, approved_only, delay_days, deadline_days, any_time, restart, quiet, minutes, control, created_by)
                values (@name, @description, @CollectionId, 100000, @Enabled, @kinds, @ApprovedOnly, @DelayDays, @DeadlineDays, @AnyTime, @Restart, @Quiet, @minutes, @Control, @user) returning id
                """ : """
                update update_ring set name = @name, description = @description, collection_id = @CollectionId, enabled = @Enabled, kinds = @kinds, approved_only = @ApprovedOnly, delay_days = @DelayDays, deadline_days = @DeadlineDays,
                    any_time = @AnyTime, restart = @Restart, quiet = @Quiet, minutes = @minutes, control = @Control where id = @id returning id
                """, new { id, name = r.Name.Trim(), description = r.Description?.Trim() ?? "", r.CollectionId, r.Enabled, kinds, r.ApprovedOnly, r.DelayDays, r.DeadlineDays, r.AnyTime, r.Restart, r.Quiet, minutes = r.Minutes ?? 60, r.Control, user = c.User().UserName }, tx);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "An update ring with this name already exists."); }
        var order = (await db.QueryAsync<int>("select id from update_ring order by position, id", transaction: tx)).ToList();
        if (r.Position is { } place) { order.Remove(id.Value); order.Insert(Math.Clamp(place - 1, 0, order.Count), id.Value); }
        await db.ExecuteAsync("update update_ring r set position = o.n from unnest(@order) with ordinality o(id, n) where r.id = o.id", new { order }, tx);
        await c.Audit(db, created ? "Create update ring" : "Change update ring", "Update ring", r.Name.Trim(), detail: $"{collection}, {(r.ApprovedOnly ? "approved updates only" : $"{string.Join(", ", kinds)} after {r.DelayDays} days")}, deadline {r.DeadlineDays} days{(r.Enabled ? "" : ", not active")}", tx: tx);
        await tx.CommitAsync();
        await SoftwareCatalog.Wake(db, notifier, c.User().UserName, before is { } was && was != r.CollectionId ? [was, r.CollectionId] : [r.CollectionId]);
        return Results.Ok(new { id });
    }
}
