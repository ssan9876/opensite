using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

/// <summary>File is given for a single file, which can then continue after an interruption. Modified is in milliseconds since 1970, as browsers report it.</summary>
public sealed record UploadStart(string? Name, string? File, long Size, long Modified);
public sealed record UnpackInput(string? Path);

/// <summary>Files sent from an administrator's own computer. They land in the site's own source folder, never anywhere else.</summary>
public static class UploadApi
{
    public const string Unfinished = ".opensite-upload";
    /// <summary>The most that one request may carry. Large files arrive in several, so an interruption costs little.</summary>
    const int MaxPart = 32 << 20;
    const int MaxZipFiles = 100_000;
    const long Spare = 1L << 29;

    public static void Map(RouteGroupBuilder api)
    {
        // Chooses the folder. An upload never changes files that something else may use: another file with the same name gets a folder of its own.
        api.MapPost("/uploads", (UploadStart r, HttpContext c, ContentLibrary library) => Try(c, () =>
        {
            var name = SafeName(r.Name);
            if (r.Size < 0 || !Time(r.Modified, out var modified)) return Bad("The size or date of the upload is not valid.");
            if (r.File is not null && Manifest.PathProblem(r.File) is { } bad) return Bad($"\"{r.File}\" {bad}.");
            PrivateFiles.CreateFolder(library.SourceFolder); // Linux tells the free space only of a folder that exists
            long there = 0;
            for (var n = 1; n < 1000; n++)
            {
                var folder = n == 1 ? name : $"{name} ({n})";
                var full = Path.Combine(library.SourceFolder, folder);
                if (Path.Exists(full))
                {
                    if (r.File is null) continue;
                    var target = Path.Combine([full, .. r.File.Split('/')]);
                    if (Same(target, r.Size, modified)) there = r.Size;
                    else if (new FileInfo(Part(target, r.Size, r.Modified)) is { Exists: true } part) there = part.Length;
                    else continue;
                }
                if (NoSpace(library, r.Size - there) is { } full2) return Bad(full2);
                Directory.CreateDirectory(full);
                return Task.FromResult(Results.Ok(new { folder, path = full, offset = there }));
            }
            return Bad("Too many uploads have this name.");
        })).Needs(Permissions.AppRead);

        // One part of a file. The answer says how much of the file is here, so the sender knows where to go on.
        api.MapPut("/uploads", (string path, long offset, long size, long modified, HttpContext c, Database data, ContentLibrary library) => Try(c, async () =>
        {
            if (Manifest.PathProblem(path) is { } bad) return await Bad($"\"{path}\" {bad}.");
            if (!path.Contains('/')) return await Bad("Files must be put in a folder.");
            if (size < 0 || offset < 0 || offset > size || !Time(modified, out var time)) return await Bad("The size or date of the upload is not valid.");
            if (c.Request.ContentLength is not { } length || length > size - offset) return await Bad("This part does not fit the file.");
            var target = Path.Combine([library.SourceFolder, .. path.Split('/')]);
            var folder = Path.GetDirectoryName(target)!;
            await using var db = await data.Open();
            // The top folder was made when the upload started. This refuses links that lead elsewhere, before anything is written.
            for (var d = folder; ; d = Path.GetDirectoryName(d)!) if (Directory.Exists(d)) { await library.Folder(db, d); break; }
            if (Same(target, size, time)) return Results.Ok(new { offset = size });
            if (NoSpace(library, length) is { } full) return await Bad(full);
            Directory.CreateDirectory(folder);
            var part = Part(target, size, modified);
            long now;
            await using (var f = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            {
                if (f.Length > size) f.SetLength(0);
                if (offset == f.Length && length > 0) { f.Position = offset; await c.Request.Body.CopyToAsync(f, 1 << 18, c.RequestAborted); }
                now = f.Length;
            }
            if (now < size) return Results.Ok(new { offset = now });
            File.SetLastWriteTimeUtc(part, time);
            File.Move(part, target, true);
            await c.Audit(db, "Upload file", "Package source", path, detail: ContentLibrary.Size(size));
            return Results.Ok(new { offset = size });
        })).Needs(Permissions.AppRead).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxPart));

