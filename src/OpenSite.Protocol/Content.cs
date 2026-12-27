using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace OpenSite.Protocol;

public sealed record ChunkRef(string Hash, int Size);
public sealed record ManifestFile(string Path, long Size, ChunkRef[] Chunks);

/// <summary>
/// Lists the files of one content version and the chunks that make them up. A manifest is known by the SHA-256 of its bytes,
/// so whoever learned that hash from the site can check every file, no matter which server it came from.
/// </summary>
public sealed record Manifest(ManifestFile[] Files)
{
    public const int MaxBytes = 256 * 1024 * 1024;
    static readonly HashSet<string> Devices = new(["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(n => new[] { "COM" + n, "LPT" + n })], StringComparer.OrdinalIgnoreCase);

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, ProtocolJson.Default.Manifest);

    public static Manifest Parse(byte[] data)
    {
        var m = JsonSerializer.Deserialize(data, ProtocolJson.Default.Manifest);
        if (m?.Files is null) throw new InvalidDataException("The content list is empty.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in m.Files)
        {
            if (f?.Path is null || PathProblem(f.Path) is not null || !seen.Add(f.Path)) throw new InvalidDataException("The content list has a file name that is not allowed.");
            if (f.Chunks is null || f.Chunks.Any(c => c is null || !ChunkStore.IsHash(c.Hash) || c.Size is < 1 or > Chunker.Max) || f.Chunks.Sum(c => (long)c.Size) != f.Size) throw new InvalidDataException("The content list is damaged.");
        }
        return m;
    }

    /// <summary>Paths use "/" and must be valid on Windows, where all content ends up. Null means the path is fine.</summary>
    public static string? PathProblem(string path)
    {
        if (path.Length is 0 or > 1000) return "is too long";
        foreach (var part in path.Split('/'))
        {
            if (part.Length is 0 or > 255 || part is "." or "..") return "is not a valid path";
            if (part.Any(c => c < 32 || "<>:\"|?*\\".Contains(c))) return "has a character that Windows does not allow";
            if (part[^1] is '.' or ' ') return "has a name that ends in a dot or space";
            if (Devices.Contains(part.Split('.')[0].TrimEnd())) return "uses a name that Windows reserves";
        }
        return null;
    }

    public IEnumerable<ChunkRef> DistinctChunks() => Files.SelectMany(f => f.Chunks).DistinctBy(c => c.Hash);
    public long Size => Files.Sum(f => f.Size);
}

/// <summary>
/// Cuts data where its content says so (FastCDC-style gear hash), not at fixed positions. Inserting bytes near the start of
/// a large image therefore changes one or two chunks instead of all of them.
/// </summary>
public static class Chunker
{
    public const int Min = 1024 * 1024, Max = 16 * 1024 * 1024;
    const ulong Mask = 0xFFFFFCUL << 40; // 22 high bits: one cut every 4 MB on average
    static readonly ulong[] Gear = Enumerable.Range(0, 256).Select(i => BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData([(byte)i, .. "opensite-gear"u8]))).ToArray();

    static int Cut(ReadOnlySpan<byte> data)
    {
        ulong h = 0;
        for (var i = Min; i < data.Length; i++)
        {
            h = (h << 1) + Gear[data[i]];
            if ((h & Mask) == 0) return i + 1;
        }
        return data.Length;
    }

    /// <summary>Each returned piece is only valid until the next one is asked for.</summary>
    public static IEnumerable<ReadOnlyMemory<byte>> Split(Stream source)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Max);
        try
        {
            var have = 0;
            for (var end = false; ;)
            {
                while (!end && have < Max)
                {
                    var n = source.Read(buffer, have, Max - have);
                    end = n == 0;
                    have += n;
                }
                if (have == 0) yield break;
                var cut = Cut(buffer.AsSpan(0, have));
                yield return buffer.AsMemory(0, cut);
                Buffer.BlockCopy(buffer, cut, buffer, 0, have -= cut);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

/// <summary>A folder of files named after the SHA-256 of what is in them. Identical data is stored once.</summary>
public sealed class ChunkStore(string root)
{
    public string Root => root;
    public static bool IsHash(string? h) => h is { Length: 64 } && h.All(char.IsAsciiHexDigitLower);
    public static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
    public string PathOf(string hash) => IsHash(hash) ? Path.Combine(root, hash[..2], hash) : throw new ArgumentException("Not a content hash.");

    /// <summary>A quick check by size. <see cref="Verify"/> reads the data.</summary>
    public bool Has(ChunkRef c) => new FileInfo(PathOf(c.Hash)) is { Exists: true } f && f.Length == c.Size;
    public bool Has(string hash) => File.Exists(PathOf(hash));

    public async Task Write(string hash, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        var path = PathOf(hash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var f = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous, BufferSize = 0 }))
            {
                await f.WriteAsync(data, ct);
                f.Flush(true); // a chunk that has its final name must survive a power cut
            }
            File.Move(temp, path, true);
        }
        catch { File.Delete(temp); throw; }
    }

