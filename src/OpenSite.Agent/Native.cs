using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenSite.Agent;

static partial class Native
{
    [LibraryImport("kernel32.dll")] public static partial uint GetSystemFirmwareTable(uint provider, uint table, byte[]? buffer, uint size);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetFirmwareType(out int type);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFirmwareEnvironmentVariableW", StringMarshalling = StringMarshalling.Utf16)] public static partial uint GetFirmwareVariable(string name, string guid, [Out] byte[] value, uint size);
    [LibraryImport("kernel32.dll", EntryPoint = "SetFirmwareEnvironmentVariableW", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetFirmwareVariable(string name, string guid, byte[] value, uint size);
    [LibraryImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool OpenProcessToken(nint process, uint access, out SafeFileHandle token);
    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool LookupPrivilegeValue(string? system, string name, out long id);
    [StructLayout(LayoutKind.Sequential, Pack = 4)] public struct Privilege { public uint Count; public long Id; public uint Attributes; }
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool AdjustTokenPrivileges(SafeFileHandle token, [MarshalAs(UnmanagedType.Bool)] bool none, in Privilege to, uint size, nint before, nint needed);
    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)] public static partial uint QueryDosDevice(string name, [Out] char[] target, uint size);
    [LibraryImport("kernel32.dll")] public static partial uint WTSGetActiveConsoleSessionId();
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseHandle(nint h);
    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool WTSQuerySessionInformation(nint server, uint session, int kind, out nint buffer, out uint bytes);
    [LibraryImport("wtsapi32.dll")] public static partial void WTSFreeMemory(nint p);
    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial int NetGetJoinInformation(string? server, out nint name, out int status);
    [LibraryImport("netapi32.dll", EntryPoint = "DsGetSiteNameW", StringMarshalling = StringMarshalling.Utf16)] public static partial int DsGetSiteName(string? computer, out nint name);
    [LibraryImport("netapi32.dll")] public static partial int NetApiBufferFree(nint p);
    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial int NetJoinDomain(string? server, string domain, string? ou, string account, string password, uint options);
    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial int NetUserDel(string? server, string user);
    [LibraryImport("userenv.dll", EntryPoint = "DeleteProfileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteProfile(string sid, string? path, string? computer);
    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial int NetUserModalsGet(string? server, uint level, out nint buffer);
    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial int NetUserSetInfo(string? server, string user, uint level, in nint info, out uint badField);
    /// <summary>Year, month, day of week, day, hour, minute, second, millisecond, in UTC.</summary>
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetSystemTime(ushort[] time);
    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true)] public static partial nint OpenSCManager(nint machine, nint database, uint access);
    [LibraryImport("advapi32.dll", EntryPoint = "CreateServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint CreateService(nint manager, string name, string displayName, uint access, uint type, uint start, uint error, string path, nint group, nint tag, nint dependencies, nint account, nint password);
    [LibraryImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseServiceHandle(nint h);
    [StructLayout(LayoutKind.Sequential)] public struct TpmInfo { public uint Struct, Version, Interface, Revision; }
    [LibraryImport("tbs.dll")] public static partial uint Tbsi_GetDeviceInfo(uint size, out TpmInfo info);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);
}
