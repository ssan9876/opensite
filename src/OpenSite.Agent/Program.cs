using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using OpenSite.Agent;
using OpenSite.Protocol;

const string Service = "OpenSiteAgent", RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", RunName = "OpenSite Software Center";
var target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenSite Agent", "opensite-agent.exe");
var center = Path.Combine(Path.GetDirectoryName(target)!, "OpenSiteSoftwareCenter.exe");
string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;

try
{
    switch (args.FirstOrDefault())
    {
        case "run":
        {
            // As a service it may still have to finish a task sequence, which enrols this computer on the way
            if (!Environment.UserInteractive) { ServiceBase.Run(new AgentService(InstallCenter)); return 0; }
            if (AgentState.Load() is not { } state) { Console.Error.WriteLine("This computer is not enrolled. Use the install command from the console."); return 1; }
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            await AgentLoop.Run(state, stop.Token);
            return 0;
        }
        case "osd": return await OsdHost.InWindowsPe();
        case "osd-register": StartTime.Extend(); return Register();
        case "enroll": await Enroll(); return 0;
        case "install": return await Install();
        case "uninstall": return Uninstall();
        case "upgrade": return await AgentUpgrade.Apply(target, InstallCenter); // started by the agent itself
        case "inventory": Console.WriteLine(JsonSerializer.Serialize(InventoryCollector.Collect(Console.Error.WriteLine), AgentJson.Default.InventoryReport)); return 0;
        case "version": Console.WriteLine(AgentState.Version); return 0;
        default:
            Console.Error.WriteLine("Commands: install --server <name:port> --authority <fingerprint> --token <token>, uninstall, inventory, version");
            return 2;
    }
}
catch (Exception e) when (e is SiteException or HttpRequestException or CryptographicException or InvalidOperationException or IOException or UnauthorizedAccessException or OperationCanceledException or Win32Exception)
{
    Console.Error.WriteLine("Error: " + (e is HttpRequestException ? $"Cannot reach the site server. {e.GetBaseException().Message}" : e.Message));
    return 1;
}

async Task<AgentState> Enroll()
{
    if (Option("--server") is not { } server || Option("--authority") is not { } authority || Option("--token") is not { } token || server.LastIndexOf(':') is var i && (i < 1 || !int.TryParse(server[(i + 1)..], out _)))
        throw new InvalidOperationException("Needs --server <name:port>, --authority <fingerprint> and --token <token>.");
    var state = await AgentState.Enroll(server[..i], int.Parse(server[(i + 1)..]), authority, token);
    Console.WriteLine($"Enrolled in site {state.File.SiteCode} as {state.File.DeviceId}.");
    return state;
}

static bool Elevated() { using var id = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }

static int Sc(params string[] a)
{
    var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) { UseShellExecute = false, RedirectStandardOutput = true };
    foreach (var x in a) info.ArgumentList.Add(x);
    using var p = Process.Start(info)!;
    p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return p.ExitCode;
}

void Stop()
{
    Sc("stop", Service);
    foreach (var p in Process.GetProcessesByName("opensite-agent"))
        using (p)
            try { if (string.Equals(p.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase)) p.WaitForExit(30000); } catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
}

static void Start(string file, string argument)
{
    using var p = Process.Start(new ProcessStartInfo(file, argument) { UseShellExecute = false, CreateNoWindow = true })!;
    p.WaitForExit(30000);
}

void CloseCenter()
{
    foreach (var p in Process.GetProcessesByName("OpenSiteSoftwareCenter"))
        using (p)
            try { if (string.Equals(p.MainModule?.FileName, center, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(5000); } } catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
}

// A problem here must not stop the agent itself from working
void InstallCenter()
{
    using var file = typeof(AgentState).Assembly.GetManifestResourceStream("center.exe");
    if (file is null) return;
    try
    {
        CloseCenter();
        using (var to = File.Create(center)) file.CopyTo(to);
        Start(center, "/register");
        using var run = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(RunKey);
        run.SetValue(RunName, $"\"{center}\" /tray");
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception) { Console.WriteLine("Software Center could not be installed: " + e.Message); }
}

void UninstallCenter()
{
    if (!File.Exists(center)) return;
    CloseCenter();
    try { Start(center, "/unregister"); File.Delete(center); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception) { }
    using var run = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey, true);
    run?.DeleteValue(RunName, false);
}

