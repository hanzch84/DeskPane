using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DeskPane.Core;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Interop;

/// <summary>Shows the real Windows Explorer context menu for files (Open with, Send to, 7-Zip, Properties...).</summary>
internal static class ShellContextMenu
{
    private const uint CMD_FIRST = 1;
    private const uint CMD_LAST = 0x7FFF;
    private const uint CMF_NORMAL = 0x0;
    private const uint CMF_CANRENAME = 0x10;
    private const uint CMF_EXTENDEDVERBS = 0x100;
    private const uint GCS_VERBW = 0x4;
    private const int CMIC_MASK_UNICODE = 0x4000;
    private const int CMIC_MASK_SHIFT_DOWN = 0x10000000;
    private const int CMIC_MASK_CONTROL_DOWN = 0x40000000;
    private const int CMIC_MASK_PTINVOKE = 0x20000000;
    private const int SW_SHOWNORMAL = 1;

    private static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid IID_IContextMenu = new("000214e4-0000-0000-c000-000000000046");

    private static IContextMenu2? s_active2;
    private static IContextMenu3? s_active3;

    /// <summary>Forward owner-draw messages so submenus like "Send to" / "Open with" populate.</summary>
    public static bool TryHandleMenuMessage(int msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (s_active2 == null && s_active3 == null) return false;
        if (msg != WM_INITMENUPOPUP && msg != WM_DRAWITEM && msg != WM_MEASUREITEM && msg != WM_MENUCHAR) return false;

        try
        {
            if (s_active3 != null)
                return s_active3.HandleMenuMsg2((uint)msg, wParam, lParam, out result) == 0;
            if (s_active2 != null)
                return s_active2.HandleMenuMsg((uint)msg, wParam, lParam) == 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "HandleMenuMsg");
        }
        return false;
    }

    /// <param name="interceptVerb">Return true to handle a verb yourself (e.g. "rename").</param>
    public static void Show(IntPtr owner, IReadOnlyList<string> paths, POINT pt, Func<string, bool>? interceptVerb = null)
    {
        var pidls = new List<IntPtr>();
        IntPtr hMenu = IntPtr.Zero;
        IShellFolder? parent = null;
        IContextMenu? menu = null;

        try
        {
            foreach (var p in paths)
            {
                if (SHParseDisplayName(p, IntPtr.Zero, out var pidl, 0, out _) == 0 && pidl != IntPtr.Zero)
                    pidls.Add(pidl);
            }
            if (pidls.Count == 0) return;

            var iidFolder = IID_IShellFolder;
            if (SHBindToParent(pidls[0], ref iidFolder, out var parentPtr, out _) != 0 || parentPtr == IntPtr.Zero) return;
            parent = (IShellFolder)Marshal.GetObjectForIUnknown(parentPtr);
            Marshal.Release(parentPtr);

            var children = new IntPtr[pidls.Count];
            for (int i = 0; i < pidls.Count; i++) children[i] = ILFindLastID(pidls[i]);

            var iidMenu = IID_IContextMenu;
            if (parent.GetUIObjectOf(owner, (uint)children.Length, children, ref iidMenu, IntPtr.Zero, out var menuPtr) != 0
                || menuPtr == IntPtr.Zero) return;
            menu = (IContextMenu)Marshal.GetObjectForIUnknown(menuPtr);
            Marshal.Release(menuPtr);

            hMenu = CreatePopupMenu();
            bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
            uint flags = CMF_NORMAL | CMF_CANRENAME | (shift ? CMF_EXTENDEDVERBS : 0);
            if (menu.QueryContextMenu(hMenu, 0, CMD_FIRST, CMD_LAST, flags) < 0) return;

            s_active3 = menu as IContextMenu3;
            s_active2 = s_active3 == null ? menu as IContextMenu2 : null;

            SetForegroundWindow(owner);
            int cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, owner, IntPtr.Zero);
            PostMessage(owner, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            s_active2 = null;
            s_active3 = null;

            if (cmd < CMD_FIRST) return;
            uint offset = (uint)cmd - CMD_FIRST;

            var verb = GetVerb(menu, offset);
            if (verb != null && interceptVerb?.Invoke(verb) == true) return;

            var info = new CMINVOKECOMMANDINFOEX
            {
                cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE
                        | (shift ? CMIC_MASK_SHIFT_DOWN : 0)
                        | ((GetAsyncKeyState(0x11) & 0x8000) != 0 ? CMIC_MASK_CONTROL_DOWN : 0),
                hwnd = owner,
                lpVerb = new IntPtr(offset),
                lpVerbW = new IntPtr(offset),
                nShow = SW_SHOWNORMAL,
                ptInvoke = pt,
            };
            menu.InvokeCommand(ref info);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Shell context menu");
        }
        finally
        {
            s_active2 = null;
            s_active3 = null;
            if (hMenu != IntPtr.Zero) DestroyMenu(hMenu);
            if (menu != null) Marshal.ReleaseComObject(menu);
            if (parent != null) Marshal.ReleaseComObject(parent);
            foreach (var pidl in pidls) Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static string? GetVerb(IContextMenu menu, uint offset)
    {
        IntPtr buffer = Marshal.AllocHGlobal(520);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            if (menu.GetCommandString(new UIntPtr(offset), GCS_VERBW, IntPtr.Zero, buffer, 260) != 0) return null;
            return Marshal.PtrToStringUni(buffer);
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ---- COM interop ----

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindingContext, out IntPtr pidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr ppv, out IntPtr ppidlLast);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILFindLastID(IntPtr pidl);

    [StructLayout(LayoutKind.Sequential)]
    internal struct CMINVOKECOMMANDINFOEX
    {
        public int cbSize;
        public int fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        public IntPtr lpParameters;
        public IntPtr lpDirectory;
        public int nShow;
        public int dwHotKey;
        public IntPtr hIcon;
        public IntPtr lpTitle;
        public IntPtr lpVerbW;
        public IntPtr lpParametersW;
        public IntPtr lpDirectoryW;
        public IntPtr lpTitleW;
        public POINT ptInvoke;
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        // Placeholders keep the vtable layout; they are never called.
        void ParseDisplayName();
        void EnumObjects();
        void BindToObject();
        void BindToStorage();
        void CompareIDs();
        void CreateViewObject();
        void GetAttributesOf();

        [PreserveSig]
        int GetUIObjectOf(IntPtr hwndOwner, uint cidl,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] apidl,
            ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);
    }

    [ComImport, Guid("000214e4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
    }

    [ComImport, Guid("000214f4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, Guid("bcfce0a0-ec17-11d0-8d10-00a0c90f2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
    }
}
