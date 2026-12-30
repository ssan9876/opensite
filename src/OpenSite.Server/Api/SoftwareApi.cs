using Dapper;
using Npgsql;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

public sealed record TypeInput(int? Id, string? Name, string? Source, string? Install, string? Uninstall, int? TimeoutMinutes, int[]? SuccessCodes, int[]? RestartCodes, DetectionRule[]? Detection, AppRequirements? Needs, bool AsUser = false);
public sealed record AppInput(string? Name, string? Publisher, string? Version, string? Description, TypeInput[]? Types, int[]? Needs, AppLink[]? Supersedes, int[]? DpIds, int[]? GroupIds);
public sealed record ProgramInput(int? Id, string? Name, string? Command, int? TimeoutMinutes, int[]? SuccessCodes, int[]? RestartCodes);
public sealed record ProgramsInput(ProgramInput[]? Programs);
public sealed record DeploymentInput(int? AppId, int? ProgramId, int CollectionId, bool Uninstall, bool Required, DateTimeOffset? AvailableAt, DateTimeOffset? Deadline, bool AnyTime, bool Restart, bool Quiet, bool? Enabled, bool Early = false, string? RepeatUnit = null, int? RepeatEvery = null);
public sealed record WindowInput(string? Name, int Days, int StartMinute, int Minutes);
public sealed record WindowsInput(WindowInput[]? Windows);

/// <summary>What a person entered is not valid. The message is shown to them.</summary>
public sealed class InputException(string message) : Exception(message);

