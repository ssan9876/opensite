using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

/// <summary>Inner is a file inside an ISO, such as sources/install.wim.</summary>
public sealed record ImageInput(string? Name, string? Description, string? Source, string? Inner, int? BootIndex, int[]? DpIds, int[]? GroupIds, int? Keep = null);
/// <summary>Null keeps what was saved.</summary>
public sealed record VersionInput(string? Note, bool? Pinned);
/// <summary>Secrets are keyed "step/setting". Left out means unchanged; an empty text removes one.</summary>
public sealed record SequenceInput(string? Name, string? Description, int BootImageId, OsdStep[]? Steps, Dictionary<string, string>? Secrets);
/// <summary>Start: network, windows or both. AnyTime: from Windows also outside maintenance windows. ConfirmDevices must repeat the number of computers that a required deployment will erase.</summary>
public sealed record OsdDeploymentInput(int? SequenceId, int CollectionId, bool Required, DateTimeOffset? AvailableAt, bool? Enabled, int? ConfirmDevices, string? Start = null, bool? AnyTime = null);
/// <summary>An empty password removes it; null keeps it.</summary>
public sealed record OsdSettingsInput(bool UnknownComputers, string? Password, int MaxRequired, bool CommandPrompt, int RunHours);
public sealed record ImportInput(string? Name, string? Mac, string? HardwareId, int? CollectionId);
public sealed record ProtectInput(bool Protected);

/// <summary>Images, task sequences, their deployments, and what computers in Windows PE talk to.</summary>
public static class OsdApi
{
    static async Task<IResult> Guarded(Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (Exception e) when (e is InputException or ContentException) { return Auth.Problem(400, e.Message); }
    }
    static bool MayDeploy(HttpContext c) => Permissions.Has(c.User().Permissions, Permissions.OsdDeploy);

    public static void Map(RouteGroupBuilder api)
    {
        MapImages(api);
        MapSequences(api);
        MapDeployments(api);
        MapSettings(api);
    }

    // ---- Images ----

    static void MapImages(RouteGroupBuilder api)
    {
        api.MapGet("/images/{kind}", async (string kind, Database data) =>
        {
            await using var db = await data.Open();
            return (await db.QueryAsync<(int Id, int Package, string Name, string Description, int BootIndex, string Editions, string Source, string Inner, string Status, string Error, long ReadBytes, string CreatedBy, DateTime CreatedAt, int? Number, int Keep, int Versions, long? Size, int Targets, int Complete, int Failed, string[] Sequences)>("""
                select i.id, p.id, i.name, i.description, i.boot_index, i.editions::text, p.source, p.inner_path, p.state, p.error, p.read_bytes, i.created_by, i.created_at, c.number, i.keep, (select count(*)::int from content x where x.package_id = p.id), c.size, coalesce(t.targets, 0), coalesce(t.complete, 0), coalesce(t.failed, 0),
                    array(select s.name from task_sequence s where s.boot_image_id = i.id or exists (select 1 from task_sequence_use u where u.sequence_id = s.id and u.image_id = i.id) order by 1)
                from os_image i join package p on p.image_id = i.id left join content c on c.id = p.content_id
                    left join (select package_id, count(*)::int as targets, (count(*) filter (where state in ('Complete', 'Validating')))::int as complete, (count(*) filter (where state = 'Failed'))::int as failed from package_status group by 1) t on t.package_id = p.id
                where i.kind = @kind order by i.name
                """, new { kind })).Select(i => new
            {
                i.Id, packageId = i.Package, i.Name, i.Description, i.BootIndex, editions = JsonSerializer.Deserialize<WimEdition[]>(i.Editions, JsonSerializerOptions.Web), i.Source, i.Inner, i.Status, i.Error, i.ReadBytes, i.CreatedBy, i.CreatedAt, version = i.Number, i.Keep, i.Versions, i.Size, i.Targets, i.Complete, i.Failed, i.Sequences
            });
        }).Needs(Permissions.OsdRead).Limited(Limit.Open);

        // What can be imported from a file: the file itself, or the images inside an ISO
        api.MapGet("/image-source", (string path, Database data, ContentLibrary library) => Guarded(async () =>
        {
            await using var db = await data.Open();
            var file = await library.FilePath(db, path);
            try
            {
                var inside = file.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ? SourceFile.Images(file) : [""];
                if (inside.Length == 0) return Auth.Problem(400, "This ISO file has no Windows images. Use a Windows installation ISO from Microsoft.");
                return Results.Ok(inside.Select(i => { using var s = new SourceFile(file, i); return new { inner = i, size = s.Stream.Length, editions = Wim.Read(s.Stream) }; }).ToList());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return Auth.Problem(400, "The file could not be read: " + e.Message); }
        })).Needs(Permissions.OsdManage);

        api.MapPost("/images/{kind}", (string kind, ImageInput r, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) => SaveImage(null, kind, r, c, data, library, notifier)).Needs(Permissions.OsdManage);
        api.MapPut("/images/{kind}/{id:int}", (string kind, int id, ImageInput r, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) => SaveImage(id, kind, r, c, data, library, notifier)).Needs(Permissions.OsdManage);

        api.MapPost("/images/{kind}/{id:int}/update", async (string kind, int id, HttpContext c, Database data, ContentLibrary library) =>
        {
            await using var db = await data.Open();
            if (!MayDeploy(c) && await Deployed(db, id)) return NotAllowed();
            if (await db.ExecuteScalarAsync<string?>("update package p set state = 'Pending', error = '' from os_image i where i.id = p.image_id and i.id = @id and i.kind = @kind returning i.name", new { id, kind }) is not { } name) return Auth.Problem(404, "The image no longer exists.");
            await c.Audit(db, "Update content", Kind(kind), name);
            library.Signal();
            return Results.NoContent();
        }).Needs(Permissions.OsdManage);

        api.MapDelete("/images/{kind}/{id:int}", async (string kind, int id, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) =>
        {
            await using var db = await data.Open();
            var dps = (await db.QueryAsync<int>("select t.dp_id from package_target t join package p on p.id = t.package_id where p.image_id = @id", new { id })).ToList();
            string? name;
            try { name = await db.ExecuteScalarAsync<string?>("delete from os_image where id = @id and kind = @kind returning name", new { id, kind }); }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation) { return Auth.Problem(409, "A task sequence uses this image. Change or delete it first."); }
            if (name is null) return Auth.Problem(404, "The image no longer exists.");
            await c.Audit(db, "Delete image", Kind(kind), name);
            library.Signal(clean: true);
            foreach (var d in dps) notifier.Wake(d);
            return Results.NoContent();
        }).Needs(Permissions.OsdManage);

