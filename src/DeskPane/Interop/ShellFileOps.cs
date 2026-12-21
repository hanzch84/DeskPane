using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using DeskPane.Core;

namespace DeskPane.Interop;

/// <summary>
/// File operations through the Windows shell so users get the native progress UI,
/// conflict dialogs, Recycle Bin and Ctrl+Z undo in Explorer.
/// Operations run on a background STA thread so the desktop never freezes.
/// </summary>
internal static class ShellFileOps
{
    private const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3, FO_RENAME = 4;
    private const ushort FOF_RENAMEONCOLLISION = 0x0008;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMMKDIR = 0x0200;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    public static void Move(IntPtr owner, IReadOnlyList<string> sources, string destinationFolder) =>
        RunAsync(owner, FO_MOVE, sources, destinationFolder, FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR);

    public static void Copy(IntPtr owner, IReadOnlyList<string> sources, string destinationFolder, bool renameOnCollision) =>
        RunAsync(owner, FO_COPY, sources, destinationFolder,
            (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR | (renameOnCollision ? FOF_RENAMEONCOLLISION : 0)));

    public static void Delete(IntPtr owner, IReadOnlyList<string> paths, bool permanently) =>
        RunAsync(owner, FO_DELETE, paths, null, permanently ? (ushort)0 : (ushort)(FOF_ALLOWUNDO | FOF_WANTNUKEWARNING));

    public static void Rename(IntPtr owner, string from, string to) =>
        RunAsync(owner, FO_RENAME, new[] { from }, to, FOF_ALLOWUNDO);

    private static void RunAsync(IntPtr owner, uint func, IReadOnlyList<string> from, string? to, ushort flags)
    {
        if (from.Count == 0) return;
        var thread = new Thread(() =>
        {
            try
            {
                var op = new SHFILEOPSTRUCT
                {
                    hwnd = owner,
                    wFunc = func,
                    pFrom = string.Join("\0", from) + "\0", // double-null terminated
                    pTo = to == null ? null : to + "\0",
                    fFlags = flags,
                };
                int rc = SHFileOperation(ref op);
                if (rc != 0 && !op.fAnyOperationsAborted)
                    Log.Info($"SHFileOperation func={func} returned 0x{rc:X}");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "SHFileOperation");
            }
        })
        {
            IsBackground = true,
            Name = "DeskPane.FileOp",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }
}
