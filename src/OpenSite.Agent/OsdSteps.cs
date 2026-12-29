using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using OpenSite.Protocol;

namespace OpenSite.Agent;

/// <summary>What the steps of a task sequence do to the real computer.</summary>
sealed partial class OsdSteps(Func<OsdRunner> runner, Func<SiteClient> connect, Action<string> log, Action<int?, string?> progress, Action installCenter)
{
    public const string FolderName = "_OpenSite";
    static readonly string System32 = Environment.SystemDirectory;
    static readonly string SystemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
    /// <summary>True in any Windows PE.</summary>
    public static bool MiniWindows { get { using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT"); return k is not null; } }
    /// <summary>What Windows says its own drive is, such as \Device\HarddiskVolume3 or \Device\Ramdisk{...}.</summary>
    public static string SystemDevice { get { var b = new char[1024]; var n = Native.QueryDosDevice(SystemDrive, b, (uint)b.Length); return n == 0 ? "" : new string(b).Split('\0')[0]; } }
    /// <summary>True only in a Windows PE that runs from memory. Nothing in here erases a disk anywhere else. The drive letter alone says nothing: Windows PE on a disk also uses X:.</summary>
    public static bool FromMemory { get; } = MiniWindows && SystemDevice.StartsWith(@"\Device\Ramdisk", StringComparison.OrdinalIgnoreCase);
    /// <summary>Where the state is kept: in memory at first, on the new Windows drive as soon as there is one.</summary>
    public static string Folder(OsdState s) => Path.Combine((FromMemory && s.Variables.GetValueOrDefault("OSDrive") is { Length: > 0 } d ? d : SystemDrive) + "\\", FolderName);

    OsdRunner R => runner();
    string Work => Folder(R.State);
    string Drive => R["OSDrive"] ?? throw new StepException("No disk has been prepared yet.");

    /// <summary>Also used before there is a run, by a computer that starts one from Windows.</summary>
    public static Task<int> Execute(string command, string folder, Action<string> log, Action<string>? line, CancellationToken stop) => new OsdSteps(null!, null!, log, (_, _) => { }, () => { }).Run(command, folder, TimeSpan.FromMinutes(10), line, stop);

    public Task<bool> Detect(DetectionRule r, CancellationToken stop) { PrivateFiles.CreateFolder(Work); return new Machine(Work).Detect(r, false, stop); }

    public async Task<StepEnd> Act(OsdStep s, CancellationToken stop)
    {
        string Get(string name) => R.Expand(s.Get(name));
        var minutes = int.TryParse(s.Get("timeoutMinutes"), out var t) ? t : 60;
        if (StepTypes.Before.Contains(s.Type) && !FromMemory) throw new StepException("This step only works in Windows PE.");
        if (StepTypes.After.Contains(s.Type) && FromMemory) throw new StepException("This step needs the installed Windows.");
        switch (s.Type)
        {
            case StepTypes.Command:
            {
                var good = s.Get("successCodes") is { Length: > 0 } list ? list.Split(',').Select(x => int.Parse(x)).ToArray() : [0];
                var code = await Run(Get("command"), Work, TimeSpan.FromMinutes(minutes), null, stop);
                if (code is 3010 or 1641 && !FromMemory && !good.Contains(code)) return StepEnd.Restart;
                return good.Contains(code) ? StepEnd.Done : throw new StepException($"The command ended with code {code}.");
            }
            case StepTypes.PowerShell:
            {
                if (!File.Exists(Path.Combine(System32, "WindowsPowerShell", "v1.0", "powershell.exe"))) throw new StepException("This Windows PE image has no PowerShell. Use a command, or run the script after Setup Windows and Agent.");
                PrivateFiles.CreateFolder(Work);
                var file = Path.Combine(Work, $"script-{Guid.NewGuid():N}.ps1");
                await File.WriteAllTextAsync(file, Get("script"), new UTF8Encoding(true), stop);
                try { return await Run($"\"{file}\"", Work, TimeSpan.FromMinutes(minutes), null, stop) is var code and not 0 ? throw new StepException($"The script ended with code {code}.") : StepEnd.Done; }
                finally { File.Delete(file); }
            }
            case StepTypes.Variable: R[s.Get("variable")] = Get("value"); log($"{s.Get("variable")} = {Get("value")}"); return StepEnd.Done;
            case StepTypes.Restart: if (s.Get("target") == "winpe") { await Stage(stop); await Stager.Arm(stop); } return StepEnd.Restart;
            case StepTypes.Prepare: await Prepare(stop); return StepEnd.Restart;
            case StepTypes.Capture: await Capture(Get("name"), s.Get("force") == "true", stop); return StepEnd.Done;
            case StepTypes.Partition: await Partition(s.Get("disk"), stop); return StepEnd.Done;
            case StepTypes.Image: await Apply(int.Parse(s.Get("image")), int.Parse(s.Get("index")), stop); return StepEnd.Done;
            case StepTypes.Drivers: { var p = Package(s); await AddDrivers(new(p, [""]), stop); return StepEnd.Done; }
            case StepTypes.AutoDrivers: await AutoDrivers(stop); return StepEnd.Done;
            case StepTypes.Content:
            {
                var p = Package(s);
                var to = Get("folder") is { Length: > 0 } folder ? Environment.ExpandEnvironmentVariables(folder) : Path.Combine(Work, "content", p.Id.ToString());
                if (!Path.IsPathFullyQualified(to)) throw new StepException($"{to} is not a full path.");
                await Download(p.Name, p.Manifest, to, stop);
                if (s.Get("variable") is { Length: > 0 } name) { R[name] = to; log($"{name} = {to}"); }
                return StepEnd.Done;
            }
            case StepTypes.Settings:
                foreach (var k in new[] { "computerName", "owner", "organization", "timeZone", "language", "keyboard" }) R["Setup_" + k] = Get(k);
                R["Setup_step"] = s.Id;
                return StepEnd.Done;
            case StepTypes.Agent: if (FromMemory) { await PrepareSetup(stop); return StepEnd.Repeat; } if (!MiniWindows && FirstRun.Stop(log)) return StepEnd.Repeat; await FinishSetup(stop); return StepEnd.Done;
            case StepTypes.App: return await Install(int.Parse(s.Get("apps")), null, stop);
            case StepTypes.Program: return await Install(null, R.State.Job.Programs.First(p => p.Id == int.Parse(s.Get("program"))), stop);
            case StepTypes.Domain: await Join(Get("domain"), Get("ou"), Get("user"), await Secret(s.Id, "password", stop), stop); return StepEnd.Restart;
            case StepTypes.BitLocker: await Encrypt(Get("method"), s.Get("everything") == "true", s.Get("directory") == "true", stop); return StepEnd.Done;
            case StepTypes.Network: await Network(s.Get("mode"), Get("address"), Get("prefix"), Get("gateway"), Get("dns"), Get("suffix"), stop); return StepEnd.Done;
            case StepTypes.Updates: return await Updates(s.Get("kinds").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), stop);
            default: throw new StepException($"This agent does not know the step type \"{s.Type}\". Update the site server.");
        }
    }

    async Task<string> Secret(string step, string setting, CancellationToken stop) { using var site = connect(); return await site.Secret(step, setting, stop); }

    /// <summary>Runs a command and copies its output to the log.</summary>
    async Task<int> Run(string command, string folder, TimeSpan limit, Action<string>? line, CancellationToken stop, bool quiet = false)
    {
        PrivateFiles.CreateFolder(folder);
        var (file, arguments) = Machine.Parse(command, folder);
        Process p;
        try { p = Process.Start(new ProcessStartInfo(file, arguments) { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true })!; }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode is 2 or 3) { throw new StepException($"{Path.GetFileName(file)} was not found. Paths with spaces need quotation marks."); }
        using (p)
        using (var time = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            p.StandardInput.Close();
            var count = 0;
            async Task Copy(StreamReader from)
            {
                while (await from.ReadLineAsync() is { } text)
                {
                    text = text.TrimEnd();
                    if (line is not null) line(text);
                    if (!quiet && text.Trim().Length > 0 && (line is null || !text.Contains('%')) && Interlocked.Increment(ref count) <= 400) log("   " + text);
                }
            }
            var copies = Task.WhenAll(Copy(p.StandardOutput), Copy(p.StandardError));
            time.CancelAfter(limit);
            try { await p.WaitForExitAsync(time.Token); }
            catch (OperationCanceledException) { p.Kill(true); if (stop.IsCancellationRequested) throw; throw new StepException($"The command was stopped because it took longer than {limit.TotalMinutes:0} minutes."); }
            // A program that stays running in the background may keep the output open
            await Task.WhenAny(copies, Task.Delay(3000, CancellationToken.None));
            return p.ExitCode;
        }
    }

