using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskPane.Core;

public sealed class AppConfig
{
    public int Version { get; set; } = 4;
    public AppSettings Settings { get; set; } = new();
    public List<PaneConfig> Panes { get; set; } = new();
    public List<AutoSortRule> AutoSortRules { get; set; } = new();

    /// <summary>Per-display-topology layout snapshots (key = e.g. "0,0,5120,1440") so resolution switches restore cleanly.</summary>
    public Dictionary<string, List<PaneLayoutEntry>> LayoutSnapshots { get; set; } = new();
}

public sealed class PaneLayoutEntry
{
    public string PaneId { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AppTheme>))]
public enum AppTheme
{
    FrostedGlass,
    DarkGlass,
    LightGlass,
    System,
}

[JsonConverter(typeof(JsonStringEnumConverter<LiveWallpaperMode>))]
public enum LiveWallpaperMode
{
    Auto,
    AlwaysOn,
    Off,
}

public sealed class AppSettings
{
    /// <summary>Double-click on empty desktop space toggles all panes (Fences "Quick-Hide").</summary>
    public bool QuickHideOnDesktopDoubleClick { get; set; } = true;

    /// <summary>Optional Windows 11 Acrylic blur behind panes (locks corners to 8px native DWM round).</summary>
    public bool Blur { get; set; } = false;

    /// <summary>Visual glass theme.</summary>
    public AppTheme Theme { get; set; } = AppTheme.FrostedGlass;

    /// <summary>Background glass tint opacity (0.05 to 0.85).</summary>
    public double BackgroundOpacity { get; set; } = 0.22;

    /// <summary>macOS-style rounded square corner radius in DIPs (8 to 28).</summary>
    public int CornerRadius { get; set; } = 22;

    /// <summary>Frosted glass blur radius (0 = clear glass, 24 = heavy frost).</summary>
    public int BlurRadius { get; set; } = 10;

    /// <summary>Convex glass edge refraction intensity (0.0 to 1.0).</summary>
    public double RefractionStrength { get; set; } = 0.72;

    /// <summary>Icon size inside panes in DIPs (28 to 80).</summary>
    public int IconSize { get; set; } = 46;

    /// <summary>Register "Add as DeskPane panel" in Windows Explorer folder context menu (HKCU).</summary>
    public bool ExplorerContextMenu { get; set; } = true;

    /// <summary>Live wallpaper (Lively Wallpaper / Wallpaper Engine) real-time glass mode.</summary>
    public LiveWallpaperMode LiveWallpaper { get; set; } = LiveWallpaperMode.Auto;

    /// <summary>Target capture/render FPS in live wallpaper mode (15, 30, or 60).</summary>
    public int LiveWallpaperFps { get; set; } = 30;

    /// <summary>Global hotkey for Quick-Hide (e.g. "Ctrl+Alt+H").</summary>
    public string QuickHideHotkey { get; set; } = "Ctrl+Alt+H";

    /// <summary>Global hotkey for Peek overlay (e.g. "Ctrl+Alt+P").</summary>
    public string PeekHotkey { get; set; } = "Ctrl+Alt+P";

    /// <summary>Enable live folder watching for Auto-Sort rules.</summary>
    public bool AutoSortEnabled { get; set; } = false;

    /// <summary>Folder watched by Auto-Sort (defaults to user Desktop when empty).</summary>
    public string? AutoSortSourceFolder { get; set; }
}

public sealed class AutoSortRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "새 규칙";
    public bool Enabled { get; set; } = true;

    /// <summary>Comma-separated extensions such as ".png, .jpg, .webp".</summary>
    public string Extensions { get; set; } = string.Empty;

    /// <summary>Optional case-insensitive filename keyword match.</summary>
    public string NameContains { get; set; } = string.Empty;

    /// <summary>Destination folder path where matched files are moved.</summary>
    public string TargetFolder { get; set; } = string.Empty;
}

public sealed class PaneConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "새 박스";
    public string? FolderPath { get; set; }

    // NTFS identity so the pane automatically tracks the folder if moved or renamed on the same volume.
    public string? FolderRoot { get; set; }
    public uint VolumeSerial { get; set; }
    public ulong FileId { get; set; }

    // Geometry in physical screen pixels. Height is always the expanded height.
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public bool RolledUp { get; set; }
    public bool Locked { get; set; }
    public SortMode Sort { get; set; } = SortMode.Name;
}

[JsonConverter(typeof(JsonStringEnumConverter<SortMode>))]
public enum SortMode
{
    Name,
    DateModified,
    Type,
    Size,
}

public static class ConfigStore
{
    public static string Directory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeskPane");

    public static string FilePath { get; } = Path.Combine(Directory, "config.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, Options) ?? new AppConfig();
                cfg.Settings ??= new AppSettings();
                cfg.Panes ??= new List<PaneConfig>();
                cfg.AutoSortRules ??= new List<AutoSortRule>();
                cfg.LayoutSnapshots ??= new Dictionary<string, List<PaneLayoutEntry>>();
                if (cfg.Version < 3)
                {
                    cfg.Version = 3;
                    cfg.Settings.Blur = false;
                    cfg.Settings.Theme = AppTheme.FrostedGlass;
                    cfg.Settings.BackgroundOpacity = 0.26;
                    cfg.Settings.CornerRadius = 20;
                }
                if (cfg.Version < 4)
                {
                    cfg.Version = 4;
                    if (string.Equals(cfg.Settings.PeekHotkey, "Alt+Space", StringComparison.OrdinalIgnoreCase))
                        cfg.Settings.PeekHotkey = "Ctrl+Alt+P";
                }
                return cfg;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Config load failed; backing up and starting fresh");
            try { File.Copy(FilePath, FilePath + ".broken", overwrite: true); } catch { /* ignore */ }
        }
        return new AppConfig();
    }

    public static void Save(AppConfig config)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(config, Options));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Config save failed");
        }
    }
}
