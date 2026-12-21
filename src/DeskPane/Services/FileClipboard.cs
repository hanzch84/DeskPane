using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Windows;

namespace DeskPane.Services;

/// <summary>Explorer-compatible file clipboard (Ctrl+C / Ctrl+X / Ctrl+V).</summary>
internal static class FileClipboard
{
    private const string PreferredDropEffect = "Preferred DropEffect";
    private const int DropEffectCopy = 1, DropEffectMove = 2, DropEffectLink = 4;

    public static void Set(IEnumerable<string> paths, bool cut)
    {
        var list = new StringCollection();
        list.AddRange(paths.ToArray());
        var data = new DataObject();
        data.SetFileDropList(list);
        data.SetData(PreferredDropEffect, new MemoryStream(BitConverter.GetBytes(cut ? DropEffectMove : DropEffectCopy | DropEffectLink)));
        try { Clipboard.SetDataObject(data, copy: true); }
        catch (Exception ex) { Core.Log.Error(ex, "Clipboard set"); }
    }

    public static bool HasFiles()
    {
        try { return Clipboard.ContainsFileDropList(); }
        catch { return false; }
    }

    public static (IReadOnlyList<string> Files, bool Cut) Get()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList()) return (Array.Empty<string>(), false);
            var files = Clipboard.GetFileDropList().Cast<string>().ToList();

            bool cut = false;
            if (Clipboard.GetData(PreferredDropEffect) is MemoryStream ms && ms.Length >= 4)
            {
                var buf = new byte[4];
                ms.Position = 0;
                ms.ReadExactly(buf, 0, 4);
                cut = (BitConverter.ToInt32(buf, 0) & DropEffectMove) != 0;
            }
            if (cut) Clipboard.Clear(); // a cut can only be pasted once, like Explorer
            return (files, cut);
        }
        catch (Exception ex)
        {
            Core.Log.Error(ex, "Clipboard get");
            return (Array.Empty<string>(), false);
        }
    }
}

internal static class FileNameRules
{
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string? Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "이름을 입력하세요.";
        if (name.IndexOfAny(Invalid) >= 0) return "파일 이름에는 \\ / : * ? \" < > | 문자를 사용할 수 없습니다.";
        if (name.EndsWith('.') || name.EndsWith(' ')) return "이름은 마침표나 공백으로 끝날 수 없습니다.";
        if (Reserved.Contains(Path.GetFileNameWithoutExtension(name))) return "시스템에서 예약된 이름입니다.";
        return null;
    }

    public static string UniqueName(string folder, string baseName)
    {
        if (!Path.Exists(Path.Combine(folder, baseName))) return baseName;
        for (int i = 2; i < 1000; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!Path.Exists(Path.Combine(folder, candidate))) return candidate;
        }
        return baseName;
    }
}
