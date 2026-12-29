using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using OpenSite.Protocol;

namespace OpenSite.Agent;

/// <summary>What the progress window shows. It reads this from a file.</summary>
sealed record SetupProgress(string Title, int Step, int Steps, string Text, int? Percent);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase), JsonSerializable(typeof(SetupProgress))]
sealed partial class SetupProgressJson : JsonSerializerContext;

/// <summary>
/// Shows on the sign-in screen how far the installation is. The window belongs to the system, so it takes no input at all, and it is never put
/// on the desktop of a signed-in user.
/// </summary>
sealed class ProgressWindow(string folder)
{
    readonly string _file = Path.Combine(folder, "progress.json"), _program = Path.Combine(folder, "progress.exe");
    Process? _window;
    uint? _session;
    string? _problem;

    public void Update(SetupProgress p, Action<string> log)
    {
        try
        {
            if (!File.Exists(_program))
            {
                using var from = typeof(AgentState).Assembly.GetManifestResourceStream("center.exe");
                if (from is null) return; // a development build
                PrivateFiles.CreateFolder(folder);
                using var to = File.Create(_program);
                from.CopyTo(to);
            }
            // Replaced in one go, so that the window never reads half a file
            File.WriteAllBytes(_file + ".new", JsonSerializer.SerializeToUtf8Bytes(p, SetupProgressJson.Default.SetupProgress));
            for (var i = 0; ; i++) // the window, or a virus scanner, may be reading it right now
                try { File.Move(_file + ".new", _file, true); break; }
                catch (Exception e) when (i < 20 && (e is IOException or UnauthorizedAccessException)) { Thread.Sleep(50); }
            var session = Sessions.Console;
            if (session is null or 0 || _window is { HasExited: false } && _session == session) return;
            Close();
            using var token = Sessions.Own(session.Value);
            _window = Sessions.Start(token, $"\"{_program}\" /progress \"{_file}\"", folder, @"winsta0\winlogon", true);
            _session = session;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            if (_problem != e.Message) log("The progress window could not be shown: " + (_problem = e.Message)); // the installation goes on without it
        }
    }

    public void Close()
    {
        try { if (_window is { HasExited: false }) { _window.Kill(); _window.WaitForExit(5000); } } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _window?.Dispose();
        _window = null;
    }
}

