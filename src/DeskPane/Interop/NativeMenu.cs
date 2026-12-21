using System;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Interop;

/// <summary>Thin wrapper over Win32 popup menus so our menus look like the OS (incl. Windows 11 styling).</summary>
internal sealed class NativeMenu : IDisposable
{
    private IntPtr _handle;
    private readonly bool _isSubmenu;

    public NativeMenu() : this(false) { }

    private NativeMenu(bool isSubmenu)
    {
        _handle = CreatePopupMenu();
        _isSubmenu = isSubmenu;
    }

    public NativeMenu Add(int id, string text, bool isChecked = false, bool enabled = true)
    {
        uint flags = MF_STRING | (isChecked ? MF_CHECKED : 0) | (enabled ? 0 : MF_GRAYED);
        AppendMenu(_handle, flags, new UIntPtr((uint)id), text);
        return this;
    }

    public NativeMenu Separator()
    {
        AppendMenu(_handle, MF_SEPARATOR, UIntPtr.Zero, null);
        return this;
    }

    /// <summary>Submenus are destroyed together with their parent.</summary>
    public NativeMenu AddSubmenu(string text)
    {
        var sub = new NativeMenu(true);
        AppendMenu(_handle, MF_POPUP, new UIntPtr((ulong)sub._handle.ToInt64()), text);
        return sub;
    }

    /// <returns>Selected command id, or 0 when dismissed.</returns>
    public int Show(IntPtr owner, int x, int y)
    {
        SetForegroundWindow(owner);
        int cmd = TrackPopupMenuEx(_handle, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY, x, y, owner, IntPtr.Zero);
        PostMessage(owner, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        return cmd;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero && !_isSubmenu) DestroyMenu(_handle);
        _handle = IntPtr.Zero;
    }
}
