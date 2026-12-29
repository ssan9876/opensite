using System.Text.Json;
using Dapper;
using Npgsql;
using OpenSite.Protocol;

namespace OpenSite.Server;

/// <summary>What an administrator enters for one deployment type, stored as JSON.</summary>
public sealed record TypeSettings(string Install, string? Uninstall, int TimeoutMinutes, int[] SuccessCodes, int[] RestartCodes, DetectionRule[] Detection, AppRequirements Needs, bool AsUser = false)
{
    public static TypeSettings Parse(string json) => JsonSerializer.Deserialize<TypeSettings>(json, JsonSerializerOptions.Web)!;
    public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);
}

/// <summary>Works out what each device should install, and wakes devices when that changes.</summary>
public static class SoftwareCatalog
{
    /// <summary>The application itself and everything it needs or replaces, directly or through others.</summary>
    const string Closure = """
        with recursive want(id) as (select unnest(@ids) union select x.other from want w join (select app_id, needs_id as other from app_dependency union all select app_id, old_id from app_supersede) x on x.app_id = w.id)
        """;

    public static async Task<AppDef[]> Apps(NpgsqlConnection db, int[] ids)
    {
        if (ids.Length == 0) return [];
        var apps = (await db.QueryAsync<(int Id, string Name, string Publisher, string Version, string Description)>(Closure + "select id, name, publisher, version, description from application where id in (select id from want) order by id", new { ids })).ToList();
        var all = apps.Select(a => a.Id).ToArray();
        var types = (await db.QueryAsync<(int App, int Id, string Name, string Settings, int? Package, string? Manifest, long? Size)>("""
            select t.app_id, t.id, t.name, t.settings::text, p.id, c.manifest, c.size from app_type t left join package p on p.app_type_id = t.id left join content c on c.id = p.content_id where t.app_id = any(@all) order by t.app_id, t.position
            """, new { all })).ToLookup(t => t.App);
        var needs = (await db.QueryAsync<(int App, int Needs)>("select app_id, needs_id from app_dependency where app_id = any(@all) order by 1, 2", new { all })).ToLookup(n => n.App, n => n.Needs);
        var old = (await db.QueryAsync<(int App, int Old, bool Uninstall)>("select app_id, old_id, uninstall from app_supersede where app_id = any(@all) order by 1, 2", new { all })).ToLookup(n => n.App);
        AppLink[] Replaces(int app)
        {
            var found = new Dictionary<int, bool>();
            void Add(int id) { foreach (var o in old[id]) if (o.Old != app && found.TryAdd(o.Old, o.Uninstall)) Add(o.Old); }
            Add(app);
            return found.Select(f => new AppLink(f.Key, f.Value)).ToArray();
        }
        return apps.Select(a => new AppDef(a.Id, a.Name, a.Publisher, a.Version, a.Description, types[a.Id].Select(t =>
        {
            var s = TypeSettings.Parse(t.Settings);
            return new AppType(t.Id, t.Name, t.Package is not null, t.Manifest, t.Size ?? 0, s.Install, s.Uninstall, s.TimeoutMinutes, s.SuccessCodes, s.RestartCodes, s.Detection, s.Needs, s.AsUser);
        }).ToArray(), needs[a.Id].ToArray(), Replaces(a.Id))).ToArray();
    }

    public static async Task<SoftwarePolicy> For(NpgsqlConnection db, int device)
    {
        var rows = (await db.QueryAsync<Row>("""
            select d.id, d.app_id as "App", d.program_id as "ProgramId", d.uninstall, d.required, d.available_at as "Available", d.deadline, d.any_time as "AnyTime", d.restart, d.quiet, d.run_no as "RunNo",
                case when s.state in ('Succeeded', 'Restart needed') then s.run_no else 0 end as "DoneRun", case when s.state in ('Succeeded', 'Restart needed') then s.changed_at end as "DoneAt", d.early, d.repeat_unit as "RepeatUnit", d.repeat_every as "RepeatEvery", g.name as "Program", trim(p.name || ' ' || p.version) as "Package", g.command, g.timeout_minutes as "Timeout", g.success_codes as "Success", g.restart_codes as "Restarts", c.manifest, c.size, q.name as "Sequence", q.description as "SequenceText", q.erases, q.captures
            from deployment d join collection_target m on m.collection_id = d.collection_id and m.device_id = @device left join deployment_status s on s.deployment_id = d.id and s.device_id = @device
                left join package_program g on g.id = d.program_id left join package p on p.id = g.package_id left join content c on c.id = p.content_id left join task_sequence q on q.id = d.sequence_id
            where d.enabled and (d.sequence_id is null or d.start <> 'network' and not exists (select 1 from collection_member x join collection y on y.id = x.collection_id and y.protected where x.device_id = @device)) order by d.id
            """, new { device })).ToList();
        var windows = await db.QueryAsync<(int, int, int)>("select w.days, w.start_minute, w.minutes from collection_window w join collection_member m on m.collection_id = w.collection_id where m.device_id = @device order by w.id", new { device });
        return new(await Apps(db, rows.Select(r => r.App).OfType<int>().Distinct().ToArray()), rows.Select(r => new Deployment(r.Id, r.App,
            r.ProgramId is { } id ? new(id, r.Program!, r.Package!, r.Manifest, r.Size ?? 0, r.Command!, r.Timeout!.Value, r.Success!, r.Restarts!) : null,
            r.Uninstall, r.Required, Utc(r.Available), r.Deadline is { } x ? Utc(x) : null, r.AnyTime, r.Restart, r.Quiet, r.RunNo, r.DoneRun ?? 0, r.Sequence is { } q ? new(q, r.SequenceText!, r.Erases!.Value, r.Captures!.Value) : null,
            r.RepeatUnit is { } unit ? new(unit, r.RepeatEvery!.Value) : null, r.Early, r.DoneAt is { } done ? Utc(done) : null)).ToArray(),
            windows.Select(w => new MaintenanceWindow(w.Item1, w.Item2, w.Item3)).ToArray(), await db.ExecuteScalarAsync<int>("select restart_minutes from client_settings"));
    }
    static DateTimeOffset Utc(DateTime t) => new(DateTime.SpecifyKind(t, DateTimeKind.Utc));