        // Driver packages are often one .zip file. Its files replace it.
        api.MapPost("/uploads/unpack", (UnpackInput r, HttpContext c, Database data, ContentLibrary library) => Try(c, async () =>
        {
            var path = r.Path ?? "";
            if (Manifest.PathProblem(path) is { } bad) return await Bad($"\"{path}\" {bad}.");
            if (!path.Contains('/') || !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return await Bad("This is not a .zip file.");
            await using var db = await data.Open();
            var file = await library.FilePath(db, Path.Combine([library.SourceFolder, .. path.Split('/')]));
            var name = Path.GetFileNameWithoutExtension(file).TrimEnd('.', ' ');
            var target = Path.Combine(Path.GetDirectoryName(file)!, name.Length > 0 ? name : "files");
            if (Path.Exists(target)) return await Bad($"There is already a folder with the name {Path.GetFileName(target)}.");
            var temp = target + Unfinished;
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            int count;
            try
            {
                count = await Unpack(library, file, temp, c.RequestAborted);
                Directory.Move(temp, target);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
            File.Delete(file);
            await c.Audit(db, "Unpack file", "Package source", path, detail: $"{count} files");
            return Results.Ok(new { files = count });
        })).Needs(Permissions.AppRead);

        // Uploads stay after they were read, because Update Content reads them again. This frees the space of those that nothing uses.
        api.MapDelete("/uploads", (string path, HttpContext c, Database data, ContentLibrary library) => Try(c, async () =>
        {
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0')) return await Bad("This is not a full path.");
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var root = Path.GetFullPath(library.SourceFolder);
            if (!ContentLibrary.Inside(path, root) || ContentLibrary.Inside(root, path)) return await Bad("Only uploaded files can be deleted here.");
            var folder = Directory.Exists(path);
            if (!folder && !File.Exists(path)) return Auth.Problem(404, "The file or folder no longer exists.");
            await using var db = await data.Open();
            if (folder) await library.Folder(db, path); else await library.FilePath(db, path);
            foreach (var (name, source) in await db.QueryAsync<(string, string)>("select name, source from package"))
                if (ContentLibrary.Inside(source, path) || ContentLibrary.Inside(path, source)) return Auth.Problem(409, $"{name} uses these files. Update Content would fail without them.");
            if (folder && new DirectoryInfo(path).EnumerateFiles("*" + Unfinished, SearchOption.AllDirectories).Any(f => f.LastWriteTimeUtc > DateTime.UtcNow.AddMinutes(-10))) return Auth.Problem(409, "Files are being sent to this folder right now.");
            if (folder) Directory.Delete(path, true); else File.Delete(path);
            await c.Audit(db, "Delete files", "Package source", Path.GetRelativePath(root, path));
            return Results.NoContent();
        })).Needs(Permissions.AppRead);
    }

    /// <summary>Uploads that nobody continued for a week. Captured images have their own rules.</summary>
    public static void Clean(string sources)
    {
        var old = DateTime.UtcNow.AddDays(-7);
        if (!Directory.Exists(sources)) return;
        foreach (var top in new DirectoryInfo(sources).EnumerateDirectories().Where(d => d.LinkTarget is null && d.Name != "captured").ToList())
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var f in top.EnumerateFiles("*" + Unfinished, options).Where(f => f.LastWriteTimeUtc < old).ToList()) f.Delete();
                if (top.LastWriteTimeUtc < old && !top.EnumerateFileSystemInfos().Any()) top.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // tried again tomorrow
    }

    static async Task<int> Unpack(ContentLibrary library, string file, string to, CancellationToken stop)
    {
        using var zip = ZipFile.OpenRead(file);
        if (zip.Entries.Count > MaxZipFiles) throw new ContentException($"The .zip file has more than {MaxZipFiles} files.");
        long left = 0;
        try { foreach (var e in zip.Entries) left = checked(left + e.Length); } catch (OverflowException) { throw new ContentException("The .zip file is damaged."); }
        if (NoSpace(library, left) is { } full) throw new ContentException(full);
        var buffer = new byte[1 << 17];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries)
        {
            var name = e.FullName.Replace('\\', '/'); // some old programs write it this way
            if (name.EndsWith('/')) continue; // a folder
            if (Manifest.PathProblem(name) is { } bad) throw new ContentException($"The .zip file has a file \"{name}\", which {bad}.");
            if (!seen.Add(name)) throw new ContentException($"The .zip file has \"{name}\" twice.");
            var target = Path.Combine([to, .. name.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var from = e.Open();
            await using var f = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
            // The sizes in the list may be a lie, made to fill the disk
            for (int n; (n = await from.ReadAsync(buffer, stop)) > 0;) { if ((left -= n) < 0) throw new ContentException("The .zip file is damaged."); await f.WriteAsync(buffer.AsMemory(0, n), stop); }
        }
        return seen.Count > 0 ? seen.Count : throw new ContentException("The .zip file is empty.");
    }

    static string SafeName(string? name)
    {
        var s = string.Concat((name ?? "").Select(c => c < 32 || "<>:\"|?*\\/".Contains(c) ? '_' : c)).Trim();
        if (s.Length > 100) s = s[..100];
        s = s.TrimEnd('.', ' ');
        // "captured" belongs to images that computers send
        return s.Length == 0 || Manifest.PathProblem(s) is not null || s.EndsWith(Unfinished) || s.Equals("captured", StringComparison.OrdinalIgnoreCase) ? "Upload" : s;
    }

    /// <summary>The name depends on what is sent, so that parts of different files are never mixed.</summary>
    static string Part(string target, long size, long modified) => $"{target}.{Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes($"{size}/{modified}")))[..12]}{Unfinished}";
    static bool Same(string file, long size, DateTime modified) => new FileInfo(file) is { Exists: true } f && f.Length == size && Math.Abs((f.LastWriteTimeUtc - modified).TotalMilliseconds) < 1;
    static bool Time(long modified, out DateTime time)
    {
        var good = modified is >= 0 and < 253402300800000;
        time = good ? DateTimeOffset.FromUnixTimeMilliseconds(modified).UtcDateTime : default;
        return good;
    }
    static string? NoSpace(ContentLibrary library, long needed) => ContentDownload.FreeSpace(library.SourceFolder) is { } d && d.Free < needed + Spare
        ? $"There is not enough free space on the site server: {ContentLibrary.Size(needed)} are needed, {ContentLibrary.Size(Math.Max(0, d.Free - Spare))} are free." : null;
    static Task<IResult> Bad(string message) => Task.FromResult(Auth.Problem(400, message));

    static async Task<IResult> Try(HttpContext c, Func<Task<IResult>> work)
    {
        if (!ContentApi.MayAdd(c)) return Auth.Problem(403, "You do not have permission to do this.");
        try { return await work(); }
        catch (Exception e) when (e is ContentException or InvalidDataException or UnauthorizedAccessException) { return Auth.Problem(400, e.Message); }
        // The console tries again after 409. An earlier request for the same file may still be ending.
        catch (Exception e) when (e is IOException or OperationCanceledException) { return Auth.Problem(409, "The site server could not store the file. " + e.Message); }
    }
}
