using System;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Interop;

/// <summary>
/// Pins pane windows to the desktop layer: they sit just above the wallpaper/icons,
/// below every normal application window, and survive "Show desktop" (Win+D).
/// This is done by making the desktop's SHELLDLL_DefView the owner of the pane.
/// </summary>
internal static class DesktopAttacher
{
    public static IntPtr FindDesktopDefView()
    {
        IntPtr progman = FindWindow("Progman", null);
        IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView != IntPtr.Zero) return defView;

        // When a wallpaper slideshow/animation is active the DefView lives in a WorkerW.
        EnumWindows((hwnd, _) =>
        {
            if (ClassOf(hwnd) == "WorkerW")
            {
                var dv = FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv != IntPtr.Zero)
                {
                    defView = dv;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        // Windows 11 24H2+: WorkerW may be a child of Progman.
        if (defView == IntPtr.Zero && progman != IntPtr.Zero)
        {
            IntPtr worker = IntPtr.Zero;
            while ((worker = FindWindowEx(progman, worker, "WorkerW", null)) != IntPtr.Zero)
            {
                var dv = FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv != IntPtr.Zero) return dv;
            }
        }
        return defView;
    }

    public static bool Attach(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        // Hide from taskbar / Alt+Tab and strip min/max boxes (prevents Aero Snap & Win+Up/Down).
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        long newEx = (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        long newStyle = style & ~(WS_MAXIMIZEBOX | WS_MINIMIZEBOX);
        if (newEx != ex) SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(newEx));
        if (newStyle != style) SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(newStyle));

        var defView = FindDesktopDefView();
        if (defView == IntPtr.Zero) return false;

        // Clear any leftover TOPMOST flag before returning to the desktop layer.
        if ((GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0)
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

        if (GetWindowLongPtr(hwnd, GWLP_HWNDPARENT) != defView)
            SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, defView);

        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | (newEx != ex || newStyle != style ? SWP_FRAMECHANGED : 0));
        return true;
    }

    /// <summary>True when <paramref name="hwnd"/> is part of the desktop surface (not an app window).</summary>
    public static bool IsDesktopSurface(IntPtr hwnd, out bool isIconListView)
    {
        isIconListView = false;
        if (hwnd == IntPtr.Zero) return false;

        switch (ClassOf(hwnd))
        {
            case "SysListView32":
                if (ClassOf(GetParent(hwnd)) == "SHELLDLL_DefView")
                {
                    isIconListView = true;
                    return true;
                }
                return false;
            case "SHELLDLL_DefView":
            case "WorkerW":
            case "Progman":
                return true;
            default:
                return false;
        }
    }
}
