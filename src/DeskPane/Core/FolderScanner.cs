using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media;
using Microsoft.Win32;

namespace DeskPane.Core;

public sealed record ItemInfo(
    string Path,
    string Name,
    string FileName,
    bool IsFolder,
    DateTime LastWriteUtc,
    long Size,
    string Extension);

/// <summary>A file or folder shown inside a pane.</summary>
public sealed class PaneItem : INotifyPropertyChanged
{
    private string _name;
    private string _fileName;
    private ImageSource? _icon;

    public PaneItem(ItemInfo info)
    {
        Path = info.Path;
        _name = info.Name;
        _fileName = info.FileName;
        IsFolder = info.IsFolder;
        LastWriteUtc = info.LastWriteUtc;
    }

    public string Path { get; }
    public bool IsFolder { get; }
    public DateTime LastWriteUtc { get; set; }

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; OnPropertyChanged(); } }
    }

    /// <summary>Full file name including extension (used for the tooltip).</summary>
    public string FileName
    {
        get => _fileName;
        set { if (_fileName != value) { _fileName = value; OnPropertyChanged(); } }
    }

    public ImageSource? Icon
    {
        get => _icon;
        set { if (!ReferenceEquals(_icon, value)) { _icon = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class FolderScanner
{
    public static (bool Exists, List<ItemInfo> Items) Scan(string? folder, SortMode sort)
    {
        var list = new List<ItemInfo>();
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return (false, list);

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };

        foreach (var fsi in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
        {
            bool isDir = fsi is DirectoryInfo;
            list.Add(new ItemInfo(
                fsi.FullName,
                DisplayNames.For(fsi.Name, isDir),
                fsi.Name,
                isDir,
                fsi.LastWriteTimeUtc,
                isDir ? 0 : ((FileInfo)fsi).Length,
                isDir ? string.Empty : fsi.Extension.ToLowerInvariant()));
        }

        list.Sort((a, b) => Compare(a, b, sort));
        return (true, list);
    }

    public static int Compare(ItemInfo a, ItemInfo b, SortMode sort)
    {
        if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;

        int c = sort switch
        {
            SortMode.DateModified => b.LastWriteUtc.CompareTo(a.LastWriteUtc),
            SortMode.Size => b.Size.CompareTo(a.Size),
            SortMode.Type => string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase),
            _ => 0,
        };
        return c != 0 ? c : NaturalCompare(a.FileName, b.FileName);
    }

    /// <summary>Explorer-style "file2 &lt; file10" ordering.</summary>
    public static int NaturalCompare(string a, string b) => StrCmpLogicalW(a, b);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string psz1, string psz2);
}

/// <summary>Mimics how Explorer displays file names (hidden extensions for known types).</summary>
public static class DisplayNames
{
    private static readonly ConcurrentDictionary<string, bool> KnownTypes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<bool> HideKnownExtensions = new(ReadHideFileExt);

    private static readonly HashSet<string> AlwaysHidden = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lnk", ".url", ".pif", ".appref-ms",
    };

    public static string For(string fileName, bool isFolder)
    {
        var (editable, _, _) = SplitForRename(fileName, isFolder);
        return editable;
    }

    /// <summary>
    /// Splits a filename the same way Windows Explorer's Rename box does:
    /// hidden extensions (.lnk, .url, and known types when HideFileExt is enabled) are kept out
    /// of the editable text and automatically re-appended so shortcuts never lose their .lnk extension.
    /// </summary>
    public static (string EditableName, string PreservedExtension, int SelectLength) SplitForRename(string fileName, bool isFolder)
    {
        if (isFolder) return (fileName, string.Empty, fileName.Length);

        var ext = System.IO.Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext)) return (fileName, string.Empty, fileName.Length);

        var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrEmpty(stem)) return (fileName, string.Empty, fileName.Length);

        if (AlwaysHidden.Contains(ext) || (HideKnownExtensions.Value && IsKnownType(ext)))
            return (stem, ext, stem.Length);

        return (fileName, string.Empty, stem.Length);
    }

    private static bool IsKnownType(string ext) =>
        KnownTypes.GetOrAdd(ext, e =>
        {
            try
            {
                using var key = Registry.ClassesRoot.OpenSubKey(e);
                return key != null;
            }
            catch
            {
                return false;
            }
        });

    private static bool ReadHideFileExt()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return key?.GetValue("HideFileExt") is not int v || v != 0;
        }
        catch
        {
            return true;
        }
    }
}