    async Task Must(string command, CancellationToken stop, Action<string>? line = null, int minutes = 30)
    {
        log("> " + command);
        if (await Run(command, Work, TimeSpan.FromMinutes(minutes), line, stop) is var code and not 0) throw new StepException($"{command.Split(' ')[0]} ended with code {code}.");
    }

    // ---- Disk and image ----

    async Task Partition(string wanted, CancellationToken stop)
    {
        if (R.State.Site.Resume is not null) throw new StepException("The disk is not erased after the sequence was in Windows.");
        Native.GetFirmwareType(out var firmware);
        if (firmware != 2) throw new StepException("This computer started in legacy BIOS mode. Switch its firmware to UEFI.");
        var disks = InventoryCollector.Disks().Select(d => (Number: (int)d["number"]!, Size: (double?)d["sizeGB"] ?? 0, Bus: (string)d["bus"]!, Model: (string)d["model"]!)).ToList();
        foreach (var d in disks) log($"Disk {d.Number}: {d.Model}, {d.Size} GB, {d.Bus}");
        bool Usable((int Number, double Size, string Bus, string Model) d) => d.Size >= 30 && d.Bus is not ("USB" or "SD" or "iSCSI" or "File-backed virtual"); // built-in flash storage reports MMC, memory cards SD
        if (wanted.Length > 0)
        {
            if (disks.All(d => d.Number != int.Parse(wanted))) throw new StepException($"This computer has no disk {wanted}.");
            if (!Usable(disks.First(d => d.Number == int.Parse(wanted)))) throw new StepException($"Disk {wanted} is removable or smaller than 30 GB, so it is left alone.");
        }
        else if (!disks.Any(Usable)) throw new StepException("No internal disk of at least 30 GB was found. The Windows PE image may need a storage driver.");
        var number = wanted.Length > 0 ? int.Parse(wanted) : disks.First(Usable).Number;
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        char Free(string from) => from.First(c => !used.Contains(c));
        var (windows, efi) = (Free("WVUTRQ"), Free("SPONML"));
        PrivateFiles.CreateFolder(Work);
        var script = Path.Combine(Work, "disk.txt");
        await File.WriteAllTextAsync(script, $"select disk {number}\r\nclean\r\nconvert gpt\r\ncreate partition efi size=260\r\nformat quick fs=fat32 label=System\r\nassign letter={efi}\r\ncreate partition msr size=16\r\ncreate partition primary\r\nformat quick fs=ntfs label=Windows\r\nassign letter={windows}\r\nexit\r\n", stop);
        if (!FromMemory) throw new StepException("This step only works in Windows PE."); // checked again right before the one line that cannot be undone
        log($"Erasing disk {number}.");
        await Must($"diskpart.exe /s \"{script}\"", stop);
        if (!Directory.Exists(windows + ":\\") || !Directory.Exists(efi + ":\\")) throw new StepException("The new partitions did not appear.");
        R["OSDrive"] = windows + ":";
        R["EfiDrive"] = efi + ":";
    }

