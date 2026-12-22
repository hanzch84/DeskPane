using System;
using System.IO;
using System.Runtime.InteropServices;
using DeskPane.Core;
using Microsoft.Win32;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Interop;

/// <summary>
/// Registers/unregisters the per-user (HKCU, no admin required) Windows Explorer
/// folder context menu ("DeskPane 바탕화면 패널로 추가") and forwards CLI requests
/// to the running DeskPane instance via WM_COPYDATA.
/// </summary>
internal static class ShellRegistration
{
    private const string FolderKey = @"Software\Classes\Directory\shell\DeskPane.AddPane";
    private const string BackgroundKey = @"Software\Classes\Directory\Background\shell\DeskPane.AddPane";

    public const int WM_COPYDATA = 0x004A;
    public static readonly IntPtr CopyDataAddPaneTag = new(0x4450414E); // "DPAN"

    [StructLayout(LayoutKind.Sequential)]
    public struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref COPYDATASTRUCT lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, IntPtr packageFullName);

    /// <summary>True when running inside an MSIX / Microsoft Store package.</summary>
    public static bool IsPackagedMsix { get; } = DetectPackagedMsix();

    private static bool DetectPackagedMsix()
    {
        try
        {
            int len = 0;
            const int APPMODEL_ERROR_NO_PACKAGE = 15700;
            return GetCurrentPackageFullName(ref len, IntPtr.Zero) != APPMODEL_ERROR_NO_PACKAGE;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsContextMenuRegistered
    {
        get
        {
            if (IsPackagedMsix) return false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(FolderKey);
                return key != null;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void SetContextMenu(bool enabled)
    {
        if (IsPackagedMsix) return;
        try
        {
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return;

                RegisterEntry(FolderKey, "DeskPane 바탕화면 패널로 추가", $"\"{exe}\" --add-pane \"%1\"", exe);
                RegisterEntry(BackgroundKey, "이 폴더를 DeskPane 패널로 추가", $"\"{exe}\" --add-pane \"%V\"", exe);
            }
            else
            {
                Registry.CurrentUser.DeleteSubKeyTree(FolderKey, throwOnMissingSubKey: false);
                Registry.CurrentUser.DeleteSubKeyTree(BackgroundKey, throwOnMissingSubKey: false);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Explorer context menu registration failed");
        }
    }

    private static void RegisterEntry(string keyPath, string label, string command, string iconExe)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath);
        key.SetValue(null, label);
        key.SetValue("Icon", $"\"{iconExe}\",0");
        using var cmd = key.CreateSubKey("command");
        cmd.SetValue(null, command);
    }

    /// <summary>Parses "--add-pane &lt;folder&gt;" from command-line arguments.</summary>
    public static string? ParseAddPaneArg(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--add-pane", StringComparison.OrdinalIgnoreCase))
            {
                var raw = args[i + 1].Trim().Trim('"');
                if (raw.Length > 3) raw = raw.TrimEnd('\\', '/');
                return string.IsNullOrWhiteSpace(raw) ? null : raw;
            }
        }
        return null;
    }

    /// <summary>Sends a folder path to an already-running DeskPane instance via WM_COPYDATA.</summary>
    public static bool TryForwardAddPane(string folderPath)
    {
        try
        {
            IntPtr target = FindWindow(null, MessageWindow.WindowTitle);
            if (target == IntPtr.Zero) return false;

            IntPtr strPtr = Marshal.StringToHGlobalUni(folderPath);
            try
            {
                var cds = new COPYDATASTRUCT
                {
                    dwData = CopyDataAddPaneTag,
                    cbData = (folderPath.Length + 1) * 2,
                    lpData = strPtr,
                };
                SendMessage(target, WM_COPYDATA, IntPtr.Zero, ref cds);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(strPtr);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "ForwardAddPane failed");
            return false;
        }
    }
}
