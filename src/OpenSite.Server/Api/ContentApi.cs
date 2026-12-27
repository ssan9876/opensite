using Dapper;
using Npgsql;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

public sealed record PackageInput(string? Name, string? Manufacturer, string? Version, string? Description, string? Source, int[]? DpIds, int[]? GroupIds);
public sealed record TargetsInput(int[]? DpIds, int[]? GroupIds);
public sealed record ValidateInput(int? DpId);
public sealed record ContentSettingsInput(string[]? SourceRoots);

/// <summary>Packages, their source folders and where they are distributed.</summary>
public static class ContentApi
{
    public static void Map(RouteGroupBuilder api)
    {
        MapSources(api);

        api.MapGet("/packages", async (bool? all, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select p.id, p.name, p.manufacturer, p.version, p.description, p.source, p.state as status, p.error, p.read_bytes as "readBytes", p.created_by as "createdBy", p.created_at as "createdAt",
                    c.number, c.size, c.files, c.new_bytes as "newBytes", c.manifest, c.created_at as "contentAt", coalesce(t.targets, 0) as targets, coalesce(t.complete, 0) as complete, coalesce(t.failed, 0) as failed, (select count(*)::int from package_program g where g.package_id = p.id) as programs, p.app_type_id is not null as application, p.image_id is not null as image, p.is_driver as driver
                from package p left join content c on c.id = p.content_id left join (select package_id, count(*)::int as targets, (count(*) filter (where state in ('Complete', 'Validating')))::int as complete, (count(*) filter (where state = 'Failed'))::int as failed from package_status group by 1) t on t.package_id = p.id where @all or (p.app_type_id is null and p.image_id is null and not p.is_driver) order by p.name, p.version
                """, new { all = all ?? false });
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        api.MapPost("/packages", (PackageInput r, HttpContext c, Database data, ContentLibrary library) => Save(null, r, c, data, library)).Needs(Permissions.AppManage);
        api.MapPut("/packages/{id:int}", (int id, PackageInput r, HttpContext c, Database data, ContentLibrary library) => Save(id, r, c, data, library)).Needs(Permissions.AppManage);

        api.MapPost("/packages/{id:int}/update", async (int id, HttpContext c, Database data, ContentLibrary library) =>
        {
            await using var db = await data.Open();
            if ((await SoftwareCatalog.PackageDeployedTo(db, id)).Length > 0 && !Permissions.Has(c.User().Permissions, Permissions.AppDeploy)) return Auth.Problem(403, "This package is deployed to computers, so changing it needs the permission to deploy software.");
            if (await db.ExecuteScalarAsync<string?>("update package set state = 'Pending', error = '' where id = @id and app_type_id is null and image_id is null and not is_driver returning name", new { id }) is not { } name) return Auth.Problem(404, "The package no longer exists.");
            await c.Audit(db, "Update content", "Package", name);
            library.Signal();
            return Results.NoContent();
        }).Needs(Permissions.AppManage);

        api.MapDelete("/packages/{id:int}", async (int id, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) =>
        {
            await using var db = await data.Open();
            var dps = (await db.QueryAsync<int>("select dp_id from package_target where package_id = @id", new { id })).ToList();
            string? name;
            try { name = await db.ExecuteScalarAsync<string?>("delete from package where id = @id and app_type_id is null and image_id is null and not is_driver returning name", new { id }); }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation) { return Auth.Problem(409, "A program of this package is deployed or used in a task sequence. Remove that first."); }
            if (name is null) return Auth.Problem(404, "The package no longer exists.");
            await c.Audit(db, "Delete package", "Package", name);
            library.Signal(clean: true);
            foreach (var d in dps) notifier.Wake(d);
            return Results.NoContent();
        }).Needs(Permissions.AppManage);

        api.MapGet("/packages/{id:int}/status", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select d.id, y.host_name as name, s.state, s.done_bytes as "doneBytes", s.size, s.message, s.changed_at as "changedAt", s.validated_at as "validatedAt"
                from package_status s join distribution_point d on d.id = s.dp_id join site_system y on y.id = d.system_id where s.package_id = @id order by 2
                """, new { id });
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        api.MapGet("/packages/{id:int}/files", async (int id, Database data, ContentLibrary library) =>
        {
            await using var db = await data.Open();
            var manifest = await db.ExecuteScalarAsync<string?>("select c.manifest from package p join content c on c.id = p.content_id where p.id = @id", new { id });
            return manifest is null ? Results.Ok(Array.Empty<object>()) : library.Store.ReadManifest(manifest) is { } m ? Results.Ok(m.Files.Take(2000).Select(f => new { f.Path, f.Size, Parts = f.Chunks.Length }))
                : Auth.Problem(409, "The content library copy of this package is damaged. Choose Update Content to read the source again.");
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        api.MapGet("/packages/{id:int}/targets", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            return new { dpIds = await db.QueryAsync<int>("select dp_id from package_dp where package_id = @id", new { id }), groupIds = await db.QueryAsync<int>("select group_id from package_dp_group where package_id = @id", new { id }) };
        }).Needs(Permissions.AppRead).Limited(Limit.Open);

        api.MapPut("/packages/{id:int}/targets", async (int id, TargetsInput r, HttpContext c, Database data, DpNotifier notifier) =>
        {
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            if (await db.ExecuteScalarAsync<string?>("select name from package where id = @id and app_type_id is null for update", new { id }, tx) is not { } name) return Auth.Problem(404, "The package no longer exists.");
            var before = (await db.QueryAsync<int>("select dp_id from package_target where package_id = @id", new { id }, tx)).ToHashSet();
            await SetTargets(db, tx, id, r.DpIds, r.GroupIds);
            var after = (await db.QueryAsync<int>("select dp_id from package_target where package_id = @id", new { id }, tx)).ToHashSet();
            await db.ExecuteAsync("delete from dp_content s where package_id = @id and not exists (select 1 from package_target t where t.package_id = s.package_id and t.dp_id = s.dp_id)", new { id }, tx);
            await c.Audit(db, "Distribute content", "Package", name, detail: $"{after.Count} distribution points, {after.Except(before).Count()} added, {before.Except(after).Count()} removed", tx: tx);
            await tx.CommitAsync();
            foreach (var d in before.Union(after)) notifier.Wake(d);
            return Results.NoContent();
        }).Needs(Permissions.ContentManage);

        api.MapPost("/packages/{id:int}/validate", async (int id, ValidateInput r, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) =>
        {
            await using var db = await data.Open();
            var dps = await Validate(db, "t.package_id = @id and (@DpId::int is null or t.dp_id = @DpId)", new { id, r.DpId }, library, notifier);
            if (dps == 0) return Auth.Problem(400, "This package is not on that distribution point.");
            await c.Audit(db, "Validate content", "Package", await db.ExecuteScalarAsync<string>("select name from package where id = @id", new { id }) ?? "", detail: $"{dps} distribution points");
            return Results.NoContent();
        }).Needs(Permissions.ContentManage);
    }

    /// <summary>Asks for a full check of stored content. Damaged parts are replaced by themselves.</summary>
    public static async Task<int> Validate(NpgsqlConnection db, string where, object args, ContentLibrary library, DpNotifier notifier)
    {
        var dps = (await db.QueryAsync<(int Id, bool BuiltIn)>($"""
            with n as (insert into dp_content as s (dp_id, package_id, validate_no) select t.dp_id, t.package_id, 1 from package_target t where {where} on conflict (dp_id, package_id) do update set validate_no = s.validate_no + 1 returning dp_id, package_id),
                own as (update package set check_store = true from n join distribution_point d on d.id = n.dp_id and d.built_in where package.id = n.package_id and package.content_id is not null)
            select distinct n.dp_id, d.built_in from n join distribution_point d on d.id = n.dp_id
            """, args)).ToList();
        foreach (var d in dps) if (d.BuiltIn) library.Signal(); else notifier.Wake(d.Id);
        return dps.Count;
    }

    public static async Task SetTargets(NpgsqlConnection db, NpgsqlTransaction tx, int id, int[]? dps, int[]? groups) => await db.ExecuteAsync("""
        delete from package_dp where package_id = @id; delete from package_dp_group where package_id = @id;
        insert into package_dp select @id, id from distribution_point where id = any(@dps); insert into package_dp_group select @id, id from dp_group where id = any(@groups)
        """, new { id, dps = dps ?? [], groups = groups ?? [] }, tx);

    static async Task<IResult> Save(int? id, PackageInput r, HttpContext c, Database data, ContentLibrary library)
    {
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 200) return Auth.Problem(400, "Enter a name of up to 200 characters.");
        if (r.Manufacturer?.Length > 200 || r.Version?.Length > 60 || r.Description?.Length > 2000) return Auth.Problem(400, "A field is too long.");
        if (string.IsNullOrWhiteSpace(r.Source)) return Auth.Problem(400, "Choose a source folder.");
        var send = r.DpIds is { Length: > 0 } || r.GroupIds is { Length: > 0 };
        if (send && !Permissions.Has(c.User().Permissions, Permissions.ContentManage)) return Auth.Problem(403, "You do not have permission to distribute content.");
        await using var db = await data.Open();
        try { await library.Folder(db, r.Source); } catch (ContentException e) { return Auth.Problem(400, e.Message); }
        var p = new { id, name = r.Name.Trim(), manufacturer = r.Manufacturer?.Trim() ?? "", version = r.Version?.Trim() ?? "", description = r.Description?.Trim() ?? "", source = Path.GetFullPath(r.Source), user = c.User().UserName };
        try
        {
            if (id is { } own && (await SoftwareCatalog.PackageDeployedTo(db, own)).Length > 0 && !Permissions.Has(c.User().Permissions, Permissions.AppDeploy)) return Auth.Problem(403, "This package is deployed to computers, so changing it needs the permission to deploy software.");
            await using var tx = await db.BeginTransactionAsync();
            var created = id is null;
            id = await db.ExecuteScalarAsync<int?>(created ? "insert into package (name, manufacturer, version, description, source, created_by) values (@name, @manufacturer, @version, @description, @source, @user) returning id"
                : "update package set name = @name, manufacturer = @manufacturer, version = @version, description = @description, source = @source, state = case when source <> @source then 'Pending' else state end where id = @id and app_type_id is null and image_id is null and not is_driver returning id", p, tx);
            if (id is null) return Auth.Problem(404, "The package no longer exists.");
            if (created && send) await SetTargets(db, tx, id.Value, r.DpIds, r.GroupIds);
            await c.Audit(db, created ? "Create package" : "Change package", "Package", p.name, detail: p.source, tx: tx);
            await tx.CommitAsync();
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "A package with this name and version already exists."); }
        library.Signal();
        return Results.Ok(new { id });
    }