    [GeneratedRegex(@"(\d{1,3})\.\d%")] private static partial Regex Percent();

    async Task Apply(int id, int index, CancellationToken stop)
    {
        var image = R.State.Job.Images.First(i => i.Id == id);
        var folder = Path.Combine(Drive + "\\", FolderName, "image");
        if (new DriveInfo(Drive).AvailableFreeSpace < image.Size + (15L << 30)) throw new StepException("The disk is too small for this image.");
        await Download(image.Name, image.Manifest, folder, stop);
        progress(50, "Applying the image");
        await Must($"dism.exe /English /Apply-Image \"/ImageFile:{Path.Combine(folder, image.File)}\" /Index:{index} /ApplyDir:{Drive}\\", stop, line => { if (Percent().Match(line) is { Success: true } m) progress(50 + int.Parse(m.Groups[1].Value) / 2, "Applying the image"); }, 180);
        Directory.Delete(folder, true);
        if (!Directory.Exists(Path.Combine(Drive + "\\", "Windows", "System32"))) throw new StepException("The image contains no Windows.");
        await Must($"bcdboot.exe {Drive}\\Windows /s {R["EfiDrive"]} /f UEFI", stop);
        R["ImageArchitecture"] = image.Architecture;
    }

    OsdPackage Package(OsdStep s) => R.State.Job.Packages?.FirstOrDefault(p => p.Id.ToString() == s.Get("package")) ?? throw new StepException("The package of this step is missing.");

    async Task AutoDrivers(CancellationToken stop)
    {
        var ids = Devices.HardwareIds();
        OsdDrivers found;
        using (var site = connect()) found = await site.Drivers(new(R["Manufacturer"] ?? "", R["Model"] ?? "", R["ImageArchitecture"] ?? "x64", ids), stop);
        log($"This computer has {ids.Length} hardware IDs. The site has {(found.Sets.Length == 0 ? "no drivers for them" : "drivers in " + string.Join(", ", found.Sets.Select(x => x.Package.Name)))}.");
        foreach (var set in found.Sets) await AddDrivers(set, stop);
    }

