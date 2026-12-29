using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using OpenSite.Protocol;

namespace OpenSite.Agent;

sealed record WuUpdate(string Id, string Title, string? Kb, string[]? Classes, string? Severity, long Size, string? Released, bool Optional, bool Driver);
sealed record WuResult(string Id, int Code, int Error, string? Problem);
sealed record WuAnswer(WuUpdate[]? Updates, WuResult[]? Results, bool Restart, string? Problem);
[JsonSerializable(typeof(WuAnswer))] sealed partial class WuJson : JsonSerializerContext;

/// <summary>The update service that is part of Windows. It is only reachable through COM automation, so a script does the talking.</summary>
sealed class WindowsUpdates(string dir) : IUpdateSource
{
    const string Script = """
        param([string]$Out, [string]$Ids, [string]$Install)
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
        $answer = @{ Updates = @(); Results = @(); Restart = $false; Problem = $null }
        try {
            $session = New-Object -ComObject Microsoft.Update.Session
            $session.ClientApplicationID = 'OpenSite'
            $found = $session.CreateUpdateSearcher().Search('IsInstalled=0 and IsHidden=0')
            if ($found.ResultCode -ne 2 -and $found.ResultCode -ne 3) { throw "Windows Update ended with result $($found.ResultCode)." }
            if (-not $Ids) {
                $answer.Updates = @($found.Updates | ForEach-Object { $u = $_; @{ Id = $u.Identity.UpdateID; Title = $u.Title; Kb = (@($u.KBArticleIDs) -join ', '); Classes = @($u.Categories | Where-Object { $_.Type -eq 'UpdateClassification' } | ForEach-Object { $_.CategoryID })
                    Severity = "$($u.MsrcSeverity)"; Size = [long]$u.MaxDownloadSize; Released = $u.LastDeploymentChangeTime.ToString('yyyy-MM-dd'); Optional = [bool]$u.BrowseOnly; Driver = $u.Type -eq 2 } })
            } else {
                $want = $Ids.Split(','); $list = New-Object -ComObject Microsoft.Update.UpdateColl
                foreach ($u in $found.Updates) {
                    if ($want -notcontains $u.Identity.UpdateID) { continue }
                    if ($u.InstallationBehavior.CanRequestUserInput) { $answer.Results += @{ Id = $u.Identity.UpdateID; Code = 4; Error = 0; Problem = 'This update asks questions, so it cannot be installed unattended.' }; continue }
                    if (-not $u.EulaAccepted) { $u.AcceptEula() }
                    [void]$list.Add($u)
                }
                if ($list.Count) {
                    $loader = $session.CreateUpdateDownloader(); $loader.Updates = $list; $done = $loader.Download()
                    $ready = New-Object -ComObject Microsoft.Update.UpdateColl
                    for ($i = 0; $i -lt $list.Count; $i++) {
                        $r = $done.GetUpdateResult($i)
                        if ($list.Item($i).IsDownloaded) { [void]$ready.Add($list.Item($i)); if ($Install -ne 'yes') { $answer.Results += @{ Id = $list.Item($i).Identity.UpdateID; Code = 2; Error = 0; Problem = $null } } }
                        else { $answer.Results += @{ Id = $list.Item($i).Identity.UpdateID; Code = 4; Error = $r.HResult; Problem = 'The download failed.' } }
                    }
                    if ($Install -eq 'yes' -and $ready.Count) {
                        $installer = $session.CreateUpdateInstaller(); $installer.Updates = $ready
                        if ($installer.RebootRequiredBeforeInstallation) { $answer.Restart = $true } # they follow after the restart
                        else {
                            $done = $installer.Install()
                            for ($i = 0; $i -lt $ready.Count; $i++) { $r = $done.GetUpdateResult($i); $answer.Results += @{ Id = $ready.Item($i).Identity.UpdateID; Code = [int]$r.ResultCode; Error = $r.HResult; Problem = $null } }
                            $answer.Restart = [bool]$done.RebootRequired
                        }
                    }
                }
            }
        } catch {
            $e = $_.Exception; while ($e.InnerException) { $e = $e.InnerException }
            $answer.Problem = "$($e.Message.Trim()) (0x$('{0:X8}' -f $e.HResult))"
        }
        [IO.File]::WriteAllText($Out, ($answer | ConvertTo-Json -Depth 5 -Compress), (New-Object Text.UTF8Encoding $false))
        """;

