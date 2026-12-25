using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenSite.Agent;

static partial class Native
{
    [LibraryImport("kernel32.dll")] public static partial uint GetSystemFirmwareTable(uint provider, uint table, byte[]? buffer, uint size);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetFirmwareType(out int type);
    [LibraryImport("kernel32.dll")] public static partial uint WTSGetActiveConsoleSessionId();
    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool WTSQuerySessionInformation(nint server, uint session, int kind, out nint buffer, out uint bytes);
    [LibraryImport("wtsapi32.dll")] public static partial void WTSFreeMemory(nint p);
    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial int NetGetJoinInformation(string? server, out nint name, out int status);
    [LibraryImport("netapi32.dll", EntryPoint = "DsGetSiteNameW", StringMarshalling = StringMarshalling.Utf16)] public static partial int DsGetSiteName(string? computer, out nint name);
    [LibraryImport("netapi32.dll")] public static partial int NetApiBufferFree(nint p);
    [StructLayout(LayoutKind.Sequential)] public struct TpmInfo { public uint Struct, Version, Interface, Revision; }
    [LibraryImport("tbs.dll")] public static partial uint Tbsi_GetDeviceInfo(uint size, out TpmInfo info);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);
}
