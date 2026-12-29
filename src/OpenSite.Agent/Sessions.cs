using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenSite.Agent;

/// <summary>Starts programs on the screen of this computer. Services have no screen of their own.</summary>
static partial class Sessions
{
    const uint None = uint.MaxValue, UnicodeEnvironment = 0x400, NoWindow = 0x08000000;

    [StructLayout(LayoutKind.Sequential)] struct StartupInfo { public int Size; public nint Reserved, Desktop, Title; public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags; public short Show, Reserved2; public nint Reserved3, Input, Output, Error; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }

    [LibraryImport("wtsapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool WTSQueryUserToken(uint session, out SafeFileHandle token);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DuplicateTokenEx(SafeFileHandle from, uint access, nint security, int level, int type, out SafeFileHandle token);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetTokenInformation(SafeFileHandle token, int kind, in uint value, int size);
    [LibraryImport("userenv.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CreateEnvironmentBlock(out nint block, SafeFileHandle token, [MarshalAs(UnmanagedType.Bool)] bool inherit);
    [LibraryImport("userenv.dll", EntryPoint = "ExpandEnvironmentStringsForUserW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ExpandEnvironmentStringsForUser(SafeFileHandle token, string text, [Out] char[] to, int size);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetExitCodeProcess(SafeWaitHandle process, out int code);
    [LibraryImport("userenv.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyEnvironmentBlock(nint block);
    [LibraryImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUser(SafeFileHandle token, string? file, [In, Out] char[] command, nint process, nint thread, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, nint environment, string? folder, in StartupInfo start, out ProcessInfo info);

    /// <summary>The session at the screen, or null if there is none yet.</summary>
    public static uint? Console => Native.WTSGetActiveConsoleSessionId() is var s && s == None ? null : s;

    /// <summary>The token of the signed-in user, without administrator rights. Null if nobody is signed in there.</summary>
    public static SafeFileHandle? User(uint session)
    {
        if (WTSQueryUserToken(session, out var token)) return token;
        token.Dispose();
        return null;
    }

    /// <summary>The user at the screen, or else one who is connected remotely.</summary>
    public static SafeFileHandle? AnyUser()
    {
        if (Console is { } here && User(here) is { } token) return token;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("explorer"))
            using (p)
                try { if (User((uint)p.SessionId) is { } remote) return remote; } catch (InvalidOperationException) { } // it just ended
        return null;
    }

    public static System.Security.Principal.SecurityIdentifier Sid(SafeFileHandle token) { using var i = new System.Security.Principal.WindowsIdentity(token.DangerousGetHandle()); return i.User!; }

    /// <summary>Replaces variables such as %LOCALAPPDATA% with their values for that user.</summary>
    public static string Expand(SafeFileHandle token, string text)
    {
        var to = new char[32767];
        if (!ExpandEnvironmentStringsForUser(token, text, to, to.Length)) throw new System.ComponentModel.Win32Exception();
        return new string(to, 0, Array.IndexOf(to, '\0'));
    }

    /// <summary>Runs a command without a window and waits for its exit code.</summary>
    public static async Task<int> Run(SafeFileHandle token, string command, string folder, TimeSpan limit, CancellationToken stop)
    {
        var (handle, id) = Launch(token, command, folder, @"winsta0\default", false);
        using var process = new SafeWaitHandle(handle, true);
        using var ended = new ManualResetEvent(false) { SafeWaitHandle = process };
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ThreadPool.RegisterWaitForSingleObject(ended, (_, late) => done.TrySetResult(!late), null, limit, true);
        try
        {
            if (await done.Task.WaitAsync(stop)) return GetExitCodeProcess(process, out var code) ? code : throw new System.ComponentModel.Win32Exception();
        }
        finally { wait.Unregister(null); }
        try { using var p = System.Diagnostics.Process.GetProcessById(id); p.Kill(true); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        throw new TimeoutException($"The command was stopped because it took longer than {limit.TotalMinutes:0} minutes.");
    }

    /// <summary>A copy of the rights of this service, for another session.</summary>
    public static SafeFileHandle Own(uint session)
    {
        if (!Native.OpenProcessToken(-1, 0xF01FF, out var mine)) throw new System.ComponentModel.Win32Exception();
        using (mine)
        {
            if (!DuplicateTokenEx(mine, 0x2000000, 0, 2, 1, out var token)) throw new System.ComponentModel.Win32Exception();
            if (SetTokenInformation(token, 12, session, 4)) return token;
            var e = new System.ComponentModel.Win32Exception();
            token.Dispose();
            throw e;
        }
    }

    public static System.Diagnostics.Process Start(SafeFileHandle token, string command, string folder, string desktop, bool window)
    {
        var (handle, id) = Launch(token, command, folder, desktop, window);
        try { return System.Diagnostics.Process.GetProcessById(id); } finally { Native.CloseHandle(handle); }
    }

    static (nint Handle, int Id) Launch(SafeFileHandle token, string command, string folder, string desktop, bool window)
    {
        if (!CreateEnvironmentBlock(out var environment, token, false)) throw new System.ComponentModel.Win32Exception();
        var name = Marshal.StringToHGlobalUni(desktop);
        try
        {
            // 1: the Show value counts. 0 hides the window, 5 shows it.
            var start = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = name, Flags = 1, Show = (short)(window ? 5 : 0) };
            if (!CreateProcessAsUser(token, null, (command + '\0').ToCharArray(), 0, 0, false, UnicodeEnvironment | (window ? 0 : NoWindow), environment, folder, start, out var info)) throw new System.ComponentModel.Win32Exception();
            Native.CloseHandle(info.Thread);
            return (info.Process, info.ProcessId);
        }
        finally { DestroyEnvironmentBlock(environment); Marshal.FreeHGlobal(name); }
    }
}
