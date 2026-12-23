using System;
using System.Windows.Interop;
using DeskPane.Core;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Interop;

/// <summary>
/// Hidden top-level window that receives global hotkeys (Quick-Hide &amp; Peek) and the
/// "TaskbarCreated" broadcast (sent when explorer.exe restarts).
/// Also serves as the owner for the tray menu.
/// </summary>
internal sealed class MessageWindow : IDisposable
{
    public const string WindowTitle = "DeskPane.MessageWindow";

    private const int HotKeyToggleId = 1;
    private const int HotKeyPeekId = 2;
    private const int HotKeyPeekEscId = 3;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int SPI_SETDESKWALLPAPER = 0x0014;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOOLWINDOW = 0x80;

    private readonly HwndSource _source;
    private readonly int _taskbarCreatedMsg;
    private bool _toggleRegistered;
    private bool _peekRegistered;
    private bool _peekEscRegistered;

    public event Action? QuickHidePressed;
    public event Action? PeekPressed;
    public event Action? PeekEscapePressed;
    public event Action? ExplorerRestarted;
    public event Action? WallpaperChanged;
    public event Action? DisplayChanged;
    public event Action<string>? AddPaneRequested;

    public IntPtr Handle => _source.Handle;

    public MessageWindow()
    {
        _taskbarCreatedMsg = (int)RegisterWindowMessage("TaskbarCreated");
        _source = new HwndSource(new HwndSourceParameters(WindowTitle)
        {
            WindowStyle = WS_POPUP,
            ExtendedWindowStyle = WS_EX_TOOLWINDOW,
            Width = 0,
            Height = 0,
        });
        _source.AddHook(WndProc);
    }

    public (bool QuickHideOk, bool PeekOk) RegisterHotkeys(string? quickHide, string? peek)
    {
        if (_toggleRegistered) { UnregisterHotKey(Handle, HotKeyToggleId); _toggleRegistered = false; }
        if (_peekRegistered) { UnregisterHotKey(Handle, HotKeyPeekId); _peekRegistered = false; }

        if (HotkeyParser.TryParse(quickHide, out var qMod, out var qVk))
        {
            _toggleRegistered = RegisterHotKey(Handle, HotKeyToggleId, qMod | MOD_NOREPEAT, qVk);
            if (!_toggleRegistered) Log.Info($"Quick-Hide hotkey '{quickHide}' is already in use.");
        }

        if (HotkeyParser.TryParse(peek, out var pMod, out var pVk))
        {
            _peekRegistered = RegisterHotKey(Handle, HotKeyPeekId, pMod | MOD_NOREPEAT, pVk);
            if (!_peekRegistered) Log.Info($"Peek hotkey '{peek}' is already in use.");
        }

        return (_toggleRegistered, _peekRegistered);
    }

    public void SetPeekEscapeActive(bool active)
    {
        if (active && !_peekEscRegistered)
            _peekEscRegistered = RegisterHotKey(Handle, HotKeyPeekEscId, MOD_NOREPEAT, 0x1B /* VK_ESCAPE */);
        else if (!active && _peekEscRegistered)
        {
            UnregisterHotKey(Handle, HotKeyPeekEscId);
            _peekEscRegistered = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HotKeyToggleId)
            {
                QuickHidePressed?.Invoke();
                handled = true;
            }
            else if (id == HotKeyPeekId)
            {
                PeekPressed?.Invoke();
                handled = true;
            }
            else if (id == HotKeyPeekEscId)
            {
                PeekEscapePressed?.Invoke();
                handled = true;
            }
        }
        else if (msg == ShellRegistration.WM_COPYDATA)
        {
            var cds = System.Runtime.InteropServices.Marshal.PtrToStructure<ShellRegistration.COPYDATASTRUCT>(lParam);
            if (cds.dwData == ShellRegistration.CopyDataAddPaneTag && cds.lpData != IntPtr.Zero && cds.cbData > 0)
            {
                var path = System.Runtime.InteropServices.Marshal.PtrToStringUni(cds.lpData);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    AddPaneRequested?.Invoke(path);
                    handled = true;
                    return new IntPtr(1);
                }
            }
        }
        else if (msg == WM_DISPLAYCHANGE)
        {
            DisplayChanged?.Invoke();
        }
        else if (msg == WM_SETTINGCHANGE)
        {
            int spi = wParam.ToInt32();
            if (spi == SPI_SETDESKWALLPAPER)
            {
                WallpaperChanged?.Invoke();
            }
            else if (spi == 0 && lParam != IntPtr.Zero)
            {
                var section = System.Runtime.InteropServices.Marshal.PtrToStringUni(lParam);
                if (string.Equals(section, "Control Panel\\Desktop", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(section, "Control Panel\\Colors", StringComparison.OrdinalIgnoreCase))
                {
                    WallpaperChanged?.Invoke();
                }
            }
        }
        else if (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            ExplorerRestarted?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_toggleRegistered) UnregisterHotKey(Handle, HotKeyToggleId);
        if (_peekRegistered) UnregisterHotKey(Handle, HotKeyPeekId);
        if (_peekEscRegistered) UnregisterHotKey(Handle, HotKeyPeekEscId);
        _toggleRegistered = false;
        _peekRegistered = false;
        _peekEscRegistered = false;
        _source.Dispose();
    }
}
