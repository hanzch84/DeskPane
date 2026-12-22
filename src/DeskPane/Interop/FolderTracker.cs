using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DeskPane.Core;
using Microsoft.Win32.SafeHandles;

namespace DeskPane.Interop;

/// <summary>
/// Tracks folders across moves and renames on the same NTFS volume using their invariant
/// VolumeSerial + 64-bit FileId (OpenFileById + GetFinalPathNameByHandle, no admin required).
/// </summary>
internal static class FolderTracker
{
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint FILE_SHARE_ALL = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint VOLUME_NAME_DOS = 0x0;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint dwLowDateTime, dwHighDateTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh, nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh, nFileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_DESCRIPTOR
    {
        public uint dwSize;
        public int Type; // 0 = FileIdType (64-bit)
        public long FileId;
        public long Padding; // Union holds 16-byte GUID / FILE_ID_128 -> total struct size must be 24 bytes
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(
        SafeFileHandle hVolumeHint, ref FILE_ID_DESCRIPTOR lpFileId, uint dwDesiredAccess,
        uint dwShareMode, IntPtr lpSecurityAttributes, uint dwFlagsAndAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName, IntPtr lpVolumeNameBuffer, uint nVolumeNameSize,
        out uint lpVolumeSerialNumber, out uint lpMaximumComponentLength, out uint lpFileSystemFlags,
        IntPtr lpFileSystemNameBuffer, uint nFileSystemNameSize);

    /// <summary>Captures the NTFS VolumeSerial + FileId of an existing folder.</summary>
    public static bool TryCaptureIdentity(string? folderPath, out string root, out uint volumeSerial, out ulong fileId)
    {
        root = string.Empty;
        volumeSerial = 0;
        fileId = 0;
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return false;

        try
        {
            using var handle = CreateFileW(folderPath, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (handle.IsInvalid) return false;
            if (!GetFileInformationByHandle(handle, out var info)) return false;

            ulong id = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
            if (id == 0) return false;

            root = Path.GetPathRoot(folderPath) ?? string.Empty;
            volumeSerial = info.dwVolumeSerialNumber;
            fileId = id;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"CaptureIdentity failed: {folderPath}");
            return false;
        }
    }

    /// <summary>
    /// Resolves the current path of a folder that was moved or renamed on the same NTFS volume.
    /// Ignores folders moved into the Recycle Bin.
    /// </summary>
    public static bool TryResolveMovedFolder(string? savedRoot, uint savedVolumeSerial, ulong savedFileId, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (savedFileId == 0) return false;

        try
        {
            var volumeRoot = FindVolumeRoot(savedRoot, savedVolumeSerial);
            if (string.IsNullOrEmpty(volumeRoot)) return false;

            using var volHandle = CreateFileW(volumeRoot, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (volHandle.IsInvalid) return false;

            var desc = new FILE_ID_DESCRIPTOR
            {
                dwSize = (uint)Marshal.SizeOf<FILE_ID_DESCRIPTOR>(),
                Type = 0, // FileIdType
                FileId = unchecked((long)savedFileId),
            };

            using var folderHandle = OpenFileById(volHandle, ref desc, 0, FILE_SHARE_ALL, IntPtr.Zero, FILE_FLAG_BACKUP_SEMANTICS);
            if (folderHandle.IsInvalid) return false;

            var sb = new StringBuilder(1024);
            uint len = GetFinalPathNameByHandleW(folderHandle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
            if (len == 0) return false;
            if (len >= sb.Capacity)
            {
                sb = new StringBuilder((int)len + 2);
                len = GetFinalPathNameByHandleW(folderHandle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
                if (len == 0) return false;
            }

            var path = NormalizeWin32Path(sb.ToString());
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;
            if (IsInRecycleBin(path)) return false;

            resolvedPath = path;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"ResolveMovedFolder failed: id=0x{savedFileId:X}");
            return false;
        }
    }

    private static string? FindVolumeRoot(string? savedRoot, uint savedSerial)
    {
        if (!string.IsNullOrWhiteSpace(savedRoot) && Directory.Exists(savedRoot))
        {
            if (savedSerial == 0 || (GetVolumeSerial(savedRoot, out var s) && s == savedSerial))
                return savedRoot;
        }

        if (savedSerial != 0)
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                if (GetVolumeSerial(drive.Name, out var s) && s == savedSerial)
                    return drive.Name;
            }
        }
        return null;
    }

    private static bool GetVolumeSerial(string root, out uint serial) =>
        GetVolumeInformationW(root, IntPtr.Zero, 0, out serial, out _, out _, IntPtr.Zero, 0);

    internal static string NormalizeWin32Path(string raw)
    {
        if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + raw[8..];
        if (raw.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            return raw[4..];
        return raw;
    }

    internal static bool IsInRecycleBin(string path) =>
        path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase);

    /// <summary>Default safe vault directory under the user's Documents folder.</summary>
    public static string VaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DeskPane");

    /// <summary>True when a folder is safe to relocate into the DeskPane vault (not a root or Windows system folder).</summary>
    public static bool CanMoveToVault(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return false;

        var full = Path.GetFullPath(folderPath).TrimEnd('\\');
        var root = (Path.GetPathRoot(full) ?? string.Empty).TrimEnd('\\');
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return false;

        var vault = Path.GetFullPath(VaultDirectory).TrimEnd('\\');
        if (string.Equals(full, vault, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(vault + "\\", StringComparison.OrdinalIgnoreCase))
            return false;

        // Protect key Windows profile/special folders from accidental relocation.
        var protectedFolders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            DeskPane.Services.KnownFolders.Downloads,
        };

        foreach (var pf in protectedFolders)
        {
            if (string.IsNullOrWhiteSpace(pf)) continue;
            var norm = Path.GetFullPath(pf).TrimEnd('\\');
            if (string.Equals(full, norm, StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }
}