        api.MapGet("/images/{kind}/{id:int}/versions", async (string kind, int id, Database data) =>
        {
            await using var db = await data.Open();
            return (await db.QueryAsync<(int Number, bool Current, long Size, long New, string Source, string? Editions, string Note, bool Pinned, DateTime At)>("""
                select c.number, c.id = p.content_id, c.size, c.new_bytes, c.source, c.editions::text, c.note, c.pinned, c.created_at from content c join package p on p.id = c.package_id join os_image i on i.id = p.image_id where i.id = @id and i.kind = @kind order by c.number desc
                """, new { id, kind })).Select(v => new { v.Number, v.Current, v.Size, newBytes = v.New, v.Source, editions = JsonSerializer.Deserialize<WimEdition[]>(v.Editions ?? "[]", JsonSerializerOptions.Web), v.Note, v.Pinned, createdAt = v.At });
        }).Needs(Permissions.OsdRead).Limited(Limit.Open);

        api.MapPut("/images/{kind}/{id:int}/versions/{number:int}", async (string kind, int id, int number, VersionInput r, HttpContext c, Database data) =>
        {
            if (r.Note?.Length > 500) return Auth.Problem(400, "The note can have up to 500 characters.");
            await using var db = await data.Open();
            if (await db.ExecuteScalarAsync<string?>("update content c set note = coalesce(@note, note), pinned = coalesce(@Pinned, pinned) from package p join os_image i on i.id = p.image_id where p.id = c.package_id and i.id = @id and i.kind = @kind and c.number = @number returning i.name", new { id, kind, number, note = r.Note?.Trim(), r.Pinned }) is not { } name) return Auth.Problem(404, "This version no longer exists.");
            await c.Audit(db, "Change image version", Kind(kind), name, detail: $"Version {number}{r.Pinned switch { true => ", always kept", false => ", no longer always kept", _ => "" }}");
            return Results.NoContent();
        }).Needs(Permissions.OsdManage);

        api.MapDelete("/images/{kind}/{id:int}/versions/{number:int}", async (string kind, int id, int number, HttpContext c, Database data, ContentLibrary library) =>
        {
            await using var db = await data.Open();
            if (await db.ExecuteScalarAsync<string?>("delete from content c using package p, os_image i where p.id = c.package_id and i.id = p.image_id and i.id = @id and i.kind = @kind and c.number = @number and c.id <> p.content_id returning i.name", new { id, kind, number }) is not { } name) return Auth.Problem(409, "This version is in use or no longer exists.");
            await c.Audit(db, "Delete image version", Kind(kind), name, detail: $"Version {number}");
            library.Signal(clean: true);
            return Results.NoContent();
        }).Needs(Permissions.OsdManage);

        api.MapPost("/images/{kind}/{id:int}/versions/{number:int}/use", async (string kind, int id, int number, HttpContext c, Database data, DpNotifier dps, Notifier agents) =>
        {
            await using var db = await data.Open();
            if (!MayDeploy(c) && await Deployed(db, id)) return NotAllowed();
            await using var tx = await db.BeginTransactionAsync();
            if (await db.QuerySingleOrDefaultAsync<(int Package, string Name, int Content, string? Editions, string State)?>("""
                select p.id, i.name, c.id, c.editions::text, p.state from os_image i join package p on p.image_id = i.id join content c on c.package_id = p.id where i.id = @id and i.kind = @kind and c.number = @number for update of p
                """, new { id, kind, number }, tx) is not { } v) return Auth.Problem(404, "This version no longer exists.");
            if (v.State is "Pending" or "Processing") return Auth.Problem(409, "The image is being read right now. Try again when that has finished.");
            var editions = v.Editions is null ? null : JsonSerializer.Deserialize<WimEdition[]>(v.Editions, JsonSerializerOptions.Web)!;
            if (kind == "os" && editions is not null)
                foreach (var (sequence, text) in await db.QueryAsync<(string, string)>("select s.name, s.steps::text from task_sequence s join task_sequence_use u on u.sequence_id = s.id where u.image_id = @id", new { id }, tx))
                    if (JsonSerializer.Deserialize<OsdStep[]>(text, JsonSerializerOptions.Web)!.SelectMany(s => s.Tree()).FirstOrDefault(s => s.Type == StepTypes.Image && s.Get("image") == id.ToString() && editions.All(e => e.Index.ToString() != s.Get("index"))) is { } step)
                        return Auth.Problem(409, $"The task sequence {sequence} installs edition number {step.Get("index")}, which version {number} does not have.");
            await db.ExecuteAsync("update package set content_id = @Content, state = 'Ready', error = '' where id = @Package", new { v.Content, v.Package }, tx);
            await db.ExecuteAsync("update os_image set editions = coalesce(@editions::jsonb, editions), boot_index = case when boot_index <= coalesce(@count, 100) then boot_index else 1 end where id = @id", new { id, editions = v.Editions, count = editions?.Length }, tx);
            await c.Audit(db, "Use image version", Kind(kind), v.Name, detail: $"Version {number}", tx: tx);
            await tx.CommitAsync();
            foreach (var d in await db.QueryAsync<int>("select dp_id from package_target where package_id = @Package", new { v.Package })) dps.Wake(d);
            await SoftwareCatalog.Wake(db, agents, c.User().UserName, await SoftwareCatalog.PackageDeployedTo(db, v.Package));
            return Results.NoContent();
        }).Needs(Permissions.OsdManage);

