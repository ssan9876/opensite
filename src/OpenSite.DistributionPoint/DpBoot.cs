using System.Net;
using OpenSite.Boot;
using OpenSite.Protocol;

namespace OpenSite.DistributionPoint;

/// <summary>Network boot on a distribution point. The site decides which computer gets what; this only answers for it.</summary>
public sealed class DpBoot(DpState state, ContentWorker worker, ILogger<BootService> log, DpUpgrade upgrade) : IBootSite
{
    readonly string _folder = Path.Combine(state.Config.Content, "boot");
    public BootService Service => field ??= new(this, log);
    public ChunkStore Store => worker.Store;
    volatile string? _problem;
    public string? Status(bool wanted) => wanted ? _problem ?? Service.Status ?? "Starting" : null;

    public async Task<PxeAnswer?> Ask(PxeQuestion q, CancellationToken ct)
    {
        upgrade.Used();
        using var site = state.Connect();
        return await site.AskPxe(q, ct) is { Image: > 0 } a ? a : null;
    }

    public byte[]? ReadFile(string name) { try { return File.ReadAllBytes(Path.Combine(_folder, name)); } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; } }

    public async Task<string[]> SiteAddresses(IPAddress local, CancellationToken ct)
    {
        try { return (await Dns.GetHostAddressesAsync(state.Config.Server, System.Net.Sockets.AddressFamily.InterNetwork, ct)).Where(a => !IPAddress.IsLoopback(a)).Select(a => a.ToString()).ToArray(); }
        catch (System.Net.Sockets.SocketException) { return []; }
    }

    /// <summary>Fetches the boot programs that are missing or old, then switches the service on. Their hashes come with the signed policy.</summary>
    public async Task Apply(PxeSettings? settings, SiteClient site, CancellationToken ct)
    {
        try
        {
            if (settings is not null)
            {
                Directory.CreateDirectory(_folder);
                foreach (var f in settings.Files)
                {
                    if (!BootService.FileNames.Contains(f.Name)) continue;
                    if (f.Hash.Length == 0) throw new InvalidDataException("The site server build does not include the network boot files.");
                    if (ReadFile(f.Name) is { } have && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(have)) == f.Hash) continue;
                    var data = await site.Download(f.Name, ct);
                    if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)) != f.Hash) throw new InvalidDataException($"{f.Name} was damaged on the way.");
                    var path = Path.Combine(_folder, f.Name);
                    await File.WriteAllBytesAsync(path + ".tmp", data, ct);
                    File.Move(path + ".tmp", path, true);
                }
            }
            _problem = null;
            Service.Apply(settings);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { _problem = e.Message; Service.Apply(null); }
    }
}
