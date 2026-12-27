using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Npgsql;
using OpenSite.Protocol;
using OpenSite.Server.Api;

namespace OpenSite.Server;

/// <summary>Images that computers send to the site. They become ordinary operating system images.</summary>
public static class Captures
{
    static string Folder(ContentLibrary library) => Path.Combine(library.SourceFolder, "captured");
    public static string Part(ContentLibrary library, Guid run) => Path.Combine(Folder(library), run.ToString("N") + ".opensite-upload");

    /// <summary>Checks the file and adds it as an image. Returns the name that it got.</summary>
    public static async Task<string> Finish(NpgsqlConnection db, ContentLibrary library, OsdService.Run run, OsdCaptured r)
    {
        var part = Part(library, run.Id);
        if (!File.Exists(part)) throw new InputException("The image has not been sent.");
        var clean = string.Concat((r.Name ?? "").Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '(' or ')')).Trim(' ', '.');
        if (clean.Length == 0) clean = run.Name;
        if (clean.Length > 150) clean = clean[..150].TrimEnd(' ', '.');
        WimEdition[] editions;
        await using (var f = File.OpenRead(part))
        {
            if (f.Length != r.Size || Convert.ToHexStringLower(await SHA256.HashDataAsync(f)) != r.Hash) { f.Close(); File.Delete(part); throw new InputException("The image was damaged on the way."); }
            try { editions = [.. Wim.Read(f)]; } catch (Exception e) when (e is IOException or InvalidDataException or ContentException) { throw new InputException("What was sent is not an image. " + e.Message); }
        }
        if (editions.Length == 0) throw new InputException("The captured image is empty.");
        for (var n = 1; ; n++)
        {
            var name = n == 1 ? clean : $"{clean} ({n})";
            var file = Path.Combine(Folder(library), name + ".wim");
            if (File.Exists(file) || Manifest.PathProblem(name + ".wim") is not null && n < 1000) { if (n == 1000) throw new InputException("Too many images have this name."); if (Manifest.PathProblem(clean + ".wim") is not null) clean = "Captured " + run.Id.ToString("N")[..8]; continue; }
            await using var tx = await db.BeginTransactionAsync();
            if (await db.ExecuteScalarAsync<int?>("insert into os_image (kind, name, description, editions, created_by) values ('os', @name, @text, @editions::jsonb, 'task sequence') on conflict do nothing returning id",
                new { name, text = $"Captured from {run.Name} by {run.Title}", editions = JsonSerializer.Serialize(editions, JsonSerializerOptions.Web) }, tx) is not { } image) continue;
            await db.ExecuteAsync("insert into package (name, source, inner_path, image_id, created_by) values (@name, @file, '', @image, 'task sequence')", new { name, file, image }, tx);
            File.Move(part, file);
            await tx.CommitAsync();
            return name;
        }
    }

    /// <summary>Parts of images whose run is over.</summary>
    public static async Task Clean(NpgsqlConnection db, ContentLibrary library)
    {
        if (!Directory.Exists(Folder(library))) return;
        var active = (await db.QueryAsync<Guid>("select id from osd_run where state = 'Running'")).Select(i => Part(library, i)).ToHashSet();
        foreach (var f in Directory.EnumerateFiles(Folder(library), "*.opensite-upload")) if (!active.Contains(f)) try { File.Delete(f); } catch (IOException) { }
    }
}
