# Opens Software Center, reads its list through the accessibility interface that screen readers use, saves a picture and closes it.
# Touches no other window.
param([string]$Exe, [string]$Picture, [string]$Button)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing, Accessibility
Add-Type -ReferencedAssemblies System.Drawing, Accessibility @'
using System; using System.Collections.Generic; using System.Drawing; using System.Runtime.InteropServices; using System.Text; using Accessibility;
public static class Win {
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out R r);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, Each f, IntPtr p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(IntPtr h, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAccessible a);
    delegate bool Each(IntPtr h, IntPtr p);
    struct R { public int L, T, Rt, B; }
    static List<IntPtr> Children(IntPtr h) { var all = new List<IntPtr>(); EnumChildWindows(h, (c, p) => { all.Add(c); return true; }, IntPtr.Zero); return all; }
    static string Text(IntPtr h) { var s = new StringBuilder(200); GetWindowText(h, s, 200); return s.ToString().Replace("&", ""); }
    public static bool Select(IntPtr window, string name) {
        foreach (var h in Children(window)) {
            var c = new StringBuilder(200); GetClassName(h, c, 200);
            if (!c.ToString().Contains("SysListView32")) continue;
            var iid = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71"); IAccessible a;
            if (AccessibleObjectFromWindow(h, 0xFFFFFFFC, ref iid, out a) != 0) continue;
            for (var i = 0; i <= a.accChildCount + 1; i++)
                try {
                    var child = a.get_accChild(i) as IAccessible;
                    if ((child != null ? child.get_accName(0) : a.get_accName(i)) != name) continue;
                    PostMessage(h, 0x102, (IntPtr)name[0], IntPtr.Zero); // typing a letter selects the item, also without focus
                    return true;
                } catch (ArgumentException) { } catch (COMException) { }
        }
        return false;
    }
    public static bool Enabled(IntPtr window, string button) { foreach (var h in Children(window)) if (Text(h) == button && IsWindowEnabled(h)) return true; return false; }
    public static void Save(IntPtr h, string file) { R r; GetWindowRect(h, out r); using (var b = new Bitmap(r.Rt - r.L, r.B - r.T)) { using (var g = Graphics.FromImage(b)) { var dc = g.GetHdc(); PrintWindow(h, dc, 2); g.ReleaseHdc(dc); } b.Save(file); } }
}
'@
[Win]::SetProcessDPIAware() | Out-Null
$p = Start-Process $Exe -PassThru
try {
    for ($i = 0; $i -lt 60 -and $p.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 250; $p.Refresh() }
    for ($i = 0; $i -lt 60 -and -not ($ok = [Win]::Select($p.MainWindowHandle, 'Lab Tool')); $i++) { Start-Sleep -Milliseconds 250 }
    Start-Sleep -Milliseconds 800
    [Win]::Save($p.MainWindowHandle, $Picture)
    if (-not $ok) { throw 'The application is not listed in Software Center.' }
    if (-not [Win]::Enabled($p.MainWindowHandle, $Button)) { throw "The $Button button is not enabled." }
    Write-Host "Software Center lists the application and offers $Button"
} finally { Stop-Process -Id $p.Id -Force }
