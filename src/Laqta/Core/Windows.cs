using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Laqta.Core;

/// <summary>An open top-level window that can be captured on its own.</summary>
public sealed record WindowInfo(IntPtr Hwnd, string Title, string Exe, int Width, int Height)
{
    public string Label => (Title.Length > 46 ? Title[..45] + "…" : Title) + "  ·  " + Exe;
}

/// <summary>Lists the windows a user would recognise as "an app or a game" (what Alt+Tab shows).</summary>
public static class WindowList
{
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT r);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

    private const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, DWMWA_CLOAKED = 14;
    private const uint GW_OWNER = 4;

    public static bool Exists(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindow(hwnd);
    public static bool IsMinimized(IntPtr hwnd) => IsIconic(hwnd);

    public static List<WindowInfo> List()
    {
        var list = new List<WindowInfo>();
        uint self = (uint)Environment.ProcessId;
        var names = new Dictionary<uint, string>();
        EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
                if ((GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
                if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                var sb = new StringBuilder(300);
                if (GetWindowText(hwnd, sb, sb.Capacity) == 0) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == self) return true;
                if (!names.TryGetValue(pid, out var exe))
                {
                    try { using var p = Process.GetProcessById((int)pid); exe = p.ProcessName; } catch { exe = ""; }
                    names[pid] = exe;
                }
                if (exe.Length == 0 || exe is "TextInputHost" or "ApplicationFrameHost" or "SystemSettings") return true;
                GetClientRect(hwnd, out var r);
                list.Add(new WindowInfo(hwnd, sb.ToString(), exe, r.R - r.L, r.B - r.T));
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>The open window of this program, preferring the one with the remembered title.</summary>
    public static WindowInfo? Find(string exe, string title)
    {
        if (string.IsNullOrEmpty(exe)) return null;
        var same = List().Where(w => w.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase)).ToList();
        return same.FirstOrDefault(w => w.Title == title) ?? same.OrderByDescending(w => (long)w.Width * w.Height).FirstOrDefault();
    }
}
