using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

// Spike engine. State is a plain "next step" number written BEFORE each step's reboot point.
// WARNING: wipes disk 0. It refuses to run unless the server hands it the lab token.
const string Server = "http://10.77.0.1:8080";
const string StateFile = @"C:\OpenSite\state.txt";
var resumeFile = Environment.GetEnvironmentVariable("SystemDrive") + @"\OpenSite\state.txt";
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(60) };

var online = false;
void Log(string s)
{
    var line = $"[{Environment.TickCount64 / 1000}s] {s}";
    Console.WriteLine(line);
    if (!online) return;
    try { http.PostAsync(Server + "/log", new StringContent(line, Encoding.UTF8)).Wait(TimeSpan.FromSeconds(20)); } catch { }
}

int Run(string exe, string args, int lines = 4)
{
    Log($"> {exe} {args}");
    using var p = Process.Start(new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
    var err = p.StandardError.ReadToEndAsync();
    var o = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    var tail = string.Join(lines > 4 ? "\n" : " | ", (o + err.Result).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).TakeLast(lines));
    Log($"  exit {p.ExitCode}: {tail}");
    return p.ExitCode;
}

void Must(string exe, string args) { if (Run(exe, args) != 0) throw new Exception($"{exe} failed"); }

try
{
    Console.WriteLine("OpenSite spike engine starting; waiting for network...");
    string? token = null;
    for (var i = 0; i < 60 && token is null; i++)
    {
        try { token = (await http.GetStringAsync(Server + "/token")).Trim(); }
        catch (Exception e)
        {
            Console.WriteLine(e.Message);
            if (i == 2)
            {
                // In the emulated lab, wpeinit leaves the NIC uninstalled (CM_PROB_REINSTALL); loading its INF fixes it.
                Run("drvload", Environment.GetEnvironmentVariable("SystemRoot") + @"\INF\net1ix64.inf");
                Run("wpeutil", "InitializeNetwork");
            }
            await Task.Delay(5000);
        }
    }
    online = token is not null;
    if (token != "opensite-lab-wipe-ok") throw new Exception("no lab token; refusing to touch the disk");

    Log($"ENGINE UP os={Environment.OSVersion.Version} arch={RuntimeInformation.ProcessArchitecture} aot={!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported} dir={AppContext.BaseDirectory} sysdrive={Environment.GetEnvironmentVariable("SystemDrive")}");
    var sb = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled", null);
    Log($"SecureBoot={sb ?? "unknown"}");

    if (File.Exists(resumeFile))
    {
        Log($"RESUMED at step {File.ReadAllText(resumeFile).Trim()} from {AppContext.BaseDirectory}");
        File.WriteAllText(resumeFile, "done");
        Log("SPIKE COMPLETE");
        Run("wpeutil", "shutdown");
        return;
    }

    var dp = Path.Combine(Path.GetTempPath(), "dp.txt");
    File.WriteAllText(dp, "select disk 0\nclean\nconvert gpt\ncreate partition efi size=260\nformat quick fs=fat32\nassign letter=S\ncreate partition msr size=16\ncreate partition primary\nformat quick fs=ntfs\nassign letter=C\n");
    Must("diskpart", $"/s {dp}");

    Directory.CreateDirectory(@"C:\OpenSite");
    Log("downloading image");
    using (var s = await http.GetStreamAsync(Server + "/os.wim"))
    using (var f = File.Create(@"C:\OpenSite\os.wim")) await s.CopyToAsync(f);
    Log($"downloaded {new FileInfo(@"C:\OpenSite\os.wim").Length} bytes");

    Must("dism", @"/apply-image /imagefile:C:\OpenSite\os.wim /index:1 /applydir:C:\");
    Must("bcdboot", @"C:\Windows /s S: /f UEFI");
    // The stand-in OS is WinPE itself, booted flat from disk.
    Must("bcdedit", @"/store S:\EFI\Microsoft\Boot\BCD /set {default} winpe yes");
    File.WriteAllText(StateFile, "2");
    Log("REBOOTING into applied image");
    Run("wpeutil", "reboot");
}
catch (Exception e) { Log("FAILED " + e); }
