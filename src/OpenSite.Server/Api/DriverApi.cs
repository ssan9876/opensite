using Dapper;
using Npgsql;
using OpenSite.Boot;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

/// <summary>Models: computers that get the whole package, such as "Latitude 5440" or "ThinkPad T14*".</summary>
public sealed record DriverPackageInput(string? Name, string? Manufacturer, string? Version, string? Description, string? Source, string[]? Models, int[]? DpIds, int[]? GroupIds);
public sealed record BootDriversInput(int[]? PackageIds);

/// <summary>Driver packages, the drivers in them, and those that boot images use.</summary>
public static class DriverApi
{
    /// <summary>What Windows PE needs to reach the network and the disk.</summary>
    const string ForWindowsPe = "'x64' = any(v.architectures) and lower(v.class) in ('net', 'scsiadapter', 'hdc')";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/driver-packages", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select p.id, p.name, p.manufacturer, p.version, p.description, p.source, p.models, p.state as status, p.error, p.read_bytes as "readBytes", p.created_by as "createdBy", p.created_at as "createdAt", c.number, c.size, c.files, c.created_at as "contentAt",
                    coalesce(t.targets, 0) as targets, coalesce(t.complete, 0) as complete, coalesce(t.failed, 0) as failed, (select count(*)::int from driver v where v.package_id = p.id) as drivers,
                    array(select i.name from boot_image_driver b join os_image i on i.id = b.image_id where b.package_id = p.id order by 1) as "bootImages", array(select distinct s.name from task_sequence_use u join task_sequence s on s.id = u.sequence_id where u.package_id = p.id order by 1) as sequences
                from package p left join content c on c.id = p.content_id left join (select package_id, count(*)::int as targets, (count(*) filter (where state in ('Complete', 'Validating')))::int as complete, (count(*) filter (where state = 'Failed'))::int as failed from package_status group by 1) t on t.package_id = p.id
                where p.is_driver order by p.name, p.version
                """);
        }).Needs(Permissions.OsdRead).Limited(Limit.Open);

        api.MapGet("/drivers", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select v.id, v.inf, v.class, v.provider, v.version, v.released, v.architectures, v.hardware_ids[1:200] as "hardwareIds", cardinality(v.hardware_ids) as devices, trim(p.name || ' ' || p.version) as package from driver v join package p on p.id = v.package_id order by v.class, v.inf limit 20000
                """);
        }).Needs(Permissions.OsdRead).Limited(Limit.Open);

        api.MapPost("/driver-packages", (DriverPackageInput r, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) => Save(null, r, c, data, library)).Needs(Permissions.OsdManage);
        api.MapPut("/driver-packages/{id:int}", (int id, DriverPackageInput r, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) => Save(id, r, c, data, library)).Needs(Permissions.OsdManage);

        api.MapPost("/driver-packages/{id:int}/update", async (int id, HttpContext c, Database data, ContentLibrary library) =>
        {
            await using var db = await data.Open();
            if (await Refuse(c, db, id)) return NotAllowed();
            if (await db.ExecuteScalarAsync<string?>("update package set state = 'Pending', error = '' where id = @id and is_driver returning name", new { id }) is not { } name) return Gone();
            await c.Audit(db, "Update content", "Driver package", name);
            library.Signal();
            return Results.NoContent();
        }).Needs(Permissions.OsdManage);

        api.MapDelete("/driver-packages/{id:int}", async (int id, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) =>
        {
            await using var db = await data.Open();
            var dps = (await db.QueryAsync<int>("select dp_id from package_target where package_id = @id", new { id })).ToList();
            string? name;
            try { name = await db.ExecuteScalarAsync<string?>("delete from package where id = @id and is_driver returning name", new { id }); }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation) { return Auth.Problem(409, "A boot image or a task sequence uses this driver package. Remove it there first."); }
            if (name is null) return Gone();
            await c.Audit(db, "Delete driver package", "Driver package", name);
            library.Signal(clean: true);
            foreach (var d in dps) notifier.Wake(d);
            return Results.NoContent();
        }).Needs(Permissions.OsdManage);

        // Drivers for Windows PE. Missing names the distribution points that start computers with this image but lack the package.
        api.MapGet("/images/boot/{id:int}/drivers", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync($"""
                select p.id, trim(p.name || ' ' || p.version) as name, (select count(*)::int from driver v where v.package_id = p.id and {ForWindowsPe}) as usable,
                    array(select y.host_name from distribution_point d join site_system y on y.id = d.system_id where d.pxe and not exists (select 1 from package_status s where s.package_id = p.id and s.dp_id = d.id and s.state in ('Complete', 'Validating')) order by 1) as missing
                from boot_image_driver b join package p on p.id = b.package_id where b.image_id = @id order by 2
                """, new { id });
        }).Needs(Permissions.OsdRead).Limited(Limit.Open);

        api.MapPut("/images/boot/{id:int}/drivers", async (int id, BootDriversInput r, HttpContext c, Database data, DpNotifier notifier) =>
        {
            await using var db = await data.Open();
            if (!Permissions.Has(c.User().Permissions, Permissions.OsdDeploy) && await OsdApi.Deployed(db, id)) return NotAllowed();
            var wanted = (r.PackageIds ?? []).Distinct().ToArray();
            await using var tx = await db.BeginTransactionAsync();
            if (await db.ExecuteScalarAsync<string?>("select name from os_image where id = @id and kind = 'boot' for update", new { id }, tx) is not { } name) return Auth.Problem(404, "The boot image no longer exists.");
            if (wanted.Length > 20 || await db.ExecuteScalarAsync<int>("select count(*)::int from package where id = any(@wanted) and is_driver", new { wanted }, tx) != wanted.Length) return Auth.Problem(400, "Choose up to 20 driver packages.");
            if (await db.ExecuteScalarAsync<string?>($"select p.name from package p where p.id = any(@wanted) and not exists (select 1 from driver v where v.package_id = p.id and {ForWindowsPe}) limit 1", new { wanted }, tx) is { } useless) return Auth.Problem(400, $"{useless} has no network or storage drivers for x64, so it is of no use in Windows PE.");
            await db.ExecuteAsync("delete from boot_image_driver where image_id = @id; insert into boot_image_driver select @id, unnest(@wanted)", new { id, wanted }, tx);
            await c.Audit(db, "Change drivers", "Boot image", name, detail: $"{wanted.Length} driver packages", tx: tx);
            await tx.CommitAsync();
            foreach (var d in await db.QueryAsync<int>("select id from distribution_point where pxe")) notifier.Wake(d);
            return Results.NoContent();
        }).Needs(Permissions.OsdManage);
    }

    static IResult Gone() => Auth.Problem(404, "The driver package no longer exists.");
    static IResult NotAllowed() => Auth.Problem(403, "This is deployed to computers, so changing it needs the permission to deploy operating systems.");
    /// <summary>Automatic drivers reach every computer that is installed, so any deployed sequence with that step counts.</summary>
    static async Task<bool> Refuse(HttpContext c, NpgsqlConnection db, int id) => !Permissions.Has(c.User().Permissions, Permissions.OsdDeploy) && await db.ExecuteScalarAsync<bool>("""
        select exists (select 1 from deployment d join task_sequence s on s.id = d.sequence_id where exists (select 1 from task_sequence_use u where u.sequence_id = s.id and u.package_id = @id)
            or exists (select 1 from boot_image_driver b where b.image_id = s.boot_image_id and b.package_id = @id) or s.steps::text like '%"auto-apply-drivers"%')
        """, new { id });

    static async Task<IResult> Save(int? id, DriverPackageInput r, HttpContext c, Database data, ContentLibrary library)
    {
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 200) return Auth.Problem(400, "Enter a name of up to 200 characters.");
        if (r.Manufacturer?.Length > 200 || r.Version?.Length > 60 || r.Description?.Length > 2000) return Auth.Problem(400, "A field is too long.");
        if (string.IsNullOrWhiteSpace(r.Source)) return Auth.Problem(400, "Choose a source folder.");
        var models = (r.Models ?? []).Select(m => m?.Trim() ?? "").Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (models.Length > 200 || models.Any(m => m.Length > 200 || m.Trim('*').Length == 0)) return Auth.Problem(400, "Enter up to 200 computer models. A star may stand for a part of a name, but not for all of it.");
        var send = r.DpIds is { Length: > 0 } || r.GroupIds is { Length: > 0 };
        if (send && !Permissions.Has(c.User().Permissions, Permissions.ContentManage)) return Auth.Problem(403, "You do not have permission to distribute content.");
        await using var db = await data.Open();
        try { await library.Folder(db, r.Source); } catch (ContentException e) { return Auth.Problem(400, e.Message); }
        if (id is { } own && await Refuse(c, db, own)) return NotAllowed();
        var p = new { id, name = r.Name.Trim(), manufacturer = r.Manufacturer?.Trim() ?? "", version = r.Version?.Trim() ?? "", description = r.Description?.Trim() ?? "", source = Path.GetFullPath(r.Source), models, user = c.User().UserName };
        var created = id is null;
        await using var tx = await db.BeginTransactionAsync();
        try
        {
            id = await db.ExecuteScalarAsync<int?>(created ? "insert into package (name, manufacturer, version, description, source, models, is_driver, created_by) values (@name, @manufacturer, @version, @description, @source, @models, true, @user) returning id"
                : "update package set name = @name, manufacturer = @manufacturer, version = @version, description = @description, models = @models, state = case when source <> @source then 'Pending' else state end, source = @source where id = @id and is_driver returning id", p, tx);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "A driver package with this name and version already exists."); }
        if (id is null) return Gone();
        if (created && send) await ContentApi.SetTargets(db, tx, id.Value, r.DpIds, r.GroupIds);
        await c.Audit(db, created ? "Create driver package" : "Change driver package", "Driver package", p.name, detail: p.source, tx: tx);
        await tx.CommitAsync();
        library.Signal();
        return Results.Ok(new { id });
    }

    static string FolderOf(string inf) => inf.LastIndexOf('/') is > 0 and var i ? inf[..i] : "";
    /// <summary>Leaves out folders that are inside others.</summary>
    static string[] Folders(IEnumerable<string> infs) { var all = infs.Select(FolderOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); return all.Contains("") ? [""] : [.. all.Where(f => !all.Any(o => o != f && ContentDownload.InFolder(f, o))).Order(StringComparer.Ordinal)]; }

    /// <param name="dp">Only packages that this distribution point holds. Null for the site's own library.</param>
    public static async Task<BootDrivers[]> ForBootImage(NpgsqlConnection db, int image, int? dp, NpgsqlTransaction? tx = null) => (await db.QueryAsync<(string Manifest, string Inf)>($"""
        select c.manifest, v.inf from boot_image_driver b join package p on p.id = b.package_id join content c on c.id = p.content_id join driver v on v.package_id = p.id and {ForWindowsPe}
        where b.image_id = @image and (@dp::int is null or exists (select 1 from package_status s where s.package_id = p.id and s.dp_id = @dp and s.state in ('Complete', 'Validating'))) order by p.id, v.inf
        """, new { image, dp }, tx)).GroupBy(x => x.Manifest).Select(g => new BootDrivers(g.Key, Folders(g.Select(x => x.Inf)))).ToArray();

    /// <summary>Whole packages made for this model, or otherwise the single drivers whose hardware IDs this computer has.</summary>
    public static async Task<OsdDriverSet[]> Choose(NpgsqlConnection db, OsdDevices who)
    {
        var ids = (who.HardwareIds ?? []).Where(i => i is { Length: > 0 and <= 200 }).Take(5000).Select(i => i.ToUpperInvariant()).Distinct().ToArray();
        var rows = (await db.QueryAsync<(int Id, string Name, string Manifest, long Size, string Inf, bool Model)>("""
            with fit as (select p.id, exists (select 1 from unnest(p.models) m where lower(@Model) like replace(replace(replace(replace(lower(m), '\', '\\'), '%', '\%'), '_', '\_'), '*', '%')) as model from package p where p.is_driver and p.content_id is not null)
            select p.id, trim(p.name || ' ' || p.version), c.manifest, c.size, v.inf, f.model from package p join fit f on f.id = p.id join content c on c.id = p.content_id join driver v on v.package_id = p.id
            where @Architecture = any(v.architectures) and (f.model or not exists (select 1 from fit where fit.model) and v.hardware_ids && @ids) order by p.id, v.inf
            """, new { Model = who.Model ?? "", Architecture = (who.Architecture ?? "").ToLowerInvariant(), ids })).ToList();
        return rows.GroupBy(r => r.Id).Select(g => { var p = g.First(); return new OsdDriverSet(new(p.Id, p.Name, p.Manifest, p.Size), p.Model ? [""] : Folders(g.Select(x => x.Inf))); }).ToArray();
    }
}
