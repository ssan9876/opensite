using System.Net;
using System.Security.Cryptography;
using OpenSite.DistributionPoint;
using OpenSite.Protocol;

string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
try
{
    switch (args.FirstOrDefault())
    {
        case "run":
            if (DpState.Load(DpState.DefaultDir) is not { } state) { Console.Error.WriteLine("This machine is not a distribution point yet. Use the install command from the console."); return 1; }
            await DpApp.Build(state).RunAsync();
            return 0;
        case "enroll": await Join(); return 0;
        // Both are started by the system when the service has downloaded a new version
        case "upgrade": return await DpUpgrade.Apply(Option("--authority") ?? "");
        case "upgrade-service" when OperatingSystem.IsWindows(): System.ServiceProcess.ServiceBase.Run(new UpgradeService(Option("--authority") ?? "")); return 0;
        case "install":
            if (!Installer.Elevated()) { Console.Error.WriteLine(OperatingSystem.IsWindows() ? "Run this command in a PowerShell window opened with \"Run as administrator\"." : "Run this command as root, for example with sudo."); return 5; }
            var known = DpState.Load(DpState.DefaultDir);
            var keep = known is not null && Trust.Fingerprint(known.Authority).Equals(Option("--authority")?.Replace(":", ""), StringComparison.OrdinalIgnoreCase) && await StillKnown(known);
            if (keep) { Console.WriteLine("Already joined to this site; updating the program."); await Installer.Install(Option("--authority")!, known!.Config.ListenPort is > 0 and < 65536 and var port ? port : throw new InvalidOperationException("The stored port is not valid."), Installer.KnownContent(known.Config) ?? Content(), () => Task.CompletedTask); }
            else await Installer.Install(Option("--authority") ?? "", ListenPort(), Content(), Join);
            return 0;
        case "uninstall":
            if (!Installer.Elevated()) { Console.Error.WriteLine("Run this command as administrator or root."); return 5; }
            Installer.Uninstall(args.Contains("--delete-content"));
            return 0;
        case "version": Console.WriteLine(DpState.Version); return 0;
        default:
            Console.Error.WriteLine("Commands: install --server <name:port> --authority <fingerprint> --token <token> [--port <number>] [--content <folder>], uninstall [--delete-content], version");
            return 2;
    }
}
catch (Exception e) when (args.FirstOrDefault() != "run" && e is SiteException or HttpRequestException or CryptographicException or InvalidOperationException or IOException or UnauthorizedAccessException or OperationCanceledException)
{
    Console.Error.WriteLine("Error: " + (e is HttpRequestException ? $"Cannot reach the site server. {e.GetBaseException().Message}" : e.Message));
    return 1;
}

int ListenPort() => Option("--port") is not { } p ? DpState.DefaultPort : int.TryParse(p, out var n) && n is > 0 and < 65536 ? n : throw new InvalidOperationException("The port must be a number from 1 to 65535.");
string Content() => Option("--content") is not { } c ? DpState.DefaultContent : Path.IsPathFullyQualified(c) && !c.Contains('"') && !c.Contains('\n') && Path.GetDirectoryName(c) is not null ? c : throw new InvalidOperationException("Give the content folder as a full path, and not a whole drive.");

async Task Join()
{
    if (Option("--server") is not { } server || Option("--authority") is not { } authority || Option("--token") is not { } token || server.LastIndexOf(':') is var i && (i < 1 || !int.TryParse(server[(i + 1)..], out _)))
        throw new InvalidOperationException("Needs --server <name:port>, --authority <fingerprint> and --token <token>.");
    var s = await DpState.Enroll(DpState.DefaultDir, server[..i], int.Parse(server[(i + 1)..]), authority, token, ListenPort(), Content());
    Console.WriteLine($"Joined site {s.Config.SiteCode}.");
}

static async Task<bool> StillKnown(DpState state)
{
    try { using var c = state.Connect(); await c.WaitDp(new CancellationTokenSource(3000).Token); return true; }
    catch (SiteException e) when (e.Status == HttpStatusCode.Unauthorized) { return false; }
    catch (CryptographicException) { return false; }
    catch (Exception e) when (e is HttpRequestException or SiteException or OperationCanceledException) { return true; }
}