    static void MapSources(RouteGroupBuilder api)
    {
        api.MapGet("/content-settings", async (Database data, ContentLibrary library) =>
        {
            await using var db = await data.Open();
            return new { library = library.Store.Root, uploads = library.SourceFolder, sourceRoots = (await library.Roots(db)).Skip(1) };
        }).Needs(Permissions.SiteRead);

        api.MapPut("/content-settings", async (ContentSettingsInput r, HttpContext c, Database data, ContentLibrary library) =>
        {
            var roots = (r.SourceRoots ?? []).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToArray();
            foreach (var x in roots) if (library.RootProblem(x) is { } bad) return Auth.Problem(400, $"{x}: {bad}");
            await using var db = await data.Open();
            await db.ExecuteAsync("update content_settings set source_roots = @roots", new { roots });
            await c.Audit(db, "Change content settings", "Site", data.Config!.SiteCode, detail: "Source folders: " + (roots.Length > 0 ? string.Join("; ", roots) : "none added"));
            return Results.NoContent();
        }).Needs(Permissions.SiteManage);

        // Without a path: the allowed top folders. Otherwise what is in one folder.
        api.MapGet("/sources", async (string? path, HttpContext c, Database data, ContentLibrary library) =>
        {
            if (!MayAdd(c)) return Auth.Problem(403, "You do not have permission to do this.");
            await using var db = await data.Open();
            if (string.IsNullOrEmpty(path)) return Results.Ok(new { path = "", parent = (string?)null, folders = (await library.Roots(db)).Select(r => new { name = r, path = r }), files = Array.Empty<object>() });
            try
            {
                var dir = await library.Folder(db, path);
                var top = (await library.Roots(db)).Any(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)) == Path.TrimEndingDirectorySeparator(dir.FullName));
                return Results.Ok(new
                {
                    path = dir.FullName, parent = top ? "" : dir.Parent?.FullName, folders = dir.EnumerateDirectories().Where(d => d.LinkTarget is null).OrderBy(d => d.Name).Take(1000).Select(d => new { name = d.Name, path = d.FullName }),
                    files = dir.EnumerateFiles().OrderBy(f => f.Name).Take(1000).Select(f => new { name = f.Name, size = f.Length })
                });
            }
            catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException) { return Auth.Problem(400, e.Message); }
        }).Needs(Permissions.AppRead);

        // Files sent from the browser. They land in the site's own source folder, never anywhere else.
        api.MapPut("/sources/upload", async (string path, HttpContext c, Database data, ContentLibrary library) =>
        {
            if (!MayAdd(c)) return Auth.Problem(403, "You do not have permission to do this.");
            if (Manifest.PathProblem(path) is { } bad) return Auth.Problem(400, $"\"{path}\" {bad}.");
            if (!path.Contains('/')) return Auth.Problem(400, "Files must be put in a folder.");
            if (c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
            var target = Path.Combine([library.SourceFolder, .. path.Split('/')]);
            var folder = Path.GetDirectoryName(target)!;
            if (c.Request.ContentLength is { } size && ContentDownload.FreeSpace(library.SourceFolder) is { } free && free.Free < size + (1L << 29)) return Auth.Problem(400, "There is not enough free space on the site server.");
            var temp = target + ".opensite-upload";
            try
            {
                Directory.CreateDirectory(folder);
                await using (var db = await data.Open()) await library.Folder(db, folder); // refuses links that lead elsewhere
                await using (var f = new FileStream(temp, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Options = FileOptions.Asynchronous })) await c.Request.Body.CopyToAsync(f, c.RequestAborted);
                File.Move(temp, target, true);
            }
            catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                try { File.Delete(temp); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
                return Auth.Problem(400, $"{path} could not be saved. {e.Message}");
            }
            await using var log = await data.Open();
            await c.Audit(log, "Upload file", "Package source", path);
            return Results.Ok(new { folder });
        }).Needs(Permissions.AppRead);
    }

    // Both packages and operating system images start with files on the site server
    static bool MayAdd(HttpContext c) => Permissions.Has(c.User().Permissions, Permissions.AppManage) || Permissions.Has(c.User().Permissions, Permissions.OsdManage);
}
