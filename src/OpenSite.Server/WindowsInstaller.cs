using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace OpenSite.Server;

/// <summary>Double-clicking the setup exe copies it to Program Files, registers the service and opens the wizard.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsInstaller
{
    const string Service = "OpenSiteServer", Rule = "OpenSite Site Server";
    static string Target => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenSite", "opensite-server.exe");

    static bool Elevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static int? Relaunch(string verb)
    {
        if (Elevated()) return null;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, verb) { UseShellExecute = true, Verb = "runas" })!;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception) { Console.Error.WriteLine("Administrator rights are needed to install the service."); return 5; }
    }

    static int Run(string exe, params string[] args)
    {
        var i = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe)) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var a in args) i.ArgumentList.Add(a);
        using var p = Process.Start(i)!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }

    static void Must(string what, string exe, params string[] args)
    {
        Console.WriteLine(what + "...");
        if (Run(exe, args) is var code and not 0) throw new InvalidOperationException($"{what} failed with code {code}.");
    }

    /// <summary>Windows lets every user create folders in ProgramData, so someone could have prepared this one with their own files or access.</summary>
    static void CheckDataFolder()
    {
        var root = new DirectoryInfo(Environment.GetEnvironmentVariable("OPENSITE_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenSite"));
        if (!root.Exists) return;
        var acl = root.GetAccessControl();
        var owner = (SecurityIdentifier?)acl.GetOwner(typeof(SecurityIdentifier));
        using var me = WindowsIdentity.GetCurrent();
        bool Trusted(SecurityIdentifier? s) => s is not null && (s.IsWellKnown(WellKnownSidType.LocalSystemSid) || s.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || s == me.User);
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0 || !Trusted(owner) || !acl.AreAccessRulesProtected
            || acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>().Any(r => r.AccessControlType == System.Security.AccessControl.AccessControlType.Allow && !Trusted((SecurityIdentifier)r.IdentityReference)))
            throw new InvalidOperationException($"{root.FullName} already exists and other users may have access to it. Check its contents, then rename or delete it and run setup again.");
    }

    static void StopService()
    {
        Run("sc.exe", "stop", Service);
        foreach (var p in Process.GetProcessesByName("opensite-server"))
            using (p)
                try { if (string.Equals(p.MainModule?.FileName, Target, StringComparison.OrdinalIgnoreCase)) p.WaitForExit(30000); }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
    }

    static bool Confirm()
    {
        Console.WriteLine($"""
            OpenSite site server {Info.Version}

            This changes the following on this computer:
              - copies the program to {Target}
              - adds the Windows service "OpenSite Site Server", which starts with Windows
              - opens TCP ports {DataDirectory.DefaultPort} and 8646 and UDP ports 67, 69 and 4011 for it in Windows Firewall (domain and private networks)
            If it is already installed, it is stopped and replaced by this version. Make a backup first.

            To remove it later: "{Target}" uninstall
            Privacy: nothing is sent to the makers of OpenSite.

            """);
        Console.Write("Install now? [y/N] ");
        return Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes";
    }

    /// <param name="confirmed">The person already agreed, before Windows asked for administrator rights.</param>
    public static int Install(bool openBrowser, bool confirmed)
    {
        if (openBrowser && !confirmed && !Confirm()) { Console.WriteLine("Nothing was changed. To install without this question, use: install --quiet"); return 1; }
        if (Relaunch(openBrowser ? "install --confirmed" : "install --quiet") is { } code) return code;
        CheckDataFolder();
        var upgrade = Run("sc.exe", "query", Service) == 0;
        if (upgrade) { Console.WriteLine("Stopping the current version..."); StopService(); }
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        File.Copy(Environment.ProcessPath!, Target, overwrite: true);
        if (!upgrade)
        {
            Must("Registering the service", "sc.exe", "create", Service, "binPath=", $"\"{Target}\" run", "start=", "auto", "DisplayName=", "OpenSite Site Server");
            Run("sc.exe", "description", Service, "OpenSite site server and management point.");
            Run("sc.exe", "failure", Service, "reset=", "86400", "actions=", "restart/5000/restart/30000/restart/60000");
        }
        // Also on an upgrade, because newer versions use more ports
        {
            Run("netsh.exe", "advfirewall", "firewall", "delete", "rule", $"name={Rule}");
            Must("Allowing the console port through Windows Firewall (domain and private networks)", "netsh.exe", "advfirewall", "firewall", "add", "rule", $"name={Rule}", "dir=in", "action=allow", "protocol=TCP",
                $"localport={DataDirectory.DefaultPort},8646", "profile=domain,private", $"program={Target}");
            Must("Allowing the network boot ports through Windows Firewall", "netsh.exe", "advfirewall", "firewall", "add", "rule", $"name={Rule}", "dir=in", "action=allow", "protocol=UDP", "localport=67,69,4011", "profile=domain,private", $"program={Target}");
        }
        var data = new DataDirectory();
        var url = $"https://localhost:{DataDirectory.DefaultPort}/";
        if (data.LoadConfig() is null) url += "#setup=" + data.SetupToken();
        Must("Starting the service", "sc.exe", "start", Service);
        Console.WriteLine($"Installed. Continue in your browser:\n  {url}\nThe browser warns about the certificate the first time, because this server issued it itself.");
        if (openBrowser) { Thread.Sleep(3000); Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        return 0;
    }

    public static int Uninstall()
    {
        if (Relaunch("uninstall") is { } code) return code;
        StopService();
        Run("sc.exe", "delete", Service);
        Run("netsh.exe", "advfirewall", "firewall", "delete", "rule", $"name={Rule}");
        try { File.Delete(Target); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.WriteLine($"Delete {Target} by hand: {e.Message}"); }
        Console.WriteLine($"Removed. Settings in {new DataDirectory().Root} and the database were kept.");
        return 0;
    }
}
