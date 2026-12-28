using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace OpenSite.Protocol;

public sealed record ProgramFile(string Name, string Hash);
/// <summary>A newer version of a program that the site hands out. Kind is agent or dp. The site signs it by itself, so that whoever installs it does not need to trust the one who downloaded it.</summary>
public sealed record ProgramUpdate(string Kind, string Version, ProgramFile[] Files);

/// <summary>Fetching and checking newer versions of the agent and the distribution point.</summary>
public static class ProgramUpgrade
{
    const int MaxSize = 512 * 1024 * 1024;
    public static bool Newer(string? offered, string? mine) => Version.TryParse(offered, out var a) && Version.TryParse(mine, out var b) && a > b;

    /// <summary>Checks who signed the update, what it is for, and that it is newer. An old update, sent again, is refused.</summary>
    public static (ProgramUpdate Update, ProgramFile File) Open(SignedPolicy signed, X509Certificate2 ca, string kind, string mine, string name)
    {
        var u = Trust.OpenUpdate(signed, ca);
        if (u.Kind != kind || !Newer(u.Version, mine)) throw new CryptographicException("The offered program is not a newer version of this one.");
        return (u, u.Files?.FirstOrDefault(f => f.Name == name) ?? throw new CryptographicException($"The site has no {name}."));
    }

    static string Program(string folder) => Path.Combine(folder, "program");
    static string Signature(string folder) => Path.Combine(folder, "update.json");

    /// <summary>Downloads the program and its signature into a folder.</summary>
    public static async Task Fetch(SiteClient site, SignedPolicy signed, ProgramFile file, string folder, CancellationToken ct)
    {
        PrivateFiles.CreateFolder(folder);
        var tmp = Program(folder) + ".tmp";
        await using (var to = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite))
        {
            await site.DownloadTo(file.Name, to, ct);
            to.Position = 0;
            if (Convert.ToHexString(await SHA256.HashDataAsync(to, ct)) != file.Hash) throw new InvalidDataException("The downloaded program is not the one that the site signed.");
            to.Flush(true);
        }
        File.Move(tmp, Program(folder), true);
        PrivateFiles.Write(Signature(folder), JsonSerializer.SerializeToUtf8Bytes(signed, ProtocolJson.Default.SignedPolicy));
    }

    /// <summary>
    /// Reads a downloaded program for installing it. The folder may belong to an account with fewer rights, so everything is read once into memory and
    /// checked there: what is returned is what the site signed, whatever happens to the files.
    /// </summary>
    public static (string Version, byte[] Program) Read(string folder, X509Certificate2 ca, string kind, string mine, string name)
    {
        static byte[] Take(string path)
        {
            using var f = File.OpenRead(path);
            if (f.Length > MaxSize) throw new InvalidDataException("The downloaded program is too large.");
            var data = new byte[f.Length];
            f.ReadExactly(data);
            return data;
        }
        var signed = JsonSerializer.Deserialize(Take(Signature(folder)), ProtocolJson.Default.SignedPolicy) ?? throw new InvalidDataException("The update has no signature.");
        var (update, file) = Open(signed, ca, kind, mine, name);
        var program = Take(Program(folder));
        return Convert.ToHexString(SHA256.HashData(program)) == file.Hash ? (update.Version, program) : throw new CryptographicException("The downloaded program is not the one that the site signed.");
    }

    /// <summary>Puts the new program in place and starts it. If it does not keep running, the old one comes back.</summary>
    /// <param name="running">Whether the service runs.</param>
    /// <returns>What went wrong, or null.</returns>
    public static async Task<string?> Swap(string target, byte[] program, Action stop, Action start, Func<bool> running, TimeSpan trial, Action? extra = null)
    {
        string old = target + ".old", fresh = target + ".new";
        await using (var f = new FileStream(fresh, FileMode.Create, FileAccess.Write)) { await f.WriteAsync(program); f.Flush(true); } // a power cut must not leave a broken program
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fresh, (UnixFileMode)0b111_101_101);
        string? problem = null;
        var moved = false;
        try
        {
            stop();
            File.Delete(old);
            File.Move(target, old); // works while the program still runs, unlike writing into it
            moved = true;
            File.Move(fresh, target);
            extra?.Invoke();
            start();
            for (var until = DateTime.UtcNow + trial; DateTime.UtcNow < until; await Task.Delay(1000))
                if (!running()) { problem = "The new version stopped soon after it was started."; break; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { problem = "The new version could not be started. " + e.Message; }
        if (problem is null) { try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } return null; }
        try { stop(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
        if (moved)
        {
            var bad = target + ".bad";
            File.Delete(bad);
            if (File.Exists(target)) File.Move(target, bad);
            File.Move(old, target);
            try { File.Delete(bad); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try { File.Delete(fresh); } catch (IOException) { }
        start();
        return problem + " The earlier version was put back.";
    }
}

/// <summary>What the last attempt gave, kept in one small file: the version and the problem. Empty after a success.</summary>
public static class UpgradeResult
{
    public static void Write(string path, string version, string? problem) => File.WriteAllText(path, version + "\n" + problem);
    /// <summary>The problem, and whether this version may be tried now. A version that failed is tried again after a day.</summary>
    public static (string? Problem, bool Try) Read(string path, string? version)
    {
        try
        {
            var text = File.ReadAllText(path).Split('\n', 2);
            var problem = text.Length > 1 && text[1].Length > 0 ? $"Version {text[0]}: {text[1]}" : null;
            return (problem, problem is null || text[0] != version || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(1));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, true); }
    }
}
