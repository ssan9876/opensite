using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using OpenSite.Protocol;

namespace OpenSite.Agent;

/// <summary>Replaces the agent with a newer version from its site. A second process does it, because the service has to stop.</summary>
static class AgentUpgrade
{
    const string Service = "OpenSiteAgent";
    static string Folder => Path.Combine(AgentState.Dir, "upgrade");
    static string ResultFile => Path.Combine(AgentState.Dir, "upgrade.txt");
    static string Name => $"opensite-agent-{(RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64")}.exe";
    static DateTimeOffset? _at;
    static string? _version;
    static string? _problem;

    /// <summary>For the next check-in.</summary>
    public static string? Problem => _problem ?? UpgradeResult.Read(ResultFile, null).Problem;

    /// <summary>Called at each check-in while the site offers a newer version. Waits for its turn and for a quiet moment.</summary>
    /// <returns>When to come back, or null if there is nothing to wait for.</returns>
    public static async Task<DateTimeOffset?> Consider(AgentState state, SiteClient site, SignedPolicy signed, int within, Func<TimeSpan, bool> hold, CancellationToken ct)
    {
        if (Environment.UserInteractive) return null; // not running as the service
        try
        {
            var (update, file) = ProgramUpgrade.Open(signed, state.Authority, "agent", AgentState.Version, Name);
            if (!UpgradeResult.Read(ResultFile, update.Version).Try) return null;
            var now = DateTimeOffset.UtcNow;
            if (_version != update.Version) { _version = update.Version; _at = now.AddMinutes(Random.Shared.NextDouble() * Math.Clamp(within, 0, 1440)); } // not all computers at once
            if (_at > now) return _at;
            if (OsdHost.Waiting) return now.AddMinutes(5);
            Log.Write($"Downloading version {update.Version} of the agent.");
            await ProgramUpgrade.Fetch(site, signed, file, Folder, ct);
            var (_, program) = ProgramUpgrade.Read(Folder, state.Authority, "agent", AgentState.Version, Name);
            var exe = Path.Combine(Folder, "opensite-agent.exe");
            await File.WriteAllBytesAsync(exe, program, ct);
            if (OsdHost.Waiting || !hold(TimeSpan.FromMinutes(5))) return now.AddMinutes(5); // an installation is running
            var info = new ProcessStartInfo(exe) { ArgumentList = { "upgrade", "--from", AgentState.Version }, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AgentState.Dir };
            info.Environment["OPENSITE_AGENT_DATA"] = AgentState.Dir;
            using var p = Process.Start(info);
            _problem = null;
            _at = now.AddHours(1); // if it is still this version by then, something went wrong
            return null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _problem = "The new version could not be downloaded. " + e.GetBaseException().Message;
            _at = DateTimeOffset.UtcNow.AddHours(1);
            Log.Write(_problem);
            return _at;
        }
    }

    /// <summary>The second process: the new version, started by the old one.</summary>
    /// <param name="center">Replaces Software Center.</param>
    public static async Task<int> Apply(string target, Action center)
    {
        using var service = new ServiceController(Service);
        bool Running() { service.Refresh(); return service.Status == ServiceControllerStatus.Running; }
        void Stop()
        {
            service.Refresh();
            if (service.Status != ServiceControllerStatus.Stopped) { if (service.CanStop) service.Stop(); service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60)); }
            foreach (var p in Process.GetProcessesByName("opensite-agent"))
                using (p) try { if (string.Equals(p.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase)) p.WaitForExit(30000); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        var problem = await ProgramUpgrade.Swap(target, await File.ReadAllBytesAsync(Environment.ProcessPath!), Stop, () => { service.Start(); service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60)); }, Running, TimeSpan.FromSeconds(60), center);
        UpgradeResult.Write(ResultFile, AgentState.Version, problem);
        Log.Write(problem ?? $"The agent was upgraded to version {AgentState.Version}.");
        return problem is null ? 0 : 1;
    }

    /// <summary>Removes what the last upgrade left behind. The second process may still run for a minute, so this is only tried.</summary>
    public static void Clean() { try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
}