/// <summary>The steps that change the installed Windows itself.</summary>
sealed partial class OsdSteps
{
    /// <summary>Windows is in its first-run pages for so long that they will not end by themselves. Marks them as finished. True if the computer must restart.</summary>
    public static bool EndStuckSetup(Action<string> log)
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Setup", true);
        // In the first part of Setup the computer is still being put together. Only the pages after it can be skipped.
        if (k is null || k.GetValue("SystemSetupInProgress") is 1 || k.GetValue("OOBEInProgress") is not 1) return false;
        FirstRun.Forget();
        foreach (var (name, value) in new[] { ("OOBEInProgress", 0), ("SetupType", 0), ("SetupPhase", 0), ("RestartSetup", 0) }) k.SetValue(name, value, RegistryValueKind.DWord);
        k.SetValue("CmdLine", "");
        log("The first-run pages of Windows did not end, so the agent ended them. The computer restarts.");
        return true;
    }

    async Task<List<string>> Script(string script, CancellationToken stop, bool quiet = false, int minutes = 15)
    {
        PrivateFiles.CreateFolder(Work);
        var file = Path.Combine(Work, $"step-{Guid.NewGuid():N}.ps1");
        var lines = new List<string>();
        await File.WriteAllTextAsync(file, "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'\r\ntry {\r\n" + script + "\r\n} catch { \"PROBLEM $($_.Exception.Message -replace '\\s+', ' ')\"; exit 1 }", new UTF8Encoding(true), stop);
        try
        {
            var code = await Run($"\"{file}\"", Work, TimeSpan.FromMinutes(minutes), l => { lock (lines) lines.Add(l); }, stop, quiet);
            if (code != 0) throw new StepException(lines.FirstOrDefault(l => l.StartsWith("PROBLEM "))?[8..] ?? $"The script ended with code {code}.");
            return lines;
        }
        finally { File.Delete(file); }
    }

    /// <summary>Installs what Windows Update offers now. Some updates only appear after others and a restart, so a sequence may have this step twice.</summary>
    async Task<StepEnd> Updates(string[] kinds, CancellationToken stop)
    {
        var source = new WindowsUpdates(Work);
        UpdateFound[] offered;
        try { offered = await source.Scan(stop); }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException) { throw new StepException("Windows Update could not be searched: " + e.Message); }
        var list = offered.Where(u => !u.Optional && (kinds.Length > 0 ? kinds : UpdateKinds.Usual).Contains(u.Kind)).ToList();
        log($"Windows Update offers {offered.Length} updates, {list.Count} of them are wanted.");
        foreach (var u in list) log($"  {u.Title}");
        if (list.Count == 0) return StepEnd.Done;
        UpdateResult[] results;
        bool restart;
        try { (results, restart) = await source.Install(list.Select(u => u.Id).ToArray(), true, stop); }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException) { throw new StepException("The updates could not be installed: " + e.Message); }
        var failed = results.Where(r => r.State == UpdateStates.Failed).ToList();
        foreach (var r in failed) log($"{list.FirstOrDefault(u => u.Id == r.Id)?.Title}: {r.Message}");
        if (failed.Count > 0 && failed.Count == results.Length) throw new StepException("None of the updates could be installed.");
        return restart ? StepEnd.Restart : StepEnd.Done;
    }

    [GeneratedRegex(@"^KEY (\{[0-9A-Fa-f-]{36}\}) ((?:\d{6}-){7}\d{6})$")] private static partial Regex RecoveryLine();

    /// <summary>The recovery password is at the site before anything is encrypted.</summary>
    async Task Encrypt(string method, bool everything, bool directory, CancellationToken stop)
    {
        var name = method switch { "" or "xts-aes-256" => "XtsAes256", "xts-aes-128" => "XtsAes128", _ => throw new StepException("This encryption method does not exist.") };
        var keys = (await Script("""
            $t = Get-Tpm
            if (-not $t.TpmPresent) { throw 'This computer has no TPM. Switch it on in the firmware settings.' }
            # Soon after an installation Windows may not own the TPM yet, and then BitLocker cannot use it, although it says "ready". This does not clear the TPM.
            if (-not ($t.TpmReady -and $t.TpmOwned)) {
              $r = Initialize-Tpm -WarningAction SilentlyContinue
              for ($i = 0; $i -lt 30 -and -not ($t.TpmReady -and $t.TpmOwned); $i++) { Start-Sleep 2; $t = Get-Tpm }
              if ($r.ClearRequired -or $r.PhysicalPresenceRequired) { throw 'The TPM still belongs to an earlier installation. Clear it in the firmware settings.' }
              if (-not $t.TpmReady) { throw 'The TPM is not ready to use. Look at it in the firmware settings.' }
            }
            $d = $env:SystemDrive
            if (-not ((Get-BitLockerVolume -MountPoint $d).KeyProtector | Where-Object KeyProtectorType -eq 'RecoveryPassword')) { Add-BitLockerKeyProtector -MountPoint $d -RecoveryPasswordProtector -WarningAction SilentlyContinue | Out-Null }
            (Get-BitLockerVolume -MountPoint $d).KeyProtector | Where-Object KeyProtectorType -eq 'RecoveryPassword' | ForEach-Object { "KEY $($_.KeyProtectorId) $($_.RecoveryPassword)" }
            """, stop, quiet: true)).Select(l => RecoveryLine().Match(l.Trim())).Where(m => m.Success).Select(m => (Id: m.Groups[1].Value, Password: m.Groups[2].Value)).ToList();
        if (keys.Count == 0) throw new StepException("Windows made no recovery password, so the disk was not encrypted.");
        foreach (var k in keys) using (var site = connect()) await site.SaveRecoveryKey(new(SystemDrive, k.Id, k.Password), stop);
        log($"The recovery password {string.Join(", ", keys.Select(k => k.Id))} is stored at the site.");
        if (directory)
        {
            await Script(string.Join("\r\n", keys.Select(k => $"Backup-BitLockerKeyProtector -MountPoint $env:SystemDrive -KeyProtectorId '{k.Id}' | Out-Null")), stop);
            log("It is also stored in Active Directory.");
        }
        var state = await Script($$"""
            $d = $env:SystemDrive; $v = Get-BitLockerVolume -MountPoint $d
            if ($v.VolumeStatus -eq 'FullyDecrypted') { Enable-BitLocker -MountPoint $d -EncryptionMethod {{name}} {{(everything ? "" : "-UsedSpaceOnly ")}}-SkipHardwareTest -TpmProtector -WarningAction SilentlyContinue | Out-Null }
            else {
              if (-not ($v.KeyProtector | Where-Object KeyProtectorType -like 'Tpm*')) { Add-BitLockerKeyProtector -MountPoint $d -TpmProtector | Out-Null }
              if ($v.ProtectionStatus -ne 'On') { Resume-BitLocker -MountPoint $d | Out-Null }
            }
            $v = Get-BitLockerVolume -MountPoint $d; if ($v.VolumeStatus -eq 'FullyDecrypted') { throw 'Windows did not start to encrypt the disk.' }
            "BitLocker: $($v.VolumeStatus), $($v.EncryptionPercentage) percent, $($v.EncryptionMethod)"
            """, stop, quiet: true);
        log(state.LastOrDefault(l => l.StartsWith("BitLocker:")) ?? "BitLocker is on."); // encrypting goes on in the background, also after a restart
    }

    /// <summary>The adapter that this computer uses to talk to the site.</summary>
    static int Adapter(IPAddress site)
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Connect(site, 9);
        var own = ((IPEndPoint)s.LocalEndPoint!).Address;
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            if (n.GetIPProperties() is var p && p.UnicastAddresses.Any(u => u.Address.Equals(own))) return p.GetIPv4Properties().Index;
        throw new StepException("The network adapter that reaches the site was not found.");
    }

    async Task Network(string mode, string address, string prefix, string gateway, string dns, string suffix, CancellationToken stop)
    {
        var (host, port) = (R.State.Address ?? R.State.Site.Server, R.State.Site.Port);
        var site = (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, stop)).FirstOrDefault() ?? throw new StepException($"{host} was not found.");
        var i = Adapter(site);
        var automatic = $"""
            Get-NetRoute -InterfaceIndex {i} -DestinationPrefix 0.0.0.0/0 -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false
            Set-NetIPInterface -InterfaceIndex {i} -AddressFamily IPv4 -Dhcp Enabled
            Set-DnsClientServerAddress -InterfaceIndex {i} -ResetServerAddresses
            ipconfig.exe /renew | Out-Null
            """;
        if (mode == "dhcp") { await Script(automatic, stop); log("The network adapter gets its address from DHCP."); }
        else
        {
            var n = NetworkValues.Check(address, prefix, gateway, dns, suffix);
            await Script($"""
                Set-NetIPInterface -InterfaceIndex {i} -AddressFamily IPv4 -Dhcp Disabled
                Get-NetRoute -InterfaceIndex {i} -DestinationPrefix 0.0.0.0/0 -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false
                Get-NetIPAddress -InterfaceIndex {i} -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false
                New-NetIPAddress -InterfaceIndex {i} -IPAddress {n.Address} -PrefixLength {n.Prefix}{(n.Gateway.Length > 0 ? " -DefaultGateway " + n.Gateway : "")} | Out-Null
                Set-DnsClientServerAddress -InterfaceIndex {i} -ServerAddresses {string.Join(",", n.Dns)}
                {(n.Suffix.Length > 0 ? $"Set-DnsClient -InterfaceIndex {i} -ConnectionSpecificSuffix '{n.Suffix}'" : "")}
                """, stop);
            log($"The network adapter has the address {n.Address}/{n.Prefix}, gateway {(n.Gateway.Length > 0 ? n.Gateway : "none")}, DNS {string.Join(", ", n.Dns)}.");
        }
        // A wrong address would cut this computer off for good
        for (var until = Environment.TickCount64 + 120_000; Environment.TickCount64 < until; await Task.Delay(3000, stop))
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(10_000);
                if (await SiteClient.Clock(host, port, limit.Token) is not null) return;
            }
            catch (Exception) when (!stop.IsCancellationRequested) { }
        if (mode != "dhcp") await Script(automatic, stop);
        throw new StepException("The site could not be reached with these network settings" + (mode == "dhcp" ? "." : ", so the adapter went back to DHCP."));
    }
}
