using System.Collections.Concurrent;

namespace OpenSite.Server;

public sealed record Listener(int Port);

/// <summary>Wakes agents that are holding a request open, so "run now" does not wait for the next check-in.</summary>
public sealed class Notifier
{
    readonly ConcurrentDictionary<int, TaskCompletionSource> _waiting = new();

    public Task Register(int device)
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting.AddOrUpdate(device, mine, (_, old) => { old.TrySetResult(); return mine; });
        return mine.Task;
    }
    public void Wake(int device) { if (_waiting.TryRemove(device, out var w)) w.TrySetResult(); }
}

/// <summary>The agent programs built into this server. Development builds may not have them.</summary>
public static class AgentPackages
{
    static readonly Microsoft.Extensions.FileProviders.ManifestEmbeddedFileProvider Files = new(typeof(AgentPackages).Assembly);
    static readonly ConcurrentDictionary<string, string?> Hashes = new();
    public static Stream? Open(string arch) => arch is "x64" or "arm64" && Files.GetFileInfo($"agent/opensite-agent-{arch}.exe") is { Exists: true } f ? f.CreateReadStream() : null;
    public static string? Hash(string arch) => Hashes.GetOrAdd(arch, a => { using var s = Open(a); return s is null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s)); });
}
