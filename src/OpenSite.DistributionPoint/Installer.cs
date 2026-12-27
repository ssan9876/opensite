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
    internal static string Target => OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenSite Distribution Point", "opensite-dp.exe") : "/usr/local/bin/opensite-dp";

    // The helper that upgrades this program. On Windows it runs from its own copy, because a program that is being replaced should not depend on its file.
    const string HelperUnit = "opensite-dp-upgrade", HelperFile = $"/etc/systemd/system/{HelperUnit}.service", WatchFile = $"/etc/systemd/system/{HelperUnit}.path", Account = @"NT SERVICE\" + Service;
    internal static string HelperTarget => OperatingSystem.IsWindows() ? Path.Combine(Path.GetDirectoryName(Target)!, "opensite-dp-upgrade.exe") : Target + "-upgrade";
    /// <summary>Installed with a helper, so it can be upgraded from the site.</summary>
    public static bool Managed => string.Equals(Environment.ProcessPath, Target, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && File.Exists(OperatingSystem.IsWindows() ? HelperTarget : WatchFile);

    /// <summary>The security ID that Windows gives to a service, made from its name.</summary>
    public static string ServiceSid(string name)
    {
        var hash = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.Unicode.GetBytes(name.ToUpperInvariant()));
        return "S-1-5-80-" + string.Join('-', Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(hash, i * 4)));
    }

    /// <summary>
    /// The content folder, in a file that only administrators can write. The service can change its own settings, so an installer that runs with all rights must not
    /// give away the folder that is named there.
    /// </summary>
    static string FolderFile => OperatingSystem.IsWindows() ? Path.Combine(Path.GetDirectoryName(Target)!, "content.txt") : "/var/lib/opensite-dp-upgrade/content";
    internal static string? KnownContent(DpConfig stored)
    {
        if (File.Exists(FolderFile)) return File.ReadAllText(FolderFile).Trim();
        // Before version 0.7: on Windows the service was SYSTEM, so its settings were safe; on Linux the unit names the folder
        if (OperatingSystem.IsWindows()) return Run("sc.exe", "qc", Service).Output.Contains("LocalSystem", StringComparison.OrdinalIgnoreCase) ? stored.Content : null;
        return File.Exists(UnitFile) && System.Text.RegularExpressions.Regex.Match(File.ReadAllText(UnitFile), "^ReadWritePaths=\"[^\"]*\" \"([^\"]+)\"\\s*$", System.Text.RegularExpressions.RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : null;
    }

    static void NoLink(string folder) { if (new DirectoryInfo(folder) is { Exists: true, LinkTarget: not null }) throw new InvalidOperationException($"{folder} is a link to another folder. Give the real folder with --content."); }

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

    internal static bool Running()
    {
        if (!OperatingSystem.IsWindows()) return Run("systemctl", "is-active", "--quiet", Unit).Code == 0;
        using var s = new System.ServiceProcess.ServiceController(Service);
        return s.Status == System.ServiceProcess.ServiceControllerStatus.Running;
    }

    internal static void Stop()
    {
        if (!OperatingSystem.IsWindows()) { Run("systemctl", "stop", Unit); return; }
        Run("sc.exe", "stop", Service);
        foreach (var p in Process.GetProcessesByName("opensite-dp"))
            using (p)
                try { if (p.Id != Environment.ProcessId && string.Equals(p.MainModule?.FileName, Target, StringComparison.OrdinalIgnoreCase)) p.WaitForExit(30000); } catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
    }

    internal static void Start()
    {
        if (!OperatingSystem.IsWindows()) { Must("Starting the service", "systemctl", "start", Unit); return; }
        Must("Starting the service", "sc.exe", "start", Service);
        using var s = new System.ServiceProcess.ServiceController(Service);
        try { s.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromSeconds(60)); } catch (System.ServiceProcess.TimeoutException) { throw new InvalidOperationException("The service did not start within a minute. Look in the Windows event log."); }
    }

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
            authority = Trust.Fingerprint(DpState.Load(dir)!.Authority); // the enrolment has checked it
            NoLink(dir);
            NoLink(content);
            if (OperatingSystem.IsWindows()) SetUpWindows(exists, dir, port, content, authority); else SetUpLinux(dir, port, content, authority);
        }
        catch when (exists) { try { Start(); } catch (InvalidOperationException) { } throw; } // an upgrade that failed must not leave the old one stopped
        Start();
        Console.WriteLine($"The distribution point is installed and running on port {port}.");
    }

    static void SetUpWindows(bool exists, string dir, int port, string content, string authority)
    {
        // The service has an account of its own that can write to its data and content, and nowhere else. Earlier versions ran as SYSTEM.
        if (exists) Must("Changing the account of the service", "sc.exe", "config", Service, "obj=", Account, "password=", "");
        else
        {
            Must("Registering the service", "sc.exe", "create", Service, "binPath=", $"\"{Target}\" run", "start=", "delayed-auto", "obj=", Account, "DisplayName=", "OpenSite Distribution Point");
            Run("sc.exe", "description", Service, "Stores content of its OpenSite site and hands it to nearby computers.");
            Run("sc.exe", "failure", Service, "reset=", "86400", "actions=", "restart/10000/restart/60000/restart/300000");
        }
        Run("sc.exe", "privs", Service, "SeChangeNotifyPrivilege");
        var sid = ServiceSid(Service);
        Directory.CreateDirectory(content);
        foreach (var folder in new[] { dir, content }) Must($"Giving the service access to {folder}", "icacls.exe", folder, "/grant", $"*{sid}:(OI)(CI)M");
        // On most drives ordinary users may change files in new folders. Computers start from these.
        foreach (var folder in new[] { "store", "boot" }.Select(f => Path.Combine(content, f)))
        {
            Directory.CreateDirectory(folder);
            NoLink(folder);
            Must($"Protecting {folder}", "icacls.exe", folder, "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", $"*{sid}:(OI)(CI)M");
        }
        File.WriteAllText(FolderFile, content);

        // The helper keeps the rights that an upgrade needs. The service may start it, but cannot change it or tell it what to do.
        if (Run("sc.exe", "query", DpUpgrade.Helper).Code == 0) Run("sc.exe", "stop", DpUpgrade.Helper);
        File.Copy(Environment.ProcessPath!, HelperTarget + ".new", true);
        File.Move(HelperTarget + ".new", HelperTarget, true);
        var command = $"\"{HelperTarget}\" upgrade-service --authority {authority}";
        if (Run("sc.exe", "query", DpUpgrade.Helper).Code == 0) Must("Changing the upgrade helper", "sc.exe", "config", DpUpgrade.Helper, "binPath=", command);
        else Must("Registering the upgrade helper", "sc.exe", "create", DpUpgrade.Helper, "binPath=", command, "start=", "demand", "DisplayName=", "OpenSite Distribution Point Upgrade");
        Run("sc.exe", "description", DpUpgrade.Helper, "Installs new versions of the distribution point that the site server has signed.");
        Must("Setting who may start the upgrade helper", "sc.exe", "sdset", DpUpgrade.Helper, $"D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;LCRP;;;{sid})");

        Run("netsh.exe", "advfirewall", "firewall", "delete", "rule", $"name={Rule}");
        Must("Opening the port in Windows Firewall", "netsh.exe", "advfirewall", "firewall", "add", "rule", $"name={Rule}", "dir=in", "action=allow", "protocol=TCP", $"localport={port},8646", "profile=domain,private", $"program={Target}");
        Must("Opening the network boot ports in Windows Firewall", "netsh.exe", "advfirewall", "firewall", "add", "rule", $"name={Rule}", "dir=in", "action=allow", "protocol=UDP", "localport=67,69,4011", "profile=domain,private", $"program={Target}");
    }

    static void SetUpLinux(string dir, int port, string content, string authority)
    {
        if (!Directory.Exists("/run/systemd/system")) throw new InvalidOperationException("This Linux system does not use systemd, which the distribution point needs.");
        if (Run("id", Unit).Code != 0) Must("Creating the service account", "useradd", "--system", "--user-group", "--home-dir", dir, "--no-create-home", "--shell", File.Exists("/usr/sbin/nologin") ? "/usr/sbin/nologin" : "/sbin/nologin", Unit);
        PrivateFiles.CreateFolder(content);
        // Only what the installer made itself, and never what a link points to: the service could have put one there
        string[] own = [dir, content, .. new[] { "dp.json", "identity.pfx" }.Select(f => Path.Combine(dir, f)).Where(File.Exists)];
        Must("Setting the owner of the data and content folders", "chown", ["-h", $"{Unit}:{Unit}", .. own]);
        Directory.CreateDirectory(Path.GetDirectoryName(FolderFile)!);
        File.WriteAllText(FolderFile, content);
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
        File.WriteAllText(HelperFile, $"""
            [Unit]
            Description=Installs new versions of the OpenSite distribution point that the site server has signed

            [Service]
            Type=oneshot
            ExecStartPre=/bin/cp -f {Target} {HelperTarget}
            ExecStart={HelperTarget} upgrade --authority {authority}
            CacheDirectory={HelperUnit}
            Environment=OPENSITE_DP_DATA={dir} DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/cache/{HelperUnit}
            TimeoutStartSec=15min
            PrivateTmp=yes
            ProtectHome=yes

            """.ReplaceLineEndings("\n"));
        File.WriteAllText(WatchFile, $"""
            [Unit]
            Description=Waits for a new version of the OpenSite distribution point

            [Path]
            PathChanged={Path.Combine(dir, "upgrade", "ready")}

            [Install]
            WantedBy=multi-user.target

            """.ReplaceLineEndings("\n"));
        Must("Loading the service", "systemctl", "daemon-reload");
        Must("Turning on the upgrade helper", "systemctl", "enable", "--quiet", "--now", HelperUnit + ".path");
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
        var content = DpState.Load(DpState.DefaultDir)?.Config is { } config ? KnownContent(config) : null;
        Stop();
        if (OperatingSystem.IsWindows())
        {
            Run("sc.exe", "delete", Service);
            Run("sc.exe", "stop", DpUpgrade.Helper);
            Run("sc.exe", "delete", DpUpgrade.Helper);
            File.Delete(Path.Combine(Path.GetDirectoryName(Target)!, "upgrade.txt"));
            File.Delete(FolderFile);
            Run("netsh.exe", "advfirewall", "firewall", "delete", "rule", $"name={Rule}");
        }
        else { Run("systemctl", "disable", Unit); Run("systemctl", "disable", "--now", HelperUnit + ".path"); foreach (var f in new[] { UnitFile, HelperFile, WatchFile, FolderFile }) File.Delete(f); Run("systemctl", "daemon-reload"); }
        foreach (var f in new[] { "dp.json", "identity.pfx", "content.json" }) File.Delete(Path.Combine(DpState.DefaultDir, f));
        // Only the folder this program made and filled is ever deleted
        if (content is not null && Path.Combine(content, "store") is var store && Directory.Exists(store))
            if (deleteContent) Directory.Delete(store, true); else Console.WriteLine($"Downloaded content was kept in {store}.");
        try { File.Delete(Target); File.Delete(HelperTarget); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.WriteLine($"Delete {Target} by hand; the program is still in use."); }
        Console.WriteLine("The distribution point was removed. Delete it in the console as well.");
    }
}