    [GeneratedRegex("success", RegexOptions.IgnoreCase)] private static partial Regex Success();

    async Task AddDrivers(OsdDriverSet set, CancellationToken stop)
    {
        if (!Directory.Exists(Path.Combine(Drive + "\\", "Windows", "System32"))) throw new StepException("There is no Windows on the disk yet.");
        var folder = Path.Combine(Drive + "\\", FolderName, $"drivers-{set.Package.Id}");
        await Download(set.Package.Name, set.Package.Manifest, folder, stop, set.Folders);
        progress(null, $"Adding {set.Package.Name}");
        foreach (var f in set.Folders)
        {
            var (good, from) = (0, Path.Combine([folder, .. f.Split('/')]));
            var command = $"dism.exe /English /Image:{Drive}\\ /Add-Driver \"/Driver:{from.TrimEnd('\\')}\" /Recurse";
            log("> " + command);
            var code = await Run(command, Work, TimeSpan.FromMinutes(60), line => { if (line.Contains(".inf", StringComparison.OrdinalIgnoreCase) && Success().IsMatch(line)) good++; }, stop);
            // Packages often also hold drivers for other kinds of Windows, which DISM counts as errors
            if (code != 0 && good == 0) throw new StepException($"No driver of {set.Package.Name} could be added. DISM ended with code {code}.");
            log(code == 0 ? $"Drivers added: {good}." : $"Drivers added: {good}. DISM ended with code {code} because of others that do not fit this Windows.");
        }
        Directory.Delete(folder, true);
    }

