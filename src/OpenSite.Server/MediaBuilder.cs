using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using OpenSite.Boot;
using OpenSite.Protocol;
using OpenSite.Server.Api;

namespace OpenSite.Server;

/// <summary>
/// Makes boot media from a boot image. The file waits in the content folder until it was fetched or an hour has passed.
/// It holds no password and no key of the site: whoever finds a stick can only ask the site for what the computer may have.
/// </summary>
public sealed class MediaBuilder(Database data, ContentLibrary library, Pki pki, Listener listener, ILogger<MediaBuilder> log)
{
    public sealed record Ready(string Path, string Name, string User, DateTime Expires);
    readonly ConcurrentDictionary<string, Ready> _ready = new();
    readonly SemaphoreSlim _one = new(1);
    bool _started;
    string Folder => Path.Combine(data.Config!.ContentPath, "media");

    void Clean()
    {
        foreach (var (k, r) in _ready) if (r.Expires < DateTime.UtcNow) _ready.TryRemove(k, out _);
        if (!Directory.Exists(Folder)) return;
        var keep = _ready.Values.Select(r => r.Path).ToHashSet();
        // A download that is still running holds the file open on Windows; it goes next time
        foreach (var f in Directory.EnumerateFiles(Folder)) if (!keep.Contains(f)) try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogDebug("{File} is still in use", f); }
    }

    /// <summary>Addresses at which a computer can find the site if its name is not in DNS.</summary>
    static string[] Addresses() => NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.ToString().StartsWith("169.254.")).Select(a => a.ToString()).Distinct().Take(8).ToArray();

    public async Task<(string Key, string Image, long Size)> Create(int image, string user, CancellationToken stop)
    {
        await using var db = await data.Open(stop);
        if (await db.QuerySingleOrDefaultAsync<(string Name, int Index, string? Manifest)?>("select i.name, i.boot_index, c.manifest from os_image i join package p on p.image_id = i.id left join content c on c.id = p.content_id where i.id = @image and i.kind = 'boot'", new { image }) is not { } i) throw new InputException("The boot image no longer exists.");
        if (i.Manifest is null || library.Store.ReadManifest(i.Manifest)?.Files is not [var file]) throw new InputException("The boot image is not ready yet.");
        using var agent = new MemoryStream();
        using (var s = AgentPackages.OpenFile(BootService.Agent) ?? throw new InputException("This server build does not include the agent for x64 computers.")) s.CopyTo(agent);
        var config = new BootConfig(data.Config!.HostName, listener.Port, pki.CaPublic.RawData, Addresses());

        List<(string, byte[])> files = [("opensite-agent.exe", agent.ToArray()), ("winpeshl.ini", BootService.ShellFile), ("opensite.json", JsonSerializer.SerializeToUtf8Bytes(config, ProtocolJson.Default.BootConfig))];
        if (await DriverApi.ForBootImage(db, image, null) is { Length: > 0 } drivers) try { files.Add((DriverZip.Name, DriverZip.Build(library.Store, drivers))); } catch (InvalidDataException e) { throw new InputException(e.Message); }

        await _one.WaitAsync(stop); // each one needs the space of a whole image
        try
        {
            if (!_started) { _started = true; if (Directory.Exists(Folder)) foreach (var f in Directory.EnumerateFiles(Folder)) File.Delete(f); }
            Clean();
            PrivateFiles.CreateFolder(Folder);
            if (ContentDownload.FreeSpace(Folder) is { } free && free.Free < file.Size + (1L << 30)) throw new InputException("There is not enough free space on the site server.");
            var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var path = Path.Combine(Folder, key + ".iso");
            try
            {
                long size;
                await using (var to = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16))
                {
                    await BootMedia.Create(to, "OPENSITE", i.Index, file.Size, async s =>
                    {
                        foreach (var part in file.Chunks) { await using var from = File.OpenRead(library.Store.PathOf(part.Hash)); await from.CopyToAsync(s, stop); }
                    }, [.. files]);
                    size = to.Length;
                }
                _ready[key] = new(path, "OpenSite " + string.Concat(i.Name.Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.')).Trim() + ".iso", user, DateTime.UtcNow.AddHours(1));
                return (key, i.Name, size);
            }
            catch (Exception e)
            {
                try { File.Delete(path); } catch (IOException) { }
                if (e is InvalidDataException or IOException) throw new InputException("The boot media could not be made. " + e.Message);
                throw;
            }
        }
        finally { _one.Release(); }
    }

    /// <summary>Only for the user who asked for it.</summary>
    public Ready? Find(string key, string user) => _ready.TryGetValue(key, out var r) && r.User == user && r.Expires > DateTime.UtcNow && File.Exists(r.Path) ? r : null;
}