    /// <summary>A test on a computer that is in use must not change its Windows.</summary>
    static bool Test => Environment.GetEnvironmentVariable("OPENSITE_AGENT_NO_RESTART") is not null;

    async Task<WuAnswer> Run(string ids, bool install, TimeSpan limit, CancellationToken ct)
    {
        PrivateFiles.CreateFolder(dir);
        var file = Path.Combine(dir, $"wu-{Guid.NewGuid():N}.ps1");
        await File.WriteAllTextAsync(file, Script, new UTF8Encoding(true), ct);
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")) { WorkingDirectory = Environment.SystemDirectory, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file, "-Out", file + ".json" }) start.ArgumentList.Add(a);
            if (ids.Length > 0) foreach (var a in new[] { "-Ids", ids, "-Install", install ? "yes" : "no" }) start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
            time.CancelAfter(limit);
            try { await p.WaitForExitAsync(time.Token); }
            // Stopping in the middle of an installation could harm Windows, so the script is left alone and the next look shows the result
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { if (ids.Length == 0) p.Kill(true); throw new TimeoutException($"Windows Update did not answer within {limit.TotalMinutes:0} minutes."); }
            if (!File.Exists(file + ".json")) throw new InvalidOperationException($"The update script ended with code {p.ExitCode}.");
            var answer = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(file + ".json", ct), WuJson.Default.WuAnswer)!;
            return answer.Problem is { } why ? throw new InvalidOperationException(why) : answer;
        }
        finally { foreach (var f in new[] { file, file + ".json" }) try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    public async Task<UpdateFound[]> Scan(CancellationToken ct) => (await Run("", false, TimeSpan.FromHours(1), ct)).Updates?.Where(u => Guid.TryParse(u.Id, out _)).Select(u => new UpdateFound(u.Id.ToLowerInvariant(), u.Title, u.Kb ?? "",
        u.Driver ? UpdateKinds.Driver : UpdateKinds.Of(u.Classes ?? []), u.Severity ?? "", u.Size, DateTimeOffset.TryParse(u.Released, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.UtcNow, u.Optional)).ToArray() ?? [];

    public async Task<(UpdateResult[] Results, bool Restart)> Install(string[] ids, bool install, CancellationToken ct)
    {
        if (Test) throw new InvalidOperationException("The installation was left out, because OPENSITE_AGENT_NO_RESTART is set.");
        var a = await Run(string.Join(',', ids), install, TimeSpan.FromHours(6), ct);
        // 2 is success, 3 is success with warnings
        return (a.Results?.Select(r => new UpdateResult(r.Id.ToLowerInvariant(), r.Code is not (2 or 3) ? UpdateStates.Failed : install ? UpdateStates.Installed : UpdateStates.Downloaded, r.Error == 0 ? null : r.Error,
            r.Code is 2 or 3 ? null : $"{r.Problem ?? "The installation failed."}{(r.Error == 0 ? "" : $" Windows reports 0x{r.Error:X8}.")}", DateTimeOffset.UtcNow)).ToArray() ?? [], a.Restart);
    }

    const string Au = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", Value = "NoAutoUpdate", Mark = "OpenSiteSetNoAutoUpdate";

    /// <summary>A setting that somebody else made, for example with a group policy, is left alone.</summary>
    public void Control(bool on) { if (!Test) Switch(on); }
    public static void Switch(bool on)
    {
        using var key = on ? Registry.LocalMachine.CreateSubKey(Au) : Registry.LocalMachine.OpenSubKey(Au, true);
        if (key is null) return;
        var ours = key.GetValue(Mark) is 1;
        if (on && !ours && key.GetValue(Value) is null) { key.SetValue(Mark, 1, RegistryValueKind.DWord); key.SetValue(Value, 1, RegistryValueKind.DWord); Log.Write("The update ring now decides about Windows updates. Automatic updates of Windows are off."); }
        else if (!on && ours) { key.DeleteValue(Value, false); key.DeleteValue(Mark, false); Log.Write("Automatic updates of Windows are on again."); }
    }
}