    async Task Download(string name, string manifest, string folder, CancellationToken stop, string[]? only = null)
    {
        var done = new HashSet<(string, long)>();
        var shown = -1L;
        for (var attempt = 1; ; attempt++)
        {
            Exception? last = null;
            try
            {
                using var site = connect();
                var access = await site.Locate(manifest, stop);
                foreach (var at in access.Locations)
                    try
                    {
                        log($"Downloading {name} from {at.Host}:{at.Port}.");
                        using var from = Open(access, at);
                        await ContentDownload.ToFolder(from, manifest, folder, done, (have, total) => { var p = total == 0 ? 50 : have * 50 / total; if (Interlocked.Exchange(ref shown, p) != p) progress((int)p, $"Downloading {name}"); }, stop, only);
                        return;
                    }
                    catch (Exception e) when (!stop.IsCancellationRequested) { last = e; log($"That did not work: {e.GetBaseException().Message}"); }
            }
            catch (Exception e) when (!stop.IsCancellationRequested && e is not SiteException { Status: System.Net.HttpStatusCode.Unauthorized }) { last = e; }
            if (attempt == 10) throw new StepException($"{name} could not be downloaded. {(last is SiteException ? last : last?.GetBaseException())?.Message}");
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * attempt)), stop);
        }
    }

    X509Certificate2 Authority => field ??= X509CertificateLoader.LoadCertificate(R.State.Site.Authority);
    SiteClient Open(ContentAccess access, ContentLocation at) => SiteClient.ForContent(at, Authority, null, access.Ticket, at.DpId is null ? R.State.Address : null);

    // ---- Back into Windows PE, and capturing ----

    OsdStage Stager => new((name, manifest, folder, only, stop) => Download(name, manifest, folder, stop, only), async (command, line, stop) => { log("> " + command); return await Run(command, Work, TimeSpan.FromMinutes(10), line, stop); }, log);

    Task Stage(CancellationToken stop) => Stager.Prepare(R.State.Job.Boot ?? throw new StepException("The site sent no boot image for this sequence."), R.State.Site with { Resume = R.State.Job.Run, Addresses = [.. R.State.Site.Addresses.Append(R.State.Address).OfType<string>().Distinct()] }, stop);

    const string SetupState = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Setup\State", Sealed = "IMAGE_STATE_GENERALIZE_RESEAL_TO_OOBE";

    async Task Prepare(CancellationToken stop)
    {
        await Stage(stop); // first, because the network may be gone after sysprep
        if (MiniWindows) log("This is Windows PE on a disk, so there is nothing to generalize.");
        else
        {
            var sysprep = Path.Combine(System32, "Sysprep");
            log("Sysprep removes what belongs to this one computer. This takes a few minutes.");
            var code = await Run($"\"{Path.Combine(sysprep, "sysprep.exe")}\" /generalize /oobe /quit /quiet", Work, TimeSpan.FromMinutes(60), null, stop);
            using var k = Registry.LocalMachine.OpenSubKey(SetupState);
            if (code != 0 || k?.GetValue("ImageState") as string != Sealed)
            {
                var errors = Path.Combine(sysprep, "Panther", "setuperr.log");
                if (File.Exists(errors)) foreach (var line in (await File.ReadAllLinesAsync(errors, stop)).TakeLast(15)) log("   " + line);
                throw new StepException($"Sysprep did not finish (code {code}). The log above usually names the app that prevents it.");
            }
        }
        await Stager.Arm(stop);
    }

    /// <summary>The drive with the Windows to capture. Only one may qualify, so that nobody gets the wrong image.</summary>
    string Installed()
    {
        if (R["OSDrive"] is { Length: > 0 } d) return d;
        var all = DriveInfo.GetDrives().Where(v => v.DriveType == DriveType.Fixed && v.Name[..2] != SystemDrive && v.IsReady && File.Exists(Path.Combine(v.Name, "Windows", "System32", "ntoskrnl.exe"))).Select(v => v.Name[..2]).ToList();
        if (all.Count != 1) throw new StepException(all.Count == 0 ? "No Windows was found on the disks of this computer. An encrypted disk cannot be read here." : $"Several Windows installations were found: {string.Join(", ", all)}.");
        R["OSDrive"] = all[0]; // from now on the state is kept there
        return all[0];
    }

    /// <summary>Works on a registry file of the Windows on the disk.</summary>
    async Task Offline(string drive, string file, Action<RegistryKey> work, CancellationToken stop)
    {
        await Must($"reg.exe load HKLM\\OpenSiteOffline \"{Path.Combine(drive + "\\", "Windows", "System32", "config", file)}\"", stop);
        try { using var k = Registry.LocalMachine.OpenSubKey("OpenSiteOffline", true)!; work(k); }
        finally { GC.Collect(); GC.WaitForPendingFinalizers(); await Must("reg.exe unload HKLM\\OpenSiteOffline", stop); } // open keys would prevent this
    }

    async Task Capture(string name, bool force, CancellationToken stop)
    {
        if (!FromMemory) throw new StepException("This step only works in Windows PE.");
        var drive = Installed();
        var state = "";
        await Offline(drive, "SOFTWARE", k => { using var s = k.OpenSubKey(SetupState["SOFTWARE\\".Length..]); state = s?.GetValue("ImageState") as string ?? "unknown"; }, stop);
        if (state != Sealed)
        {
            if (!force) throw new StepException($"This Windows was not prepared with Sysprep (its state is {state}), so copies of it would clash with each other.");
            log($"This Windows was not prepared with Sysprep. Its state is {state}.");
        }
        // The image must not contain this computer's agent. New computers get their own.
        await Offline(drive, "SYSTEM", k => { foreach (var set in k.GetSubKeyNames().Where(n => n.StartsWith("ControlSet", StringComparison.OrdinalIgnoreCase))) k.DeleteSubKeyTree($@"{set}\Services\OpenSiteAgent", false); }, stop);
        await Offline(drive, "SOFTWARE", k => { using var run = k.OpenSubKey(@"Microsoft\Windows\CurrentVersion\Run", true); run?.DeleteValue("OpenSite Software Center", false); }, stop);
        if (Directory.Exists(AgentFolder(drive))) Directory.Delete(AgentFolder(drive), true);

        var folder = Path.Combine(drive + "\\", FolderName, "capture");
        PrivateFiles.CreateFolder(folder);
        var (file, list) = (Path.Combine(folder, "image.wim"), Path.Combine(folder, "exclude.ini"));
        File.Delete(file);
        await File.WriteAllTextAsync(list, $"[ExclusionList]\r\n\\$ntfs.log\r\n\\hiberfil.sys\r\n\\pagefile.sys\r\n\\swapfile.sys\r\n\\System Volume Information\r\n\\RECYCLER\r\n\\$Recycle.Bin\r\n\\Windows\\CSC\r\n\\{FolderName}\r\n\r\n[CompressionExclusionList]\r\n*.mp3\r\n*.zip\r\n*.cab\r\n*.wim\r\n", stop);
        progress(0, "Capturing");
        await Must($"dism.exe /English /Capture-Image \"/ImageFile:{file}\" /CaptureDir:{drive}\\ \"/Name:{name.Replace("\"", "")}\" /Compress:max \"/ConfigFile:{list}\" \"/ScratchDir:{folder}\"", stop, line => { if (Percent().Match(line) is { Success: true } m) progress(int.Parse(m.Groups[1].Value) * 6 / 10, "Capturing"); }, 600);

        // Sent in parts, so that a short interruption costs one part and not everything
        await using var f = new FileStream(file, FileMode.Open, FileAccess.Read);
        log($"The image has {f.Length >> 20} MB. Sending it to the site.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var part = new byte[16 << 20];
        long hashed = 0;
        for (var (at, failures) = (-1L, 0); at < f.Length;)
            try
            {
                using var site = connect();
                if (at < 0) at = await site.Upload(0, ReadOnlyMemory<byte>.Empty, stop);
                while (at < f.Length)
                {
                    f.Position = at;
                    var n = await f.ReadAtLeastAsync(part, part.Length, false, stop);
                    var next = await site.Upload(at, part.AsMemory(0, n), stop);
                    if (next > f.Length) throw new StepException("The site has another file for this run.");
                    if (at == hashed && next == at + n) { hash.AppendData(part, 0, n); hashed = next; }
                    (at, failures) = (next, 0);
                    progress(60 + (int)(at * 40 / f.Length), "Sending the image");
                }
            }
            catch (Exception e) when (!stop.IsCancellationRequested && e is not StepException and not SiteException { Status: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.BadRequest })
            {
                if (++failures == 20) throw new StepException("The image could not be sent. " + (e is SiteException ? e : e.GetBaseException()).Message);
                log("Sending did not work yet: " + (e is SiteException ? e : e.GetBaseException()).Message);
                at = -1;
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * failures)), stop);
            }
        if (hashed != f.Length) { f.Position = hashed; for (int n; (n = await f.ReadAsync(part, stop)) > 0;) hash.AppendData(part, 0, n); }
        progress(100, "The site checks the image");
        using (var site = connect()) await site.Captured(new(name, Convert.ToHexStringLower(hash.GetHashAndReset()), f.Length), stop);
        log($"The site has the image {name}. Distribute it before you use it.");
        f.Close();
        Directory.Delete(folder, true);
    }

    // ---- Windows Setup and the agent ----

    static string AgentFolder(string drive) => Path.Combine(drive + "\\", "Program Files", "OpenSite Agent");
    static string[] AnswerFiles(string drive) => [Path.Combine(drive + "\\", "Windows", "Panther", "unattend.xml"), Path.Combine(drive + "\\", "Windows", "Panther", "Unattend", "unattend.xml"), Path.Combine(drive + "\\", "Windows", "System32", "Sysprep", "unattend.xml")];

    async Task PrepareSetup(CancellationToken stop)
    {
        var name = Unattend.Name(R["Setup_computerName"] is { Length: > 0 } n ? n : R.State.Job.ComputerName ?? R["ComputerName"] ?? "");
        log($"The computer will be called {name}.");
        R["ComputerName"] = name;
        string? key = null;
        if (R["Setup_step"] is { Length: > 0 } step) try { key = await Secret(step, "productKey", stop); } catch (SiteException e) when (e.Status == System.Net.HttpStatusCode.NotFound) { }
        Directory.CreateDirectory(AgentFolder(Drive));
        File.Copy(Environment.ProcessPath!, Path.Combine(AgentFolder(Drive), "opensite-agent.exe"), true);
        SetupScript.Add(Drive);
        var file = AnswerFiles(Drive)[0];
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // Meets every password rule; nobody ever learns it
        await File.WriteAllBytesAsync(file, Unattend.Build(new(name, "aA1!" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)), key, R["Setup_owner"], R["Setup_organization"], R["Setup_timeZone"], R["Setup_language"], R["Setup_keyboard"], R["ImageArchitecture"] ?? "x64", await ImageLanguage(stop))), stop);
    }

    /// <summary>The language that the installed image speaks. It is the only one that Windows Setup can be told to use.</summary>
    async Task<string?> ImageLanguage(CancellationToken stop)
    {
        string? found = null;
        var code = await Run($"dism.exe /English /Image:{Drive}\\ /Get-Intl", Work, TimeSpan.FromMinutes(30), line => found ??= Unattend.LanguageIn(line), stop);
        log(found is null ? $"The language of the image could not be read (code {code})." : $"The image is in {found}.");
        return found;
    }

    async Task FinishSetup(CancellationToken stop)
    {
        foreach (var f in AnswerFiles(SystemDrive).Where(File.Exists)) File.Delete(f); // Delete fails if the folder is missing
        if (MiniWindows) log("This is Windows PE on a disk, so there are no accounts to set up.");
        else
        {
            string? password = null;
            if (R["Setup_step"] is { Length: > 0 } step) try { password = await Secret(step, "adminPassword", stop); } catch (SiteException e) when (e.Status == System.Net.HttpStatusCode.NotFound) { }
            Accounts.SetAdministrator(password);
            FirstRun.CleanUp(log);
            StartTime.Restore();
            SetupScript.Remove(SystemDrive);
            log(password is null ? "The local administrator account was switched off." : "The local administrator password was set.");
        }
        for (var attempt = 1; ; attempt++)
            try
            {
                using var site = connect();
                var agent = await AgentState.Enroll(R.State.Site.Server, R.State.Site.Port, Trust.Fingerprint(Authority), await site.EnrollToken(stop), stop);
                log($"The agent is enrolled as {agent.File.DeviceId}.");
                break;
            }
            catch (Exception e) when (attempt < 5 && !stop.IsCancellationRequested) { log("Enrolment did not work yet: " + e.GetBaseException().Message); await Task.Delay(15000, stop); }
        installCenter();
    }

    /// <summary>Uses the same engine as ordinary deployments, with one deployment that is due now.</summary>
    async Task<StepEnd> Install(int? app, ProgramDef? program, CancellationToken stop)
    {
        if (R.State.Job.Apps.FirstOrDefault(a => a.Id == app) is { } chosen && chosen.Types.Any(t => t.AsUser)) throw new StepException($"{chosen.Name} installs as the signed-in user, but nobody is signed in during a task sequence. Deploy it to a collection instead.");
        var dir = Path.Combine(Work, "software-" + Guid.NewGuid().ToString("N")[..8]);
        PrivateFiles.CreateFolder(dir);
        var engine = new SoftwareEngine(new Machine(dir), dir, connect, Open, log);
        engine.Load();
        var past = DateTimeOffset.UtcNow.AddMinutes(-1);
        var policy = new SoftwarePolicy(R.State.Job.Apps, [new(1, app, program, false, true, past, past, true, false, true, 1, 0)], [], 60);
        engine.Update(policy, false);
        try
        {
            for (var until = DateTime.UtcNow.AddMinutes(20); ;)
            {
                await engine.Pass(stop);
                var i = engine.View().Single();
                switch (i.State)
                {
                    case SoftwareStates.Succeeded: return StepEnd.Done;
                    case SoftwareStates.RestartNeeded: return StepEnd.Restart;
                    case SoftwareStates.Waiting when DateTime.UtcNow < until: await Task.Delay(15000, stop); engine.Update(policy, true); break; // files not reachable yet
                    default: throw new StepException(i.Message ?? i.State);
                }
            }
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    async Task Join(string domain, string ou, string user, string password, CancellationToken stop)
    {
        if (!user.Contains('\\') && !user.Contains('@')) user = $"{domain}\\{user}";
        for (var attempt = 1; ; attempt++)
        {
            var code = Native.NetJoinDomain(null, domain, ou.Length == 0 ? null : ou, user, password, 0x1 | 0x2 | 0x20); // join, create the account, also if joined already
            if (code == 0) { log($"Joined {domain}."); return; }
            var text = new System.ComponentModel.Win32Exception(code).Message;
            if (attempt == 5 || code is 5 or 1326 or 1327 or 1331 or 1909 or 8557) throw new StepException($"Joining {domain} failed with code {code}: {text}"); // trying a wrong password again could lock the account
            log($"Joining did not work yet, code {code}: {text}");
            await Task.Delay(20000, stop);
        }
    }

    public static void Reboot()
    {
        // Windows PE has no shutdown.exe, and wpeutil exists only there
        var (file, arguments) = MiniWindows ? ("wpeutil.exe", "reboot") : ("shutdown.exe", "/r /f /t 5 /d p:4:2");
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(System32, file), arguments) { UseShellExecute = false, CreateNoWindow = true });
    }

    /// <summary>Windows Setup, including the first-run pages, has finished.</summary>
    public static bool SetupFinished
    {
        get
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Setup");
            return k is null || k.GetValue("SystemSetupInProgress") is not 1 && k.GetValue("OOBEInProgress") is not 1;
        }
    }
}

