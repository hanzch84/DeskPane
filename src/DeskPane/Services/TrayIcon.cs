using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DeskPane.Core;
using DeskPane.Interop;
using Microsoft.Win32;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Services;

/// <summary>Notification-area icon. Left click toggles all panes; right click opens the app menu.</summary>
internal sealed class TrayIcon : IDisposable
{
    private const int CmdNewPane = 1, CmdToggle = 2, CmdPeek = 3, CmdSortNow = 4,
        CmdRefreshWallpaper = 5, CmdSettings = 6, CmdOpenConfig = 7, CmdExit = 8;

    private readonly NotifyIcon _icon;
    private readonly PaneManager _manager;
    private readonly IntPtr _menuOwner;
    private readonly Action _exit;

    public TrayIcon(PaneManager manager, IntPtr menuOwner, Action exit)
    {
        _manager = manager;
        _menuOwner = menuOwner;
        _exit = exit;

        _icon = new NotifyIcon
        {
            Icon = AppIcon.Create(SystemInformation.SmallIconSize.Width),
            Text = "DeskPane — 클릭: 박스 숨기기/보이기",
            Visible = true,
        };
        _icon.MouseUp += OnMouseUp;
        _icon.ShowBalloonTip(3000, "DeskPane 실행됨", $"바탕화면에서 박스를 확인하세요. (Peek: {manager.Config.Settings.PeekHotkey})", ToolTipIcon.Info);
    }

    private void OnMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) _manager.ToggleHidden();
        else if (e.Button == MouseButtons.Right) ShowMenu();
    }

    private void ShowMenu()
    {
        var s = _manager.Config.Settings;
        using var menu = new NativeMenu();
        menu.Add(CmdNewPane, "새 박스 만들기...")
            .Add(CmdToggle, (_manager.IsHidden ? "모든 박스 보이기" : "모든 박스 숨기기") + $"\t{s.QuickHideHotkey}")
            .Add(CmdPeek, (_manager.IsPeeking ? "Peek 오버레이 종료" : "Peek 오버레이 (위로 띄우기)") + $"\t{s.PeekHotkey}", _manager.IsPeeking)
            .Separator()
            .Add(CmdSortNow, "지금 자동 분류 실행", enabled: _manager.Config.AutoSortRules.Count > 0)
            .Add(CmdRefreshWallpaper, "배경화면 다시 감지 (라이브 월페이퍼)")
            .Add(CmdSettings, "설정...")
            .Separator()
            .Add(CmdOpenConfig, "설정 폴더 열기")
            .Add(CmdExit, "DeskPane 종료");

        GetCursorPos(out var pt);
        switch (menu.Show(_menuOwner, pt.X, pt.Y))
        {
            case CmdNewPane: _manager.CreatePaneInteractive(); break;
            case CmdToggle: _manager.ToggleHidden(); break;
            case CmdPeek: _manager.TogglePeek(); break;
            case CmdSortNow: _manager.RunAutoSortNow(); break;
            case CmdRefreshWallpaper: _manager.RefreshWallpaperNow(); break;
            case CmdSettings: _manager.OpenSettings(); break;
            case CmdOpenConfig:
                try { Process.Start(new ProcessStartInfo(ConfigStore.Directory) { UseShellExecute = true }); }
                catch (Exception ex) { Log.Error(ex, "Open config folder"); }
                break;
            case CmdExit: _exit(); break;
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Icon?.Dispose();
        _icon.Dispose();
    }
}

internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DeskPane";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Autostart");
        }
    }
}

/// <summary>Draws the app icon at runtime (rounded tile with a 2×2 grid of boxes).</summary>
internal static class AppIcon
{
    public static Icon Create(int size)
    {
        size = Math.Max(16, size);
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            float s = size / 32f;
            g.ScaleTransform(s, s);

            using (var tile = RoundedRect(new RectangleF(1, 1, 30, 30), 8))
            using (var brush = new LinearGradientBrush(new PointF(0, 0), new PointF(32, 32),
                       Color.FromArgb(255, 76, 194, 255), Color.FromArgb(255, 0, 103, 192)))
            {
                g.FillPath(brush, tile);
            }

            using var white = new SolidBrush(Color.FromArgb(240, 255, 255, 255));
            using var faded = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
            foreach (var (x, y, b) in new[] { (7f, 7f, white), (17f, 7f, faded), (7f, 17f, faded), (17f, 17f, white) })
            {
                using var p = RoundedRect(new RectangleF(x, y, 8, 8), 2.5f);
                g.FillPath(b, p);
            }
        }

        IntPtr h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { DestroyIcon(h); }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