    sealed class Row
    {
        public int Id { get; set; } public int? App { get; set; } public int? ProgramId { get; set; } public bool Uninstall { get; set; } public bool Required { get; set; } public DateTime Available { get; set; } public DateTime? Deadline { get; set; }
        public bool AnyTime { get; set; } public bool Restart { get; set; } public bool Quiet { get; set; } public int RunNo { get; set; } public int? DoneRun { get; set; } public string? Program { get; set; } public string? Package { get; set; }
        public string? Command { get; set; } public int? Timeout { get; set; } public int[]? Success { get; set; } public int[]? Restarts { get; set; } public string? Manifest { get; set; } public long? Size { get; set; } public string? Sequence { get; set; } public string? SequenceText { get; set; } public bool? Erases { get; set; } public bool? Captures { get; set; }
        public DateTime? DoneAt { get; set; } public bool Early { get; set; } public string? RepeatUnit { get; set; } public int? RepeatEvery { get; set; }
    }

    /// <summary>The packages with this content that the device's deployments use. Usually one; two packages can hold the same files.</summary>
    public static async Task<int[]> PackagesFor(NpgsqlConnection db, int device, string manifest) => (await db.QueryAsync<int>("""
        with recursive mine as (select d.app_id, d.program_id from deployment d join collection_target m on m.collection_id = d.collection_id where m.device_id = @device and d.enabled),
            want(id) as (select app_id from mine where app_id is not null union select x.other from want w join (select app_id, needs_id as other from app_dependency union all select app_id, old_id from app_supersede) x on x.app_id = w.id)
        select p.id from package p join content c on c.id = p.content_id where c.manifest = @manifest and (p.app_type_id in (select t.id from app_type t join want w on w.id = t.app_id)
            or p.id in (select g.package_id from package_program g join mine on mine.program_id = g.id)
            or exists (select 1 from deployment d join collection_member m on m.collection_id = d.collection_id and m.device_id = @device join task_sequence q on q.id = d.sequence_id where d.enabled and d.start <> 'network' and not q.in_windows
                and (p.image_id = q.boot_image_id or p.id in (select b.package_id from boot_image_driver b where b.image_id = q.boot_image_id))))
        """, new { device, manifest })).ToArray();

    /// <summary>Tells the devices of a collection that they have a new policy. Devices that are off get it at their next check-in.</summary>
    public static async Task Wake(NpgsqlConnection db, Notifier notifier, string user, params int[] collections)
    {
        var ids = (await db.QueryAsync<int>("""
            insert into device_action (device_id, type, requested_by) select distinct d.id, 'policy', @user from device d join collection_target m on m.device_id = d.id where m.collection_id = any(@collections) and d.key_hash is not null and not d.blocked
            on conflict (device_id, type) where completed_at is null do update set delivered_at = null returning device_id
            """, new { collections, user })).ToList();
        foreach (var id in ids) notifier.Wake(id);
    }

    /// <summary>Collections whose devices receive one of these applications, also as a dependency.</summary>
    public static async Task<int[]> DeployedTo(NpgsqlConnection db, int app, NpgsqlTransaction? tx = null) => (await db.QueryAsync<int>("""
        with recursive users(id) as (select @app union select x.app_id from users u join (select app_id, needs_id as other from app_dependency union all select app_id, old_id from app_supersede) x on x.other = u.id)
        select distinct collection_id from deployment where app_id in (select id from users)
        """, new { app }, tx)).ToArray();
    /// <summary>Whether a deployed task sequence uses the application, also as a dependency, or the package. It runs what it finds at that moment.</summary>
    public static Task<bool> InSequence(NpgsqlConnection db, int? app, int? package, NpgsqlTransaction? tx = null) => db.ExecuteScalarAsync<bool>("""
        with recursive users(id) as (select @app::int union select x.app_id from users u join (select app_id, needs_id as other from app_dependency union all select app_id, old_id from app_supersede) x on x.other = u.id)
        select exists (select 1 from deployment d join task_sequence_use u on u.sequence_id = d.sequence_id where u.app_id in (select id from users) or u.package_id = @package or u.program_id in (select id from package_program where package_id = @package))
        """, new { app, package }, tx);

    /// <summary>Changing what computers already run needs the permission to deploy it.</summary>
    public static async Task<bool> MayChange(Microsoft.AspNetCore.Http.HttpContext c, NpgsqlConnection db, int? app, int? package, NpgsqlTransaction? tx = null)
    {
        var held = Api.Auth.User(c).Permissions;
        if (!Permissions.Has(held, Permissions.AppDeploy) && (app is { } a ? await DeployedTo(db, a, tx) : await PackageDeployedTo(db, package!.Value, tx)).Length > 0) return false;
        return Permissions.Has(held, Permissions.OsdDeploy) || !await InSequence(db, app, package, tx);
    }

    public static async Task<int[]> PackageDeployedTo(NpgsqlConnection db, int package, NpgsqlTransaction? tx = null) =>
        (await db.QueryAsync<int>("select distinct d.collection_id from deployment d join package_program g on g.id = d.program_id where g.package_id = @package", new { package }, tx)).ToArray();
}