/// <summary>
/// Windows 11 creates an account "defaultuser0" and signs it in to go through the first-run pages, even if the answers hide all of them, and also if they
/// create another account. That can end at the page "Why did my PC restart?" instead of the sign-in screen, so the agent ends it.
/// </summary>
static class FirstRun
{
    const string Oobe = @"SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE", Winlogon = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
    static readonly string[] SignIn = ["SystemAutoLogon", "DefaultUserName", "DefaultPassword", "AutoLogonSID", "AutoLogonCount", "LastUsedUsername"];

    /// <summary>The temporary account, if it exists and is the one that Windows made a note of.</summary>
    static (string Name, string Sid)? Temporary()
    {
        using var k = Registry.LocalMachine.OpenSubKey(Oobe);
        if (k?.GetValue("DefaultAccountSAMName") is not string { Length: > 0 } name || k.GetValue("DefaultAccountSID") is not string { Length: > 0 } sid) return null;
        try { return new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier)).Value == sid ? (name, sid) : null; }
        catch (IdentityNotMappedException) { return null; }
    }

    /// <summary>Turns off the automatic sign-in of the temporary account. True if the computer must restart to end its session.</summary>
    public static bool Stop(Action<string> log)
    {
        if (Temporary() is not { } t) return false;
        using var k = Registry.LocalMachine.OpenSubKey(Winlogon, true) ?? throw new StepException("The sign-in settings of Windows could not be opened.");
        if (k.GetValue("AutoAdminLogon")?.ToString() != "1" || !t.Name.Equals(k.GetValue("DefaultUserName") as string, StringComparison.OrdinalIgnoreCase)) return false;
        k.SetValue("AutoAdminLogon", "0");
        foreach (var name in SignIn) k.DeleteValue(name, false);
        using (var o = Registry.LocalMachine.OpenSubKey(Oobe, true)) o?.DeleteValue("LaunchUserOOBE", false);
        log("The first-run pages of Windows were ended. The computer restarts.");
        return true;
    }

    /// <summary>For first-run pages that hang: the automatic sign-in belongs to them, whoever it is for.</summary>
    public static void Forget()
    {
        using (var k = Registry.LocalMachine.OpenSubKey(Winlogon, true))
            if (k is not null) { k.SetValue("AutoAdminLogon", "0"); foreach (var name in SignIn) k.DeleteValue(name, false); }
        using var o = Registry.LocalMachine.OpenSubKey(Oobe, true);
        o?.DeleteValue("LaunchUserOOBE", false);
    }

    public static void CleanUp(Action<string> log)
    {
        if (Temporary() is not { } t) return;
        if (!Native.DeleteProfile(t.Sid, null, null)) log($"The folder of the temporary account {t.Name} could not be deleted: {new System.ComponentModel.Win32Exception().Message}");
        Accounts.Delete(t.Name);
        using (var o = Registry.LocalMachine.OpenSubKey(Oobe, true)) foreach (var name in new[] { "DefaultAccountAction", "DefaultAccountSAMName", "DefaultAccountSID" }) o?.DeleteValue(name, false);
        log($"The temporary account {t.Name} was deleted.");
    }
}

