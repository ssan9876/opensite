using System.Collections.Concurrent;
using System.IO.Compression;
using OpenSite.Protocol;

namespace OpenSite.Boot;

/// <summary>Packs the drivers for Windows PE into one file, because a computer that starts from the network can only fetch whole files.</summary>
public static class DriverZip
{
    public const string Name = "drivers.zip";
    const long Most = 300 << 20;
    static readonly ConcurrentDictionary<string, byte[]> Made = new();

    /// <summary>Throws InvalidDataException if a package is damaged or missing, or if this is too much for Windows PE.</summary>
    public static byte[] Build(ChunkStore store, BootDrivers[] drivers)
    {
        var key = string.Join("|", drivers.Select(d => d.Manifest + ":" + string.Join(";", d.Folders)));
        if (Made.TryGetValue(key, out var have)) return have;
        using var m = new MemoryStream();
        using (var zip = new ZipArchive(m, ZipArchiveMode.Create, true))
        {
            long size = 0;
            for (var i = 0; i < drivers.Length; i++)
            {
                var list = store.ReadManifest(drivers[i].Manifest) ?? throw new InvalidDataException("A driver package is not complete.");
                foreach (var f in list.Files.Where(f => drivers[i].Folders.Any(o => ContentDownload.InFolder(f.Path, o))))
                {
                    if ((size += f.Size) > Most) throw new InvalidDataException("The drivers for Windows PE are larger than 300 MB. Use a driver package with fewer drivers.");
                    using var to = zip.CreateEntry($"{i}/{f.Path}", CompressionLevel.Fastest).Open();
                    foreach (var c in f.Chunks)
                        try { using var from = File.OpenRead(store.PathOf(c.Hash)); from.CopyTo(to); } catch (IOException e) { throw new InvalidDataException("A driver package is not complete.", e); }
                }
            }
        }
        if (Made.Count >= 4) Made.Clear();
        return Made[key] = m.ToArray();
    }
}
