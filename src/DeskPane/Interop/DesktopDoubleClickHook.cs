using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using DeskPane.Core;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Interop;

/// <summary>
/// Detects a double-click on an empty area of the desktop (Fences "Quick-Hide").
/// Uses a low-level mouse hook; the hook itself only records timestamps, the
/// actual desktop check runs afterwards on the dispatcher.
/// </summary>
internal sealed class DesktopDoubleClickHook : IDisposable
{
    private readonly Action _onDoubleClick;
    private readonly Action<POINT>? _onClick;
    private readonly LowLevelMouseProc _proc;
    private readonly Dispatcher _dispatcher;
    private IntPtr _hook;
    private uint _lastTime;
    private POINT _lastPt;

    public DesktopDoubleClickHook(Action onDoubleClick, Action<POINT>? onClick = null)
    {
        _onDoubleClick = onDoubleClick;
        _onClick = onClick;
        _proc = Callback; // keep delegate alive
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    public void Install()
    {
        if (_hook != IntPtr.Zero) return;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
            Log.Info($"Mouse hook install failed: {Marshal.GetLastWin32Error()}");
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam == (IntPtr)WM_LBUTTONDOWN)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            var clickPt = info.pt;
            if (_onClick != null)
                _dispatcher.BeginInvoke(() => _onClick(clickPt));

            uint elapsed = unchecked(info.time - _lastTime);
            int maxDx = GetSystemMetrics(SM_CXDOUBLECLK) / 2;
            int maxDy = GetSystemMetrics(SM_CYDOUBLECLK) / 2;

            if (_lastTime != 0 && elapsed <= GetDoubleClickTime()
                && Math.Abs(info.pt.X - _lastPt.X) <= maxDx
                && Math.Abs(info.pt.Y - _lastPt.Y) <= maxDy)
            {
                _lastTime = 0;
                var pt = info.pt;
                _dispatcher.BeginInvoke(() => Evaluate(pt));
            }
            else
            {
                _lastTime = info.time;
                _lastPt = info.pt;
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private void Evaluate(POINT pt)
    {
        var hwnd = WindowFromPoint(pt);
        if (!DesktopAttacher.IsDesktopSurface(hwnd, out bool isListView)) return;

        if (isListView)
        {
            // Double-click on an icon opens it (selection count > 0); only react to empty space.
            if (SendMessageTimeout(hwnd, LVM_GETSELECTEDCOUNT, IntPtr.Zero, IntPtr.Zero,
                    SMTO_ABORTIFHUNG, 200, out var count) == IntPtr.Zero)
                return;
            if (count != IntPtr.Zero) return;
        }

        _onDoubleClick();
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }
}
