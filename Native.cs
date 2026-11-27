using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Tungsten;

[StructLayout(LayoutKind.Sequential)]
public struct RECT { public int Left, Top, Right, Bottom; public int Width => Right - Left; public int Height => Bottom - Top; }

[StructLayout(LayoutKind.Sequential)]
public struct POINT { public int X, Y; }

[StructLayout(LayoutKind.Sequential)]
public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

[StructLayout(LayoutKind.Sequential)]
public struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT ptMinPosition, ptMaxPosition; public RECT rcNormalPosition; }

/// <summary>A display: its handle, full bounds and work area (bounds minus the taskbar), in physical pixels.</summary>
public sealed record MonitorArea(IntPtr Handle, RECT Bounds, RECT Work, bool Primary);

public sealed class WinInfo
{
    public IntPtr Hwnd;
    public uint Pid;
    public string Title = "";
    public string? Exe;
    public bool Minimized;
}

public static class Native
{
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    /// <summary>3 = exclusive Direct3D fullscreen, 2 = busy/fullscreen app, 5 = normal.</summary>
    public static int NotificationState() => SHQueryUserNotificationState(out int s) == 0 ? s : -1;
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern IntPtr SetWindowLongPtr(IntPtr h, int idx, IntPtr v);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO mi);
    delegate bool MonitorEnumProc(IntPtr m, IntPtr dc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
    [DllImport("user32.dll")] static extern bool SetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);

    public const int SW_MINIMIZE = 6, SW_RESTORE = 9, SW_FORCEMINIMIZE = 11;
    public const uint WM_SYSCOMMAND = 0x0112, WM_CLOSE = 0x0010;
    public static readonly IntPtr SC_MINIMIZE = (IntPtr)0xF020;
    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, WS_EX_NOACTIVATE = 0x08000000;
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;

    static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow", "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
        "ForegroundStaging", "MultitaskingViewFrame", "TaskListThumbnailWnd", "Windows.UI.Input.InputSite.WindowClass",
    };

    public static string GetTitle(IntPtr h)
    {
        int n = GetWindowTextLength(h);
        if (n <= 0) return "";
        var sb = new StringBuilder(n + 1);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string GetClass(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string? ProcessPath(uint pid)
    {
        IntPtr hp = OpenProcess(0x1000 /*QUERY_LIMITED_INFORMATION*/, false, pid);
        if (hp == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int n = sb.Capacity;
            return QueryFullProcessImageName(hp, 0, sb, ref n) ? sb.ToString() : null;
        }
        finally { CloseHandle(hp); }
    }

    /// <summary>A real, user-facing top-level app window (not shell, tool, owned or cloaked).</summary>
    public static bool IsCandidate(IntPtr h)
    {
        if (h == IntPtr.Zero || !IsWindow(h) || !IsWindowVisible(h)) return false;
        if (GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return false;
        long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return false;
        if (DwmGetWindowAttribute(h, 14 /*DWMWA_CLOAKED*/, out int cloaked, 4) == 0 && cloaked != 0) return false;
        if (ShellClasses.Contains(GetClass(h))) return false;
        if (GetWindowTextLength(h) == 0) return false;
        return true;
    }

    public static WinInfo? Describe(IntPtr h)
    {
        if (!IsWindow(h)) return null;
        GetWindowThreadProcessId(h, out uint pid);
        return new WinInfo { Hwnd = h, Pid = pid, Title = GetTitle(h), Exe = ProcessPath(pid), Minimized = IsIconic(h) };
    }

    public static List<WinInfo> AppWindows()
    {
        var list = new List<WinInfo>();
        uint me = (uint)Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            if (!IsCandidate(h)) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == me) return true;
            list.Add(new WinInfo { Hwnd = h, Pid = pid, Title = GetTitle(h), Exe = ProcessPath(pid), Minimized = IsIconic(h) });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static RECT MonitorRect(IntPtr h)
    {
        IntPtr mon;
        if (h != IntPtr.Zero) mon = MonitorFromWindow(h, 2 /*NEAREST*/);
        else { GetCursorPos(out var p); mon = MonitorFromPoint(p, 2); }
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(mon, ref mi);
        return mi.rcMonitor;
    }

    public static bool IsFullscreen(IntPtr h)
    {
        if (IsIconic(h) || !GetWindowRect(h, out var r)) return false;
        return Covers(r, MonitorRect(h));
    }

    static bool Covers(RECT r, RECT m) => r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;

    /// <summary>Every connected display, left to right.</summary>
    public static List<MonitorArea> Monitors()
    {
        var list = new List<MonitorArea>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (m, _, _, _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(m, ref mi)) list.Add(new MonitorArea(m, mi.rcMonitor, mi.rcWork, (mi.dwFlags & 1 /*PRIMARY*/) != 0));
            return true;
        }, IntPtr.Zero);
        list.Sort((a, b) => a.Bounds.Left != b.Bounds.Left ? a.Bounds.Left.CompareTo(b.Bounds.Left) : a.Bounds.Top.CompareTo(b.Bounds.Top));
        return list;
    }

    /// <summary>The display a window is on (for a minimized window, the one it restores to) and the next one, wrapping round.</summary>
    public static (MonitorArea src, MonitorArea dst)? OtherMonitor(IntPtr h)
    {
        var all = Monitors();
        if (all.Count < 2) return null;
        var cur = MonitorFromWindow(h, 2 /*NEAREST*/);
        int i = Math.Max(0, all.FindIndex(m => m.Handle == cur));
        return (all[i], all[(i + 1) % all.Count]);
    }

    /// <summary>
    /// Moves a top-level window from one display to another, keeping its state: borderless fullscreen fills the new
    /// display, maximized stays maximized there, and a normal window keeps its place in the work area (shrunk if it
    /// doesn't fit). A minimized window is restored first. Blocks while the window's process handles the move.
    /// True when Windows reports the window on <paramref name="dst"/> afterwards.
    /// </summary>
    public static bool MoveToMonitor(IntPtr h, MonitorArea src, MonitorArea dst)
    {
        const uint flags = SWP_NOZORDER | SWP_NOACTIVATE | 0x200 /*NOOWNERZORDER*/;
        var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(h, ref wp)) return false;
        // Maximized, or minimized from maximized (WPF_RESTORETOMAXIMIZED): it should end up maximized on the new display.
        bool maximized = IsZoomed(h) || (IsIconic(h) && (wp.flags & 2) != 0);
        if (!maximized && IsIconic(h))
        {
            ShowWindow(h, 4 /*SW_SHOWNOACTIVATE*/);
            for (int i = 0; i < 20 && IsIconic(h); i++) System.Threading.Thread.Sleep(50);
        }

        if (maximized)
        {
            // Move the restore rectangle, restore onto the new display, then maximize there.
            // rcNormalPosition is in workspace coordinates (offset by the primary work area) unless it is a tool window.
            var primary = Monitors().FirstOrDefault(m => m.Primary);
            bool workspace = (GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64() & WS_EX_TOOLWINDOW) == 0 && primary != null;
            int ox = workspace ? primary!.Work.Left - primary.Bounds.Left : 0, oy = workspace ? primary!.Work.Top - primary.Bounds.Top : 0;
            var normal = Offset(wp.rcNormalPosition, ox, oy);
            wp.rcNormalPosition = Offset(Map(normal, src, dst, fill: false), -ox, -oy);
            wp.showCmd = 4; // SW_SHOWNOACTIVATE
            if (!SetWindowPlacement(h, ref wp)) return false;
            ShowWindow(h, 3 /*SW_MAXIMIZE*/);
        }
        else if (GetWindowRect(h, out var r))
        {
            bool fullscreen = Covers(r, src.Bounds);
            var to = Map(r, src, dst, fill: fullscreen);
            SetWindowPos(h, IntPtr.Zero, to.Left, to.Top, to.Width, to.Height, flags);
            // A window that changes DPI on the way may resize itself; put a fullscreen one back to exactly fill the display.
            System.Threading.Thread.Sleep(150);
            if (fullscreen && GetWindowRect(h, out var now) && !Covers(now, dst.Bounds))
                SetWindowPos(h, IntPtr.Zero, to.Left, to.Top, to.Width, to.Height, flags);
        }
        else return false;

        return MonitorFromWindow(h, 2 /*NEAREST*/) == dst.Handle;
    }

    static RECT Offset(RECT r, int dx, int dy) => new() { Left = r.Left + dx, Top = r.Top + dy, Right = r.Right + dx, Bottom = r.Bottom + dy };

    /// <summary>Where <paramref name="r"/> goes on <paramref name="dst"/>: the whole display when filling, else the same spot in the work area.</summary>
    static RECT Map(RECT r, MonitorArea src, MonitorArea dst, bool fill)
    {
        if (fill) return dst.Bounds;
        var (s, d) = (src.Work, dst.Work);
        int w = Math.Min(r.Width, d.Width), hgt = Math.Min(r.Height, d.Height);
        int x = Math.Clamp(d.Left + (r.Left - s.Left), d.Left, d.Right - w);
        int y = Math.Clamp(d.Top + (r.Top - s.Top), d.Top, d.Bottom - hgt);
        return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + hgt };
    }

    public static void MakeTopmost(IntPtr h) =>
        SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    /// <summary>
    /// Bring a window to the foreground even when Windows' foreground lock would normally refuse
    /// (e.g. while a fullscreen game owns focus).
    /// </summary>
    public static void ForceForeground(IntPtr h)
    {
        if (h == IntPtr.Zero) return;
        if (GetForegroundWindow() == h) return;
        if (SetForegroundWindow(h) && GetForegroundWindow() == h) return;

        IntPtr fg = GetForegroundWindow();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        uint me = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        try
        {
            BringWindowToTop(h);
            SetForegroundWindow(h);
        }
        finally { if (attached) AttachThreadInput(me, fgThread, false); }

        if (GetForegroundWindow() != h)
        {
            // Last resort: a synthetic Alt tap makes us the "last input" process, which lifts the lock.
            keybd_event(0x12, 0, 0x1, UIntPtr.Zero);
            keybd_event(0x12, 0, 0x1 | 0x2, UIntPtr.Zero);
            SetForegroundWindow(h);
        }
    }
}
