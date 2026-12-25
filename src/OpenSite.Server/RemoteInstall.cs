using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using OpenSite.Protocol;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace OpenSite.Server;

public interface IRemoteShell : IDisposable { Task<(int Code, string Output)> Run(string script, CancellationToken ct); }

/// <summary>Sign-in for one remote installation. Kept in memory while it runs and never stored.</summary>
public sealed record RemoteLogin(string? User, string? Password, string? PrivateKey, string? HostKey, int? Port);

public sealed class UntrustedHostKeyException(string type, string fingerprint) : Exception("The server's SSH host key is not known.") { public string Type => type; public string Fingerprint => fingerprint; }

/// <summary>Runs shell scripts as root over SSH.</summary>
public sealed class SshShell : IRemoteShell
{
    readonly SshClient _client;
    readonly string _user, _password;
    SshShell(SshClient client, string user, string password) { _client = client; _user = user; _password = password; }

    public static async Task<SshShell> Connect(string host, RemoteLogin login, CancellationToken ct)
    {
        var user = login.User ?? "";
        AuthenticationMethod method;
        try
        {
            method = string.IsNullOrWhiteSpace(login.PrivateKey) ? new PasswordAuthenticationMethod(user, login.Password ?? "")
                : new PrivateKeyAuthenticationMethod(user, new PrivateKeyFile(new MemoryStream(Encoding.ASCII.GetBytes(login.PrivateKey.Trim() + "\n"))));
        }
        catch (Exception e) when (e is SshException or ArgumentException or InvalidOperationException or NotSupportedException) { throw new RemoteException($"The private key cannot be used. {e.Message} Keys with a passphrase are not supported here."); }
        var client = new SshClient(new Renci.SshNet.ConnectionInfo(host, login.Port ?? 22, user, method) { Timeout = TimeSpan.FromSeconds(15) }) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
        UntrustedHostKeyException? unknown = null;
        // This happens before the password is sent, so an impostor never gets it
        client.HostKeyReceived += (_, e) => { e.CanTrust = e.FingerPrintSHA256 == login.HostKey; if (!e.CanTrust) unknown = new(e.HostKeyName, e.FingerPrintSHA256); };
        try { await client.ConnectAsync(ct); return new(client, user, login.Password ?? ""); }
        catch (Exception) when (unknown is not null) { client.Dispose(); throw unknown; }
        catch (SshAuthenticationException) { client.Dispose(); throw new RemoteException("The user name, password or key was not accepted."); }
        catch (Exception e) when (e is SshException or System.Net.Sockets.SocketException or IOException) { client.Dispose(); throw new RemoteException($"Cannot connect to SSH on {host}:{login.Port ?? 22}. {e.Message}"); }
    }

    static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    public async Task<(int Code, string Output)> Run(string script, CancellationToken ct)
    {
        var sudo = _user != "root";
        using var c = _client.CreateCommand(sudo ? $"LC_ALL=C sudo -S -p '' sh -c {Quote(script)} 2>&1" : $"sh -c {Quote(script)} 2>&1");
        try
        {
            var done = c.ExecuteAsync(ct);
            if (sudo) using (var input = c.CreateInputStream()) input.Write(Encoding.UTF8.GetBytes(_password + "\n"));
            await done;
            return (c.ExitStatus ?? -1, c.Result.Trim());
        }
        catch (SshException e) { throw new RemoteException($"The SSH connection failed. {e.Message}"); }
    }
    public void Dispose() => _client.Dispose();
}

/// <summary>Builds the one-line commands that install agents and distribution points. Remote installation runs the same ones.</summary>
public static partial class InstallCommands
{
    [GeneratedRegex(@"^([A-Za-z]:\\[^""'%\p{C}<>|?*$`]*|/[^""'%\p{C}\\$`]*)$")] private static partial Regex FolderPattern();
    public static bool FolderOk(string f, bool windows) => FolderPattern().IsMatch(f) && f.StartsWith('/') != windows && !f.Split('/', '\\').Contains("..");

