using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using OpenSite.Protocol;

namespace OpenSite.Agent;

/// <summary>Starts a task sequence in Windows PE, and goes on with it in the new Windows.</summary>
static class OsdHost
{
    const string StateName = "state.json", LogName = "osd.log";
    static string Drive => Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
    static string StatePath => Path.Combine(Drive + "\\", OsdSteps.FolderName, StateName);
    /// <summary>A sequence has started on this computer and is not finished.</summary>
    public static bool Waiting => !OsdSteps.FromMemory && File.Exists(StatePath) && Ours(StatePath);
    /// <summary>Everybody may create folders on a Windows drive. What is in the state runs as SYSTEM, so it must come from there too.</summary>
    static bool Ours(string state) => PrivateFiles.Trusted(Path.GetDirectoryName(state)!) && PrivateFiles.Trusted(state);

    // ---- In Windows PE ----

    public static async Task<int> InWindowsPe()
    {
        if (!OsdSteps.FromMemory) { Console.Error.WriteLine($"This command only works in a Windows PE that was started from the network by the site. This system runs from {OsdSteps.SystemDevice}."); await Task.Delay(OsdSteps.MiniWindows ? 60000 : 0); return 2; }
        try { Console.Title = "OpenSite"; } catch (IOException) { }
        Console.WriteLine($"OpenSite operating system deployment, version {AgentState.Version}\n");
        var prompt = false;
        string? problem = null;
        try
        {
            var config = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(Path.Combine(Environment.SystemDirectory, "opensite.json")), ProtocolJson.Default.BootConfig)!;
            await ExtraDrivers();
            await Network();
            var address = await FindSite(config, TimeSpan.FromMinutes(5), CancellationToken.None);
            using var ca = X509CertificateLoader.LoadCertificate(config.Authority);
            using var site = new SiteClient(config.Server, config.Port, ca, null, address);
            if (config.Resume is { } run) return await GoOn(config, address, run);
            var identity = Identity();
            string? password = null;
            OsdOffers offers;
            while (true)
            {
                try { offers = await site.Offers(new(identity, password, config.Deployment, null, config.Key)); }
                catch (SiteException e) when (e.Status == HttpStatusCode.BadRequest && password is not null) { Console.WriteLine(e.Message); offers = new(true, null, false, []); }
                if (!offers.PasswordNeeded) break;
                password = Ask("Password: ", true);
            }
            prompt = offers.CommandPrompt;
            Console.WriteLine($"This computer: {offers.Computer ?? "not known to the site"}, {identity.Manufacturer} {identity.Model}, serial number {identity.SerialNumber ?? "unknown"}");
            if ((offers.Items.FirstOrDefault(i => i.Deployment == config.Deployment) ?? Choose(offers.Items)) is not { } offer) problem = "The site has nothing to install on this computer. If an installation is going on, remove the boot media, so that the computer starts from its disk.";
            else
            {
                var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                var start = await site.StartRun(new(identity, password, offer.Deployment, nonce, config.Key));
                var job = Trust.OpenJob(start.Job, ca, nonce);
                var (end, error) = await Execute(NewState(config with { Deployment = null, Key = null }, address, job, start.Secret, identity), CancellationToken.None);
                if (end == RunEnd.Failed) problem = error;
            }
        }
        catch (Exception e) { problem = e is SiteException or CryptographicException or InvalidDataException or StepException ? e.Message : e.GetBaseException().Message; }
        if (problem is not null) await Stopped(problem, prompt);
        OsdSteps.Reboot();
        await Task.Delay(TimeSpan.FromMinutes(5)); // closing this program would restart Windows PE at once
        return 0;
    }

    static OsdState NewState(BootConfig config, string? address, OsdJob job, string secret, OsdIdentity identity)
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ComputerName"] = job.ComputerName ?? "", ["SerialNumber"] = identity.SerialNumber ?? "", ["Manufacturer"] = identity.Manufacturer ?? "", ["Model"] = identity.Model ?? "",
            ["MacAddress"] = identity.Macs.FirstOrDefault() ?? "", ["Architecture"] = identity.Architecture, ["RunId"] = job.Run.ToString()
        };
        foreach (var v in job.Variables ?? []) all[v.Name] = v.Value;
        return new(config, address, job, secret, all);
    }

    /// <summary>The sequence was in Windows and continues here. Its state is on the disk of that Windows.</summary>
    static async Task<int> GoOn(BootConfig config, string? address, Guid run)
    {
        string? problem = null;
        try
        {
            OsdState? state = null;
            for (var i = 0; i < 20 && state is null; i++, await Task.Delay(1000)) // disks may appear late
                foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady && d.Name[..2] != Drive))
                    if (Path.Combine(d.Name, OsdSteps.FolderName, StateName) is var file && File.Exists(file) && Ours(file) && JsonSerializer.Deserialize(await File.ReadAllBytesAsync(file), OsdJson.Default.OsdState) is { } s && s.Job.Run == run)
                    {
                        state = s with { Site = config, Address = address, Variables = new(s.Variables, StringComparer.OrdinalIgnoreCase) { ["OSDrive"] = d.Name[..2] } };
                        break;
                    }
            if (state is null) problem = "The task sequence that was going on is not on the disks of this computer. An encrypted disk cannot be read here.";
            else if (await Execute(state, CancellationToken.None) is (RunEnd.Failed, var error)) problem = error;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { problem = e.Message; }
        if (problem is not null) await Stopped(problem, false);
        OsdSteps.Reboot();
        await Task.Delay(TimeSpan.FromMinutes(5));
        return 0;
    }

    static OsdOffer? Choose(OsdOffer[] items)
    {
        if (items.FirstOrDefault(i => i.Required) is { } required) { Console.WriteLine($"Starting {required.Name}, which an administrator assigned to this computer."); return required; }
        if (items.Length == 0) return null;
        Console.WriteLine("\nInstalling an operating system erases the disk of this computer.\n");
        for (var i = 0; i < items.Length; i++) Console.WriteLine($"  {i + 1}. {items[i].Name}{(items[i].Description.Length > 0 ? " - " + items[i].Description : "")}");
        Console.WriteLine();
        while (true) if (int.TryParse(Ask("Number to install, or turn the computer off: ", false), out var n) && n > 0 && n <= items.Length) return items[n - 1];
    }

    static string Ask(string label, bool hidden)
    {
        Console.Write(label);
        if (!hidden) return Console.ReadLine()?.Trim() ?? "";
        var text = new StringBuilder();
        while (Console.ReadKey(true) is var k && k.Key != ConsoleKey.Enter)
            if (k.Key == ConsoleKey.Backspace) { if (text.Length > 0) { text.Length--; Console.Write("\b \b"); } }
            else if (!char.IsControl(k.KeyChar)) { text.Append(k.KeyChar); Console.Write('*'); }
        Console.WriteLine();
        return text.ToString();
    }

    static async Task Stopped(string problem, bool prompt)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\n{problem}\n");
        Console.ResetColor();
        Console.WriteLine($"The computer restarts in 5 minutes. Press Enter to restart now{(prompt ? ", or C for a command prompt" : "")}.");
        for (var until = DateTime.UtcNow.AddMinutes(5); DateTime.UtcNow < until; await Task.Delay(200))
        {
            if (!Console.KeyAvailable) continue;
            var key = Console.ReadKey(true).Key;
            if (key == ConsoleKey.Enter) return;
            if (key != ConsoleKey.C || !prompt) continue;
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false })!;
            await p.WaitForExitAsync();
            return;
        }
    }

    // ---- In the new Windows, called by the service ----

    /// <summary>Returns false if the computer is about to restart.</summary>
    public static async Task<bool> Resume(Action installCenter, CancellationToken stop)
    {
        // First-run pages that hang are ended once. If that does not help, waiting is all that is left.
        var ended = Path.Combine(Path.GetDirectoryName(StatePath)!, "setup-ended");
        var late = Environment.TickCount64 + (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        while (!OsdSteps.SetupFinished)
        {
            await Task.Delay(2000, stop);
            if (Environment.TickCount64 < late || File.Exists(ended) || !OsdSteps.EndStuckSetup(Log.Write)) continue;
            File.WriteAllText(ended, "");
            OsdSteps.Reboot();
            return false;
        }
        OsdState state;
        try { state = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(StatePath, stop), OsdJson.Default.OsdState)!; }
        catch (JsonException e) { Log.Write("The saved task sequence cannot be read: " + e.Message); File.Move(StatePath, StatePath + ".bad", true); return true; }
        Log.Write($"Going on with the task sequence {state.Job.Name}.");
        // Without the site most steps cannot work, but a missing network is no reason to give up quickly
        try { state = state with { Address = await FindSite(state.Site, TimeSpan.FromMinutes(30), stop) }; } catch (StepException e) { Log.Write(e.Message); }
        var (end, _) = await Execute(state, stop, installCenter);
        if (end != RunEnd.Restart) return true;
        OsdSteps.Reboot();
        return false;
    }

    /// <summary>Starts a deployed task sequence. True means that Windows PE is ready and the computer must restart; otherwise the sequence is waiting to run here.</summary>
    public static async Task<bool> Begin(AgentState agent, int deployment, CancellationToken stop)
    {
        var identity = Identity();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        using var site = agent.Connect();
        var begin = await site.BeginRun(new(identity, null, deployment, nonce), stop);
        var config = new BootConfig(agent.File.Server, agent.File.Port, agent.File.Authority, await Lookup(agent.File.Server, stop));
        if (begin.Start is { } start)
        {
            Save(NewState(config, null, Trust.OpenJob(start.Job, agent.Authority, nonce), start.Secret, identity));
            return false;
        }
        var work = Path.Combine(Drive + "\\", OsdSteps.FolderName);
        PrivateFiles.SecureFolder(work);
        async Task Download(string name, string manifest, string folder, string[]? only, CancellationToken ct)
        {
            var access = await site.Locate(manifest, ct);
            var done = new HashSet<(string, long)>();
            for (var i = 0; ; i++)
                try { Log.Write($"Downloading {name} from {access.Locations[i].Host}."); using var from = SiteClient.ForContent(access.Locations[i], agent.Authority, agent.Identity, access.Ticket); await ContentDownload.ToFolder(from, manifest, folder, done, (_, _) => { }, ct, only); return; }
                catch (Exception e) when (!ct.IsCancellationRequested && i < access.Locations.Length - 1) { Log.Write("That did not work: " + e.GetBaseException().Message); }
        }
        var stage = new OsdStage(Download, (command, line, ct) => OsdSteps.Execute(command, work, Log.Write, line, ct), Log.Write);
        try { await stage.Prepare(begin.Boot!, config with { Deployment = deployment, Key = begin.Key }, stop); await stage.Arm(stop); }
        catch (Exception e) when (e is StepException or InvalidDataException) { throw new InvalidOperationException(e.Message); }
        return true;
    }

    /// <summary>Windows PE may not be able to look up the name.</summary>
    static async Task<string[]> Lookup(string server, CancellationToken stop)
    {
        try { return (await Dns.GetHostAddressesAsync(server, System.Net.Sockets.AddressFamily.InterNetwork, stop)).Where(a => !IPAddress.IsLoopback(a)).Select(a => a.ToString()).ToArray(); }
        catch (System.Net.Sockets.SocketException) { return []; }
    }

    // ---- Both ----

    static async Task<(RunEnd End, string? Error)> Execute(OsdState state, CancellationToken stop, Action? installCenter = null)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ca = X509CertificateLoader.LoadCertificate(state.Site.Authority);
        SiteClient Connect() => SiteClient.ForRun(state.Site.Server, state.Site.Port, ca, state.Secret, state.Address);
        OsdRunner? runner = null;
        var report = new Reporter(Connect, () => OsdSteps.Folder(runner!.State), cancel, (state.Job.Variables ?? []).Where(v => v.Hidden && v.Value.Length > 2).Select(v => v.Value).ToArray());
        var steps = new OsdSteps(() => runner!, Connect, report.Log, report.Progress, installCenter ?? (() => { }));
        runner = new(state, steps.Act, steps.Detect, Save, (line, name) => report.Step(runner!.Lines.Take(line + 1).Count(l => l.Step.Type != StepTypes.Group), name), report.Log);
        report.Steps = runner.Lines.Count(l => l.Step.Type != StepTypes.Group);
        runner["InWinPE"] = OsdSteps.FromMemory ? "true" : "false";
        if (!OsdSteps.FromMemory) { runner["OSDrive"] = Drive; runner["EfiDrive"] = null; } // the letters from Windows PE mean nothing here
        Save(runner.State);
        var sending = report.Run();
        using var showing = new CancellationTokenSource();
        var window = OsdSteps.MiniWindows ? null : new ProgressWindow(OsdSteps.Folder(state));
        var shown = window is null ? Task.CompletedTask : Task.Run(async () =>
        {
            while (!showing.IsCancellationRequested)
            {
                window.Update(report.Shown(state.Job.Name), report.Log);
                try { await Task.Delay(1000, showing.Token); } catch (OperationCanceledException) { }
            }
        }, CancellationToken.None);
        RunEnd end;
        string? error = null;
        try { end = await runner.Run(cancel.Token); error = runner.Error; }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { end = RunEnd.Failed; error = "The task sequence was stopped by an administrator."; }
        if (end == RunEnd.Restart && !Firmware.StartWindowsNext(OsdSteps.FromMemory ? runner["EfiDrive"] : null)) report.Log("The firmware could not be told to start from the disk. If the computer starts from the network or a USB stick again, change its boot order.");
        report.Log(end switch { RunEnd.Succeeded => "The task sequence is finished.", RunEnd.Restart => "Restarting.", _ => error ?? "Failed." });
        await report.Finish(end, error, sending, stop);
        showing.Cancel();
        await shown;
        if (end != RunEnd.Restart) window?.Close(); // otherwise it stays until Windows shuts down
        if (end != RunEnd.Restart) Clean(OsdSteps.Folder(runner.State));
        return (end, error);
    }

    static void Save(OsdState s)
    {
        var folder = OsdSteps.Folder(s);
        PrivateFiles.SecureFolder(folder);
        PrivateFiles.Write(Path.Combine(folder, StateName), JsonSerializer.SerializeToUtf8Bytes(s, OsdJson.Default.OsdState));
    }

    /// <summary>Keeps only the log, beside the agent.</summary>
    static void Clean(string folder)
    {
        try
        {
            File.Delete(Path.Combine(folder, StateName)); // first, so that nothing starts again if the rest fails
            var log = Path.Combine(folder, LogName);
            if (!OsdSteps.FromMemory && File.Exists(log)) File.Move(log, Path.Combine(AgentState.Dir, LogName), true);
            Directory.Delete(folder, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"{folder} could not be removed completely: {e.Message}"); }
    }

    static OsdIdentity Identity()
    {
        var b = Smbios.Read();
        var macs = InventoryCollector.Macs();
        return new(b.HardwareId, macs, (string?)b.System["serialNumber"] is { Length: > 0 } s ? Unattend.Name("PC-" + s) : macs.Length > 0 ? Unattend.Name("PC-" + macs[0].Replace(":", "")) : "New computer", (string?)b.System["serialNumber"], (string?)b.System["manufacturer"], (string?)b.System["model"],
            RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(), InventoryCollector.Addresses());
    }

    /// <summary>Finds a way to the site and sets the clock by it. Returns the address to use, or null if the name works.</summary>
    static async Task<string?> FindSite(BootConfig site, TimeSpan patience, CancellationToken stop)
    {
        Console.WriteLine($"Looking for the site server {site.Server}:{site.Port}.");
        Exception? last = null;
        for (var until = Environment.TickCount64 + (long)patience.TotalMilliseconds; Environment.TickCount64 < until; await Task.Delay(3000, stop))
            foreach (var address in (string?[])[null, .. site.Addresses.Distinct()])
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    limit.CancelAfter(TimeSpan.FromSeconds(20));
                    // The time is not verified, but a wrong one only makes certificate checks fail
                    if (await SiteClient.Clock(address ?? site.Server, site.Port, limit.Token) is { } now && (now - DateTimeOffset.UtcNow).Duration() > TimeSpan.FromMinutes(2)) SetClock(now);
                    return address;
                }
                catch (Exception e) when (!stop.IsCancellationRequested) { last = e; }
        throw new StepException($"The site server {site.Server}:{site.Port} cannot be reached. {last?.GetBaseException().Message}");
    }

    static void SetClock(DateTimeOffset now)
    {
        var t = now.UtcDateTime;
        Native.SetSystemTime([(ushort)t.Year, (ushort)t.Month, (ushort)t.DayOfWeek, (ushort)t.Day, (ushort)t.Hour, (ushort)t.Minute, (ushort)t.Second, 0]);
    }

    // ---- Network in Windows PE ----

    static async Task Network()
    {
        for (var i = 0; i < 10; i++) { if (HasAddress()) return; await Task.Delay(1000); }
        // Windows PE does not always pick up a driver that it has
        foreach (var inf in MissingDrivers()) { Console.WriteLine($"Loading the network driver {Path.GetFileName(inf)}."); await Tool("drvload.exe", $"\"{inf}\""); }
        await Tool("wpeutil.exe", "InitializeNetwork");
        for (var i = 0; i < 60; i++) { if (HasAddress()) return; await Task.Delay(1000); }
        throw new StepException(InventoryCollector.Macs().Length == 0 ? "Windows PE has no driver for the network adapter of this computer. Add the driver to the boot image." : "This computer got no network address. Check the cable and the DHCP server.");
    }

    static bool HasAddress() => InventoryCollector.Addresses().Any(a => !a.StartsWith("169.254.") && !a.Contains(':'));

    static async Task Tool(string name, string arguments)
    {
        try { using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, name), arguments) { UseShellExecute = false })!; await p.WaitForExitAsync(); }
        catch (System.ComponentModel.Win32Exception e) { Console.WriteLine($"{name}: {e.Message}"); }
    }

    /// <summary>Drivers that the administrator added to the boot image. Only those for network and storage devices that do not work yet are loaded.</summary>
    static async Task ExtraDrivers()
    {
        var zip = Path.Combine(Environment.SystemDirectory, "drivers.zip");
        if (!File.Exists(zip)) return;
        try
        {
            var missing = Devices.WithoutDriver("CC_01", "CC_02").ToHashSet(StringComparer.OrdinalIgnoreCase);
            Console.WriteLine($"{(missing.Count == 0 ? "All network and storage devices have a driver." : "Looking for drivers for network and storage devices.")}");
            if (missing.Count == 0) return;
            var arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
            var folder = Path.Combine(Drive + "\\", "OpenSite-drivers");
            using var z = System.IO.Compression.ZipFile.OpenRead(zip);
            foreach (var e in z.Entries.Where(e => e.FullName.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)))
            {
                using var m = new MemoryStream();
                using (var s = e.Open()) await s.CopyToAsync(m);
                if (InfFile.Parse(m.ToArray()) is not { } inf || !inf.Architectures.Contains(arch) || !inf.HardwareIds.Any(missing.Contains)) continue;
                // Windows PE has little space, so only the folder of this driver is unpacked
                var dir = e.FullName[..(e.FullName.LastIndexOf('/') + 1)];
                foreach (var f in z.Entries.Where(f => f.FullName.StartsWith(dir, StringComparison.Ordinal) && Manifest.PathProblem(f.FullName) is null))
                {
                    var to = Path.Combine([folder, .. f.FullName.Split('/')]);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    if (!File.Exists(to)) System.IO.Compression.ZipFileExtensions.ExtractToFile(f, to);
                }
                Console.WriteLine($"Loading {e.Name}: {inf.Provider} {inf.Version}.");
                await Tool("drvload.exe", $"\"{Path.Combine([folder, .. e.FullName.Split('/')])}\"");
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { Console.WriteLine("The extra drivers could not be used: " + e.Message); }
    }

    static IEnumerable<string> MissingDrivers()
    {
        var ids = Devices.WithoutDriver("CC_02").ToList();
        if (ids.Count == 0) yield break;
        foreach (var inf in Directory.EnumerateFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF"), "net*.inf"))
        {
            var words = File.ReadAllText(inf).Split([',', '\r', '\n', ' ', '\t', ';', '"'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (ids.Any(words.Contains)) yield return inf;
        }
    }

    /// <summary>Sends progress to the site in the background. A site that is away does not hold up the sequence.</summary>
    sealed class Reporter(Func<SiteClient> connect, Func<string> folder, CancellationTokenSource cancel, string[] hidden)
    {
        readonly Lock _gate = new();
        readonly StringBuilder _log = new();
        readonly SemaphoreSlim _wake = new(0, 1);
        readonly CancellationTokenSource _end = new();
        int _step;
        int? _percent;
        string _name = "Starting", _detail = "";
        bool _changed;
        public int Steps { get; set; }

        public void Log(string line)
        {
            if (line.Length == 0) return;
            line = Mask(line);
            var text = $"{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}";
            Console.WriteLine(line);
            lock (_gate)
            {
                _log.Append(text);
                if (_log.Length > 500_000) _log.Remove(0, _log.Length - 400_000);
                _changed = true;
                try { PrivateFiles.CreateFolder(folder()); File.AppendAllText(Path.Combine(folder(), LogName), text); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        string Mask(string text) { foreach (var h in hidden) text = text.Replace(h, "***"); return text; }
        void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } }
        public void Step(int number, string name) { lock (_gate) { (_step, _name, _detail, _percent, _changed) = (number, name, "", null, true); } Wake(); }
        public SetupProgress Shown(string title) { lock (_gate) return new(title, _step, Steps, Mask(_detail.Length > 0 ? $"{_name}: {_detail}" : _name), _percent); }
        public void Progress(int? percent, string? detail) { lock (_gate) { if (percent == _percent && detail == _detail) return; (_percent, _detail, _changed) = (percent, detail ?? "", true); } }

        public async Task Run()
        {
            while (!_end.IsCancellationRequested)
            {
                try { await Send(SoftwareStates.Running, null, _end.Token); }
                catch (SiteException e) when (e.Status == HttpStatusCode.Unauthorized) { cancel.Cancel(); return; }
                catch (Exception) { }
                try { await _wake.WaitAsync(TimeSpan.FromSeconds(3), _end.Token); } catch (OperationCanceledException) { }
            }
        }

        async Task Send(string state, string? message, CancellationToken stop)
        {
            OsdProgress p;
            int sent;
            lock (_gate)
            {
                if (!_changed && state == SoftwareStates.Running && message is null) return;
                sent = Math.Min(_log.Length, 150_000);
                p = new(state, _step, Steps, Mask(message ?? (_detail.Length > 0 ? $"{_name}: {_detail}" : _name)), state == SoftwareStates.Running ? _percent : null, _log.ToString(0, sent));
                _changed = _log.Length > sent;
            }
            try { using var site = connect(); await site.Progress(p, stop); lock (_gate) _log.Remove(0, Math.Min(sent, _log.Length)); }
            catch { lock (_gate) _changed = true; throw; }
        }

        public async Task Finish(RunEnd end, string? error, Task sending, CancellationToken stop)
        {
            _end.Cancel();
            await sending;
            // The result matters more than an intermediate state, so it gets more time
            for (var until = Environment.TickCount64 + (end == RunEnd.Restart ? 20_000 : 600_000); Environment.TickCount64 < until;)
                try
                {
                    await Send(end switch { RunEnd.Succeeded => SoftwareStates.Succeeded, RunEnd.Failed => SoftwareStates.Failed, _ => SoftwareStates.Running }, end switch { RunEnd.Succeeded => "Finished", RunEnd.Failed => error, _ => $"{_name}: restarting" }, stop);
                    return;
                }
                catch (SiteException e) when (e.Status == HttpStatusCode.Unauthorized) { return; }
                catch (Exception) when (!stop.IsCancellationRequested) { await Task.Delay(5000, stop); }
        }
    }
}
