using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenSite.Agent;

/// <summary>
/// A second way to start the agent. Windows does not try again if the service was too slow, but it runs SetupComplete.cmd at the end of Setup
/// (not with a product key of a PC maker). An image may have its own SetupComplete.cmd, which stays as it is apart from one line.
/// </summary>
static class SetupScript
{
    const string Ours = "OpenSiteStart.cmd", Line = "call \"%~dp0" + Ours + "\"\r\n";
    static string Folder(string drive) => Path.Combine(drive + "\\", "Windows", "Setup", "Scripts");

    public static void Add(string drive)
    {
        var folder = Folder(drive);
        Directory.CreateDirectory(folder);
        // 1056: it is running already
        File.WriteAllText(Path.Combine(folder, Ours), """
            @echo off
            rem Makes sure that the OpenSite agent goes on with the installation of this computer
            for /l %%i in (1,1,5) do (
              sc.exe start OpenSiteAgent >nul 2>&1
              if not errorlevel 1 exit /b 0
              if errorlevel 1056 if not errorlevel 1057 exit /b 0
              ping -n 11 127.0.0.1 >nul
            )
            exit /b 0
            """.ReplaceLineEndings("\r\n") + "\r\n");
        var file = Path.Combine(folder, "SetupComplete.cmd");
        var before = File.Exists(file) ? File.ReadAllText(file, Encoding.Latin1) : "";
        if (!before.Contains(Ours)) File.WriteAllText(file, Line + before, Encoding.Latin1);
    }

    public static void Remove(string drive)
    {
        var folder = Folder(drive);
        var file = Path.Combine(folder, "SetupComplete.cmd");
        if (File.Exists(file) && File.ReadAllText(file, Encoding.Latin1) is var text && text.Contains(Line))
            if (text.Replace(Line, "") is { Length: > 0 } rest) File.WriteAllText(file, rest, Encoding.Latin1); else File.Delete(file);
        if (Directory.Exists(folder)) File.Delete(Path.Combine(folder, Ours));
    }
}

/// <summary>The values of the step for network settings.</summary>
static partial class NetworkValues
{
    /// <summary>Checks everything here, because the values may come from variables and end up in a script.</summary>
    public static (string Address, int Prefix, string Gateway, string[] Dns, string Suffix) Check(string address, string prefix, string gateway, string dns, string suffix)
    {
        static string Ip(string s, string what) => IPAddress.TryParse(s.Trim(), out var a) && a.AddressFamily == AddressFamily.InterNetwork && a.ToString() == s.Trim() ? a.ToString() : throw new StepException($"\"{s}\" is not a valid {what}.");
        if (!int.TryParse(prefix.Trim(), out var bits) || bits is < 8 or > 30) throw new StepException($"\"{prefix}\" is not a valid prefix length.");
        if (suffix.Length > 0 && !SuffixName().IsMatch(suffix)) throw new StepException($"\"{suffix}\" is not a valid DNS suffix.");
        var servers = dns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(d => Ip(d, "DNS server")).ToArray();
        if (servers.Length == 0) throw new StepException("A fixed address needs at least one DNS server.");
        return (Ip(address, "address"), bits, gateway.Trim().Length == 0 ? "" : Ip(gateway, "gateway"), servers, suffix);
    }
    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-]{0,250}[A-Za-z0-9])?$")] private static partial Regex SuffixName();
}