/// <summary>Applications, programs in packages, deployments and maintenance windows.</summary>
public static class SoftwareApi
{
    public static void Map(RouteGroupBuilder api)
    {
        MapApplications(api);
        MapPrograms(api);
        MapDeployments(api);

        api.MapGet("/collections/{id:int}/windows", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""select id, name, days, start_minute as "startMinute", minutes from collection_window where collection_id = @id order by id""", new { id });
        }).Needs(Permissions.DeviceRead).Limited(Limit.Collection);

        api.MapPut("/collections/{id:int}/windows", async (int id, WindowsInput r, HttpContext c, Database data, Notifier notifier) =>
        {
            var list = r.Windows ?? [];
            if (list.Length > 50) return Auth.Problem(400, "A collection can have up to 50 maintenance windows.");
            foreach (var w in list)
                if (string.IsNullOrWhiteSpace(w.Name) || w.Name.Length > 100 || w.Days is < 1 or > 127 || w.StartMinute is < 0 or > 1439 || w.Minutes is < 15 or > 1440) return Auth.Problem(400, "Give each window a name, at least one day, and a length of 15 minutes to 24 hours.");
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            if (await db.ExecuteScalarAsync<string?>("select name from collection where id = @id and not users for update", new { id }, tx) is not { } name) return Auth.Problem(404, "The collection no longer exists.");
            await db.ExecuteAsync("delete from collection_window where collection_id = @id", new { id }, tx);
            foreach (var w in list) await db.ExecuteAsync("insert into collection_window (collection_id, name, days, start_minute, minutes) values (@id, @name, @Days, @StartMinute, @Minutes)", new { id, name = w.Name!.Trim(), w.Days, w.StartMinute, w.Minutes }, tx);
            await c.Audit(db, "Change maintenance windows", "Collection", name, detail: $"{list.Length} windows", tx: tx);
            await tx.CommitAsync();
            await SoftwareCatalog.Wake(db, notifier, c.User().UserName, id);
            return Results.NoContent();
        }).Needs(Permissions.DeviceManage).Limited(Limit.Below);
    }

    static int Timeout(int? minutes) => minutes is null or >= 1 and <= 720 ? minutes ?? 60 : throw new InputException("The longest run time must be 1 to 720 minutes.");
    static int[] Codes(int[]? codes, params int[] normal) => codes is { Length: > 50 } ? throw new InputException("There are too many exit codes.") : codes ?? normal;
    static string Command(string? c, string what) => string.IsNullOrWhiteSpace(c) || c.Length > 4000 || c.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0 ? throw new InputException($"Enter {what}: one line of up to 4000 characters.") : c.Trim();

    public static void CheckRule(DetectionRule d, string name, bool user = false)
    {
        if (string.IsNullOrWhiteSpace(d.Path) || d.Path.Length > 20000) throw new InputException($"{name}: a detection rule is not complete.");
        if (d.Kind is not ("file" or "registry" or "msi" or "script") || d.Test is not ("exists" or "equals" or "version")) throw new InputException($"{name}: a detection rule has an unknown type.");
        if (d.Test == "equals" && (d.Kind != "registry" || d.Value is null) || d.Test == "version" && (d.Kind == "script" || !System.Text.RegularExpressions.Regex.IsMatch(d.Value ?? "", @"^\d{1,9}(\.\d{1,9}){0,3}$"))) throw new InputException($"{name}: enter the value to compare with. Versions look like 1.2.3.4.");
        if (d.Kind == "msi" && !Guid.TryParseExact(d.Path, "B", out _)) throw new InputException($"{name}: a product code looks like {{12345678-1234-1234-1234-123456789ABC}}.");
        if (d.Kind == "registry" && !System.Text.RegularExpressions.Regex.IsMatch(d.Path, user ? @"^HK(LM|CR|U|CU)\\.+" : @"^HK(LM|CR|U)\\.+")) throw new InputException($"{name}: a registry key must start with HKLM\\, HKCR\\ or HKU\\{(user ? " or HKCU\\" : ". HKCU\\ only works for an application that installs as the signed-in user")}.");
    }

    static TypeSettings Check(TypeInput t)
    {
        if (string.IsNullOrWhiteSpace(t.Name) || t.Name.Length > 200) throw new InputException("Each deployment type needs a name of up to 200 characters.");
        if (t.Detection is not { Length: > 0 and <= 20 } rules) throw new InputException($"{t.Name}: add 1 to 20 detection rules. Without one, the agent cannot tell whether the application is installed.");
        foreach (var d in rules) CheckRule(d, t.Name, t.AsUser);
        var n = t.Needs ?? new(null, null, null, null, null);
        if (n.Architectures?.Any(a => a is not ("x64" or "Arm64")) == true || n.Edition is not (null or "" or "workstation" or "server") || n.MinBuild < 0 || n.MinMemoryMb < 0 || n.MinDiskMb < 0) throw new InputException($"{t.Name}: a requirement is not valid.");
        return new(Command(t.Install, $"the installation command of {t.Name}"), string.IsNullOrWhiteSpace(t.Uninstall) ? null : Command(t.Uninstall, "the uninstall command"), Timeout(t.TimeoutMinutes), Codes(t.SuccessCodes, 0, 1707), Codes(t.RestartCodes, 3010, 1641), rules,
            n with { Architectures = n.Architectures is { Length: > 0 } a2 ? a2 : null, Edition = string.IsNullOrEmpty(n.Edition) ? null : n.Edition }, t.AsUser);
    }

    static void MapApplications(RouteGroupBuilder api)
    {
        api.MapGet("/applications", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select a.id, a.name, a.publisher, a.version, a.description, a.revision, a.created_by as "createdBy", a.created_at as "createdAt", a.changed_at as "changedAt",
                    (select count(*)::int from app_type where app_id = a.id) as types, (select count(*)::int from deployment where app_id = a.id and collection_in_scope(collection_id, @Scope)) as deployments,
                    case when x.failed > 0 then 'Failed' when x.pending > 0 then 'Processing' else 'Ready' end as status, coalesce(x.error, '') as error, coalesce(x.size, 0) as size, coalesce(x.packages, 0) as packages,
                    coalesce(s.targets, 0) as targets, coalesce(s.complete, 0) as complete, coalesce(s.failed, 0) as failed
                from application a
                    left join lateral (select count(*)::int as packages, count(*) filter (where p.state = 'Failed') as failed, count(*) filter (where p.state in ('Pending', 'Processing')) as pending, sum(c.size)::bigint as size, string_agg(nullif(p.error, ''), ' ') as error
                        from app_type t join package p on p.app_type_id = t.id left join content c on c.id = p.content_id where t.app_id = a.id) x on true
                    left join lateral (select count(*)::int as targets, (count(*) filter (where q.state in ('Complete', 'Validating')))::int as complete, (count(*) filter (where q.state = 'Failed'))::int as failed
                        from package_status q join package p on p.id = q.package_id join app_type t on t.id = p.app_type_id where t.app_id = a.id) s on true
                order by a.name, a.version
                """, new { c.User().Scope });
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        api.MapGet("/applications/{id:int}", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            if (await db.QuerySingleOrDefaultAsync<(string Name, string Publisher, string Version, string Description)?>("select name, publisher, version, description from application where id = @id", new { id }) is not { } a) return Auth.Problem(404, "The application no longer exists.");
            var types = await db.QueryAsync<(int Id, string Name, string Settings, string? Source, int? Package, string? State, string? Error)>("select t.id, t.name, t.settings::text, p.source, p.id, p.state, p.error from app_type t left join package p on p.app_type_id = t.id where t.app_id = @id order by t.position", new { id });
            return Results.Ok(new
            {
                id, a.Name, a.Publisher, a.Version, a.Description,
                types = types.Select(t => { var s = TypeSettings.Parse(t.Settings); return new { t.Id, t.Name, t.Source, packageId = t.Package, state = t.State, t.Error, s.Install, s.Uninstall, s.TimeoutMinutes, s.SuccessCodes, s.RestartCodes, s.Detection, s.Needs, s.AsUser }; }),
                needs = await db.QueryAsync<int>("select needs_id from app_dependency where app_id = @id", new { id }),
                supersedes = await db.QueryAsync("select old_id as app, uninstall from app_supersede where app_id = @id", new { id }),
                usedBy = await db.QueryAsync<string>("select trim(a.name || ' ' || a.version) from application a where exists (select 1 from app_dependency d where d.app_id = a.id and d.needs_id = @id) or exists (select 1 from app_supersede s where s.app_id = a.id and s.old_id = @id) order by 1", new { id })
            });
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        api.MapPost("/applications", (AppInput r, HttpContext c, Database data, ContentLibrary library, Notifier notifier, DpNotifier dps) => Save(null, r, c, data, library, notifier, dps)).Needs(Permissions.AppManage);
        api.MapPut("/applications/{id:int}", (int id, AppInput r, HttpContext c, Database data, ContentLibrary library, Notifier notifier, DpNotifier dps) => Save(id, r, c, data, library, notifier, dps)).Needs(Permissions.AppManage);

        api.MapPost("/applications/{id:int}/update", async (int id, HttpContext c, Database data, ContentLibrary library) =>
        {
            await using var db = await data.Open();
            if (!await SoftwareCatalog.MayChange(c, db, id, null)) return NotAllowed();
            var n = await db.ExecuteAsync("update package p set state = 'Pending', error = '' from app_type t where t.id = p.app_type_id and t.app_id = @id", new { id });
            if (n == 0) return Auth.Problem(400, "This application has no files.");
            await c.Audit(db, "Update content", "Application", await Name(db, id));
            library.Signal();
            return Results.NoContent();
        }).Needs(Permissions.AppManage);

        api.MapDelete("/applications/{id:int}", async (int id, HttpContext c, Database data, ContentLibrary library, DpNotifier dps) =>
        {
            await using var db = await data.Open();
            var name = await Name(db, id);
            var on = (await db.QueryAsync<int>("select distinct t.dp_id from package_target t join package p on p.id = t.package_id join app_type a on a.id = p.app_type_id where a.app_id = @id", new { id })).ToList();
            try { if (await db.ExecuteAsync("delete from application where id = @id", new { id }) == 0) return Auth.Problem(404, "The application no longer exists."); }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation) { return Auth.Problem(409, "This application is deployed, a task sequence uses it, or another application depends on it or replaces it. Remove that first."); }
            await c.Audit(db, "Delete application", "Application", name);
            library.Signal(clean: true);
            foreach (var d in on) dps.Wake(d);
            return Results.NoContent();
        }).Needs(Permissions.AppManage);

        api.MapGet("/applications/{id:int}/targets", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return new
            {
                dpIds = await db.QueryAsync<int>("select distinct x.dp_id from package_dp x join package p on p.id = x.package_id join app_type t on t.id = p.app_type_id where t.app_id = @id", new { id }),
                groupIds = await db.QueryAsync<int>("select distinct x.group_id from package_dp_group x join package p on p.id = x.package_id join app_type t on t.id = p.app_type_id where t.app_id = @id", new { id })
            };
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        api.MapPut("/applications/{id:int}/targets", async (int id, TargetsInput r, HttpContext c, Database data, DpNotifier dps) =>
        {
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            const string on = "select distinct t.dp_id from package_target t join package p on p.id = t.package_id join app_type a on a.id = p.app_type_id where a.app_id = @id";
            var packages = (await db.QueryAsync<int>("select p.id from package p join app_type t on t.id = p.app_type_id where t.app_id = @id for update of p", new { id }, tx)).ToList();
            if (packages.Count == 0) return Auth.Problem(400, "This application has no files to distribute.");
            var before = (await db.QueryAsync<int>(on, new { id }, tx)).ToHashSet();
            foreach (var p in packages) await ContentApi.SetTargets(db, tx, p, r.DpIds, r.GroupIds);
            var after = (await db.QueryAsync<int>(on, new { id }, tx)).ToHashSet();
            await db.ExecuteAsync("delete from dp_content s where package_id = any(@packages) and not exists (select 1 from package_target t where t.package_id = s.package_id and t.dp_id = s.dp_id)", new { packages }, tx);
            await c.Audit(db, "Distribute content", "Application", await Name(db, id, tx), detail: $"{after.Count} distribution points, {after.Except(before).Count()} added, {before.Except(after).Count()} removed", tx: tx);
            await tx.CommitAsync();
            foreach (var d in before.Union(after)) dps.Wake(d);
            return Results.NoContent();
        }).Needs(Permissions.ContentManage);

        api.MapGet("/applications/{id:int}/status", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select s.package_id * 100000::bigint + d.id as id, y.host_name || case when (select count(*) from app_type where app_id = @id) > 1 then ' (' || t.name || ')' else '' end as name, s.state, s.done_bytes as "doneBytes", s.size, s.message, s.changed_at as "changedAt", s.validated_at as "validatedAt"
                from package_status s join package p on p.id = s.package_id join app_type t on t.id = p.app_type_id join distribution_point d on d.id = s.dp_id join site_system y on y.id = d.system_id where t.app_id = @id order by 2
                """, new { id });
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        // Name, version and product code out of an .msi, to fill in the form
        api.MapGet("/sources/msi", async (string path, Database data, ContentLibrary library) =>
        {
            await using var db = await data.Open();
            try
            {
                var file = new FileInfo(path);
                await library.Folder(db, file.DirectoryName ?? "");
                if (file.LinkTarget is not null) return Auth.Problem(400, "Links are not followed in package sources.");
                await using var s = file.OpenRead();
                var p = Msi.Properties(s);
                string? Of(string key) => p.GetValueOrDefault(key);
                return Results.Ok(new { file = file.Name, name = Of("ProductName"), version = Of("ProductVersion"), publisher = Of("Manufacturer"), productCode = Of("ProductCode") });
            }
            catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return Auth.Problem(400, e.Message); }
        }).Needs(Permissions.AppManage);
    }

    static bool MayDeploy(HttpContext c) => Permissions.Has(c.User().Permissions, Permissions.AppDeploy);
    static IResult NotAllowed() => Auth.Problem(403, "This is deployed to computers, so changing it needs the permission to deploy software.");
    static async Task<string> Name(NpgsqlConnection db, int app, NpgsqlTransaction? tx = null) => await db.ExecuteScalarAsync<string?>("select trim(name || ' ' || version) from application where id = @app", new { app }, tx) ?? "";

    static async Task<IResult> Save(int? id, AppInput r, HttpContext c, Database data, ContentLibrary library, Notifier notifier, DpNotifier dps)
    {
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 200) return Auth.Problem(400, "Enter a name of up to 200 characters.");
        if (r.Publisher?.Length > 200 || r.Version?.Length > 60 || r.Description?.Length > 2000) return Auth.Problem(400, "A field is too long.");
        if (r.Types is not { Length: > 0 and <= 20 } types) return Auth.Problem(400, "Add at least one deployment type.");
        var send = id is null && (r.DpIds is { Length: > 0 } || r.GroupIds is { Length: > 0 });
        if (send && !Permissions.Has(c.User().Permissions, Permissions.ContentManage)) return Auth.Problem(403, "You do not have permission to distribute content.");
        var app = new { name = r.Name.Trim(), publisher = r.Publisher?.Trim() ?? "", version = r.Version?.Trim() ?? "", description = r.Description?.Trim() ?? "", user = c.User().UserName };
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        try
        {
            await db.ExecuteAsync("lock table app_dependency, app_supersede in share row exclusive mode", transaction: tx); // so that two changes cannot make a circle together
            var created = id is null;
            if (id is { } existing)
            {
                if (!await SoftwareCatalog.MayChange(c, db, existing, null, tx)) return NotAllowed();
                if (await db.ExecuteAsync("update application set name = @name, publisher = @publisher, version = @version, description = @description, revision = revision + 1, changed_at = now() where id = @id", new { id, app.name, app.publisher, app.version, app.description }, tx) == 0) return Auth.Problem(404, "The application no longer exists.");
            }
            else id = await db.ExecuteScalarAsync<int>("insert into application (name, publisher, version, description, created_by) values (@name, @publisher, @version, @description, @user) returning id", app, tx);

            var old = (await db.QueryAsync<(int Type, int? Package, string? Source)>("select t.id, p.id, p.source from app_type t left join package p on p.app_type_id = t.id where t.app_id = @id", new { id }, tx)).ToDictionary(t => t.Type);
            var gone = old.Keys.Except(types.Select(t => t.Id).OfType<int>()).ToArray();
            var sample = old.Values.Select(o => o.Package).OfType<int>().Cast<int?>().FirstOrDefault(); // new types go where the others already are
            var sampleDps = created ? r.DpIds : (await db.QueryAsync<int>("select dp_id from package_dp where package_id = @sample", new { sample }, tx)).ToArray();
            var sampleGroups = created ? r.GroupIds : (await db.QueryAsync<int>("select group_id from package_dp_group where package_id = @sample", new { sample }, tx)).ToArray();
            var position = 0;
            var seen = new HashSet<int>();
            foreach (var t in types)
            {
                var settings = Check(t).ToJson();
                if (t.Id is { } was && (!old.ContainsKey(was) || !seen.Add(was))) throw new InputException("A deployment type no longer exists. Open the application again.");
                var type = await db.ExecuteScalarAsync<int>(t.Id is null ? "insert into app_type (app_id, position, name, settings) values (@id, @position, @name, @settings::jsonb) returning id" : "update app_type set position = @position, name = @name, settings = @settings::jsonb where id = @type returning id",
                    new { id, position = position++, name = t.Name!.Trim(), settings, type = t.Id }, tx);
                var before = t.Id is { } k ? old[k] : default;
                var label = types.Length > 1 ? $"{app.name} ({t.Name.Trim()})" : app.name;
                if (string.IsNullOrWhiteSpace(t.Source)) { if (before.Package is not null) await db.ExecuteAsync("delete from package where id = @Package", new { before.Package }, tx); continue; }
                var source = Path.GetFullPath(t.Source);
                if (source != before.Source) await library.Folder(db, t.Source); // a source that is gone must not block other changes
                if (before.Package is not null) await db.ExecuteAsync("update package set name = @label, manufacturer = @publisher, version = @version, state = case when source <> @source then 'Pending' else state end, source = @source where id = @Package", new { before.Package, label, app.publisher, app.version, source }, tx);
                else
                {
                    var package = await db.ExecuteScalarAsync<int>("insert into package (name, manufacturer, version, source, created_by, app_type_id) values (@label, @publisher, @version, @source, @user, @type) returning id", new { label, app.publisher, app.version, source, app.user, type }, tx);
                    await ContentApi.SetTargets(db, tx, package, sampleDps, sampleGroups);
                }
            }
            await db.ExecuteAsync("delete from app_type where id = any(@gone); delete from app_dependency where app_id = @id; delete from app_supersede where app_id = @id", new { gone, id }, tx);
            await db.ExecuteAsync("insert into app_dependency select @id, unnest(@needs)", new { id, needs = (r.Needs ?? []).Distinct().ToArray() }, tx);
            foreach (var s in (r.Supersedes ?? []).DistinctBy(s => s.App)) await db.ExecuteAsync("insert into app_supersede values (@id, @App, @Uninstall)", new { id, s.App, s.Uninstall }, tx);
            if (await db.ExecuteScalarAsync<bool>("""
                with recursive need(id) as (select needs_id from app_dependency where app_id = @id union select d.needs_id from need n join app_dependency d on d.app_id = n.id),
                    old(id) as (select old_id from app_supersede where app_id = @id union select s.old_id from old o join app_supersede s on s.app_id = o.id)
                select exists (select 1 from need where id = @id) or exists (select 1 from old where id = @id) or exists (select 1 from need join old using (id))
                """, new { id }, tx)) throw new InputException("Applications cannot depend on or replace each other in a circle, and an application cannot need one that it replaces.");
            await c.Audit(db, created ? "Create application" : "Change application", "Application", $"{app.name} {app.version}".Trim(), detail: $"{types.Length} deployment types", tx: tx);
            await tx.CommitAsync();
        }
        catch (Exception e) when (e is InputException or ContentException) { return Auth.Problem(400, e.Message); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "An application with this name and version already exists."); }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation or PostgresErrorCodes.CheckViolation) { return Auth.Problem(400, "Choose other, existing applications as dependencies or replacements."); }
        library.Signal(clean: true);
        foreach (var d in await db.QueryAsync<int>("select id from distribution_point where not built_in")) dps.Wake(d);
        await SoftwareCatalog.Wake(db, notifier, app.user, await SoftwareCatalog.DeployedTo(db, id.Value));
        return Results.Ok(new { id });
    }

    static void MapPrograms(RouteGroupBuilder api)
    {
        api.MapGet("/programs", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("select g.id, g.name, trim(p.name || ' ' || p.version) as package from package_program g join package p on p.id = g.package_id order by 3, 2");
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        api.MapGet("/packages/{id:int}/programs", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""select id, name, command, timeout_minutes as "timeoutMinutes", success_codes as "successCodes", restart_codes as "restartCodes", (select count(*)::int from deployment where program_id = g.id and collection_in_scope(collection_id, @Scope)) as deployments from package_program g where package_id = @id order by name""", new { id, c.User().Scope });
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        api.MapPut("/packages/{id:int}/programs", async (int id, ProgramsInput r, HttpContext c, Database data, Notifier notifier) =>
        {
            var list = r.Programs ?? [];
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            if (await db.ExecuteScalarAsync<string?>("select name from package where id = @id and app_type_id is null and image_id is null and not is_driver for update", new { id }, tx) is not { } name) return Auth.Problem(404, "The package no longer exists.");
            var used = await SoftwareCatalog.PackageDeployedTo(db, id, tx);
            if (!await SoftwareCatalog.MayChange(c, db, null, id, tx)) return NotAllowed();
            try
            {
                if (list.Length > 50) throw new InputException("A package can have up to 50 programs.");
                await db.ExecuteAsync("delete from package_program where package_id = @id and id <> all(@keep)", new { id, keep = list.Select(p => p.Id).OfType<int>().ToArray() }, tx);
                foreach (var p in list)
                {
                    if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 200) throw new InputException("Each program needs a name of up to 200 characters.");
                    var n = await db.ExecuteAsync(p.Id is null ? "insert into package_program (package_id, name, command, timeout_minutes, success_codes, restart_codes) values (@id, @name, @command, @timeout, @success, @restart)"
                        : "update package_program set name = @name, command = @command, timeout_minutes = @timeout, success_codes = @success, restart_codes = @restart where id = @program and package_id = @id",
                        new { id, program = p.Id, name = p.Name.Trim(), command = Command(p.Command, $"the command of {p.Name}"), timeout = Timeout(p.TimeoutMinutes), success = Codes(p.SuccessCodes, 0), restart = Codes(p.RestartCodes, 3010, 1641) }, tx);
                    if (n == 0) throw new InputException("A program no longer exists. Open the package again.");
                }
            }
            catch (InputException e) { return Auth.Problem(400, e.Message); }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "Two programs have the same name."); }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation) { return Auth.Problem(409, "A program that is deployed or used in a task sequence cannot be removed."); }
            await c.Audit(db, "Change programs", "Package", name, detail: string.Join("; ", list.Select(p => p.Name)), tx: tx);
            await tx.CommitAsync();
            await SoftwareCatalog.Wake(db, notifier, c.User().UserName, used);
            return Results.NoContent();
        }).Needs(Permissions.AppManage);
    }

    // "Unknown" means that the device has not reported anything for the current run
    const string Groups = """
        count(*)::int as devices, (count(*) filter (where s.state = 'Succeeded'))::int as success, (count(*) filter (where s.state in ('Downloading', 'Running', 'Waiting', 'Restart needed')))::int as progress,
            (count(*) filter (where s.state = 'Failed'))::int as failed, (count(*) filter (where s.state in ('Requirements not met', 'Skipped')))::int as other, (count(*) filter (where s.state = 'Available'))::int as offered, (count(*) filter (where s.state is null))::int as unknown
        """;
    const string Columns = """
        d.id, d.app_id as "appId", d.program_id as "programId", d.collection_id as "collectionId", coalesce(trim(a.name || ' ' || a.version), q.name, trim(p.name || ' ' || p.version) || ': ' || g.name) as name, d.sequence_id as "sequenceId", d.start, q.erases, q.in_windows as "inWindows", q.captures, l.unknown, l.users, l.name as collection, d.uninstall, d.required,
        d.available_at as "availableAt", d.deadline, d.any_time as "anyTime", d.restart, d.quiet, d.early, d.repeat_unit as "repeatUnit", d.repeat_every as "repeatEvery", d.enabled, d.run_no as "runNo", d.created_by as "createdBy", d.created_at as "createdAt"
        """;
    const string From = "from deployment d join collection l on l.id = d.collection_id left join application a on a.id = d.app_id left join package_program g on g.id = d.program_id left join package p on p.id = g.package_id left join task_sequence q on q.id = d.sequence_id";

    static void MapDeployments(RouteGroupBuilder api)
    {
        api.MapGet("/deployments", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync($"select {Columns}, x.* {From} left join lateral (select {Groups} from (select device_id from collection_target where collection_id = d.collection_id union select device_id from deployment_status where deployment_id = d.id and (l.unknown or l.users)) m left join deployment_status s on s.deployment_id = d.id and s.device_id = m.device_id and s.run_no = d.run_no) x on true where @Scope::int[] is null or d.collection_id in (select scope_collections(@Scope)) order by d.id desc", new { c.User().Scope });
        }).Needs(Permissions.MonitoringRead).Limited(Limit.Self);

        api.MapGet("/deployments/{id:int}/devices", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select v.id, v.name, coalesce(s.state, case when v.key_hash is null and d.sequence_id is null then 'No agent' else 'Unknown' end) as state, s.code, coalesce(s.message, '') as message, s.changed_at as "changedAt" from deployment d join collection l on l.id = d.collection_id join lateral (select device_id from collection_target where collection_id = d.collection_id union select device_id from deployment_status where deployment_id = d.id and (l.unknown or l.users)) m on true join device v on v.id = m.device_id
                    left join deployment_status s on s.deployment_id = d.id and s.device_id = v.id and s.run_no = d.run_no where d.id = @id order by v.name limit 5000
                """, new { id });
        }).Needs(Permissions.MonitoringRead).Limited(Limit.Deployment);

        api.MapGet("/devices/{id:int}/deployments", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync($"""
                select {Columns}, coalesce(s.state, 'Unknown') as state, s.code, coalesce(s.message, '') as message, s.changed_at as "changedAt" {From} join collection_target m on m.collection_id = d.collection_id and m.device_id = @id
                    left join deployment_status s on s.deployment_id = d.id and s.device_id = @id and s.run_no = d.run_no where d.enabled and collection_in_scope(d.collection_id, @Scope) order by name
                """, new { id, c.User().Scope });
        }).Needs(Permissions.DeviceRead).Limited(Limit.Device);

        api.MapPost("/deployments", (DeploymentInput r, HttpContext c, Database data, Notifier notifier) => SaveDeployment(null, r, c, data, notifier)).Needs(Permissions.AppDeploy).Limited(Limit.Self);
        api.MapPut("/deployments/{id:int}", (int id, DeploymentInput r, HttpContext c, Database data, Notifier notifier) => SaveDeployment(id, r, c, data, notifier)).Needs(Permissions.AppDeploy).Limited(Limit.Deployment);

        api.MapPost("/deployments/{id:int}/run-again", async (int id, HttpContext c, Database data, Notifier notifier) =>
        {
            await using var db = await data.Open();
            if (await db.ExecuteScalarAsync<int?>("update deployment set run_no = run_no + 1 where id = @id and sequence_id is null returning collection_id", new { id }) is not { } collection) return Auth.Problem(404, "The deployment no longer exists.");
            await c.Audit(db, "Run deployment again", "Deployment", await Describe(db, id));
            await SoftwareCatalog.Wake(db, notifier, c.User().UserName, collection);
            return Results.NoContent();
        }).Needs(Permissions.AppDeploy).Limited(Limit.Deployment);

        api.MapDelete("/deployments/{id:int}", async (int id, HttpContext c, Database data, Notifier notifier) =>
        {
            await using var db = await data.Open();
            var name = await Describe(db, id);
            if (await db.ExecuteScalarAsync<int?>("delete from deployment where id = @id and sequence_id is null returning collection_id", new { id }) is not { } collection) return Auth.Problem(404, "The deployment no longer exists.");
            await c.Audit(db, "Delete deployment", "Deployment", name);
            await SoftwareCatalog.Wake(db, notifier, c.User().UserName, collection);
            return Results.NoContent();
        }).Needs(Permissions.AppDeploy).Limited(Limit.Deployment);
    }

    static async Task<string> Describe(NpgsqlConnection db, int id) => await db.ExecuteScalarAsync<string?>($"select coalesce(trim(a.name || ' ' || a.version), q.name, trim(p.name || ' ' || p.version) || ': ' || g.name) || ' to ' || l.name {From} where d.id = @id", new { id }) ?? "";

    static async Task<IResult> SaveDeployment(int? id, DeploymentInput r, HttpContext c, Database data, Notifier notifier)
    {
        if (id is null && r.AppId is null == r.ProgramId is null) return Auth.Problem(400, "Choose an application or a program.");
        if (r.Uninstall && !r.Required) return Auth.Problem(400, "An uninstall deployment must be required.");
        var available = (r.AvailableAt ?? DateTimeOffset.UtcNow).UtcDateTime;
        if (r.Required && r.Deadline is null) return Auth.Problem(400, "A required deployment needs a deadline.");
        var deadline = r.Required ? r.Deadline!.Value.UtcDateTime : (DateTime?)null;
        if (deadline < available) return Auth.Problem(400, "The deadline cannot be before the time it becomes available.");
        if (r.RepeatUnit is not null && (r.RepeatUnit is not ("days" or "weeks" or "months") || r.RepeatEvery is not (>= 1 and <= 365))) return Auth.Problem(400, "Repeat every 1 to 365 days, weeks or months.");
        if (r.RepeatUnit is not null && !r.Required) return Auth.Problem(400, "Only a required deployment can repeat.");
        await using var db = await data.Open();
        if (r.RepeatUnit is not null && (r.AppId is not null || id is not null && await db.ExecuteScalarAsync<bool>("select program_id is null from deployment where id = @id", new { id }))) return Auth.Problem(400, "Only programs of packages can repeat. A required application is checked regularly and installed again if it is missing.");
        if (id is null && await c.Outside(db, collections: [r.CollectionId]) is { } no) return no;
        if (r.Uninstall)
        {
            var app = r.AppId ?? await db.ExecuteScalarAsync<int?>("select app_id from deployment where id = @id", new { id });
            if (app is null) return Auth.Problem(400, "Only applications can be uninstalled.");
            if (!await db.ExecuteScalarAsync<bool>("select exists (select 1 from app_type where app_id = @app and settings->>'uninstall' is not null)", new { app })) return Auth.Problem(400, "This application has no uninstall command.");
        }
        var created = id is null;
        try
        {
            // What is deployed and where stays fixed, so that a slip in an old deployment cannot hit other computers
            id = await db.ExecuteScalarAsync<int?>(created ? """
                insert into deployment (app_id, program_id, collection_id, uninstall, required, available_at, deadline, any_time, restart, quiet, enabled, early, repeat_unit, repeat_every, created_by) values (@AppId, @ProgramId, @CollectionId, @Uninstall, @Required, @available, @deadline, @AnyTime, @Restart, @Quiet, @enabled, @early, @unit, @every, @user) returning id
                """ : "update deployment set required = @Required, available_at = @available, deadline = @deadline, any_time = @AnyTime, restart = @Restart, quiet = @Quiet, enabled = @enabled, early = @early, repeat_unit = @unit, repeat_every = @every where id = @id and uninstall = @Uninstall and sequence_id is null returning id",
                new { id, r.AppId, r.ProgramId, r.CollectionId, r.Uninstall, r.Required, available, deadline, r.AnyTime, r.Restart, r.Quiet, enabled = r.Enabled ?? true, early = r.Required && r.Early, unit = r.RepeatUnit, every = r.RepeatUnit is null ? null : r.RepeatEvery, user = c.User().UserName });
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "This is already deployed to that collection. Change or delete the existing deployment."); }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation) { return Auth.Problem(400, "The application, program or collection no longer exists."); }
        if (id is not { } saved) return Auth.Problem(404, "The deployment no longer exists.");
        var info = await db.QuerySingleAsync<(int Collection, int Devices)>("select collection_id, (select count(*)::int from collection_target m where m.collection_id = d.collection_id) from deployment d where id = @saved", new { saved });
        await c.Audit(db, created ? "Create deployment" : "Change deployment", "Deployment", await Describe(db, saved), detail: $"{(r.Uninstall ? "Uninstall" : "Install")}, {(r.Required ? $"required by {deadline:u}" : "available")}, {info.Devices} devices");
        await SoftwareCatalog.Wake(db, notifier, c.User().UserName, info.Collection);
        return Results.Ok(new { id });
    }
}