/// <summary>
/// Windows gives a service 30 to 45 seconds to start and does not try again. The first start of a new Windows can take longer, and without the agent
/// nothing goes on. So there is more time until the installation is finished. A value that is there already stays.
/// </summary>
static class StartTime
{
    const string Control = @"SYSTEM\CurrentControlSet\Control", Name = "ServicesPipeTimeout";
    const int Longer = 180_000;

    public static void Extend()
    {
        using var k = Registry.LocalMachine.OpenSubKey(Control, true);
        if (k is not null && k.GetValue(Name) is null) k.SetValue(Name, Longer, RegistryValueKind.DWord);
    }

    public static void Restore()
    {
        using var k = Registry.LocalMachine.OpenSubKey(Control, true);
        if (k?.GetValue(Name) is Longer) k.DeleteValue(Name, false);
    }
}

static class Accounts
{
    /// <summary>The built-in account has another name in some languages and can be renamed, but its ID always ends in 500.</summary>
    public static string AdministratorName()
    {
        if (Native.NetUserModalsGet(null, 2, out var p) is var code and not 0) throw new StepException($"The local accounts could not be read (code {code}).");
        try
        {
            var machine = new SecurityIdentifier(Marshal.ReadIntPtr(p, IntPtr.Size));
            return new SecurityIdentifier(WellKnownSidType.AccountAdministratorSid, machine).Translate(typeof(NTAccount)).Value.Split('\\')[^1];
        }
        finally { Native.NetApiBufferFree(p); }
    }

    public static void Delete(string name)
    {
        const int unknown = 2221;
        if (Native.NetUserDel(null, name) is var code and not 0 and not unknown) throw new StepException($"The temporary account {name} could not be deleted (code {code}).");
    }

    public static void SetAdministrator(string? password)
    {
        var name = AdministratorName();
        var text = Marshal.StringToHGlobalUni(password ?? "aA1!" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        try { if (Native.NetUserSetInfo(null, name, 1003, in text, out _) is var code and not 0) throw new StepException($"The administrator password could not be set: {new System.ComponentModel.Win32Exception(code).Message}"); }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(text); }
        nint flags = 0x10201 | (password is null ? 2 : 0); // normal account, password does not expire, and switched off without a password
        if (Native.NetUserSetInfo(null, name, 1008, in flags, out _) is var failed and not 0) throw new StepException($"The administrator account could not be changed: {new System.ComponentModel.Win32Exception(failed).Message}");
    }
}
