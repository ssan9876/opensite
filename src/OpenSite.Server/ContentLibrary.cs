using Dapper;
using Npgsql;
using OpenSite.Protocol;

namespace OpenSite.Server;

public sealed class ContentException(string message) : Exception(message);

/// <summary>
/// The site's content library. Reads package source folders, stores them as chunks and tells distribution points about new versions.
/// Only this service writes to or deletes from the store, one job at a time.
/// </summary>
public sealed class ContentLibrary(Database data, DpNotifier notifier, Notifier agents, ILogger<ContentLibrary> log) : BackgroundService
{
    readonly SemaphoreSlim _work = new(0);
    ChunkStore? _store;
    DateTime _cleaned;
    volatile bool _clean;
    public ChunkStore Store => _store ??= new(Path.Combine(data.Config!.ContentPath, "store"));
    public ManifestCache Manifests => field ??= new(Store);
    public string SourceFolder => Path.Combine(data.Config!.ContentPath, "source");
    public void Signal(bool clean = false) { if (clean) _clean = true; if (_work.CurrentCount == 0) _work.Release(); }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await data.Upgraded.WaitAsync(stop);
            await using (var db = await data.Open(stop)) await db.ExecuteAsync("update package set state = 'Pending' where state = 'Processing'"); // interrupted by a restart
            while (!stop.IsCancellationRequested)
            {
                try { if (!await Next(stop)) await _work.WaitAsync(TimeSpan.FromSeconds(30), stop); }
                catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError(e, "The content library failed; will retry"); await Task.Delay(5000, stop); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    async Task<bool> Next(CancellationToken stop)
    {
        PrivateFiles.CreateFolder(Store.Root);
        PrivateFiles.CreateFolder(SourceFolder);
        await using var db = await data.Open(stop);
        if (await db.QuerySingleOrDefaultAsync<(int Id, string Name, string Source, string Inner, int? Image, bool Driver)?>("update package set state = 'Processing', error = '', read_bytes = 0 where id = (select id from package where state = 'Pending' order by id limit 1) returning id, name, source, inner_path, image_id, is_driver") is { } p)
        {
            try { await Import(db, p.Id, p.Name, p.Source, p.Inner, p.Image, p.Driver, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
            {
                await db.ExecuteAsync("update package set state = 'Failed', error = @Message where id = @Id", new { p.Id, e.Message });
                await Database.Status(db, "Error", "Content library", $"{p.Name} could not be read: {e.Message}");
            }
            return true;
        }
        if (await db.QuerySingleOrDefaultAsync<(int Id, string Name, string Manifest)?>("select p.id, p.name, c.manifest from package p join content c on c.id = p.content_id where p.check_store and p.state in ('Ready', 'Failed') limit 1") is { } v) { await Check(db, v.Id, v.Name, v.Manifest, stop); return true; }
        if (_clean || _cleaned < DateTime.UtcNow.AddDays(-1))
        {
            _clean = false;
            _cleaned = DateTime.UtcNow;
            Api.UploadApi.Clean(SourceFolder);
            // The version before the current one stays, because distribution points may still be copying it
            await db.ExecuteAsync("""
                delete from content c using package p left join os_image i on i.id = p.image_id where p.id = c.package_id and c.id <> p.content_id and not c.pinned
                    and (select count(*) from content x where x.package_id = c.package_id and x.number > c.number) >= greatest(2, coalesce(i.keep, 0))
                """);
            var freed = Store.DeleteUnused(await db.QueryAsync<string>("select distinct manifest from content"));
            if (freed > 1 << 20) log.LogInformation("The content library freed {Size} MB", freed >> 20);
        }
        return false;
    }

    async Task Import(NpgsqlConnection db, int id, string name, string source, string inner, int? image, bool driver, CancellationToken stop)
    {
        var drivers = new List<(string Inf, InfFile About)>();
        List<(string Path, string Relative)> list;
        List<WimEdition> editions = [];
        if (image is not null)
        {
            var file = await FilePath(db, source);
            list = [(file, ImageFile(source, inner))];
            using var look = new SourceFile(file, inner);
            editions = Wim.Read(look.Stream);
            if (editions.Count == 0) throw new ContentException("This image file is empty.");
        }
        else list = List((await Folder(db, source)).FullName);
        long read = 0, added = 0;
        var shown = DateTime.UtcNow;
        var files = new List<ManifestFile>();
        foreach (var (path, relative) in list)
        {
            var chunks = new List<ChunkRef>();
            long size = 0;
            using (var f = new SourceFile(path, inner))
            {
                f.Stream.Position = 0;
                foreach (var part in Chunker.Split(f.Stream))
                {
                    var chunk = new ChunkRef(ChunkStore.Hash(part.Span), part.Length);
                    // Reading an existing chunk back repairs a damaged library: the bad copy is replaced
                    if (!Store.Has(chunk) || !await Store.Verify(chunk.Hash, stop)) { await Store.Write(chunk.Hash, part, stop); added += part.Length; }
                    chunks.Add(chunk);
                    size += part.Length;
                    read += part.Length;
                    if (DateTime.UtcNow - shown < TimeSpan.FromSeconds(1)) continue;
                    shown = DateTime.UtcNow;
                    if (await db.ExecuteAsync("update package set read_bytes = @read where id = @id", new { id, read }) == 0) return; // deleted meanwhile
                }
            }
            files.Add(new(relative, size, [.. chunks]));
            if (driver && relative.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) && size <= InfFile.MaxBytes && InfFile.Parse(await File.ReadAllBytesAsync(path, stop)) is { } about) drivers.Add((relative, about));
        }
        if (files.Count == 0) throw new ContentException("The source folder has no files.");
        if (driver && drivers.Count == 0) throw new ContentException("The source folder has no drivers (.inf files). Unpack the download from the manufacturer first.");
        var manifest = new Manifest([.. files]).ToBytes();
        if (manifest.Length > Manifest.MaxBytes) throw new ContentException("The source folder has too many files.");
        Manifest.Parse(manifest);
        var hash = ChunkStore.Hash(manifest);
        await Store.Write(hash, manifest, stop);

        await using var tx = await db.BeginTransactionAsync(stop);
        if (await db.QuerySingleOrDefaultAsync<(string? Manifest, int Number)?>("select c.manifest, coalesce((select max(number) from content x where x.package_id = p.id), 0) from package p left join content c on c.id = p.content_id where p.id = @id for update of p", new { id }, tx) is not { } old) return;
        var number = old.Number + 1;
        if (old.Manifest != hash)
        {
            // The source may hold an earlier version again
            var known = await db.QuerySingleOrDefaultAsync<(int Id, int Number)?>("select id, number from content where package_id = @id and manifest = @hash order by number desc limit 1", new { id, hash }, tx);
            if (known is { } k) { number = k.Number; await db.ExecuteAsync("update package set content_id = @content where id = @id", new { id, content = k.Id }, tx); }
            else await db.ExecuteAsync("""
                with c as (insert into content (package_id, number, manifest, size, files, new_bytes, source, editions) values (@id, @number, @hash, @read, @count, @added, @from, @editions::jsonb) returning id)
                update package set content_id = c.id from c where package.id = @id
                """, new { id, number, hash, read, count = files.Count, added, from = inner.Length > 0 ? $"{source} > {inner}" : source, editions = image is null ? null : System.Text.Json.JsonSerializer.Serialize(editions, System.Text.Json.JsonSerializerOptions.Web) }, tx);
        }
        if (image is not null) await db.ExecuteAsync("update os_image set editions = @editions::jsonb, boot_index = case when boot_index <= @count then boot_index else 1 end where id = @image", new { image, count = editions.Count, editions = System.Text.Json.JsonSerializer.Serialize(editions, System.Text.Json.JsonSerializerOptions.Web) }, tx);
        if (driver)
        {
            await db.ExecuteAsync("delete from driver where package_id = @id", new { id }, tx);
            foreach (var (inf, d) in drivers) await db.ExecuteAsync("insert into driver (package_id, inf, class, provider, version, released, architectures, hardware_ids) values (@id, @inf, @Class, @Provider, @Version, @Date, @Architectures, @HardwareIds)", new { id, inf, d.Class, d.Provider, d.Version, d.Date, d.Architectures, d.HardwareIds }, tx);
        }
        await db.ExecuteAsync("update package set state = 'Ready', read_bytes = @read where id = @id and state = 'Processing'", new { id, read }, tx);
        await tx.CommitAsync(stop);
        await Database.Status(db, "Information", "Content library", old.Manifest == hash ? $"{name} was read again; nothing has changed." : $"{name}: version {number} is ready, {files.Count} files, {Size(read)}, of which {Size(added)} is new.");
        Manifests.Forget(hash);
        foreach (var dp in await db.QueryAsync<int>("select dp_id from package_target where package_id = @id", new { id })) notifier.Wake(dp);
        if (old.Manifest != hash) // computers that wait for these files get a new policy
        {
            var app = await db.ExecuteScalarAsync<int?>("select t.app_id from package p join app_type t on t.id = p.app_type_id where p.id = @id", new { id });
            await SoftwareCatalog.Wake(db, agents, "site", app is { } a ? await SoftwareCatalog.DeployedTo(db, a) : await SoftwareCatalog.PackageDeployedTo(db, id));
        }
        Signal(clean: old.Manifest is not null && old.Manifest != hash);
    }

    public static string Size(long bytes) => bytes < 1 << 20 ? $"{bytes / 1024.0:0.#} KB" : bytes < 1 << 30 ? $"{bytes / 1048576.0:0.#} MB" : $"{bytes / 1073741824.0:0.##} GB";

    async Task Check(NpgsqlConnection db, int id, string name, string manifest, CancellationToken stop)
    {
        var bad = 0;
        if (Store.ReadManifest(manifest) is { } m)
        {
            foreach (var c in m.DistinctChunks()) if (!await Store.Verify(c.Hash, stop)) { Store.Delete(c.Hash); bad++; }
        }
        else { Store.Delete(manifest); bad++; }
        // The source holds a newer version, so reading it again would not repair this one but replace it
        var old = await db.ExecuteScalarAsync<bool>("select c.number < (select max(number) from content x where x.package_id = p.id) from package p join content c on c.id = p.content_id where p.id = @id", new { id });
        await db.ExecuteAsync("update package set check_store = false, state = case when @bad = 0 then state when @old then 'Failed' else 'Pending' end, error = case when @bad > 0 and @old then @lost else error end where id = @id", new { id, bad, old, lost = "This earlier version is damaged in the content library. Use another version, or update the content from its source." });
        await db.ExecuteAsync("insert into dp_content (dp_id, package_id, validated_at) select t.dp_id, t.package_id, now() from package_target t join distribution_point d on d.id = t.dp_id and d.built_in where t.package_id = @id on conflict (dp_id, package_id) do update set validated_at = now()", new { id });
        await Database.Status(db, bad > 0 ? "Warning" : "Information", "Content library", bad > 0 ? $"{name}: {bad} damaged parts were found in the content library. {(old ? "This is an earlier version, so they cannot be read from the source again." : "The package source is read again to replace them.")}" : $"{name}: the content library copy is good.");
    }

    /// <summary>Folders that packages may come from. Everything else on the server is off limits, whoever asks.</summary>
    public async Task<string[]> Roots(NpgsqlConnection db) => [SourceFolder, .. await db.ExecuteScalarAsync<string[]>("select source_roots from content_settings") ?? []];

    public static bool Inside(string path, string root)
    {
        var how = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return path.Equals(root, how) || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, how);
    }

    /// <summary>The settings, keys and library of the site itself must never become package content.</summary>
    public string? RootProblem(string root)
    {
        if (!Path.IsPathFullyQualified(root) || root.IndexOf('\0') >= 0) return "Enter a full path.";
        if (!Directory.Exists(root)) return "The folder does not exist, or the site server may not read it.";
        foreach (var own in new[] { data.DataRoot, Store.Root }) if (Inside(root, own) || Inside(own, root)) return $"This folder is not allowed, because it contains or is inside the site's own data in {own}.";
        return null;
    }

    public async Task<DirectoryInfo> Folder(NpgsqlConnection db, string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.IndexOf('\0') >= 0) throw new ContentException("The source folder is not a full path.");
        var root = (await Roots(db)).FirstOrDefault(r => Inside(path, r)) ?? throw new ContentException("The source folder is outside the folders that packages may be read from.");
        var dir = new DirectoryInfo(Path.GetFullPath(path));
        if (!dir.Exists) throw new ContentException($"The source folder {path} does not exist.");
        // A link could lead anywhere on the server
        for (var d = dir; d is not null && Inside(d.FullName, root); d = d.Parent)
            if (d.LinkTarget is not null && !Path.TrimEndingDirectorySeparator(d.FullName).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))) throw new ContentException($"{d.FullName} is a link. Links are not followed in package sources.");
        return dir;
    }

    /// <summary>The name under which an image is stored, whatever its source was called.</summary>
    public static string ImageFile(string source, string inner) => (inner.Length > 0 ? inner : source).EndsWith(".esd", StringComparison.OrdinalIgnoreCase) ? "image.esd" : "image.wim";

    /// <summary>One file in an allowed folder.</summary>
    public async Task<string> FilePath(NpgsqlConnection db, string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.IndexOf('\0') >= 0) throw new ContentException("The source file is not a full path.");
        var file = new FileInfo(Path.Combine((await Folder(db, Path.GetDirectoryName(path) ?? path)).FullName, Path.GetFileName(path)));
        if (!file.Exists) throw new ContentException($"The source file {path} does not exist.");
        if (file.LinkTarget is not null) throw new ContentException($"{path} is a link. Links are not followed in package sources.");
        return file.FullName;
    }

    static List<(string Path, string Relative)> List(string root)
    {
        var list = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(DirectoryInfo dir, string prefix)
        {
            foreach (var e in dir.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                var relative = prefix + e.Name;
                if (relative.EndsWith(Api.UploadApi.Unfinished)) continue;
                if (e.LinkTarget is not null) throw new ContentException($"{relative} is a link. Links are not followed in package sources.");
                if (e is DirectoryInfo d) { Walk(d, relative + "/"); continue; }
                if (Manifest.PathProblem(relative) is { } problem) throw new ContentException($"\"{relative}\" {problem}.");
                if (!seen.Add(relative)) throw new ContentException($"\"{relative}\" exists twice, in upper and lower case. Windows cannot tell them apart.");
                list.Add((e.FullName, relative));
            }
        }
        Walk(new(root), "");
        return list;
    }
}