    // The download is not trusted yet, so the commands check its hash; the program then checks the site by fingerprint
    public static string Windows(string site, string pathX64, string hashX64, string pathArm64, string hashArm64, string file, string arguments) =>
        $"$a=if($env:PROCESSOR_ARCHITECTURE -eq 'ARM64'){{'{pathArm64}','{hashArm64}'}}else{{'{pathX64}','{hashX64}'}}; $f=\"$env:TEMP\\{file}\"; curl.exe -fsSk \"https://{site}/$($a[0])\" -o $f; if((Get-FileHash $f).Hash -ne $a[1]){{throw 'The download failed or was altered.'}}; & $f {arguments}";

    public static (string Windows, string Linux)? DistributionPoint(string site, string authority, string token, int port, string? content)
    {
        string? H(string f) => AgentPackages.FileHash(f);
        if (H("opensite-dp-win-x64.exe") is not { } wx || H("opensite-dp-win-arm64.exe") is not { } wa || H("opensite-dp-linux-x64") is not { } lx || H("opensite-dp-linux-arm64") is not { } la) return null;
        var arguments = $"install --server {site} --authority {authority} --token {token} --port {port}{(content is null ? "" : $" --content \"{content}\"")}";
        var linux = $$"""
            case $(uname -m) in x86_64) a=x64 h={{lx.ToLowerInvariant()}};; aarch64) a=arm64 h={{la.ToLowerInvariant()}};; *) echo "This processor type is not supported."; exit 1;; esac; d=$(mktemp -d) || exit 1; trap "rm -rf $d" EXIT; u=https://{{site}}/download/opensite-dp-linux-$a; if command -v curl >/dev/null; then curl -fsSk $u -o $d/opensite-dp; else wget -q --no-check-certificate $u -O $d/opensite-dp; fi; echo "$h  $d/opensite-dp" | sha256sum -c --status - || { echo "The download failed or was altered."; exit 1; }; chmod 755 $d/opensite-dp; DOTNET_BUNDLE_EXTRACT_BASE_DIR=$d $d/opensite-dp {{arguments}}
            """.Trim();
        return (Windows(site, "download/opensite-dp-win-x64.exe", wx, "download/opensite-dp-win-arm64.exe", wa, "opensite-dp-setup.exe", arguments), linux);
    }

    public static string? Agent(string site, string authority, string token) => AgentPackages.Hash("x64") is not { } x64 || AgentPackages.Hash("arm64") is not { } arm64 ? null
        : Windows(site, "agent/x64", x64, "agent/arm64", arm64, "opensite-agent-setup.exe", $"install --server {site} --authority {authority} --token {token}");
}

/// <summary>Installs agents and distribution points on other machines in the background and keeps a log of each attempt.</summary>
public sealed class RemoteInstaller(Database data, Pki pki, IHostApplicationLifetime life, ILogger<RemoteInstaller> log)
{
    readonly SemaphoreSlim _slots = new(5);

    static async Task<IRemoteShell> Connect(bool windows, string host, RemoteLogin login, CancellationToken ct) =>
        windows ? await WinRmShell.Connect(host, login.Port ?? 5985, login.User ?? "", login.Password ?? "", ct) : await SshShell.Connect(host, login, ct);