    public async Task<bool> Verify(string hash, CancellationToken ct = default)
    {
        try
        {
            await using var f = new FileStream(PathOf(hash), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 17, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct)) == hash;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    public Manifest? ReadManifest(string hash)
    {
        if (!Has(hash) || new FileInfo(PathOf(hash)).Length > Manifest.MaxBytes) return null;
        var data = File.ReadAllBytes(PathOf(hash));
        return Hash(data) == hash ? Manifest.Parse(data) : null;
    }

    public void Delete(string hash) { try { File.Delete(PathOf(hash)); } catch (DirectoryNotFoundException) { } }

    /// <summary>Deletes everything that no kept manifest needs. The caller makes sure that nothing is being written.</summary>
    public long DeleteUnused(IEnumerable<string> manifests)
    {
        if (!Directory.Exists(root)) return 0;
        var keep = new HashSet<string>();
        foreach (var m in manifests)
        {
            keep.Add(m);
            if (ReadManifest(m) is { } list) keep.UnionWith(list.DistinctChunks().Select(c => c.Hash));
            else if (Has(m)) return 0; // an unreadable list means we do not know what is in use
        }
        long freed = 0;
        foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
            if (!keep.Contains(f.Name))
                try { var size = f.Length; f.Delete(); freed += size; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // being read; the next run gets it
        return freed;
    }
}

/// <summary>Remembers opened manifests, so that serving a chunk does not read the whole list again.</summary>
public sealed class ManifestCache(ChunkStore store)
{
    readonly ConcurrentDictionary<string, HashSet<string>> _chunks = new();
    /// <summary>File to send, if the manifest is stored here and contains the chunk.</summary>
    public string? Find(string manifest, string chunk)
    {
        if (!ChunkStore.IsHash(manifest) || !ChunkStore.IsHash(chunk)) return null;
        if (!_chunks.TryGetValue(manifest, out var set))
        {
            if (store.ReadManifest(manifest) is not { } m) return null;
            if (_chunks.Count > 200) _chunks.Clear();
            _chunks[manifest] = set = m.DistinctChunks().Select(c => c.Hash).ToHashSet();
        }
        return set.Contains(chunk) && store.Has(chunk) ? store.PathOf(chunk) : null;
    }
    public void Forget(string manifest) => _chunks.TryRemove(manifest, out _);
}

/// <summary>Spreads transfers over time so that they stay under a rate. Shared by all parallel downloads.</summary>
public sealed class Throttle(TimeProvider? clock = null)
{
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly Lock _gate = new();
    DateTimeOffset _next;
    /// <summary>Bytes per second; null for no limit.</summary>
    public long? Rate { get; set; }
    public Task Take(int bytes, CancellationToken ct)
    {
        if (Rate is not { } rate) return Task.CompletedTask;
        TimeSpan wait;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_next < now) _next = now;
            wait = _next - now;
            _next += TimeSpan.FromSeconds((double)bytes / rate);
        }
        return wait > TimeSpan.Zero ? Task.Delay(wait, _clock, ct) : Task.CompletedTask;
    }
}

/// <summary>Where a downloader gets a manifest and its chunks: the site server, or a distribution point.</summary>
public interface IContentSource
{
    Task<Stream> OpenManifest(string manifest, CancellationToken ct);
    Task<Stream> OpenChunk(string manifest, string chunk, CancellationToken ct);
}

/// <summary>Copies one content version into a store. Chunks that are already there are skipped, which is also how it resumes.</summary>
public static class ContentDownload
{
    const int Parallel = 4;

