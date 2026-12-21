using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeskPane.Core;

namespace DeskPane.Services;

/// <summary>
/// Watches a source folder (typically the Desktop) and moves matching files
/// into target pane folders based on ordered AutoSortRules.
/// </summary>
internal sealed class AutoSortEngine : IDisposable
{
    private static readonly HashSet<string> TemporaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".crdownload", ".part", ".partial", ".download", ".!ut",
    };

    private readonly AppConfig _config;
    private readonly object _gate = new();
    private FileSystemWatcher? _watcher;

    public AutoSortEngine(AppConfig config)
    {
        _config = config;
    }

    public string EffectiveSourceFolder =>
        !string.IsNullOrWhiteSpace(_config.Settings.AutoSortSourceFolder)
            ? _config.Settings.AutoSortSourceFolder!
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public void Reload()
    {
        Stop();
        if (!_config.Settings.AutoSortEnabled) return;

        var source = EffectiveSourceFolder;
        if (!Directory.Exists(source)) return;

        try
        {
            var w = new FileSystemWatcher(source)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime,
                InternalBufferSize = 32 * 1024,
            };
            w.Created += (_, e) => QueueFile(e.FullPath);
            w.Renamed += (_, e) => QueueFile(e.FullPath);
            w.Error += (_, e) => Log.Error(e.GetException(), "AutoSort watcher");
            w.EnableRaisingEvents = true;
            _watcher = w;
            Log.Info($"AutoSort watching: {source}");
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"AutoSort cannot watch {source}");
        }
    }

    public void Stop()
    {
        if (_watcher == null) return;
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _watcher = null;
    }

    private void QueueFile(string path)
    {
        // Wait briefly so browsers/apps finish writing or renaming the file.
        Task.Run(async () =>
        {
            await Task.Delay(700).ConfigureAwait(false);
            TrySortSingleFile(path);
        });
    }

    /// <summary>Sorts all existing files in the source folder immediately. Returns number of moved files.</summary>
    public int SortNow()
    {
        var source = EffectiveSourceFolder;
        if (!Directory.Exists(source)) return 0;

        int moved = 0;
        foreach (var file in Directory.EnumerateFiles(source))
        {
            if (TrySortSingleFile(file)) moved++;
        }
        if (moved > 0) Log.Info($"AutoSort moved {moved} file(s) from {source}");
        return moved;
    }

    private bool TrySortSingleFile(string filePath)
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(filePath)) return false;

                var attrs = File.GetAttributes(filePath);
                if (attrs.HasFlag(FileAttributes.Hidden) || attrs.HasFlag(FileAttributes.System)) return false;

                var rule = MatchRule(filePath, _config.AutoSortRules);
                if (rule == null || string.IsNullOrWhiteSpace(rule.TargetFolder)) return false;

                var sourceDir = Path.GetDirectoryName(filePath);
                if (string.Equals(sourceDir?.TrimEnd('\\'), rule.TargetFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return false;

                Directory.CreateDirectory(rule.TargetFolder);

                var fileName = Path.GetFileName(filePath);
                var destName = FileNameRules.UniqueName(rule.TargetFolder, fileName);
                var destPath = Path.Combine(rule.TargetFolder, destName);

                // Ensure file is not locked before moving.
                if (!IsFileReady(filePath)) return false;

                File.Move(filePath, destPath);
                Log.Info($"AutoSort [{rule.Name}]: {fileName} -> {rule.TargetFolder}");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"AutoSort failed: {filePath}");
                return false;
            }
        }
    }

    private static bool IsFileReady(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Pure matching function for unit testing.</summary>
    public static AutoSortRule? MatchRule(string filePath, IReadOnlyList<AutoSortRule> rules)
    {
        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName)) return null;

        var ext = Path.GetExtension(fileName);
        if (TemporaryExtensions.Contains(ext)) return null;

        foreach (var rule in rules)
        {
            if (!rule.Enabled || string.IsNullOrWhiteSpace(rule.TargetFolder)) continue;

            bool hasExt = !string.IsNullOrWhiteSpace(rule.Extensions);
            bool hasKeyword = !string.IsNullOrWhiteSpace(rule.NameContains);
            if (!hasExt && !hasKeyword) continue;

            if (hasExt)
            {
                var exts = ParseExtensions(rule.Extensions);
                if (!exts.Contains(ext)) continue;
            }

            if (hasKeyword)
            {
                if (!fileName.Contains(rule.NameContains.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            }

            return rule;
        }
        return null;
    }

    public static HashSet<string> ParseExtensions(string raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return set;
        foreach (var token in raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = token.Trim();
            if (string.IsNullOrEmpty(t)) continue;
            if (!t.StartsWith('.')) t = "." + t;
            set.Add(t);
        }
        return set;
    }

    public void Dispose() => Stop();
}