        // Boot media is made first and fetched afterwards, so that a problem is shown in the console and not saved as a broken file
        api.MapPost("/images/boot/{id:int}/media", (int id, HttpContext c, Database data, MediaBuilder media) => Guarded(async () =>
        {
            var (key, name, size) = await media.Create(id, c.User().UserName, c.RequestAborted);
            await using var db = await data.Open();
            await c.Audit(db, "Create boot media", Kind("boot"), name);
            return Results.Ok(new { key, size });
        })).Needs(Permissions.OsdManage);
        api.MapGet("/boot-media/{key}", (string key, HttpContext c, MediaBuilder media) =>
            media.Find(key, c.User().UserName) is { } r ? Results.File(r.Path, "application/octet-stream", r.Name, enableRangeProcessing: true) : Auth.Problem(404, "This file is no longer there. Create the boot media again.")).Needs(Permissions.OsdManage);
    }

    static string Kind(string kind) => kind == "boot" ? "Boot image" : "Operating system image";
    static IResult NotAllowed() => Auth.Problem(403, "This is deployed to computers, so changing it needs the permission to deploy operating systems.");
    public static Task<bool> Deployed(NpgsqlConnection db, int image) => db.ExecuteScalarAsync<bool>("select exists (select 1 from deployment d join task_sequence s on s.id = d.sequence_id where s.boot_image_id = @image or exists (select 1 from task_sequence_use u where u.sequence_id = s.id and u.image_id = @image))", new { image });

    static Task<IResult> SaveImage(int? id, string kind, ImageInput r, HttpContext c, Database data, ContentLibrary library, DpNotifier notifier) => Guarded(async () =>
    {
        if (kind is not ("os" or "boot")) return Auth.Problem(404, "Not found.");
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 200) return Auth.Problem(400, "Enter a name of up to 200 characters.");
        if (r.Description?.Length > 2000) return Auth.Problem(400, "The description is too long.");
        if (r.Keep is < 1 or > 20) return Auth.Problem(400, "Keep 1 to 20 versions.");
        if (r.BootIndex is < 1 or > 100) return Auth.Problem(400, "The image number is not valid.");
        var inner = r.Inner?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(r.Source) || inner.Length > 0 && (Manifest.PathProblem(inner) is not null || !Regex.IsMatch(inner, @"\.(wim|esd)$", RegexOptions.IgnoreCase))) return Auth.Problem(400, "Choose an image file.");
        if (kind == "boot" && ContentLibrary.ImageFile(r.Source, inner).EndsWith(".esd")) return Auth.Problem(400, "A boot image must be a .wim file.");
        var send = r.DpIds is { Length: > 0 } || r.GroupIds is { Length: > 0 };
        if (send && !Permissions.Has(c.User().Permissions, Permissions.ContentManage)) return Auth.Problem(403, "You do not have permission to distribute content.");
        await using var db = await data.Open();
        if (id is { } own && !MayDeploy(c) && await Deployed(db, own)) return NotAllowed();
        var file = await library.FilePath(db, r.Source);
        WimEdition[] editions;
        try { using var s = new SourceFile(file, inner); editions = [.. Wim.Read(s.Stream)]; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Auth.Problem(400, "The file could not be read: " + e.Message); }
        if (kind == "boot" && (editions.FirstOrDefault(e => e.Index == (r.BootIndex ?? 1)) is not { } chosen || chosen.Architecture != "x64")) return Auth.Problem(400, "Choose a Windows PE image for x64 computers.");
        var p = new { id, kind, name = r.Name.Trim(), description = r.Description?.Trim() ?? "", index = r.BootIndex ?? 1, keep = r.Keep, source = file, inner, user = c.User().UserName };
        var created = id is null;
        await using var tx = await db.BeginTransactionAsync();
        try
        {
            id = await db.ExecuteScalarAsync<int?>(created ? "insert into os_image (kind, name, description, boot_index, keep, created_by) values (@kind, @name, @description, @index, coalesce(@keep, 3), @user) returning id" : "update os_image set name = @name, description = @description, boot_index = @index, keep = coalesce(@keep, keep) where id = @id and kind = @kind returning id", p, tx);
            if (id is not { } image) return Auth.Problem(404, "The image no longer exists.");
            if (created)
            {
                var package = await db.ExecuteScalarAsync<int>("insert into package (name, source, inner_path, image_id, created_by) values (@name, @source, @inner, @image, @user) returning id", new { p.name, p.source, p.inner, image, p.user }, tx);
                if (send) await ContentApi.SetTargets(db, tx, package, r.DpIds, r.GroupIds);
            }
            else await db.ExecuteAsync("update package set name = @name, state = case when (source, inner_path) is distinct from (@source, @inner) then 'Pending' else state end, source = @source, inner_path = @inner where image_id = @id", p, tx);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "An image with this name already exists."); }
        await c.Audit(db, created ? "Import image" : "Change image", Kind(kind), p.name, detail: file + (inner.Length > 0 ? " > " + inner : ""), tx: tx);
        await tx.CommitAsync();
        library.Signal();
        foreach (var d in await db.QueryAsync<int>("select t.dp_id from package_target t join package p on p.id = t.package_id where p.image_id = @id", new { id })) notifier.Wake(d);
        return Results.Ok(new { id });
    });

    // ---- Task sequences ----

    static void MapSequences(RouteGroupBuilder api)
    {
        api.MapGet("/task-sequences", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select s.id, s.name, s.description, s.revision, s.erases, s.in_windows as "inWindows", s.captures, i.name as "bootImage", s.created_by as "createdBy", s.created_at as "createdAt", s.changed_at as "changedAt", (select count(*)::int from deployment d where d.sequence_id = s.id and collection_in_scope(d.collection_id, @Scope)) as deployments,
                    array(select o.name from task_sequence_use u join os_image o on o.id = u.image_id where u.sequence_id = s.id order by 1) as images
                from task_sequence s join os_image i on i.id = s.boot_image_id order by s.name
                """, new { c.User().Scope });
        }).Needs(Permissions.OsdRead).Limited(Limit.Open);

        api.MapGet("/task-sequences/{id:int}", async (int id, Database data) =>
        {
            await using var db = await data.Open();
            if (await db.QuerySingleOrDefaultAsync<(string Name, string Description, int Boot, string Steps)?>("select name, description, boot_image_id, steps::text from task_sequence where id = @id", new { id }) is not { } s) return Auth.Problem(404, "The task sequence no longer exists.");
            return Results.Ok(new
            {
                id, s.Name, s.Description, bootImageId = s.Boot, steps = SequenceRules.Parse(s.Steps), secrets = await db.QueryAsync<string>("select step || '/' || setting from task_sequence_secret where sequence_id = @id order by 1", new { id }),
                // Content that is not on any distribution point yet would stop a computer halfway
                missing = await db.QueryAsync<string>("""
                    with want as (select p.id from package p where p.image_id in (select image_id from task_sequence_use where sequence_id = @id union select boot_image_id from task_sequence where id = @id)
                        union select p.id from package p join app_type t on t.id = p.app_type_id join task_sequence_use u on u.app_id = t.app_id where u.sequence_id = @id
                        union select g.package_id from package_program g join task_sequence_use u on u.program_id = g.id where u.sequence_id = @id union select package_id from task_sequence_use where sequence_id = @id and package_id is not null
                        union select b.package_id from boot_image_driver b join task_sequence t on t.boot_image_id = b.image_id where t.id = @id)
                    select trim(p.name || ' ' || p.version) from package p join want using (id) where not exists (select 1 from package_status s where s.package_id = p.id and s.state in ('Complete', 'Validating')) order by 1
                    """, new { id })
            });
        }).Needs(Permissions.OsdRead).Limited(Limit.Open);

        api.MapPost("/task-sequences", (SequenceInput r, HttpContext c, Database data, Pki pki) => SaveSequence(null, r, c, data, pki)).Needs(Permissions.OsdManage);
        api.MapPut("/task-sequences/{id:int}", (int id, SequenceInput r, HttpContext c, Database data, Pki pki) => SaveSequence(id, r, c, data, pki)).Needs(Permissions.OsdManage);

        api.MapDelete("/task-sequences/{id:int}", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            string? name;
            try { name = await db.ExecuteScalarAsync<string?>("delete from task_sequence where id = @id returning name", new { id }); }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation) { return Auth.Problem(409, "This task sequence is deployed. Delete its deployments first."); }
            if (name is null) return Auth.Problem(404, "The task sequence no longer exists.");
            await c.Audit(db, "Delete task sequence", "Task sequence", name);
            return Results.NoContent();
        }).Needs(Permissions.OsdManage);
    }

    static Task<IResult> SaveSequence(int? id, SequenceInput r, HttpContext c, Database data, Pki pki) => Guarded(async () =>
    {
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 200) return Auth.Problem(400, "Enter a name of up to 200 characters.");
        if (r.Description?.Length > 2000) return Auth.Problem(400, "The description is too long.");
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (id is not null && !MayDeploy(c) && await db.ExecuteScalarAsync<bool>("select exists (select 1 from deployment where sequence_id = @id)", new { id }, tx)) return NotAllowed();
        var steps = r.Steps ?? [];
        var secrets = (id is null ? [] : await db.QueryAsync<string>("select step || '/' || setting from task_sequence_secret where sequence_id = @id for update", new { id }, tx)).ToHashSet();
        foreach (var (k, v) in r.Secrets ?? []) if (string.IsNullOrEmpty(v)) secrets.Remove(k); else secrets.Add(k);
        var shape = SequenceRules.Check(steps, secrets);
        var all = steps.SelectMany(s => s.Tree()).ToDictionary(s => s.Id);
        // Nobody confirmed that computers are erased when these deployments were made
        if (id is not null && await db.QuerySingleOrDefaultAsync<(bool Erases, bool InWindows, bool Captures, bool Used)?>("select erases, in_windows, captures, exists (select 1 from deployment d where d.sequence_id = s.id) from task_sequence s where id = @id", new { id }, tx) is { Used: true } was && (shape.Erases && !was.Erases || shape.Captures && !was.Captures || shape.InWindows != was.InWindows))
            return Auth.Problem(409, "This change makes the sequence start, erase or capture computers in another way than when it was deployed. Delete its deployments first.");
        secrets.RemoveWhere(k => !all.TryGetValue(k.Split('/')[0], out var s) || !StepTypes.Secrets.Contains((s.Type, k.Split('/')[^1])));
        foreach (var (k, v) in r.Secrets ?? [])
            if (!string.IsNullOrEmpty(v) && (k.Split('/') is not [var step, var setting] || !all.TryGetValue(step, out var s) ? "A password belongs to no step." : SequenceRules.SecretProblem(s, setting, v)) is { } bad) return Auth.Problem(400, bad);
        if (await db.ExecuteScalarAsync<string?>("select kind from os_image where id = @BootImageId", new { r.BootImageId }, tx) != "boot") return Auth.Problem(400, "Choose a boot image.");
        var uses = SequenceRules.Uses(steps);
        if (await db.ExecuteScalarAsync<int>("select count(*)::int from os_image where id = any(@Images) and kind = 'os'", new { uses.Images }, tx) != uses.Images.Length) return Auth.Problem(400, "Choose an operating system image.");
        foreach (var s in all.Values.Where(s => s.Type == StepTypes.Image))
        {
            var editions = JsonSerializer.Deserialize<WimEdition[]>(await db.ExecuteScalarAsync<string>("select editions::text from os_image where id = @image", new { image = int.Parse(s.Get("image")) }, tx) ?? "[]", JsonSerializerOptions.Web)!;
            if (editions.Length > 0 && editions.All(e => e.Index != int.Parse(s.Get("index")))) return Auth.Problem(400, $"{s.Name}: this image has no edition number {s.Get("index")}.");
        }
        if (await db.ExecuteScalarAsync<int>("select count(*)::int from package where id = any(@Drivers) and is_driver", new { uses.Drivers }, tx) != uses.Drivers.Length) return Auth.Problem(400, "Choose a driver package.");
        if (await db.ExecuteScalarAsync<int>("select count(*)::int from package where id = any(@Packages) and not is_driver and image_id is null and app_type_id is null", new { uses.Packages }, tx) != uses.Packages.Length) return Auth.Problem(400, "Choose a package.");
        if ((await SoftwareCatalog.Apps(db, uses.Apps)).FirstOrDefault(a => a.Types.Any(t => t.AsUser)) is { } personal) return Auth.Problem(400, $"{personal.Name} installs as the signed-in user, but nobody is signed in during a task sequence. Deploy it to a collection instead.");
        var created = id is null;
        try
        {
            id = await db.ExecuteScalarAsync<int?>(created ? "insert into task_sequence (name, description, boot_image_id, steps, erases, in_windows, captures, created_by) values (@name, @description, @BootImageId, @steps::jsonb, @Erases, @InWindows, @Captures, @user) returning id"
                : "update task_sequence set name = @name, description = @description, boot_image_id = @BootImageId, steps = @steps::jsonb, erases = @Erases, in_windows = @InWindows, captures = @Captures, revision = revision + 1, changed_at = now() where id = @id returning id",
                new { id, shape.Erases, shape.InWindows, shape.Captures, name = r.Name.Trim(), description = r.Description?.Trim() ?? "", r.BootImageId, steps = JsonSerializer.Serialize(steps, JsonSerializerOptions.Web), user = c.User().UserName }, tx);
            if (id is null) return Auth.Problem(404, "The task sequence no longer exists.");
            await db.ExecuteAsync("""
                delete from task_sequence_use where sequence_id = @id; delete from task_sequence_secret where sequence_id = @id and step || '/' || setting <> all(@keep);
                insert into task_sequence_use (sequence_id, image_id) select @id, unnest(@Images); insert into task_sequence_use (sequence_id, app_id) select @id, unnest(@Apps); insert into task_sequence_use (sequence_id, program_id) select @id, unnest(@Programs);
                insert into task_sequence_use (sequence_id, package_id) select @id, unnest(@packs)
                """, new { id, keep = secrets.ToArray(), uses.Images, uses.Apps, uses.Programs, packs = uses.Drivers.Concat(uses.Packages).Distinct().ToArray() }, tx);
            foreach (var (k, v) in r.Secrets ?? [])
                if (!string.IsNullOrEmpty(v)) await db.ExecuteAsync("insert into task_sequence_secret values (@id, @step, @setting, @box) on conflict (sequence_id, step, setting) do update set box = excluded.box", new { id, step = k.Split('/')[0], setting = k.Split('/')[1], box = pki.Protect(v) }, tx);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "A task sequence with this name already exists."); }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation) { return Auth.Problem(400, "An application or program in this sequence no longer exists."); }
        await c.Audit(db, created ? "Create task sequence" : "Change task sequence", "Task sequence", r.Name.Trim(), detail: $"{all.Count} steps", tx: tx);
        await tx.CommitAsync();
        return Results.Ok(new { id });
    });

    // ---- Deployments ----

    const string Exposed = "select m.device_id from collection_member m where m.collection_id = @CollectionId and not exists (select 1 from collection_member x join collection p on p.id = x.collection_id and p.protected where x.device_id = m.device_id)";

    static void MapDeployments(RouteGroupBuilder api)
    {
        // Shown before deploying: exactly which computers could be erased
        api.MapGet("/osd-impact/{collectionId:int}", async (int collectionId, Database data) =>
        {
            await using var db = await data.Open();
            var names = (await db.QueryAsync<string>($"select name from device where id in ({Exposed}) order by name", new { CollectionId = collectionId })).ToList();
            var c = await db.QuerySingleOrDefaultAsync<(bool Unknown, int Members, int Max)?>("select unknown, (select count(*)::int from collection_member m where m.collection_id = c.id), (select max_required from osd_settings) from collection c where id = @collectionId", new { collectionId });
            return c is null ? Auth.Problem(404, "The collection no longer exists.") : Results.Ok(new { devices = names.Count, names = names.Take(50), unknown = c.Value.Unknown, isProtected = c.Value.Members - names.Count, max = c.Value.Max });
        }).Needs(Permissions.OsdRead).Limited(Limit.Collection);

        api.MapPost("/osd-deployments", (OsdDeploymentInput r, HttpContext c, Database data, Notifier notifier) => SaveDeployment(null, r, c, data, notifier)).Needs(Permissions.OsdDeploy).Limited(Limit.Self);
        api.MapPut("/osd-deployments/{id:int}", (int id, OsdDeploymentInput r, HttpContext c, Database data, Notifier notifier) => SaveDeployment(id, r, c, data, notifier)).Needs(Permissions.OsdDeploy).Limited(Limit.Deployment);
        api.MapDelete("/osd-deployments/{id:int}", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            if (await db.QuerySingleOrDefaultAsync<(string, string)?>("delete from deployment d using task_sequence s, collection l where s.id = d.sequence_id and l.id = d.collection_id and d.id = @id returning s.name, l.name", new { id }) is not { } d) return Auth.Problem(404, "The deployment no longer exists.");
            await c.Audit(db, "Delete deployment", "Deployment", $"{d.Item1} to {d.Item2}");
            return Results.NoContent();
        }).Needs(Permissions.OsdDeploy).Limited(Limit.Deployment);

        api.MapGet("/osd-runs", async (HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select r.id, r.device_id as "deviceId", d.name as device, r.sequence_name as sequence, r.state as status, r.repeat, r.step, r.steps, r.message, r.percent, r.addresses, r.started_at as "startedAt", r.changed_at as "changedAt" from osd_run r join device d on d.id = r.device_id where device_in_scope(d.id, @Scope) order by r.started_at desc limit 1000
                """, new { c.User().Scope });
        }).Needs(Permissions.MonitoringRead).Limited(Limit.Self);
        api.MapGet("/osd-runs/{id:guid}/log", async (Guid id, Database data) =>
        {
            await using var db = await data.Open();
            return await db.ExecuteScalarAsync<string?>("select log from osd_run where id = @id", new { id }) is { } log ? Results.Ok(new { log }) : Auth.Problem(404, "This run no longer exists.");
        }).Needs(Permissions.MonitoringRead).Limited(Limit.Run);

        // A computer gets a required task sequence once. This lets it start again, or gives up on one that hangs.
        api.MapPost("/devices/{id:int}/allow-osd", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            var runs = (await db.QueryAsync<Guid>("update osd_run set repeat = true, message = case when state = 'Running' then 'Stopped by an administrator. Last: ' || message else message end, changed_at = case when state = 'Running' then now() else changed_at end, state = case when state = 'Running' then 'Failed' else state end, secret_hash = null where device_id = @id and not repeat returning id", new { id })).ToList();
            if (runs.Count == 0) return Auth.Problem(400, "This device has not run a task sequence, so nothing holds it back.");
            await db.ExecuteAsync("delete from deployment_status s using deployment d where d.id = s.deployment_id and d.sequence_id is not null and s.device_id = @id", new { id });
            await c.Audit(db, "Allow deployment again", "Device", await db.ExecuteScalarAsync<string>("select name from device where id = @id", new { id }) ?? "");
            return Results.NoContent();
        }).Needs(Permissions.OsdDeploy).Limited(Limit.Device);
    }

    static Task<IResult> SaveDeployment(int? id, OsdDeploymentInput r, HttpContext c, Database data, Notifier notifier) => Guarded(async () =>
    {
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        await CollectionEvaluator.Hold(db, tx); // the number that was confirmed must still be the number when this is saved
        var collection = r.CollectionId;
        if (id is not null) { if (await db.ExecuteScalarAsync<int?>("select collection_id from deployment where id = @id and sequence_id is not null", new { id }, tx) is not { } own) return Auth.Problem(404, "The deployment no longer exists."); collection = own; }
        if (await c.Outside(db, collections: [collection], tx: tx) is { } no) return no;
        var enabled = r.Enabled ?? true;
        if (await db.QuerySingleOrDefaultAsync<(string Name, bool Unknown)?>("select name, unknown from collection where id = @collection and not users", new { collection }, tx) is not { } target) return Auth.Problem(400, "Choose a collection.");
        var devices = await db.ExecuteScalarAsync<int>($"select count(*)::int from ({Exposed}) x", new { CollectionId = collection }, tx);
        var chosen = id is null ? r.SequenceId : await db.ExecuteScalarAsync<int?>("select sequence_id from deployment where id = @id", new { id }, tx);
        if (await db.QuerySingleOrDefaultAsync<(bool Erases, bool InWindows, bool Captures)?>("select erases, in_windows, captures from task_sequence where id = @chosen for share", new { chosen }, tx) is not { } shape) return Auth.Problem(400, "Choose a task sequence.");
        var start = shape.InWindows ? "windows" : r.Start ?? "network";
        if (start is not ("network" or "windows" or "both")) return Auth.Problem(400, "Choose from where computers may start this.");
        if (target.Unknown && start != "network") return Auth.Problem(400, "Unknown computers can only start a task sequence in Windows PE, from the network or from boot media.");
        if (r.Required && target.Unknown) return Auth.Problem(400, "A required deployment to unknown computers would erase any computer that starts from the network. Make it available instead.");
        // A captured computer loses its identity and its agent, so by mistake that is as bad as erasing it
        if (r.Required && enabled && (shape.Erases || shape.Captures))
        {
            var does = shape.Erases ? "erase" : "reset and capture";
            var max = await db.ExecuteScalarAsync<int>("select max_required from osd_settings", transaction: tx);
            if (devices > max) return Auth.Problem(400, $"This would {does} {devices} computers. The site allows required deployments to at most {max}. Use a smaller collection, or change the limit in the deployment settings.");
            if (r.ConfirmDevices != devices) return Results.Json(new { error = $"This will {does} {devices} computers{(start == "network" ? " when they start from the network" : "")}. Enter that number to confirm.", devices }, statusCode: 409);
        }
        var available = (r.AvailableAt ?? DateTimeOffset.UtcNow).UtcDateTime;
        var created = id is null;
        try
        {
            id = await db.ExecuteScalarAsync<int?>(created ? "insert into deployment (sequence_id, collection_id, required, available_at, deadline, enabled, start, any_time, created_by) values (@SequenceId, @collection, @Required, @available, case when @Required then @available::timestamptz end, @enabled, @start, @any, @user) returning id"
                : "update deployment set required = @Required, available_at = @available, deadline = case when @Required then @available::timestamptz end, enabled = @enabled, start = @start, any_time = @any where id = @id returning id", new { id, start, any = r.AnyTime ?? false, r.SequenceId, collection, r.Required, available, enabled, user = c.User().UserName }, tx);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "This task sequence is already deployed to that collection."); }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation or PostgresErrorCodes.CheckViolation) { return Auth.Problem(400, "Choose a task sequence."); }
        var name = await db.ExecuteScalarAsync<string>("select s.name from deployment d join task_sequence s on s.id = d.sequence_id where d.id = @id", new { id }, tx);
        await c.Audit(db, created ? "Create deployment" : "Change deployment", "Deployment", $"{name} to {target.Name}", detail: $"Operating system, {(r.Required ? "required" : "available")}{(enabled ? "" : ", switched off")}, {(target.Unknown ? "unknown computers" : $"{devices} devices")}", tx: tx);
        await tx.CommitAsync();
        if (start != "network") await SoftwareCatalog.Wake(db, notifier, c.User().UserName, collection);
        return Results.Ok(new { id });
    });

    // ---- Settings, imported computers, protected collections ----

    static void MapSettings(RouteGroupBuilder api)
    {
        api.MapGet("/osd-settings", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QuerySingleAsync("""select id, 'Operating System Deployment' as name, unknown_computers as "unknownComputers", password is not null as "hasPassword", max_required as "maxRequired", command_prompt as "commandPrompt", run_hours as "runHours" from osd_settings""");
        }).Needs(Permissions.OsdRead).Limited(Limit.Open);

        api.MapPut("/osd-settings", async (OsdSettingsInput r, HttpContext c, Database data, Pki pki) =>
        {
            if (r.MaxRequired is < 1 or > 100000) return Auth.Problem(400, "Allow 1 to 100000 computers.");
            if (r.RunHours is < 1 or > 168) return Auth.Problem(400, "A task sequence may take 1 to 168 hours.");
            if (r.Password is { Length: > 0 and < 8 } or { Length: > 100 }) return Auth.Problem(400, "The password needs 8 to 100 characters.");
            await using var db = await data.Open();
            await db.ExecuteAsync("update osd_settings set unknown_computers = @UnknownComputers, max_required = @MaxRequired, command_prompt = @CommandPrompt, run_hours = @RunHours, password = case when @keep then password else @box end",
                new { r.UnknownComputers, r.MaxRequired, r.CommandPrompt, r.RunHours, keep = r.Password is null, box = string.IsNullOrEmpty(r.Password) ? null : pki.Protect(r.Password) });
            await c.Audit(db, "Change operating system deployment settings", "Site", data.Config!.SiteCode, detail: $"Unknown computers {(r.UnknownComputers ? "on" : "off")}, up to {r.MaxRequired} required, command prompt {(r.CommandPrompt ? "on" : "off")}{(r.Password is null ? "" : r.Password.Length == 0 ? ", password removed" : ", password changed")}");
            return Results.NoContent();
        }).Needs(Permissions.OsdDeploy);

        api.MapPost("/devices/import", async (ImportInput r, HttpContext c, Database data) =>
        {
            var name = (r.Name ?? "").Trim().ToUpperInvariant();
            if (!Regex.IsMatch(name, "^[A-Z0-9-]{1,15}$") || name.All(char.IsDigit)) return Auth.Problem(400, "Enter a computer name of up to 15 letters, digits and hyphens.");
            var mac = Regex.Replace(r.Mac ?? "", "[^0-9A-Fa-f]", "").ToUpperInvariant();
            if (mac.Length is not (0 or 12)) return Auth.Problem(400, "A network address (MAC) has 12 digits, such as 52:54:00:12:34:56.");
            string? hardware = null;
            if (!string.IsNullOrWhiteSpace(r.HardwareId)) { if (!Guid.TryParse(r.HardwareId, out var g)) return Auth.Problem(400, "A hardware ID looks like 12345678-1234-1234-1234-123456789ABC."); hardware = g.ToString().ToUpperInvariant(); }
            if (mac.Length == 0 && hardware is null) return Auth.Problem(400, "Enter the network address (MAC) or the hardware ID, so that the computer can be recognized.");
            var macs = mac.Length == 0 ? [] : new[] { string.Join(":", mac.Chunk(2).Select(x => new string(x))) };
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            await CollectionEvaluator.Hold(db, tx);
            await db.ExecuteAsync("lock table device in share row exclusive mode", transaction: tx);
            if (await db.ExecuteScalarAsync<string?>("select name from device where hardware_id = @hardware or macs && @macs limit 1", new { hardware, macs }, tx) is { } same) return Auth.Problem(409, $"The site already knows this computer as {same}.");
            var before = await Exposure.Look(db, tx);
            var id = await db.ExecuteScalarAsync<int>("insert into device (name, hardware_id, macs) values (@name, @hardware, @macs) returning id", new { name, hardware, macs }, tx);
            if (r.CollectionId is { } to)
            {
                if (await db.ExecuteScalarAsync<bool?>("select built_in or users from collection where id = @to", new { to }, tx) is not false) return Auth.Problem(400, "Choose a collection that is not built in.");
                await db.ExecuteAsync("insert into collection_rule (collection_id, kind, device_id) values (@to, 'direct', @id)", new { to, id }, tx);
            }
            await CollectionEvaluator.Run(db, tx);
            if (await before.Refused(c, db, tx) is { } bad) return bad;
            await c.Audit(db, "Import computer", "Device", name, detail: string.Join(" ", macs.Append(hardware).OfType<string>()), tx: tx);
            await tx.CommitAsync();
            return Results.Ok(new { id });
        }).Needs(Permissions.DeviceManage);

        api.MapPut("/collections/{id:int}/protected", async (int id, ProtectInput r, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            if (await db.ExecuteScalarAsync<string?>("update collection set protected = @Protected where id = @id and not unknown and not users returning name", new { id, r.Protected }) is not { } name) return Auth.Problem(400, "This collection cannot be protected.");
            await c.Audit(db, r.Protected ? "Protect collection" : "Remove collection protection", "Collection", name);
            return Results.NoContent();
        }).Needs(Permissions.OsdDeploy);
    }

    // ---- Computers in Windows PE. They have no certificate yet; the secret of their run identifies them. ----

    public static bool Valid(OsdAsk? r) => r?.Identity is { Architecture: not null } i && i.HardwareId?.Length is null or <= 64;

    public static void MapComputers(WebApplication app)
    {
        var osd = app.MapGroup("/mp/osd").WithMetadata(new AnonymousApi());
        osd.MapPost("/offers", (OsdAsk r, OsdService service) => Guarded(async () => Valid(r) ? Results.Ok(await service.List(r)) : Auth.Problem(400, "The request is not valid.")));
        osd.MapPost("/start", (OsdAsk r, HttpContext c, OsdService service) => Guarded(async () => Valid(r) ? Results.Ok(await service.Start(r, c.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "")) : Auth.Problem(400, "The request is not valid.")));

        Task<IResult> AsRun(HttpContext c, Database data, OsdService service, Func<NpgsqlConnection, OsdService.Run, Task<IResult>> work) => Guarded(async () =>
        {
            await using var db = await data.Open();
            return await service.Load(db, c.Request.Headers[SiteClient.RunHeader]) is { } run ? await work(db, run) : Auth.Problem(401, "This task sequence run has ended or was stopped by an administrator.");
        });

        osd.MapPost("/progress", (OsdProgress r, HttpContext c, Database data, OsdService service, CollectionEvaluator collections) => AsRun(c, data, service, async (db, run) =>
        {
            var state = r.State is SoftwareStates.Succeeded or SoftwareStates.Failed ? r.State : SoftwareStates.Running;
            var text = Inventory.Text(r.Text, 1000);
            // The log is trimmed at the front, because the end tells what went wrong
            await db.ExecuteAsync("update osd_run set state = @state, step = @Step, steps = @Steps, message = @text, percent = @Percent, log = right(log || @log, 1000000), changed_at = now(), secret_hash = case when @state = 'Running' then secret_hash end where id = @Id",
                new { run.Id, state, r.Step, r.Steps, text, r.Percent, log = Regex.Replace((r.Log ?? "").Length > 200_000 ? r.Log![^200_000..] : r.Log ?? "", @"[\x00-\x08\x0B-\x1F]", "") });
            await OsdService.Report(db, run.Id, state, text);
            if (state != SoftwareStates.Running)
            {
                await Database.Status(db, state == SoftwareStates.Failed ? "Error" : "Information", "Operating system deployment", $"{run.Name}: {run.Title} {(state == SoftwareStates.Failed ? "failed. " + text : "finished.")}");
                collections.Signal();
            }
            return Results.NoContent();
        }));

        osd.MapPost("/locate", (ContentRequest r, HttpContext c, Database data, OsdService service, Pki pki) => AsRun(c, data, service, async (db, run) =>
        {
            if (!run.Manifests.Contains(r.Manifest)) return Auth.Problem(404, "This content does not belong to the task sequence.");
            var found = new List<(int Id, string Host, int Port, Guid Uid, bool BuiltIn, string Groups)>();
            foreach (var p in await db.QueryAsync<int>("select p.id from package p join content c on c.package_id = p.id where c.manifest = @Manifest", new { r.Manifest })) if (found.Count == 0) found = await ContentLocator.Find(db, run.Addresses, null, p);
            if (found.Count == 0) return Auth.Problem(409, "No distribution point that this computer may use has the content yet.");
            return Results.Ok(new ContentAccess(Trust.SignTicket(new("", r.Manifest, DateTimeOffset.UtcNow.AddHours(24)), pki.SigningCertificate), found.Select(f => new ContentLocation(f.Host, f.Port, f.BuiltIn ? null : f.Uid)).ToArray()));
        }));

        osd.MapPost("/secret", (OsdSecretRequest r, HttpContext c, Database data, OsdService service, Pki pki) => AsRun(c, data, service, async (db, run) =>
        {
            if (await db.ExecuteScalarAsync<byte[]?>("select box from task_sequence_secret where sequence_id = @Sequence and step = @Step and setting = @Setting", new { run.Sequence, r.Step, r.Setting }) is not { } box) return Auth.Problem(404, "The task sequence has no such password.");
            await db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name, client_ip, detail) values ('task sequence', 'Fetch password', 'Device', @Name, @ip, @detail)", new { run.Name, ip = c.Connection.RemoteIpAddress?.ToString() ?? "", detail = $"{run.Title}: {r.Setting}" });
            return Results.Ok(new OsdSecret(pki.Unprotect(box)));
        }));

        osd.MapPost("/recovery-key", (RecoveryKey r, HttpContext c, Database data, OsdService service, Pki pki) => AsRun(c, data, service, async (db, run) =>
        {
            if (!Guid.TryParse(r.KeyId, out var key) || !Regex.IsMatch(r.Password ?? "", @"^(\d{6}-){7}\d{6}$") || !Regex.IsMatch(r.Drive ?? "", "^[A-Za-z]:$")) return Auth.Problem(400, "This is not a recovery password.");
            await db.ExecuteAsync("insert into recovery_key (device_id, device_name, drive, key_id, box) values (@Device, @Name, @Drive, @key, @box) on conflict (key_id) do update set device_id = excluded.device_id, device_name = excluded.device_name, drive = excluded.drive, box = excluded.box, saved_at = now()",
                new { run.Device, run.Name, Drive = r.Drive!.ToUpperInvariant(), key, box = pki.Protect(r.Password!) });
            await db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name, client_ip, detail) values ('task sequence', 'Save recovery key', 'Device', @Name, @ip, @key)", new { run.Name, ip = c.Connection.RemoteIpAddress?.ToString() ?? "", key = key.ToString().ToUpperInvariant() });
            return Results.NoContent();
        }));

        osd.MapPost("/drivers", (OsdDevices r, HttpContext c, Database data, OsdService service) => AsRun(c, data, service, async (db, run) =>
        {
            var sets = await DriverApi.Choose(db, r);
            // From now on the run may download these too
            await db.ExecuteAsync("update osd_run set manifests = array(select distinct unnest(manifests || @more)) where id = @Id", new { run.Id, more = sets.Select(s => s.Package.Manifest).ToArray() });
            return Results.Ok(new OsdDrivers(sets));
        }));

        // A captured image arrives in parts. Offset is where the part belongs; the answer says where the next one does.
        osd.MapPost("/upload", (long offset, HttpContext c, Database data, OsdService service, ContentLibrary library) => AsRun(c, data, service, async (db, run) =>
        {
            if (!run.Captures) return Auth.Problem(403, "This task sequence does not capture an image.");
            var file = Captures.Part(library, run.Id);
            PrivateFiles.CreateFolder(Path.GetDirectoryName(file)!);
            using var body = new MemoryStream();
            await c.Request.Body.CopyToAsync(body, c.RequestAborted);
            try
            {
                if (ContentDownload.FreeSpace(library.SourceFolder) is { } free && free.Free < body.Length + (2L << 30)) return Auth.Problem(400, "There is not enough free space on the site server for this image.");
                await using var f = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                if (offset == f.Length && body.Length > 0) { f.Position = offset; await f.WriteAsync(body.GetBuffer().AsMemory(0, (int)body.Length)); }
                return Results.Ok(new OsdUpload(f.Length));
            }
            catch (IOException e) { return Auth.Problem(409, "The site server could not store this part. " + e.Message); }
        })).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(32 << 20));
        osd.MapPost("/captured", (OsdCaptured r, HttpContext c, Database data, OsdService service, ContentLibrary library) => AsRun(c, data, service, async (db, run) =>
        {
            if (!run.Captures) return Auth.Problem(403, "This task sequence does not capture an image.");
            var name = await Captures.Finish(db, library, run, r);
            await db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name, client_ip, detail) values ('task sequence', 'Capture image', 'Operating system image', @name, @ip, @detail)", new { name, ip = c.Connection.RemoteIpAddress?.ToString() ?? "", detail = $"{run.Title} on {run.Name}" });
            await Database.Status(db, "Information", "Operating system deployment", $"{run.Name}: the image {name} was captured. Distribute it before you use it.");
            library.Signal();
            return Results.NoContent();
        }));

        osd.MapPost("/enroll-token", (HttpContext c, Database data, OsdService service) => AsRun(c, data, service, async (db, run) =>
        {
            var token = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20));
            await db.ExecuteAsync("insert into enrollment_token (name, token_hash, created_by, expires_at, max_uses, allow_replace, device_id) values (@name, @hash, 'task sequence', now() + interval '1 hour', 1, true, @Device)", new { name = Inventory.Text($"{run.Title} on {run.Name}", 100), hash = ClientApi.HashToken(token), run.Device });
            return Results.Ok(new OsdSecret(token));
        }));
    }
}