    static async Task<byte[]> Read(Stream s, int max, Throttle? throttle, CancellationToken ct)
    {
        using var m = new MemoryStream();
        var part = new byte[64 * 1024];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task<int> Next()
        {
            idle.CancelAfter(TimeSpan.FromSeconds(60)); // a connection that died silently must not hold up the download forever
            try { return await s.ReadAsync(part, idle.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The server stopped sending data."); }
        }
        for (int n; (n = await Next()) > 0;)
        {
            idle.CancelAfter(Timeout.Infinite);
            if (m.Length + n > max) throw new InvalidDataException("The server sent more data than expected.");
            m.Write(part, 0, n);
            if (throttle is not null) await throttle.Take(n, ct);
        }
        return m.ToArray();
    }

    public static async Task<Manifest> FetchManifest(ChunkStore store, IContentSource source, string manifest, CancellationToken ct)
    {
        if (store.ReadManifest(manifest) is { } have) return have;
        await using var s = await source.OpenManifest(manifest, ct);
        var data = await Read(s, Manifest.MaxBytes, null, ct);
        if (ChunkStore.Hash(data) != manifest) throw new InvalidDataException("The content list was damaged or altered on the way.");
        var m = Manifest.Parse(data);
        await store.Write(manifest, data, ct);
        return m;
    }

    /// <param name="progress">Called with the bytes that are in place so far.</param>
    /// <param name="mayTransfer">Asked before each chunk, for example to wait for the allowed hours.</param>
    public static async Task Run(ChunkStore store, IContentSource source, string manifest, Throttle? throttle, Action<long> progress, Func<CancellationToken, Task>? mayTransfer, CancellationToken ct)
    {
        var m = await FetchManifest(store, source, manifest, ct);
        var all = m.DistinctChunks().ToList();
        var missing = all.Where(c => !store.Has(c)).ToList();
        var done = all.Sum(c => (long)c.Size) - missing.Sum(c => (long)c.Size);
        progress(done);
        var needed = missing.Sum(c => (long)c.Size);
        Directory.CreateDirectory(store.Root);
        if (needed > 0 && FreeSpace(store.Root) is { } free && free.Free < needed + (1L << 29)) throw new IOException($"Not enough disk space: {needed >> 20} MB are needed, {free.Free >> 20} MB are free.");
        await System.Threading.Tasks.Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct }, async (c, stop) =>
        {
            if (mayTransfer is not null) await mayTransfer(stop);
            await using var s = await source.OpenChunk(manifest, c.Hash, stop);
            var data = await Read(s, c.Size, throttle, stop);
            if (ChunkStore.Hash(data) != c.Hash) throw new InvalidDataException("A part of the content was damaged or altered on the way.");
            await store.Write(c.Hash, data, stop);
            progress(Interlocked.Add(ref done, c.Size));
        });
    }

    /// <summary>
    /// Downloads straight into the final files, without keeping the parts as well. Meant for large images on an empty disk.
    /// Done holds the parts that are finished, so that another server can continue. Only names the folders to take; null means all.
    /// </summary>
    public static async Task ToFolder(IContentSource source, string manifest, string folder, HashSet<(string, long)> done, Action<long, long> progress, CancellationToken ct, string[]? only = null)
    {
        byte[] data;
        await using (var s = await source.OpenManifest(manifest, ct)) data = await Read(s, Manifest.MaxBytes, null, ct);
        if (ChunkStore.Hash(data) != manifest) throw new InvalidDataException("The content list was damaged or altered on the way.");
        var m = Manifest.Parse(data);
        var files = m.Files.Where(f => only is null || only.Any(o => InFolder(f.Path, o))).ToList();
        long have = 0, total = files.Sum(f => f.Size);
        foreach (var f in files)
        {
            var path = Path.Combine([folder, .. f.Path.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous);
            if (RandomAccess.GetLength(file) != f.Size) RandomAccess.SetLength(file, f.Size);
            long at = 0;
            var parts = f.Chunks.Select(c => { var p = (Chunk: c, At: at); at += c.Size; return p; }).ToList();
            await System.Threading.Tasks.Parallel.ForEachAsync(parts, new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct }, async (p, stop) =>
            {
                bool skip;
                lock (done) skip = done.Contains((f.Path, p.At));
                if (!skip)
                {
                    await using var s = await source.OpenChunk(manifest, p.Chunk.Hash, stop);
                    var part = await Read(s, p.Chunk.Size, null, stop);
                    if (ChunkStore.Hash(part) != p.Chunk.Hash) throw new InvalidDataException("A part of the content was damaged or altered on the way.");
                    await RandomAccess.WriteAsync(file, part, p.At, stop);
                    lock (done) done.Add((f.Path, p.At));
                }
                progress(Interlocked.Add(ref have, p.Chunk.Size), total);
            });
        }
    }

    /// <summary>An empty folder name stands for everything.</summary>
    public static bool InFolder(string path, string folder) => folder.Length == 0 || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

    public static (long Free, long Total)? FreeSpace(string folder)
    {
        try { var d = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(Path.GetFullPath(folder))! : folder); return (d.AvailableFreeSpace, d.TotalSize); }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>Checks the site-signed permission that a client shows to download one piece of content.</summary>
public sealed class TicketGate(Func<X509Certificate2> authority)
{
    readonly ConcurrentDictionary<string, ContentTicket> _good = new();
    public bool Allows(string? header, X509Certificate2? client, string manifest)
    {
        if (header is not { Length: > 0 and < 8000 }) return false;
        if (!_good.TryGetValue(header, out var t))
        {
            try { t = Trust.OpenTicket(JsonSerializer.Deserialize(Convert.FromBase64String(header), ProtocolJson.Default.SignedPolicy) ?? throw new FormatException(), authority()); }
            catch (Exception e) when (e is FormatException or JsonException or CryptographicException) { return false; }
            if (_good.Count > 10000) _good.Clear();
            _good[header] = t;
        }
        return t.Expires > DateTimeOffset.UtcNow && t.Manifest == manifest && (t.Key.Length == 0 || client is not null && t.Key == Convert.ToHexStringLower(Trust.KeyHash(client.PublicKey)));
    }
    public const string Header = "X-OpenSite-Ticket";
}