/// <summary>Answers "which distribution points should this computer use for this content?"</summary>
public static class ContentLocator
{
    public static async Task<List<(int Id, string Host, int Port, Guid Uid, bool BuiltIn, string Groups)>> Find(NpgsqlConnection db, string[] addresses, string? adSite, int? package) =>
        (await db.QueryAsync<(int, string, int, Guid, bool, string)>("""
            with ip as (select a::inet as a from unnest(@addresses) a),
            hit as (select g.id, g.use_default from boundary_group g where not g.built_in and exists (select 1 from boundary b where b.group_id = g.id
                and (b.kind = 'site' and @adSite <> '' and lower(b.value) = lower(@adSite) or exists (select 1 from ip where family(a) = family(b.first) and a between b.first and b.last)))),
            grp as (select id, 1 as rank from hit union all select id, 2 from boundary_group where built_in and (not exists (select 1 from hit) or exists (select 1 from hit where use_default)))
            select d.id, s.host_name, d.port, d.uid, d.built_in, string_agg(b.name, ', ' order by grp.rank, b.name) from grp join boundary_group b on b.id = grp.id join boundary_group_dp gd on gd.group_id = grp.id
                join distribution_point d on d.id = gd.dp_id join site_system s on s.id = d.system_id
            where (d.built_in or d.last_seen > now() - interval '3 minutes') and (@package::int is null or exists (select 1 from package_status p where p.package_id = @package and p.dp_id = d.id and p.state in ('Complete', 'Validating')))
            group by d.id, s.host_name order by min(grp.rank), s.host_name
            """, new { addresses = addresses.Select(a => System.Net.IPAddress.TryParse(a, out var ip) ? new System.Net.IPAddress(ip.GetAddressBytes()).ToString() : null).OfType<string>().ToArray(), adSite = adSite ?? "", package })).ToList();

    /// <summary>The site server hands out content by itself, so a new site works without any other distribution point.</summary>
    public static Task AddBuiltIn(NpgsqlConnection db, string host, int port, NpgsqlTransaction? tx = null) => db.ExecuteAsync("""
        with n as (insert into distribution_point (system_id, built_in, port) select id, true, @port from site_system where lower(host_name) = lower(@host) and not exists (select 1 from distribution_point where built_in)
                on conflict do nothing returning id, system_id),
            r as (insert into site_system_role select system_id, 'Distribution point' from n on conflict do nothing)
        insert into boundary_group_dp select g.id, n.id from boundary_group g, n where g.built_in
        """, new { host, port }, tx);
}