async Task<int> Install()
{
    if (!Elevated()) { Console.Error.WriteLine("Run this command in a PowerShell window opened with \"Run as administrator\"."); return 5; }
    Environment.SetEnvironmentVariable("OPENSITE_AGENT_DATA", Path.GetDirectoryName(target));
    var exists = Sc("query", Service) == 0;
    if (exists) Stop();
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    if (!string.Equals(Environment.ProcessPath, target, StringComparison.OrdinalIgnoreCase)) File.Copy(Environment.ProcessPath!, target, true);
    InstallCenter();
    try
    {
        // Running the command again upgrades the program and keeps the enrolment, unless it belongs to another site
        var state = AgentState.Load();
        var ours = state is not null && Trust.Fingerprint(state.Authority).Equals(Option("--authority")?.Replace(":", ""), StringComparison.OrdinalIgnoreCase);
        if (ours) ours = await StillKnown(state!);
        if (ours) Console.WriteLine("Already enrolled; updating the agent.");
        else await Enroll();
        if (!exists)
        {
            if (Sc("create", Service, "binPath=", $"\"{target}\" run", "start=", "delayed-auto", "DisplayName=", "OpenSite Agent") is var code and not 0) throw new InvalidOperationException($"Windows could not register the service (code {code}).");
            Sc("description", Service, "Connects this computer to its OpenSite site server.");
            Sc("failure", Service, "reset=", "86400", "actions=", "restart/10000/restart/60000/restart/300000");
        }
    }
    finally { if (exists) Sc("start", Service); }
    if (!exists && Sc("start", Service) is var started and not 0) throw new InvalidOperationException($"The service was installed but did not start (code {started}).");
    Console.WriteLine("The OpenSite agent is installed and running.");
    return 0;
}

// Called by Windows Setup. Uses Windows directly instead of sc.exe, because it also has to work where that is missing.
int Register()
{
    var manager = Native.OpenSCManager(0, 0, 2);
    if (manager == 0) throw new Win32Exception();
    var service = Native.CreateService(manager, Service, "OpenSite Agent", 0x10000, 0x10, 2, 1, $"\"{target}\" run", 0, 0, 0, 0, 0);
    var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
    if (service != 0) Native.CloseServiceHandle(service);
    Native.CloseServiceHandle(manager);
    if (service == 0 && error != 1073) throw new Win32Exception(error); // 1073: it is there already
    if (File.Exists(Path.Combine(Environment.SystemDirectory, "sc.exe")))
    {
        Sc("description", Service, "Connects this computer to its OpenSite site server.");
        Sc("failure", Service, "reset=", "86400", "actions=", "restart/10000/restart/60000/restart/300000");
    }
    return 0;
}

static async Task<bool> StillKnown(AgentState state)
{
    // A deleted device must enrol again. Any other problem, such as no network, keeps the enrolment.
    try { using var c = state.Connect(); await c.CheckIn(new(Guid.NewGuid().ToString("N"), AgentState.Version, Environment.MachineName, InventoryCollector.Domain(), InventoryCollector.SignedInUser(), InventoryCollector.Addresses(), [])); return true; }
    catch (SiteException e) when (e.Status == System.Net.HttpStatusCode.Unauthorized) { return false; }
    catch (CryptographicException) { return false; }
    catch (Exception e) when (e is HttpRequestException or SiteException or OperationCanceledException) { return true; }
}

int Uninstall()
{
    if (!Elevated()) { Console.Error.WriteLine("Run this command as administrator."); return 5; }
    Environment.SetEnvironmentVariable("OPENSITE_AGENT_DATA", Path.GetDirectoryName(target));
    Stop();
    Sc("delete", Service);
    AgentState.Load()?.DeleteKey();
    UninstallCenter();
    WindowsUpdates.Switch(false);
    try { Directory.Delete(Path.Combine(Path.GetDirectoryName(target)!, "software"), true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    foreach (var f in new[] { "agent.json", "agent.log", "agent.log.old", "upgrade.txt" }) File.Delete(Path.Combine(Path.GetDirectoryName(target)!, f));
    try { File.Delete(target); Directory.Delete(Path.GetDirectoryName(target)!); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.WriteLine($"Delete {Path.GetDirectoryName(target)} by hand; the program is still in use."); }
    Console.WriteLine("The agent was removed. Delete the device in the console as well.");
    return 0;
}

sealed class AgentService : ServiceBase
{
    readonly Action _installCenter;
    readonly CancellationTokenSource _stop = new();
    Task _work = Task.CompletedTask;
    public AgentService(Action installCenter) { _installCenter = installCenter; ServiceName = "OpenSiteAgent"; CanShutdown = true; }
    protected override void OnStart(string[] args) => _work = Task.Run(async () =>
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (OsdHost.Waiting && !await OsdHost.Resume(_installCenter, _stop.Token)) return; // restarting
                if (AgentState.Load() is { } state) await AgentLoop.Run(state, _stop.Token); // comes back when a task sequence is waiting
                else { Log.Write("This computer is not enrolled. Use the install command from the console."); _ = Task.Run(Stop); return; }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { Log.Write("The agent stopped unexpectedly: " + e); Environment.Exit(1); } // lets Windows restart the service
    });
    protected override void OnStop() { _stop.Cancel(); _work.Wait(TimeSpan.FromSeconds(20)); }
    protected override void OnShutdown() => OnStop();
}
