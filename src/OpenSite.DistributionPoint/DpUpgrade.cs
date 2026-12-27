using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.ServiceProcess;
using OpenSite.Protocol;

namespace OpenSite.DistributionPoint;

/// <summary>
/// Upgrades this distribution point. The service has few rights: it downloads the new version and asks a small helper with more rights to install it.
/// The helper takes nothing from the service on trust. It knows the fingerprint of the site authority from its own registration, which only an administrator can
/// change, and installs only what that authority signed.
/// </summary>
public sealed class DpUpgrade(DpState state, ContentWorker worker, ILogger<DpUpgrade> log, TimeProvider clock)
{
    internal const string Helper = "OpenSiteDPUpgrade";
    public static TimeSpan Quiet { get; set; } = TimeSpan.FromMinutes(10);
    static string Name => $"opensite-dp-{(OperatingSystem.IsWindows() ? "win" : "linux")}-{(RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64")}{(OperatingSystem.IsWindows() ? ".exe" : "")}";
    static string Folder => Path.Combine(DpState.DefaultDir, "upgrade");
    internal static string Ready => Path.Combine(Folder, "ready");
    /// <summary>Only the helper can write here.</summary>
    static string ResultFile => OperatingSystem.IsWindows() ? Path.Combine(Path.GetDirectoryName(Installer.Target)!, "upgrade.txt") : "/var/lib/opensite-dp-upgrade/result";
    DateTimeOffset _used = clock.GetUtcNow(), _asked;
    DateTimeOffset? _offered;
    string? _problem;

    public string? Problem => _problem ?? UpgradeResult.Read(ResultFile, null).Problem;
    /// <summary>A computer is downloading or starting from here.</summary>
    public void Used() => _used = clock.GetUtcNow();

    /// <summary>Waits for ten minutes without downloads, but not longer than a day.</summary>
    public async Task Consider(SignedPolicy? signed, SiteClient site, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (signed is null) { _offered = null; _problem = null; return; }
        _offered ??= now;
        if (!Installer.Managed || now - _asked < TimeSpan.FromHours(1) || now - _offered < TimeSpan.FromDays(1) && (worker.Busy || now - _used < Quiet)) return;
        try
        {
            var (update, file) = ProgramUpgrade.Open(signed, state.Authority, "dp", DpState.Version, Name);
            if (!UpgradeResult.Read(ResultFile, update.Version).Try) return;
            _asked = now;
            log.LogInformation("Downloading version {Version} of the distribution point", update.Version);
            await ProgramUpgrade.Fetch(site, signed, file, Folder, ct);
            if (OperatingSystem.IsWindows()) { using var helper = new ServiceController(Helper); helper.Start(); }
            else await File.WriteAllTextAsync(Ready, update.Version, ct); // systemd watches this file
            _problem = null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { _asked = now; _problem = "The new version could not be downloaded or started. " + e.GetBaseException().Message; log.LogWarning("{Problem}", _problem); }
    }

    /// <summary>The helper, as root or SYSTEM.</summary>
    public static async Task<int> Apply(string fingerprint)
    {
        if (!File.Exists(Ready) && !OperatingSystem.IsWindows()) return 0; // the service has just deleted it
        var problem = "";
        var version = "?";
        try
        {
            var s = DpState.Load(DpState.DefaultDir) ?? throw new InvalidOperationException("This machine is not a distribution point.");
            if (!string.Equals(Trust.Fingerprint(s.Authority), fingerprint.Replace(":", ""), StringComparison.OrdinalIgnoreCase)) throw new CryptographicException("The stored site authority is not the one that this distribution point was installed for.");
            (version, var program) = ProgramUpgrade.Read(Folder, s.Authority, "dp", Installed(), Name);
            problem = await ProgramUpgrade.Swap(Installer.Target, program, Installer.Stop, Installer.Start, Installer.Running, TimeSpan.FromSeconds(30)) ?? "";
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException) { problem = e.Message; }
        Directory.CreateDirectory(Path.GetDirectoryName(ResultFile)!);
        UpgradeResult.Write(ResultFile, version, problem);
        Console.WriteLine(problem.Length > 0 ? problem : $"Upgraded to version {version}.");
        if (OperatingSystem.IsWindows() && problem.Length == 0) await RenewHelper();
        return problem.Length > 0 ? 1 : 0;
    }

    /// <summary>On Windows the helper is a copy that may be older than the program itself.</summary>
    static string Installed() => OperatingSystem.IsWindows() && File.Exists(Installer.Target) && System.Diagnostics.FileVersionInfo.GetVersionInfo(Installer.Target) is { FileMajorPart: var a, FileMinorPart: var b, FileBuildPart: var c } ? $"{a}.{b}.{c}" : DpState.Version;

    static async Task RenewHelper()
    {
        try
        {
            string me = Installer.HelperTarget, old = me + ".old";
            await using (var from = File.OpenRead(Installer.Target)) await using (var to = File.Create(me + ".new")) await from.CopyToAsync(to);
            File.Delete(old);
            File.Move(me, old);
            File.Move(me + ".new", me);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.WriteLine("The helper keeps its earlier version: " + e.Message); }
    }

    /// <summary>The service deletes the files itself. The helper must not delete anything in a folder that the service controls.</summary>
    public static void Clean() { try { File.Delete(Ready); if (Directory.Exists(Folder)) Directory.Delete(Folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
}

/// <summary>Runs the helper as a Windows service, which the distribution point service may start.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
sealed class UpgradeService : ServiceBase
{
    readonly string _authority;
    public UpgradeService(string authority) { _authority = authority; ServiceName = DpUpgrade.Helper; }
    protected override void OnStart(string[] args) => _ = Task.Run(async () => { try { await DpUpgrade.Apply(_authority); } finally { Stop(); } });
}
