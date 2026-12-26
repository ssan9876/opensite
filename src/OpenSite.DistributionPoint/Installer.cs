using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using OpenSite.Protocol;

namespace OpenSite.DistributionPoint;

/// <summary>Installs this program as a Windows service or a systemd unit.</summary>
static class Installer
{
    public const string Service = "OpenSiteDP";
    const string Rule = "OpenSite Distribution Point", Unit = "opensite-dp", UnitFile = $"/etc/systemd/system/{Unit}.service";
    static string Target => OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenSite Distribution Point", "opensite-dp.exe") : "/usr/local/bin/opensite-dp";

    public static bool Elevated()
    {
        if (!OperatingSystem.IsWindows()) return Environment.IsPrivilegedProcess;
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static (int Code, string Output) Run(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, exe) : exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(info)!;
            var error = p.StandardError.ReadToEndAsync();
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, (text + error.Result).Trim());
        }
        catch (Win32Exception e) { return (127, e.Message); }
    }

    static void Must(string what, string exe, params string[] args)
    {
        if (Run(exe, args) is { Code: not 0 } r) throw new InvalidOperationException($"{what} failed with code {r.Code}. {r.Output}");
    }

    static bool Exists() => OperatingSystem.IsWindows() ? Run("sc.exe", "query", Service).Code == 0 : File.Exists(UnitFile);

    static void Stop()
    {
        if (!OperatingSystem.IsWindows()) { Run("systemctl", "stop", Unit); return; }
        Run("sc.exe", "stop", Service);
        foreach (var p in Process.GetProcessesByName("opensite-dp"))
            using (p)
                try { if (string.Equals(p.MainModule?.FileName, Target, StringComparison.OrdinalIgnoreCase)) p.WaitForExit(30000); } catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
    }

    static void Start() => Must("Starting the service", OperatingSystem.IsWindows() ? "sc.exe" : "systemctl", "start", OperatingSystem.IsWindows() ? Service : Unit);

    /// <param name="enroll">Joins the site; called only if this machine is not a distribution point of the site already.</param>
    public static async Task Install(string authority, int port, string content, Func<Task> enroll)
    {
        var dir = DpState.DefaultDir;
        var exists = Exists();
        if (exists) { Console.WriteLine("Stopping the current version..."); Stop(); }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            if (!string.Equals(Environment.ProcessPath, Target, StringComparison.OrdinalIgnoreCase))
            {
                // Replaces the file instead of writing into it, so a running copy is never changed
                File.Copy(Environment.ProcessPath!, Target + ".new", true);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Target + ".new", (UnixFileMode)0b111_101_101);
                File.Move(Target + ".new", Target, true);
            }
            await enroll();
            if (OperatingSystem.IsWindows()) SetUpWindows(exists, port); else SetUpLinux(dir, port, content);
        }
        catch when (exists) { try { Start(); } catch (InvalidOperationException) { } throw; } // an upgrade that failed must not leave the old one stopped
        Start();
        Console.WriteLine($"The distribution point is installed and running on port {port}.");
    }

    static void SetUpWindows(bool exists, int port)
    {
        if (!exists)
        {
            Must("Registering the service", "sc.exe", "create", Service, "binPath=", $"\"{Target}\" run", "start=", "delayed-auto", "DisplayName=", "OpenSite Distribution Point");
            Run("sc.exe", "description", Service, "Stores content of its OpenSite site and hands it to nearby computers.");
            Run("sc.exe", "failure", Service, "reset=", "86400", "actions=", "restart/10000/restart/60000/restart/300000");
        }
        Run("netsh.exe", "advfirewall", "firewall", "delete", "rule", $"name={Rule}");
        Must("Opening the port in Windows Firewall", "netsh.exe", "advfirewall", "firewall", "add", "rule", $"name={Rule}", "dir=in", "action=allow", "protocol=TCP", $"localport={port},8646", "profile=domain,private", $"program={Target}");
        Must("Opening the network boot ports in Windows Firewall", "netsh.exe", "advfirewall", "firewall", "add", "rule", $"name={Rule}", "dir=in", "action=allow", "protocol=UDP", "localport=67,69,4011", "profile=domain,private", $"program={Target}");
    }

    static void SetUpLinux(string dir, int port, string content)
    {
        if (!Directory.Exists("/run/systemd/system")) throw new InvalidOperationException("This Linux system does not use systemd, which the distribution point needs.");
        if (Run("id", Unit).Code != 0) Must("Creating the service account", "useradd", "--system", "--user-group", "--home-dir", dir, "--no-create-home", "--shell", File.Exists("/usr/sbin/nologin") ? "/usr/sbin/nologin" : "/sbin/nologin", Unit);
        PrivateFiles.CreateFolder(content);
        Must("Setting the owner of the data folder", "chown", "-R", $"{Unit}:{Unit}", dir);
        Must("Setting the owner of the content folder", "chown", $"{Unit}:{Unit}", content);
        File.WriteAllText(UnitFile, $"""
            [Unit]
            Description=OpenSite distribution point
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=notify
            ExecStart={Target} run
            User={Unit}
            Group={Unit}
            CacheDirectory={Unit}
            Environment=OPENSITE_DP_DATA={dir} DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/cache/{Unit}
            Restart=on-failure
            RestartSec=5
            NoNewPrivileges=yes
            ProtectSystem=strict
            ReadWritePaths="{dir}" "{content}"
            ProtectHome=yes
            PrivateTmp=yes
            PrivateDevices=yes
            ProtectKernelTunables=yes
            ProtectKernelModules=yes
            ProtectControlGroups=yes
            RestrictSUIDSGID=yes
            RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX AF_NETLINK
            # For network boot, which always uses the ports 67 and 69
            AmbientCapabilities=CAP_NET_BIND_SERVICE
            CapabilityBoundingSet=CAP_NET_BIND_SERVICE

            [Install]
            WantedBy=multi-user.target

            """.ReplaceLineEndings("\n"));
        Must("Loading the service", "systemctl", "daemon-reload");
        Must("Turning on the service", "systemctl", "enable", "--quiet", Unit);
        string[] ports = [$"{port}/tcp", "8646/tcp", "67/udp", "69/udp", "4011/udp"]; // the last four are for network boot
        if (Run("ufw", "status") is { Code: 0 } u && u.Output.Contains("Status: active")) foreach (var p in ports) Must("Opening the port in ufw", "ufw", "allow", p);
        if (Run("firewall-cmd", "--state").Code == 0)
        {
            foreach (var p in ports)
            {
                Must("Opening the port in firewalld", "firewall-cmd", "--permanent", $"--add-port={p}");
                Must("Opening the port in firewalld", "firewall-cmd", $"--add-port={p}");
            }
        }
    }

    public static void Uninstall(bool deleteContent)
    {
        var config = DpState.Load(DpState.DefaultDir)?.Config;
        Stop();
        if (OperatingSystem.IsWindows())
        {
            Run("sc.exe", "delete", Service);
            Run("netsh.exe", "advfirewall", "firewall", "delete", "rule", $"name={Rule}");
        }
        else { Run("systemctl", "disable", Unit); File.Delete(UnitFile); Run("systemctl", "daemon-reload"); }
        foreach (var f in new[] { "dp.json", "identity.pfx", "content.json" }) File.Delete(Path.Combine(DpState.DefaultDir, f));
        // Only the folder this program made and filled is ever deleted
        if (config is not null && Path.Combine(config.Content, "store") is var store && Directory.Exists(store))
            if (deleteContent) Directory.Delete(store, true); else Console.WriteLine($"Downloaded content was kept in {store}.");
        try { File.Delete(Target); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.WriteLine($"Delete {Target} by hand; the program is still in use."); }
        Console.WriteLine("The distribution point was removed. Delete it in the console as well.");
    }
}