    /// <summary>Signs in and makes sure the account has the needed rights. Returns a description of the machine.</summary>
    public static async Task<string> Check(bool windows, string host, RemoteLogin login, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var shell = await Connect(windows, host, login, limit.Token);
            var (code, output) = await shell.Run(windows
                ? "$p=[Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent(); if(-not $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){exit 5}; \"$((Get-CimInstance Win32_OperatingSystem).Caption) ($env:PROCESSOR_ARCHITECTURE)\""
                : "[ $(id -u) = 0 ] || exit 5; [ -d /run/systemd/system ] || { echo 'systemd is not running on this machine.'; exit 6; }; . /etc/os-release; echo \"$PRETTY_NAME ($(uname -m))\"", limit.Token);
            return code == 0 ? output : throw new RemoteException(code == 5 ? "This account does not have administrator rights in a remote session." : windows || !output.Contains("sudo") && !output.Contains("assword") ? $"The check failed with code {code}. {output}" : $"The account may not use sudo with this password. {output}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new RemoteException("The machine did not answer in time."); }
    }

    public void Start(int id, bool windows, string host, RemoteLogin login, string script, int? dp) => _ = Task.Run(async () =>
    {
        var ct = life.ApplicationStopping;
        async Task Log(string text, string? state = null)
        {
            await using var db = await data.Open();
            await db.ExecuteAsync("update remote_install set log = log || @line, state = coalesce(@state, state), finished_at = case when @state::text is not null then now() end where id = @id", new { id, line = $"{DateTimeOffset.Now:HH:mm:ss} {text}\n", state });
            if (state is not null) await Database.Status(db, state == "Failed" ? "Error" : "Information", "Remote installation", $"{host}: {text}");
        }
        try
        {
            await _slots.WaitAsync(ct);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMinutes(15));
                await Log($"Connecting to {host} as {login.User} with {(windows ? "Windows Remote Management" : "SSH")}.");
                using (var shell = await Connect(windows, host, login, limit.Token))
                {
                    await Log("Signed in. Downloading and installing.");
                    var (code, output) = await shell.Run(windows ? script + "; exit $LASTEXITCODE" : script, limit.Token);
                    if (output.Length > 0) await Log(output.Length > 8000 ? output[..8000] : output);
                    if (code != 0) { await Log($"The installation failed with code {code}.", "Failed"); return; }
                }
                if (dp is { } d) await Reach(d, Log, limit.Token); else await Log("The agent was installed.", "Succeeded");
            }
            finally { _slots.Release(); }
        }
        catch (Exception e)
        {
            if (e is not (RemoteException or UntrustedHostKeyException or OperationCanceledException)) log.LogError(e, "Remote installation on {Host} failed", host);
            try { await Log(e is OperationCanceledException ? "The installation did not finish in time." : e is UntrustedHostKeyException ? "The SSH host key changed since you confirmed it, so nothing was sent." : e.Message, "Failed"); }
            catch (Exception x) { log.LogError(x, "The result could not be saved"); }
        }
    });

    async Task Reach(int dp, Func<string, string?, Task> report, CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            await using (var db = await data.Open(ct)) if (await db.ExecuteScalarAsync<bool>("select last_seen > now() - interval '1 minute' from distribution_point where id = @dp", new { dp })) break;
            if (i == 30) { await report("It was installed but has not contacted the site server within a minute. Check the service on that machine.", "Failed"); return; }
            await Task.Delay(2000, ct);
        }
        await report("The distribution point has contacted the site server.", null);
        await report(await Test(dp, ct) is { } bad ? $"Installed, but computers may not reach it: {bad}" : "Installed, and its content port can be reached.", "Succeeded");
    }

    /// <summary>Connects the way a client would. Null means it works.</summary>
    public async Task<string?> Test(int dp, CancellationToken ct)
    {
        await using var db = await data.Open(ct);
        var d = await db.QuerySingleAsync<(string Host, int Port, Guid Uid, bool BuiltIn)>("select s.host_name, d.port, d.uid, d.built_in from distribution_point d join site_system s on s.id = d.system_id where d.id = @dp", new { dp });
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(10000);
        try { await SiteClient.Probe(new(d.Host, d.Port, d.BuiltIn ? null : d.Uid), pki.CaPublic, limit.Token); return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return $"{d.Host}:{d.Port} did not answer. Check the name, the firewall and that the service runs."; }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException) { return $"{d.Host}:{d.Port} cannot be reached. {e.Message}"; }
        catch (System.Security.Authentication.AuthenticationException) { return $"Something else answers at {d.Host}:{d.Port}, not this distribution point."; }
    }
}
