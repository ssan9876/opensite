using System.Collections.Concurrent;
using OpenSite.Boot;

namespace OpenSite.Server;

public sealed record Listener(int Port);

/// <summary>Wakes agents that are holding a request open, so "run now" does not wait for the next check-in.</summary>
public class Notifier
{
    readonly ConcurrentDictionary<int, TaskCompletionSource> _waiting = new();

    public virtual Task Register(int device)
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting.AddOrUpdate(device, mine, (_, old) => { old.TrySetResult(); return mine; });
        return mine.Task;
    }
    public virtual void Wake(int device) => TryWake(device);
    protected bool TryWake(int device) { if (!_waiting.TryRemove(device, out var w)) return false; w.TrySetResult(); return true; }
}

/// <summary>Also remembers a wake-up that came while the distribution point was not waiting, so its next wait ends at once.</summary>
public sealed class DpNotifier : Notifier
{
    readonly ConcurrentDictionary<int, bool> _missed = new();
    public override Task Register(int dp) { var t = base.Register(dp); if (_missed.TryRemove(dp, out _)) TryWake(dp); return t; }
    public override void Wake(int dp) { if (TryWake(dp)) return; _missed[dp] = true; if (TryWake(dp)) _missed.TryRemove(dp, out _); }
}

/// <summary>The agent and distribution point programs built into this server. Development builds may not have them.</summary>
public static class AgentPackages
{
    static readonly Microsoft.Extensions.FileProviders.ManifestEmbeddedFileProvider Files = new(typeof(AgentPackages).Assembly);
    static readonly ConcurrentDictionary<string, string?> Hashes = new();
    static readonly string[] Names = ["opensite-agent-x64.exe", "opensite-agent-arm64.exe", "opensite-dp-win-x64.exe", "opensite-dp-win-arm64.exe", "opensite-dp-linux-x64", "opensite-dp-linux-arm64", BootService.Shim, BootService.Loader, BootService.Wimboot];
    public static Stream? OpenFile(string name) => Names.Contains(name) && Files.GetFileInfo("agent/" + name) is { Exists: true } f ? f.CreateReadStream() : null;
    public static Stream? Open(string arch) => OpenFile($"opensite-agent-{arch}.exe");
    public static string? FileHash(string name) => Hashes.GetOrAdd(name, a => { using var s = OpenFile(a); return s is null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s)); });
    public static string? Hash(string arch) => FileHash($"opensite-agent-{arch}.exe");
}
