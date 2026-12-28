using System.Security.AccessControl;
using System.Security.Principal;

namespace OpenSite.Protocol;

/// <summary>Folders and files that only administrators, the service account and the creating user may read.</summary>
public static class PrivateFiles
{
    public static void CreateFolder(string dir)
    {
        if (Directory.Exists(dir)) return;
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return;
        }
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var me = WindowsIdentity.GetCurrent();
        foreach (var sid in new IdentityReference[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), me.User! })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        if (Path.GetDirectoryName(dir) is { } parent) Directory.CreateDirectory(parent);
        new DirectoryInfo(dir).Create(acl); // never exists with wider rights, not even for a moment
    }

    /// <summary>
    /// For a folder in a place where ordinary users may create folders, such as C:\. If somebody else made it, or can change it, it is moved aside and a new one is made.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static void SecureFolder(string dir)
    {
        if (Directory.Exists(dir) && !Trusted(dir)) Directory.Move(dir, $"{dir}.untrusted-{Guid.NewGuid():N}");
        CreateFolder(dir);
        if (!Trusted(dir)) throw new UnauthorizedAccessException($"{dir} can be changed by other users.");
    }

    /// <summary>Whether only SYSTEM, administrators and the current user own and can change a file or folder. A link is never trusted.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool Trusted(string path)
    {
        FileSystemInfo item = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (!item.Exists || item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        FileSystemSecurity acl = item is DirectoryInfo d ? d.GetAccessControl() : ((FileInfo)item).GetAccessControl();
        using var me = WindowsIdentity.GetCurrent();
        bool Good(IdentityReference? who) => who is SecurityIdentifier s && (s.IsWellKnown(WellKnownSidType.LocalSystemSid) || s.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || s == me.User);
        const FileSystemRights reading = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;
        return Good(acl.GetOwner(typeof(SecurityIdentifier))) && acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().All(r => r.AccessControlType == AccessControlType.Deny || Good(r.IdentityReference) || (r.FileSystemRights & ~reading) == 0);
    }

    /// <summary>After a power cut the file has either the old or the new content.</summary>
    public static void Write(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        File.Delete(tmp);
        var o = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) o.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var f = new FileStream(tmp, o)) { f.Write(data); f.Flush(true); }
        File.Move(tmp, path, overwrite: true);
    }
}
