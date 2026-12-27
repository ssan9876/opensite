using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenSite.Protocol;

namespace OpenSite.Agent;

/// <summary>
/// Lets a computer that runs Windows start Windows PE from its own disk, once. The files are prepared first and Windows is told last,
/// so a problem leaves the computer as it was.
/// </summary>
/// <param name="download">Gets a package into a folder. The last value names the folders to take; null means all.</param>
/// <param name="run">Runs a program and returns its exit code; its output goes to the last value.</param>
sealed class OsdStage(Func<string, string, string, string[]?, CancellationToken, Task> download, Func<string, Action<string>?, CancellationToken, Task<int>> run, Action<string> log)
{
    static readonly string Drive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
    static string Folder => Path.Combine(Drive + "\\", OsdSteps.FolderName, "boot");
    // Always the same two entries, so that they never pile up
    const string Device = "{6f70656e-7369-7465-0001-77696e706501}", Loader = "{6f70656e-7369-7465-0002-77696e706502}";

    public async Task Prepare(OsdBoot boot, BootConfig config, CancellationToken stop)
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64) throw new StepException("Starting Windows PE from the disk only works on x64 computers.");
        Native.GetFirmwareType(out var firmware);
        if (firmware != 2) throw new StepException("This computer started in legacy BIOS mode. Switch its firmware to UEFI.");
        if (Directory.Exists(Folder)) Directory.Delete(Folder, true);
        PrivateFiles.CreateFolder(Folder);
        if (new DriveInfo(Drive).AvailableFreeSpace < boot.Image.Size + (2L << 30)) throw new StepException("There is not enough free space for Windows PE on the disk.");
        await download(boot.Image.Name, boot.Image.Manifest, Folder, null, stop);
        List<(string, byte[])> files = [("opensite-agent.exe", await File.ReadAllBytesAsync(Environment.ProcessPath!, stop)), ("winpeshl.ini", "[LaunchApps]\r\nwpeinit.exe\r\n%SYSTEMROOT%\\System32\\opensite-agent.exe, osd\r\n"u8.ToArray()),
            ("opensite.json", JsonSerializer.SerializeToUtf8Bytes(config, ProtocolJson.Default.BootConfig))];
        if (boot.Drivers.Length > 0)
        {
            var (from, zip) = (Path.Combine(Folder, "drivers"), Path.Combine(Folder, "drivers.zip"));
            for (var i = 0; i < boot.Drivers.Length; i++) await download("drivers for Windows PE", boot.Drivers[i].Manifest, Path.Combine(from, i.ToString()), boot.Drivers[i].Folders, stop);
            ZipFile.CreateFromDirectory(from, zip, CompressionLevel.Fastest, false);
            files.Add(("drivers.zip", await File.ReadAllBytesAsync(zip, stop)));
            Directory.Delete(from, true);
            File.Delete(zip);
        }
        var image = Path.Combine(Folder, "image.wim");
        await using var f = new FileStream(image, FileMode.Open, FileAccess.ReadWrite);
        var wim = new WimFile(f);
        await File.WriteAllBytesAsync(Path.Combine(Folder, "boot.sdi"), wim.ReadFile(boot.Index, @"\Windows\Boot\DVD\EFI\boot.sdi") ?? throw new StepException("The boot image has no boot.sdi, so it cannot be started from a disk."), stop);
        wim.Add(boot.Index, @"\Windows\System32", [.. files]);
    }

    /// <summary>The next start goes to Windows PE. All later ones go to Windows again.</summary>
    public async Task Arm(CancellationToken stop)
    {
        var store = "";
        async Task<int> Bcd(string arguments, bool must = true)
        {
            var lines = new List<string>();
            var code = await run($"bcdedit.exe {store}{arguments}", l => { lock (lines) lines.Add(l); }, stop);
            if (must && code != 0) throw new StepException($"Windows could not be told to start Windows PE. bcdedit {arguments.Split(' ')[0]} ended with code {code}. {string.Join(" ", lines)}");
            return code;
        }
        string? letter = null;
        if (await Bcd("/enum {bootmgr}", false) != 0)
        {
            // Some systems do not say where their boot settings are
            letter = "SPONMLK".First(c => !Directory.Exists(c + ":\\")) + ":";
            if (await run($"mountvol.exe {letter} /S", null, stop) != 0) throw new StepException("The boot settings of this computer cannot be opened.");
            store = $"/store {letter}\\EFI\\Microsoft\\Boot\\BCD ";
        }
        try
        {
            await Bcd($"/delete {Loader} /f", false);
            await Bcd($"/delete {Device} /f", false);
            await Bcd($"/create {Device} /d \"OpenSite memory disk\" /device");
            await Bcd($"/set {Device} ramdisksdidevice partition={Drive}");
            await Bcd($"/set {Device} ramdisksdipath \\{OsdSteps.FolderName}\\boot\\boot.sdi");
            await Bcd($"/create {Loader} /d \"OpenSite Windows PE\" /application osloader");
            foreach (var name in new[] { "device", "osdevice" }) await Bcd($"/set {Loader} {name} ramdisk=[{Drive}]\\{OsdSteps.FolderName}\\boot\\image.wim,{Device}");
            await Bcd($"/set {Loader} path \\windows\\system32\\boot\\winload.efi");
            await Bcd($"/set {Loader} systemroot \\windows");
            await Bcd($"/set {Loader} nx optin");
            await Bcd($"/set {Loader} detecthal yes");
            await Bcd($"/set {Loader} winpe yes");
            await Bcd($"/bootsequence {Loader}");
        }
        finally { if (letter is not null) await run($"mountvol.exe {letter} /D", null, stop); }
        // With BitLocker, Windows PE could not read the disk. This stops asking for the key for one start; the disk stays encrypted.
        if (File.Exists(Path.Combine(Environment.SystemDirectory, "manage-bde.exe")) && await run($"manage-bde.exe -protectors -disable {Drive} -RebootCount 1", null, stop) == 0) log("BitLocker is suspended for the next start.");
        // Windows' own boot manager knows about it, the firmware does not
        if (!Firmware.StartWindowsNext()) log("The firmware could not be told to start from the disk. This matters only if the boot order begins with the network or a USB stick.");
        log("The next start goes to Windows PE.");
    }
}
