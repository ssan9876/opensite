using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using OpenSite.Protocol;

namespace OpenSite.Agent;

/// <summary>The real computer.</summary>
sealed class Machine(string dir) : IMachine
{
    static readonly string System32 = Environment.SystemDirectory;
    static readonly string PowerShell = Path.Combine(System32, "WindowsPowerShell", "v1.0", "powershell.exe");

    public DateTimeOffset Now => DateTimeOffset.UtcNow;
    public DateTimeOffset BootTime => DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64);
    public TimeZoneInfo Zone => TimeZoneInfo.Local;

    public MachineFacts Facts()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        // Windows shows a little less memory than is built in, so round up to whole gigabytes
        var memory = (long)Math.Ceiling(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (double)(1 << 30)) * 1024;
        return new(Environment.OSVersion.Version.Build, RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "Arm64" : "x64", k?.GetValue("InstallationType") as string is { } t && t != "Client", memory, new DriveInfo(Path.GetPathRoot(System32)!).AvailableFreeSpace >> 20);
    }

    public async Task<bool> Detect(DetectionRule r, CancellationToken ct)
    {
        switch (r.Kind)
        {
            case "file":
            {
                var path = Environment.ExpandEnvironmentVariables(r.Path);
                if (r.Test == "exists") return File.Exists(path) || Directory.Exists(path);
                if (!File.Exists(path)) return false;
                var v = FileVersionInfo.GetVersionInfo(path);
                return AtLeast($"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}.{v.FilePrivatePart}", r.Value);
            }
            case "registry":
            {
                var i = r.Path.IndexOf('\\');
                using var root = RegistryKey.OpenBaseKey(r.Path[..i] switch { "HKLM" => RegistryHive.LocalMachine, "HKCR" => RegistryHive.ClassesRoot, "HKU" => RegistryHive.Users, _ => throw new InvalidDataException("Unknown registry root.") }, r.Wow64 ? RegistryView.Registry32 : RegistryView.Registry64);
                using var key = root.OpenSubKey(r.Path[(i + 1)..].TrimEnd('\\'));
                if (key is null) return false;
                if (r.Test == "exists" && string.IsNullOrEmpty(r.Name)) return true;
                var value = key.GetValue(r.Name ?? "") switch { null => null, string[] list => string.Join("\n", list), byte[] b => Convert.ToHexString(b), var x => Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture) };
                return value is not null && (r.Test == "exists" || (r.Test == "version" ? AtLeast(value, r.Value) : string.Equals(value, r.Value, StringComparison.OrdinalIgnoreCase)));
            }
            case "msi":
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + r.Path);
                    if (key?.GetValue("WindowsInstaller") is 1 && (r.Test == "exists" || AtLeast(key.GetValue("DisplayVersion") as string ?? "", r.Value))) return true;
                }
                return false;
            case "script":
            {
                var file = Path.Combine(dir, $"detect-{Guid.NewGuid():N}.ps1");
                await File.WriteAllTextAsync(file, r.Path, new UTF8Encoding(true), ct); // Windows PowerShell needs the mark to read UTF-8
                try
                {
                    using var p = Process.Start(new ProcessStartInfo(PowerShell) { ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file }, WorkingDirectory = System32, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true })!;
                    p.StandardInput.Close();
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(TimeSpan.FromMinutes(5));
                    try
                    {
                        var errors = p.StandardError.ReadToEndAsync(limit.Token);
                        var output = await p.StandardOutput.ReadToEndAsync(limit.Token);
                        await p.WaitForExitAsync(limit.Token);
                        if (p.ExitCode != 0) throw new InvalidOperationException($"The script ended with code {p.ExitCode}. {(await errors).Trim()}");
                        return output.Trim().Length > 0;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { p.Kill(true); throw new TimeoutException("The script took longer than 5 minutes."); }
                }
                finally { File.Delete(file); }
            }
            default: throw new InvalidDataException($"This agent does not know the detection type \"{r.Kind}\".");
        }
    }

    /// <summary>Compares number by number; text such as "v1.2 beta" counts as 1.2.</summary>
    public static bool AtLeast(string have, string? want)
    {
        static long[] Parts(string s) { var m = System.Text.RegularExpressions.Regex.Match(s, @"\d{1,9}(\.\d{1,9})*"); return m.Success ? m.Value.Split('.').Select(long.Parse).ToArray() : []; }
        long[] a = Parts(have), b = Parts(want ?? "");
        if (a.Length == 0) return false;
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            long x = i < a.Length ? a[i] : 0, y = i < b.Length ? b[i] : 0;
            if (x != y) return x > y;
        }
        return true;
    }

    /// <summary>Finds the program in the content folder first, then where Windows looks. Batch files, scripts and .msi files get the program that runs them.</summary>
    public static (string File, string Arguments) Parse(string command, string folder)
    {
        command = Environment.ExpandEnvironmentVariables(command.Trim());
        string program, rest;
        if (command.StartsWith('"')) { var end = command.IndexOf('"', 1); if (end < 0) throw new InvalidOperationException("The command has a quotation mark that is not closed."); (program, rest) = (command[1..end], command[(end + 1)..].Trim()); }
        else { var end = command.IndexOf(' '); (program, rest) = end < 0 ? (command, "") : (command[..end], command[(end + 1)..].Trim()); }
        if (!Path.IsPathFullyQualified(program))
            foreach (var name in new[] { program, program + ".exe", program + ".cmd", program + ".bat" })
                if (File.Exists(Path.Combine(folder, name))) { program = Path.GetFullPath(Path.Combine(folder, name)); break; }
        return Path.GetExtension(program).ToLowerInvariant() switch
        {
            ".cmd" or ".bat" => (Path.Combine(System32, "cmd.exe"), $"/d /s /c \"\"{program}\" {rest}\""),
            ".ps1" => (PowerShell, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{program}\" {rest}"),
            ".msi" => (Path.Combine(System32, "msiexec.exe"), $"/i \"{program}\" /qn /norestart {rest}"),
            _ => (program, rest)
        };
    }

    public async Task<int> Run(string command, string folder, TimeSpan limit, CancellationToken ct)
    {
        var (file, arguments) = Parse(command, folder);
        Process p;
        try { p = Process.Start(new ProcessStartInfo(file, arguments) { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true })!; }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode is 2 or 3) { throw new InvalidOperationException($"{Path.GetFileName(file)} was not found. Paths with spaces need quotation marks."); }
        using (p)
        using (var time = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            time.CancelAfter(limit);
            try { await p.WaitForExitAsync(time.Token); return p.ExitCode; }
            // When the agent itself stops, the installer is left to finish; detection finds the result later
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { p.Kill(true); throw new TimeoutException($"The command was stopped because it took longer than {limit.TotalMinutes:0} minutes."); }
        }
    }

    public void Restart(int minutes, string reason)
    {
        if (Environment.GetEnvironmentVariable("OPENSITE_AGENT_NO_RESTART") is not null) { Log.Write("The restart was left out, because OPENSITE_AGENT_NO_RESTART is set."); return; }
        if (OsdSteps.MiniWindows) { _ = Task.Delay(TimeSpan.FromMinutes(minutes)).ContinueWith(_ => OsdSteps.Reboot()); return; } // it has no shutdown.exe
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(System32, "shutdown.exe")) { ArgumentList = { "/r", "/t", (minutes * 60).ToString(), "/d", "p:4:2", "/c", reason }, UseShellExecute = false, CreateNoWindow = true });
    }
}
