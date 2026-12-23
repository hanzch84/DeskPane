using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using DeskPane.Core;
using DeskPane.Interop;
using DeskPane.Services;
using Microsoft.Win32;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Views;

public partial class PaneWindow : Window
{
    private const double HeaderDip = 36;      // header row (34) + frame border (2)
    private const int MaxItems = 400;          // keep the desktop light even for huge folders
    private const double SnapThresholdDip = 10;
    private const double SnapGapDip = 8;

    private const int CmdRename = 1, CmdChangeFolder = 2, CmdOpenFolder = 3, CmdRoll = 4, CmdLock = 5,
        CmdNewPane = 6, CmdDelete = 7, CmdNewFolder = 8, CmdPaste = 9, CmdRefresh = 10, CmdSettings = 11,
        CmdFitContent = 12, CmdMoveToVault = 13, CmdSortBase = 20, CmdIconSmall = 30, CmdIconMedium = 31, CmdIconLarge = 32,
        CmdGroupRoll = 40, CmdGroupUnroll = 41, CmdGroupLock = 42, CmdGroupUnlock = 43,
        CmdGroupAlignLeft = 44, CmdGroupAlignTop = 45, CmdGroupStackV = 46, CmdGroupStackH = 47,
        CmdGroupClear = 48;

    private readonly PaneManager _manager;
    private readonly ObservableCollection<PaneItem> _items = new();
    private readonly Dictionary<string, PaneItem> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _expandTimer;
    private readonly DispatcherTimer _collapseTimer;
    private readonly PaneGlassSurface _glassSurface = new();

    private IntPtr _hwnd;
    private FileSystemWatcher? _watcher;
    private int _refreshVersion;
    private bool _tempExpanded;
    private bool _menuOpen;
    private bool _dragOver;
    private bool _closingIntentionally;
    private bool _hideRequested;
    private bool _isPeeking;

    // Window move / resize (VSync-coalesced via CompositionTarget.Rendering)
    private enum DragMode { None, PendingMove, Move, Resize }
    private DragMode _dragMode;
    private POINT _dragStartCursor;
    private Rect32 _dragStartRect;
    private Edges _resizeEdges;
    private bool _hasPendingDragRect;
    private Rect32 _pendingDragRect;
    private bool _pendingMoveOnly;
    private bool _renderingHooked;
    private byte[]? _dragOverlay;
    private int _dragOverlayW, _dragOverlayH;
    private bool _usedAtomicDrag;
    private bool _isExternalDragging;
    private bool _dragPauseHeld;
    private Rect32 _lastAtomicRect;

    // Multi-pane group drag
    private List<(PaneWindow Pane, Rect32 StartRect)>? _groupDragItems;
    private bool _hasPendingGroupDelta;
    private int _pendingGroupDx, _pendingGroupDy;

    // Dragging items out & marquee (rubber-band) selection
    private Point? _itemDragStart;
    private PaneItem? _pendingSelect;
    private bool _isDraggingOut;
    private bool _isMarqueePending;
    private bool _isMarqueeActive;
    private Point _marqueeStart;
    private HashSet<PaneItem>? _marqueeInitialSelection;

    public PaneConfig Config { get; }

    internal PaneWindow(PaneManager manager, PaneConfig config)
    {
        _manager = manager;
        Config = config;
        InitializeComponent();

        ItemsList.ItemsSource = _items;
        TitleText.Text = config.Title;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); Refresh(); };
        _expandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _expandTimer.Tick += (_, _) => { _expandTimer.Stop(); TryHoverExpand(); };
        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _collapseTimer.Tick += (_, _) => { _collapseTimer.Stop(); TryHoverCollapse(); };

        foreach (var grip in Grips.Children.OfType<Rectangle>())
        {
            grip.MouseLeftButtonDown += Grip_MouseLeftButtonDown;
            grip.MouseMove += Grip_MouseMove;
            grip.MouseLeftButtonUp += (_, _) => grip.ReleaseMouseCapture();
            grip.LostMouseCapture += (_, _) => EndWindowDrag();
        }

        SourceInitialized += OnSourceInitialized;
        MouseEnter += OnMouseEnterPane;
        MouseLeave += OnMouseLeavePane;
        DragEnter += OnDragEnterPane;
        DragOver += OnDragOverPane;
        DragLeave += OnDragLeavePane;
        Drop += OnDropPane;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (_isPeeking) { _manager.SetPeek(false); e.Handled = true; }
                else if (_manager.SelectedPaneCount > 0) { _manager.ClearPaneSelection(); e.Handled = true; }
            }
        };
    }

    // ------------------------------------------------------------------
    // Lifetime
    // ------------------------------------------------------------------

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        DesktopAttacher.Attach(_hwnd);
        RestoreGeometry();
        ApplyAppearance();
        ApplyLockState();
        ApplyRollState();

        EnsureFolderIdentityOrRecover();
        StartWatching();
        Refresh();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Alt+F4 on a focused pane must not destroy it.
        if (!_closingIntentionally && !_manager.IsShuttingDown) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        UnhookDragRendering();
        _glassSurface.Dispose();
        StopWatching();
        _refreshTimer.Stop();
        _expandTimer.Stop();
        _collapseTimer.Stop();
        _manager.OnPaneClosed(this, _closingIntentionally);
        base.OnClosed(e);
    }

    public void CloseIntentionally()
    {
        _closingIntentionally = true;
        Close();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyAppearance();
        foreach (var item in _items) LoadIcon(item);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_WINDOWPOSCHANGING:
            {
                if (!_isPeeking)
                {
                    // Always stay at the bottom of the z-order (just above the desktop) unless in Peek mode.
                    var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                    if ((wp.flags & SWP_NOZORDER) == 0 && wp.hwndInsertAfter != HWND_BOTTOM)
                    {
                        wp.hwndInsertAfter = HWND_BOTTOM;
                        Marshal.StructureToPtr(wp, lParam, false);
                    }
                }
                break;
            }
            case WM_SYSCOMMAND:
            {
                int cmd = wParam.ToInt32() & 0xFFF0;
                if (cmd == SC_MAXIMIZE || cmd == SC_MINIMIZE) handled = true;
                break;
            }
            default:
                if (ShellContextMenu.TryHandleMenuMessage(msg, wParam, lParam, out var result))
                {
                    handled = true;
                    return result;
                }
                break;
        }
        return IntPtr.Zero;
    }

    public IntPtr Hwnd => _hwnd;
    public double DpiScaleValue => Scale;
    public bool IsDragging => _dragMode != DragMode.None || _isExternalDragging || _usedAtomicDrag;

    /// <summary>Updates the glass backdrop from the latest captured live wallpaper frame (skipped while dragging).</summary>
    public void RefreshLiveGlass()
    {
        if (_hwnd == IntPtr.Zero || IsDragging || !IsVisible) return;
        UpdateGlassBackdrop();
    }

    public void SetGroupSelected(bool selected) =>
        GroupSelectHighlight.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;

    public void SetLocked(bool locked)
    {
        Config.Locked = locked;
        ApplyLockState();
    }

    public void MoveToRectAndSave(Rect32 r)
    {
        if (_hwnd == IntPtr.Zero) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = r.Left / dpi.DpiScaleX;
        Top = r.Top / dpi.DpiScaleY;
        SetRect(r);
        UpdateGlassBackdrop();
        SaveGeometry();
    }

    internal void BeginExternalAtomicDrag()
    {
        _isExternalDragging = true;
        ToolTipService.SetIsEnabled(Header, false);
        CaptureDragOverlay();
    }

    internal void ApplyAtomicDragRect(Rect32 r)
    {
        if (_hwnd == IntPtr.Zero) return;
        if (_dragOverlay != null && !_manager.Config.Settings.Blur)
        {
            var s = _manager.Config.Settings;
            var theme = ResolveTheme(s.Theme);
            double op = Math.Clamp(s.BackgroundOpacity, 0.05, 0.88);
            int radius = Math.Clamp(s.CornerRadius, 6, 28);
            if (LiquidGlassRenderer.Instance.UpdateLayeredDragFrame(
                _hwnd, _glassSurface, r, _dragOverlay, _dragOverlayW, _dragOverlayH,
                Scale, radius, op, s.BlurRadius, s.RefractionStrength, theme))
            {
                _usedAtomicDrag = true;
                _lastAtomicRect = r;
                return;
            }
        }
        SetWindowPos(_hwnd, IntPtr.Zero, r.Left, r.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        UpdateGlassBackdrop();
    }

    internal void EndExternalAtomicDrag()
    {
        _isExternalDragging = false;
        ToolTipService.SetIsEnabled(Header, true);
        _dragOverlay = null;
        if (_usedAtomicDrag)
        {
            _usedAtomicDrag = false;
            var r = _lastAtomicRect;
            var dpi = VisualTreeHelper.GetDpi(this);
            Left = r.Left / dpi.DpiScaleX;
            Top = r.Top / dpi.DpiScaleY;
            SetWindowPos(_hwnd, IntPtr.Zero, r.Left, r.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            UpdateGlassBackdrop();
        }
        SaveGeometry();
    }

    public void EnsureAttached()
    {
        if (_hwnd == IntPtr.Zero || _isPeeking) return;
        var defView = DesktopAttacher.FindDesktopDefView();
        bool isTopMost = (GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0;
        if (isTopMost || (defView != IntPtr.Zero && GetWindowLongPtr(_hwnd, GWLP_HWNDPARENT) != defView))
        {
            Log.Info($"Re-attaching pane '{Config.Title}' to desktop");
            DesktopAttacher.Attach(_hwnd);
        }

        // Periodically detect moved/renamed folders and auto-recover via NTFS FileId.
        if (!string.IsNullOrEmpty(Config.FolderPath) && !Directory.Exists(Config.FolderPath))
        {
            if (!TryRecoverMovedFolder() && (_items.Count > 0 || ReconnectButton.Visibility != Visibility.Visible))
                Refresh();
        }
    }

    private void EnsureFolderIdentityOrRecover()
    {
        if (string.IsNullOrEmpty(Config.FolderPath)) return;
        if (Directory.Exists(Config.FolderPath))
        {
            CaptureFolderIdentity();
        }
        else
        {
            TryRecoverMovedFolder();
        }
    }

    private void CaptureFolderIdentity()
    {
        if (!FolderTracker.TryCaptureIdentity(Config.FolderPath, out var root, out var serial, out var fileId))
            return;
        if (Config.FolderRoot != root || Config.VolumeSerial != serial || Config.FileId != fileId)
        {
            Config.FolderRoot = root;
            Config.VolumeSerial = serial;
            Config.FileId = fileId;
            _manager.RequestSave();
        }
    }

    private bool TryRecoverMovedFolder()
    {
        if (Config.FileId == 0) return false;
        if (!FolderTracker.TryResolveMovedFolder(Config.FolderRoot, Config.VolumeSerial, Config.FileId, out var newPath))
            return false;

        if (string.Equals(Config.FolderPath, newPath, StringComparison.OrdinalIgnoreCase))
            return false;

        var oldPath = Config.FolderPath;
        Log.Info($"Auto-recovered moved folder for '{Config.Title}': '{oldPath}' -> '{newPath}'");
        RebindFolder(newPath, updateTitleIfMatched: false);
        return true;
    }

    private void RebindFolder(string newPath, bool updateTitleIfMatched = true)
    {
        bool titleWasFolderName = updateTitleIfMatched
            && string.Equals(Config.Title, PaneManager.FolderTitle(Config.FolderPath), StringComparison.Ordinal);

        Config.FolderPath = newPath;
        if (titleWasFolderName) SetTitle(PaneManager.FolderTitle(newPath));

        CaptureFolderIdentity();
        _byPath.Clear();
        _items.Clear();
        StartWatching();
        Refresh();
        _manager.RequestSave();
    }

    public void Reattach()
    {
        if (_hwnd != IntPtr.Zero && !_isPeeking) DesktopAttacher.Attach(_hwnd);
    }

    // ------------------------------------------------------------------
    // Peek overlay (Fences Peek)
    // ------------------------------------------------------------------

    public void SetPeek(bool active)
    {
        if (_hwnd == IntPtr.Zero || _isPeeking == active) return;
        _isPeeking = active;
        PeekHighlight.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        if (active)
        {
            // Detach from desktop owner temporarily and float above all app windows.
            SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, IntPtr.Zero);
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        else
        {
            SetWindowPos(_hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            DesktopAttacher.Attach(_hwnd);
        }
    }

    // ------------------------------------------------------------------
    // Visibility (Quick-Hide)
    // ------------------------------------------------------------------

    public void FadeOut()
    {
        _hideRequested = true;
        var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
        anim.Completed += (_, _) => { if (_hideRequested) Hide(); };
        BeginAnimation(OpacityProperty, anim);
    }

    public void FadeIn()
    {
        _hideRequested = false;
        if (!IsVisible)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            Show();
        }
        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
    }

    // ------------------------------------------------------------------
    // Appearance (macOS Glass / Theme / Opacity / Corner Radius)
    // ------------------------------------------------------------------

    public void ApplyAppearance()
    {
        var s = _manager.Config.Settings;
        var theme = ResolveTheme(s.Theme);
        double op = Math.Clamp(s.BackgroundOpacity, 0.10, 0.90);
        // When Windows 11 Acrylic blur is active, DWM clips to a smooth 8px round rect;
        // match Frame radius to 8px so there is zero corner bleed.
        int radius = s.Blur ? 8 : Math.Clamp(s.CornerRadius, 6, 28);

        byte ScaleAlpha(double factor) => (byte)Math.Clamp((int)Math.Round(op * factor * 255), 12, 245);

        if (theme == AppTheme.LightGlass)
        {
            Frame.BorderBrush = MakeRimBrush(
                Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF));
            Resources["PaneTextBrush"] = new SolidColorBrush(Color.FromArgb(0xF0, 0x12, 0x12, 0x16));
            Resources["PaneTextOutlineBrush"] = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
            Resources["PaneTextShadowBrush"] = new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF));
            Resources["PaneSubtleBrush"] = new SolidColorBrush(Color.FromArgb(0xA6, 0x12, 0x12, 0x16));
            Resources["PaneHoverBrush"] = new SolidColorBrush(Color.FromArgb(0x1E, 0x00, 0x00, 0x00));
        }
        else if (theme == AppTheme.DarkGlass)
        {
            Frame.BorderBrush = MakeRimBrush(
                Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF));
            Resources["PaneTextBrush"] = new SolidColorBrush(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
            Resources["PaneTextOutlineBrush"] = new SolidColorBrush(Color.FromArgb(0x66, 0x00, 0x00, 0x00));
            Resources["PaneTextShadowBrush"] = new SolidColorBrush(Color.FromArgb(0x30, 0x00, 0x00, 0x00));
            Resources["PaneSubtleBrush"] = new SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
            Resources["PaneHoverBrush"] = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        }
        else // FrostedGlass
        {
            Frame.BorderBrush = MakeRimBrush(
                Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
            Resources["PaneTextBrush"] = new SolidColorBrush(Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF));
            Resources["PaneTextOutlineBrush"] = new SolidColorBrush(Color.FromArgb(0x7A, 0x00, 0x00, 0x00));
            Resources["PaneTextShadowBrush"] = new SolidColorBrush(Color.FromArgb(0x38, 0x00, 0x00, 0x00));
            Resources["PaneSubtleBrush"] = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
            Resources["PaneHoverBrush"] = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
        }

        double iconSize = Math.Clamp(s.IconSize, 28, 80);
        Resources["PaneIconSize"] = iconSize;
        Resources["PaneItemWidth"] = iconSize + 30.0;
        Resources["PaneItemFontSize"] = iconSize <= 34 ? 10.5 : (iconSize >= 60 ? 12.0 : 11.5);

        // Keep the vertical scrollbar cleanly above the bottom rounded corner arc at any CornerRadius.
        double sbBottom = Math.Max(6, radius - 2);
        Resources["PaneScrollBarMargin"] = new Thickness(0, 4, 4, sbBottom);

        Frame.CornerRadius = new CornerRadius(radius);
        DropHighlight.CornerRadius = new CornerRadius(radius);
        PeekHighlight.CornerRadius = new CornerRadius(radius);
        GroupSelectHighlight.CornerRadius = new CornerRadius(radius);

        bool collapsed = Config.RolledUp && !_tempExpanded;
        int innerR = Math.Max(0, radius - 1);
        Header.CornerRadius = collapsed ? new CornerRadius(innerR) : new CornerRadius(innerR, innerR, 0, 0);

        if (_hwnd != IntPtr.Zero) Composition.SetBlur(_hwnd, s.Blur);

        if (s.Blur)
        {
            GlassBackdrop.Source = null;
            GlassBackdrop.Visibility = Visibility.Collapsed;
            Frame.Background = MakeFallbackGlassBrush(theme, ScaleAlpha);
        }
        else
        {
            UpdateGlassBackdrop(theme, radius, op, ScaleAlpha);
        }
    }

    private void UpdateGlassBackdrop()
    {
        var s = _manager.Config.Settings;
        if (s.Blur || _hwnd == IntPtr.Zero) return;
        var theme = ResolveTheme(s.Theme);
        double op = Math.Clamp(s.BackgroundOpacity, 0.05, 0.88);
        int radius = Math.Clamp(s.CornerRadius, 6, 28);
        byte ScaleAlpha(double factor) => (byte)Math.Clamp((int)Math.Round(op * factor * 255), 12, 245);
        UpdateGlassBackdrop(theme, radius, op, ScaleAlpha);
    }

    private void UpdateGlassBackdrop(AppTheme theme, int radius, double op, Func<double, byte> scaleAlpha)
    {
        if (_hwnd == IntPtr.Zero) return;
        var s = _manager.Config.Settings;
        var bmp = LiquidGlassRenderer.Instance.RenderPaneBackdrop(
            _glassSurface, GetRect(), Scale, radius, op, s.BlurRadius, s.RefractionStrength, theme);

        if (bmp != null)
        {
            if (!ReferenceEquals(GlassBackdrop.Source, bmp))
                GlassBackdrop.Source = bmp;
            GlassBackdrop.Visibility = Visibility.Visible;
            Frame.Background = Brushes.Transparent;
        }
        else
        {
            GlassBackdrop.Source = null;
            GlassBackdrop.Visibility = Visibility.Collapsed;
            Frame.Background = MakeFallbackGlassBrush(theme, scaleAlpha);
        }
    }

    private static Brush MakeFallbackGlassBrush(AppTheme theme, Func<double, byte> scaleAlpha) =>
        theme switch
        {
            AppTheme.LightGlass => MakeGlassBrush(
                Color.FromArgb(scaleAlpha(1.25), 0xFA, 0xFB, 0xFD),
                Color.FromArgb(scaleAlpha(0.85), 0xEB, 0xEE, 0xF5),
                Color.FromArgb(scaleAlpha(1.05), 0xF4, 0xF6, 0xFA)),
            AppTheme.DarkGlass => MakeGlassBrush(
                Color.FromArgb(scaleAlpha(1.25), 0x24, 0x26, 0x2E),
                Color.FromArgb(scaleAlpha(0.78), 0x14, 0x16, 0x1C),
                Color.FromArgb(scaleAlpha(1.02), 0x1C, 0x1E, 0x26)),
            _ => MakeGlassBrush(
                Color.FromArgb(scaleAlpha(1.30), 0xFF, 0xFF, 0xFF),
                Color.FromArgb(scaleAlpha(0.60), 0xE8, 0xEE, 0xF8),
                Color.FromArgb(scaleAlpha(0.92), 0xFF, 0xFF, 0xFF)),
        };

    private static LinearGradientBrush MakeGlassBrush(Color topLeft, Color mid, Color bottomRight) =>
        new(new GradientStopCollection
        {
            new GradientStop(topLeft, 0.0),
            new GradientStop(mid, 0.55),
            new GradientStop(bottomRight, 1.0),
        }, new Point(0, 0), new Point(1, 1));

    private static LinearGradientBrush MakeRimBrush(Color topLeft, Color mid, Color bottomRight) =>
        new(new GradientStopCollection
        {
            new GradientStop(topLeft, 0.0),
            new GradientStop(mid, 0.5),
            new GradientStop(bottomRight, 1.0),
        }, new Point(0, 0), new Point(1, 1));

    private static AppTheme ResolveTheme(AppTheme theme)
    {
        if (theme != AppTheme.System) return theme;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0 ? AppTheme.LightGlass : AppTheme.DarkGlass;
        }
        catch
        {
            return AppTheme.DarkGlass;
        }
    }

    private void ApplyLockState()
    {
        Grips.Visibility = Config.Locked ? Visibility.Collapsed : Visibility.Visible;
        LockGlyph.Visibility = Config.Locked ? Visibility.Visible : Visibility.Collapsed;
        Header.Cursor = Config.Locked ? Cursors.Arrow : Cursors.SizeAll;
        TitleHost.Margin = new Thickness(Config.Locked ? 6 : 16, 2, 6, 0);
    }

    private void ApplyRollState()
    {
        bool collapsed = Config.RolledUp && !_tempExpanded;
        int innerR = Math.Max(0, Math.Clamp(_manager.Config.Settings.CornerRadius, 6, 28) - 1);

        Body.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        Header.CornerRadius = collapsed ? new CornerRadius(innerR) : new CornerRadius(innerR, innerR, 0, 0);
        Header.BorderThickness = collapsed ? new Thickness(0) : new Thickness(0, 0, 0, 1);
        RollButton.Content = Config.RolledUp ? "\uE70D" : "\uE70E";
        RollButton.ToolTip = Config.RolledUp ? "펼치기 (헤더 더블클릭)" : "접기 (헤더 더블클릭)";

        var vertical = Config.RolledUp ? Visibility.Collapsed : Visibility.Visible;
        TopGrip.Visibility = BottomGrip.Visibility = vertical;
        TopLeftGrip.Visibility = TopRightGrip.Visibility = vertical;
        BottomLeftGrip.Visibility = BottomRightGrip.Visibility = vertical;

        if (_hwnd == IntPtr.Zero) return;
        var r = GetRect();
        int h = collapsed ? HeaderPx : Config.Height;
        if (h > 0 && r.Height != h)
        {
            SetRect(new Rect32(r.Left, r.Top, r.Right, r.Top + h));
            UpdateGlassBackdrop();
        }
    }

    public void SetTitle(string title)
    {
        Config.Title = title;
        TitleText.Text = title;
    }

    // ------------------------------------------------------------------
    // Geometry
    // ------------------------------------------------------------------

    private double Scale => _hwnd == IntPtr.Zero ? 1.0 : Math.Max(1, GetDpiForWindow(_hwnd)) / 96.0;
    private int HeaderPx => (int)Math.Round(HeaderDip * Scale);

    public Rect32 GetRect()
    {
        GetWindowRect(_hwnd, out var r);
        return r.ToRect32();
    }

    private void SetRect(Rect32 r) =>
        SetWindowPos(_hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);

    private void RestoreGeometry()
    {
        var c = Config;
        var r = new Rect32(c.X, c.Y, c.X + c.Width, c.Y + c.Height);
        if (c.Width < 100 || c.Height < 30 || !IsHeaderOnScreen(r))
        {
            r = _manager.SuggestRect();
            c.X = r.Left; c.Y = r.Top; c.Width = r.Width; c.Height = r.Height;
            _manager.RequestSave();
        }
        SetRect(r);
    }

    /// <summary>Returns the pane's expanded rect (using Config.Height when rolled up).</summary>
    public Rect32 GetExpandedRect()
    {
        var r = GetRect();
        int h = Config.RolledUp && Config.Height > HeaderPx ? Config.Height : r.Height;
        return new Rect32(r.Left, r.Top, r.Right, r.Top + h);
    }

    /// <summary>Applies a layout rect from a per-resolution snapshot or group fit without clobbering other snapshots.</summary>
    public void ApplyDisplayLayout(Rect32 expandedRect)
    {
        if (_hwnd == IntPtr.Zero) return;
        Config.X = expandedRect.Left;
        Config.Y = expandedRect.Top;
        Config.Width = expandedRect.Width;
        Config.Height = expandedRect.Height;

        int actualH = Config.RolledUp && !_tempExpanded ? HeaderPx : expandedRect.Height;
        var applied = new Rect32(expandedRect.Left, expandedRect.Top, expandedRect.Right, expandedRect.Top + actualH);

        var dpi = VisualTreeHelper.GetDpi(this);
        Left = applied.Left / dpi.DpiScaleX;
        Top = applied.Top / dpi.DpiScaleY;
        SetRect(applied);
    }

    /// <summary>Moves the pane back onto a monitor if a display was disconnected.</summary>
    public void EnsureOnScreen()
    {
        if (_hwnd == IntPtr.Zero) return;
        var r = GetRect();
        if (IsHeaderOnScreen(r)) return;

        var target = _manager.SuggestRect();
        SetRect(new Rect32(target.Left, target.Top, target.Left + r.Width, target.Top + r.Height));
        SaveGeometry();
    }

    public bool IsFullyOnSomeMonitor()
    {
        if (_hwnd == IntPtr.Zero) return true;
        var r = GetExpandedRect();
        var mon = MonitorFromPoint(new POINT { X = r.Left + r.Width / 2, Y = r.Top + 8 }, MONITOR_DEFAULTTONULL);
        if (mon == IntPtr.Zero) return false;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(mon, ref mi)) return false;
        return r.Left >= mi.rcWork.Left && r.Top >= mi.rcWork.Top
            && r.Right <= mi.rcWork.Right && r.Bottom <= mi.rcWork.Bottom;
    }

    private static bool IsHeaderOnScreen(Rect32 r)
    {
        var pt = new POINT { X = r.Left + r.Width / 2, Y = r.Top + 8 };
        return MonitorFromPoint(pt, MONITOR_DEFAULTTONULL) != IntPtr.Zero;
    }

    private void SaveGeometry()
    {
        var r = GetRect();
        Config.X = r.Left;
        Config.Y = r.Top;
        Config.Width = r.Width;
        if (!Config.RolledUp) Config.Height = r.Height;
        _manager.RecordCurrentLayoutSnapshot();
        _manager.RequestSave();
    }

    private Rect32 GetWorkArea(Rect32 near) => NativeMethods.GetWorkArea(near.ToRECT()).ToRect32();

    // ------------------------------------------------------------------
    // Header: move / roll-up / menu
    // ------------------------------------------------------------------

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            _manager.TogglePaneSelection(this);
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 2)
        {
            EndWindowDrag();
            ToggleRoll();
            e.Handled = true;
            return;
        }

        // Clicking an unselected pane without Ctrl clears any multi-pane selection.
        if (!_manager.IsPaneSelected(this) && _manager.SelectedPaneCount > 0)
            _manager.ClearPaneSelection();

        if (Config.Locked) return;

        GetCursorPos(out _dragStartCursor);
        _dragStartRect = GetRect();
        _dragMode = DragMode.PendingMove;
        if (!_dragPauseHeld)
        {
            _dragPauseHeld = true;
            _manager.BeginDragPause();
        }
        ToolTipService.SetIsEnabled(Header, false);
        Header.CaptureMouse();
        e.Handled = true;
    }

    private void Header_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragMode != DragMode.PendingMove && _dragMode != DragMode.Move) return;

        GetCursorPos(out var p);
        int dx = p.X - _dragStartCursor.X, dy = p.Y - _dragStartCursor.Y;
        if (_dragMode == DragMode.PendingMove)
        {
            if (Math.Abs(dx) < 4 && Math.Abs(dy) < 4) return;
            _dragMode = DragMode.Move;

            if (_manager.IsPaneSelected(this) && _manager.SelectedPaneCount >= 2)
            {
                var members = _manager.GetSelectedPanes().Where(w => !w.Config.Locked).ToList();
                if (members.Count >= 2)
                {
                    _groupDragItems = members.Select(w => (w, w.GetRect())).ToList();
                    foreach (var (pane, _) in _groupDragItems) pane.BeginExternalAtomicDrag();
                }
                else
                {
                    _groupDragItems = null;
                    CaptureDragOverlay();
                }
            }
            else
            {
                _groupDragItems = null;
                CaptureDragOverlay();
            }
        }

        if (_groupDragItems != null)
        {
            int gdx = dx, gdy = dy;
            if (!IsAltDown())
            {
                double s = Scale;
                var startRects = _groupDragItems.Select(x => x.StartRect).ToList();
                var movingSet = new HashSet<PaneWindow>(_groupDragItems.Select(x => x.Pane));
                var bounds = GroupLayoutMath.BoundingBox(startRects).Offset(dx, dy);
                (gdx, gdy) = GroupLayoutMath.SnapGroupMove(
                    startRects, dx, dy, _manager.GetUnselectedRects(movingSet), GetWorkArea(bounds),
                    (int)(SnapThresholdDip * s), (int)(SnapGapDip * s));
            }
            _pendingGroupDx = gdx;
            _pendingGroupDy = gdy;
            _hasPendingGroupDelta = true;
            HookDragRendering();
            return;
        }

        var r = _dragStartRect.Offset(dx, dy);
        if (!IsAltDown())
        {
            double s = Scale;
            r = SnapMath.SnapMove(r, _manager.GetOtherRects(this), GetWorkArea(r),
                (int)(SnapThresholdDip * s), (int)(SnapGapDip * s));
        }
        _pendingDragRect = r;
        _pendingMoveOnly = true;
        _hasPendingDragRect = true;
        HookDragRendering();
    }

    private void HookDragRendering()
    {
        if (_renderingHooked) return;
        _renderingHooked = true;
        CompositionTarget.Rendering += OnDragRenderFrame;
    }

    private void UnhookDragRendering()
    {
        if (!_renderingHooked) return;
        _renderingHooked = false;
        CompositionTarget.Rendering -= OnDragRenderFrame;
        FlushPendingDragFrame();
    }

    private void OnDragRenderFrame(object? sender, EventArgs e) => FlushPendingDragFrame();

    private void CaptureDragOverlay()
    {
        _dragOverlay = null;
        _usedAtomicDrag = false;
        if (_manager.Config.Settings.Blur || _hwnd == IntPtr.Zero) return;

        try
        {
            var r = GetRect();
            if (r.Width <= 4 || r.Height <= 4) return;

            var dpi = VisualTreeHelper.GetDpi(this);
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                r.Width, r.Height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            // Render only Frame (rim + header + Body icons), excluding GlassBackdrop sibling
            rtb.Render(Frame);

            int stride = r.Width * 4;
            var buf = new byte[stride * r.Height];
            rtb.CopyPixels(buf, stride, 0);
            _dragOverlay = buf;
            _dragOverlayW = r.Width;
            _dragOverlayH = r.Height;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "CaptureDragOverlay failed");
            _dragOverlay = null;
        }
    }

    private void FlushPendingDragFrame()
    {
        if (_hasPendingGroupDelta && _groupDragItems != null)
        {
            _hasPendingGroupDelta = false;
            int gdx = _pendingGroupDx, gdy = _pendingGroupDy;
            foreach (var (pane, startRect) in _groupDragItems)
                pane.ApplyAtomicDragRect(startRect.Offset(gdx, gdy));
            return;
        }

        if (!_hasPendingDragRect || _hwnd == IntPtr.Zero) return;
        _hasPendingDragRect = false;

        var r = _pendingDragRect;
        if (_pendingMoveOnly && _dragOverlay != null && !_manager.Config.Settings.Blur)
        {
            var s = _manager.Config.Settings;
            var theme = ResolveTheme(s.Theme);
            double op = Math.Clamp(s.BackgroundOpacity, 0.05, 0.88);
            int radius = Math.Clamp(s.CornerRadius, 6, 28);

            if (LiquidGlassRenderer.Instance.UpdateLayeredDragFrame(
                _hwnd, _glassSurface, r, _dragOverlay, _dragOverlayW, _dragOverlayH,
                Scale, radius, op, s.BlurRadius, s.RefractionStrength, theme))
            {
                _usedAtomicDrag = true;
                _lastAtomicRect = r;
                return;
            }
        }

        if (_pendingMoveOnly)
            SetWindowPos(_hwnd, IntPtr.Zero, r.Left, r.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        else
            SetRect(r);

        UpdateGlassBackdrop();
    }

    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => Header.ReleaseMouseCapture();

    private void Header_LostMouseCapture(object sender, MouseEventArgs e) => EndWindowDrag();

    private void Header_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowPaneMenu(includeFolderActions: false);
        e.Handled = true;
    }

    private void RollButton_Click(object sender, RoutedEventArgs e) => ToggleRoll();

    private void MenuButton_Click(object sender, RoutedEventArgs e) => ShowPaneMenu(includeFolderActions: true);

    private void EndWindowDrag()
    {
        UnhookDragRendering();
        var mode = _dragMode;
        _dragMode = DragMode.None;
        ToolTipService.SetIsEnabled(Header, true);

        if (_groupDragItems != null)
        {
            var items = _groupDragItems;
            _groupDragItems = null;
            foreach (var (pane, _) in items) pane.EndExternalAtomicDrag();
            if (_dragPauseHeld)
            {
                _dragPauseHeld = false;
                _manager.EndDragPause();
            }
            return;
        }

        _dragOverlay = null;
        if (_usedAtomicDrag)
        {
            _usedAtomicDrag = false;
            var r = _lastAtomicRect;
            var dpi = VisualTreeHelper.GetDpi(this);
            Left = r.Left / dpi.DpiScaleX;
            Top = r.Top / dpi.DpiScaleY;
            SetWindowPos(_hwnd, IntPtr.Zero, r.Left, r.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            UpdateGlassBackdrop();
        }
        if (mode == DragMode.Move || mode == DragMode.Resize) SaveGeometry();
        if (_dragPauseHeld)
        {
            _dragPauseHeld = false;
            _manager.EndDragPause();
        }
    }

    private static bool IsAltDown() => (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;

    public void ToggleRoll()
    {
        if (!Config.RolledUp && _hwnd != IntPtr.Zero) Config.Height = GetRect().Height;
        Config.RolledUp = !Config.RolledUp;
        _tempExpanded = false;
        ApplyRollState();
        _manager.RequestSave();
    }

    // ------------------------------------------------------------------
    // Resize grips
    // ------------------------------------------------------------------

    private void Grip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Config.Locked || sender is not Rectangle grip) return;

        if (e.ClickCount == 2)
        {
            FitToContent();
            e.Handled = true;
            return;
        }

        _resizeEdges = (grip.Tag as string) switch
        {
            "Left" => Edges.Left,
            "Right" => Edges.Right,
            "Top" => Edges.Top,
            "Bottom" => Edges.Bottom,
            "TopLeft" => Edges.Top | Edges.Left,
            "TopRight" => Edges.Top | Edges.Right,
            "BottomLeft" => Edges.Bottom | Edges.Left,
            "BottomRight" => Edges.Bottom | Edges.Right,
            _ => Edges.None,
        };
        if (_resizeEdges == Edges.None) return;

        GetCursorPos(out _dragStartCursor);
        _dragStartRect = GetRect();
        _dragMode = DragMode.Resize;
        if (!_dragPauseHeld)
        {
            _dragPauseHeld = true;
            _manager.BeginDragPause();
        }
        grip.CaptureMouse();
        e.Handled = true;
    }

    private void Grip_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragMode != DragMode.Resize) return;

        GetCursorPos(out var p);
        int dx = p.X - _dragStartCursor.X, dy = p.Y - _dragStartCursor.Y;
        var s0 = _dragStartRect;
        int l = s0.Left, t = s0.Top, r = s0.Right, b = s0.Bottom;
        if (_resizeEdges.HasFlag(Edges.Left)) l += dx;
        if (_resizeEdges.HasFlag(Edges.Right)) r += dx;
        if (_resizeEdges.HasFlag(Edges.Top)) t += dy;
        if (_resizeEdges.HasFlag(Edges.Bottom)) b += dy;

        double s = Scale;
        int minW = (int)(MinWidth * s), minH = (int)(80 * s);
        if (r - l < minW) { if (_resizeEdges.HasFlag(Edges.Left)) l = r - minW; else r = l + minW; }
        if (b - t < minH) { if (_resizeEdges.HasFlag(Edges.Top)) t = b - minH; else b = t + minH; }

        var rect = new Rect32(l, t, r, b);
        if (!IsAltDown())
        {
            rect = SnapMath.SnapResize(rect, _resizeEdges, _manager.GetOtherRects(this), GetWorkArea(rect),
                (int)(SnapThresholdDip * s), (int)(SnapGapDip * s), minW, minH);
        }
        _pendingDragRect = rect;
        _pendingMoveOnly = false;
        _hasPendingDragRect = true;
        HookDragRendering();
    }

    // ------------------------------------------------------------------
    // Hover expand for rolled-up panes
    // ------------------------------------------------------------------

    private void OnMouseEnterPane(object sender, MouseEventArgs e)
    {
        HeaderButtons.Opacity = 1;
        _collapseTimer.Stop();
        if (Config.RolledUp && !_tempExpanded) _expandTimer.Start();
    }

    private void OnMouseLeavePane(object sender, MouseEventArgs e)
    {
        if (!_menuOpen) HeaderButtons.Opacity = 0;
        _expandTimer.Stop();
        if (_tempExpanded) _collapseTimer.Start();
    }

    private void TryHoverExpand()
    {
        if (!Config.RolledUp || _tempExpanded || _dragMode != DragMode.None) return;
        if (!IsMouseOver && !_dragOver) return;
        _tempExpanded = true;
        ApplyRollState();
    }

    private void TryHoverCollapse()
    {
        if (!_tempExpanded) return;
        if (IsMouseOver || _menuOpen || _dragOver || _dragMode != DragMode.None)
        {
            _collapseTimer.Start();
            return;
        }
        _tempExpanded = false;
        ApplyRollState();
    }

    // ------------------------------------------------------------------
    // Folder content
    // ------------------------------------------------------------------

    private void StartWatching()
    {
        StopWatching();
        var folder = Config.FolderPath;
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;

        try
        {
            var w = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                               | NotifyFilters.LastWrite | NotifyFilters.Attributes,
                InternalBufferSize = 64 * 1024,
            };
            FileSystemEventHandler changed = (_, _) => ScheduleRefresh();
            w.Created += changed;
            w.Deleted += changed;
            w.Changed += changed;
            w.Renamed += (_, _) => ScheduleRefresh();
            w.Error += (_, args) =>
            {
                Log.Error(args.GetException(), $"Watcher error: {folder}");
                Dispatcher.BeginInvoke(() => { StartWatching(); ScheduleRefresh(); });
            };
            w.EnableRaisingEvents = true;
            _watcher = w;
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"Cannot watch {folder}");
        }
    }

    private void StopWatching()
    {
        if (_watcher == null) return;
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _watcher = null;
    }

    private void ScheduleRefresh() => Dispatcher.BeginInvoke(() =>
    {
        _refreshTimer.Stop();
        _refreshTimer.Start();
    });

    public void Refresh()
    {
        int version = ++_refreshVersion;
        var folder = Config.FolderPath;
        var sort = Config.Sort;

        Task.Run(() => FolderScanner.Scan(folder, sort)).ContinueWith(t =>
        {
            if (version != _refreshVersion) return;
            if (t.IsFaulted) Log.Error(t.Exception, $"Scan failed: {folder}");
            var (exists, list) = t.IsFaulted ? (false, new List<ItemInfo>()) : t.Result;
            ApplyScan(exists, list);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ApplyScan(bool exists, List<ItemInfo> list)
    {
        var desired = new List<PaneItem>(Math.Min(list.Count, MaxItems));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var info in list.Take(MaxItems))
        {
            if (_byPath.TryGetValue(info.Path, out var item) && item.IsFolder == info.IsFolder)
            {
                item.Name = info.Name;
                item.FileName = info.FileName;
                if (item.LastWriteUtc != info.LastWriteUtc)
                {
                    item.LastWriteUtc = info.LastWriteUtc;
                    LoadIcon(item);
                }
            }
            else
            {
                item = new PaneItem(info);
                _byPath[info.Path] = item;
                LoadIcon(item);
            }
            desired.Add(item);
            seen.Add(info.Path);
        }

        foreach (var key in _byPath.Keys.Where(k => !seen.Contains(k)).ToList()) _byPath.Remove(key);

        // Reconcile in place so selection and scroll position survive refreshes.
        var keep = new HashSet<PaneItem>(desired);
        for (int i = _items.Count - 1; i >= 0; i--)
            if (!keep.Contains(_items[i])) _items.RemoveAt(i);
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < _items.Count && ReferenceEquals(_items[i], desired[i])) continue;
            int idx = _items.IndexOf(desired[i]);
            if (idx >= 0) _items.Move(idx, i);
            else _items.Insert(i, desired[i]);
        }

        string tooltip = Config.FolderPath ?? string.Empty;
        if (exists) tooltip += $"\n항목 {list.Count:N0}개" + (list.Count > MaxItems ? $" (처음 {MaxItems}개만 표시)" : string.Empty);
        Header.ToolTip = tooltip;

        if (!exists)
        {
            EmptyText.Text = "연결된 폴더를 찾을 수 없습니다.\n이동한 폴더를 여기에 끌어다 놓거나 아래 버튼으로 다시 연결하세요.";
            ReconnectButton.Visibility = Visibility.Visible;
            EmptyOverlay.Visibility = Visibility.Visible;
        }
        else if (list.Count == 0)
        {
            EmptyText.Text = "비어 있음\n파일을 여기로 끌어다 놓으세요";
            ReconnectButton.Visibility = Visibility.Collapsed;
            EmptyOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            ReconnectButton.Visibility = Visibility.Collapsed;
            EmptyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void LoadIcon(PaneItem item)
    {
        // Always request native 256px shell icon/thumbnail so WPF downscales cleanly with Fant filter
        // instead of double-resampling an odd intermediate size.
        IconLoader.Instance.Request(item.Path, 256, item.LastWriteUtc.Ticks,
            bmp => Dispatcher.BeginInvoke(() => { if (bmp != null) item.Icon = bmp; }));
    }

    // ------------------------------------------------------------------
    // Item interaction
    // ------------------------------------------------------------------

    private static T? FindAncestor<T>(object? source) where T : DependencyObject
    {
        var dep = source as DependencyObject;
        while (dep != null && dep is not T)
            dep = dep is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(dep)
                : LogicalTreeHelper.GetParent(dep);
        return dep as T;
    }

    private static PaneItem? ItemFromSource(object? source) => FindAncestor<ListBoxItem>(source)?.DataContext as PaneItem;

    private List<PaneItem> SelectedItemsInOrder() =>
        _items.Where(i => ItemsList.SelectedItems.Contains(i)).ToList();

    private void ItemsList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pendingSelect = null;
        if (FindAncestor<ScrollBar>(e.OriginalSource) != null) return;

        var item = ItemFromSource(e.OriginalSource);
        if (item == null)
        {
            _itemDragStart = null;
            if (e.ClickCount == 2)
            {
                EndMarquee();
                FitToContent();
                e.Handled = true;
                return;
            }
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                ItemsList.UnselectAll();

            // Begin rubber-band (marquee) drag selection for icons
            _marqueeStart = e.GetPosition(Body);
            _isMarqueePending = true;
            _marqueeInitialSelection = Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
                ? new HashSet<PaneItem>(SelectedItemsInOrder())
                : new HashSet<PaneItem>();
            ItemsList.Focus();
            return;
        }

        if (e.ClickCount == 2)
        {
            OpenItems(new[] { item });
            e.Handled = true;
            return;
        }

        _itemDragStart = e.GetPosition(ItemsList);

        if (ItemsList.SelectedItems.Contains(item) && ItemsList.SelectedItems.Count > 1
            && Keyboard.Modifiers == ModifierKeys.None)
        {
            _pendingSelect = item;
            ItemsList.Focus();
            e.Handled = true;
        }
    }

    private void ItemsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isMarqueePending || _isMarqueeActive)
        {
            EndMarquee();
            return;
        }

        if (_pendingSelect != null)
        {
            ItemsList.SelectedItems.Clear();
            ItemsList.SelectedItem = _pendingSelect;
            _pendingSelect = null;
        }
        _itemDragStart = null;
    }

    private void ItemsList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isMarqueePending || _isMarqueeActive)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndMarquee();
                return;
            }
            var cur = e.GetPosition(Body);
            if (_isMarqueePending)
            {
                if (Math.Abs(cur.X - _marqueeStart.X) < 5 && Math.Abs(cur.Y - _marqueeStart.Y) < 5)
                    return;
                _isMarqueePending = false;
                _isMarqueeActive = true;
                ItemsList.CaptureMouse();
                MarqueeBox.Visibility = Visibility.Visible;
            }
            UpdateMarqueeSelection(cur);
            e.Handled = true;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed || _itemDragStart is not { } start || _isDraggingOut) return;

        var pos = e.GetPosition(ItemsList);
        if (Math.Abs(pos.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var paths = SelectedItemsInOrder().Select(i => i.Path).ToList();
        var pressed = ItemFromSource(e.OriginalSource);
        if (paths.Count == 0 && pressed != null) paths.Add(pressed.Path);
        if (paths.Count == 0) return;

        _itemDragStart = null;
        _pendingSelect = null;
        _isDraggingOut = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
            DragDrop.DoDragDrop(ItemsList, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "DoDragDrop");
        }
        finally
        {
            _isDraggingOut = false;
        }
    }

    private void ItemsList_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var item = ItemFromSource(e.OriginalSource);
        if (item == null)
        {
            ShowPaneMenu(includeFolderActions: true);
            return;
        }

        if (!ItemsList.SelectedItems.Contains(item))
        {
            ItemsList.SelectedItems.Clear();
            ItemsList.SelectedItem = item;
        }

        var paths = SelectedItemsInOrder().Select(i => i.Path).ToList();
        GetCursorPos(out var pt);
        _menuOpen = true;
        try
        {
            ShellContextMenu.Show(_hwnd, paths, pt, verb =>
            {
                if (string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase))
                {
                    Dispatcher.BeginInvoke(() => RenameItem(item));
                    return true;
                }
                return false;
            });
        }
        finally
        {
            _menuOpen = false;
        }
    }

    private void ItemsList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var selected = SelectedItemsInOrder();
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        switch (e.Key)
        {
            case Key.Enter when selected.Count > 0:
                OpenItems(selected);
                break;
            case Key.Delete when selected.Count > 0:
                ShellFileOps.Delete(_hwnd, selected.Select(i => i.Path).ToList(), permanently: shift);
                break;
            case Key.F2 when selected.Count == 1:
                RenameItem(selected[0]);
                break;
            case Key.F5:
                Refresh();
                break;
            case Key.C when ctrl && selected.Count > 0:
                FileClipboard.Set(selected.Select(i => i.Path), cut: false);
                break;
            case Key.X when ctrl && selected.Count > 0:
                FileClipboard.Set(selected.Select(i => i.Path), cut: true);
                break;
            case Key.V when ctrl:
                Paste();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void OpenItems(IEnumerable<PaneItem> items)
    {
        var list = items.ToList();
        if (list.Count > 0 && !System.IO.Path.Exists(list[0].Path) && !Directory.Exists(Config.FolderPath))
        {
            if (TryRecoverMovedFolder() && !string.IsNullOrEmpty(Config.FolderPath))
            {
                // Remap paths immediately so the double-clicked item opens without needing a second click.
                foreach (var item in list)
                {
                    var remapped = System.IO.Path.Combine(Config.FolderPath, item.FileName);
                    if (System.IO.Path.Exists(remapped)) OpenSinglePath(remapped);
                }
                return;
            }
        }

        foreach (var item in list) OpenSinglePath(item.Path);
    }

    private static void OpenSinglePath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WorkingDirectory = System.IO.Path.GetDirectoryName(path) ?? string.Empty,
            });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // User cancelled.
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"Open failed: {path}");
        }
    }

    private void ReconnectButton_Click(object sender, RoutedEventArgs e) => ChangeFolder();

    private void RenameItem(PaneItem item)
    {
        var dir = System.IO.Path.GetDirectoryName(item.Path);
        if (dir == null) return;

        var current = System.IO.Path.GetFileName(item.Path);
        var (editable, preservedExt, selectLen) = DisplayNames.SplitForRename(current, item.IsFolder);
        var edited = PromptDialog.Ask("이름 바꾸기", null, editable, selectLen, FileNameRules.Validate, anchor: this);
        if (edited == null) return;

        // Re-append preserved hidden extension (.lnk, .url, etc.) unless the user explicitly typed it.
        var finalName = !string.IsNullOrEmpty(preservedExt)
            && !edited.EndsWith(preservedExt, StringComparison.OrdinalIgnoreCase)
            ? edited + preservedExt
            : edited;

        if (string.Equals(finalName, current, StringComparison.Ordinal)) return;

        ShellFileOps.Rename(_hwnd, item.Path, System.IO.Path.Combine(dir, finalName));
    }

    private void Paste()
    {
        if (!Directory.Exists(Config.FolderPath)) return;
        var (files, cut) = FileClipboard.Get();
        if (files.Count == 0) return;

        if (cut) ShellFileOps.Move(_hwnd, files, Config.FolderPath!);
        else ShellFileOps.Copy(_hwnd, files, Config.FolderPath!, renameOnCollision: true);
    }

    private void CreateNewFolder()
    {
        var folder = Config.FolderPath;
        if (!Directory.Exists(folder)) return;

        var name = PromptDialog.Ask("새 폴더", "만들 폴더 이름을 입력하세요.", FileNameRules.UniqueName(folder!, "새 폴더"), -1,
            n => FileNameRules.Validate(n) ?? (System.IO.Path.Exists(System.IO.Path.Combine(folder!, n)) ? "같은 이름이 이미 있습니다." : null),
            anchor: this);
        if (name == null) return;

        try { Directory.CreateDirectory(System.IO.Path.Combine(folder!, name)); }
        catch (Exception ex) { Log.Error(ex, "Create folder"); }
    }

    // ------------------------------------------------------------------
    // Pane menu
    // ------------------------------------------------------------------

    /// <summary>Resizes the pane to the tightest rectangle that shows all items with no scrollbar.</summary>
    public void FitToContent()
    {
        if (_hwnd == IntPtr.Zero || Config.Locked) return;

        if (Config.RolledUp)
        {
            Config.RolledUp = false;
            _tempExpanded = false;
            ApplyRollState();
        }

        // Force layout pass so ListBoxItem containers have accurate measured heights.
        ItemsList.UpdateLayout();

        double scale = Scale;
        var curRect = GetRect();
        var work = GetWorkArea(curRect);
        double iconSize = Math.Clamp(_manager.Config.Settings.IconSize, 28, 80);
        double defaultTileW = (iconSize + 30.0) + 18.0; // StackPanel width + padding(12) + border(2) + margin(4)
        double defaultTileH = iconSize + 2.0 + 29.0 + 14.0; // icon + margin(2) + fixed 2-line label(29) + padding/border/margin

        double tileW = defaultTileW;
        var heights = new List<double>(_items.Count);
        for (int i = 0; i < _items.Count; i++)
        {
            if (ItemsList.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem lbi)
            {
                if (lbi.ActualWidth <= 0) lbi.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double w = (lbi.ActualWidth > 0 ? lbi.ActualWidth : lbi.DesiredSize.Width) + lbi.Margin.Left + lbi.Margin.Right;
                double h = (lbi.ActualHeight > 0 ? lbi.ActualHeight : lbi.DesiredSize.Height) + lbi.Margin.Top + lbi.Margin.Bottom;
                if (w > tileW) tileW = w;
                heights.Add(h > 10 ? h : defaultTileH);
            }
            else
            {
                heights.Add(defaultTileH);
            }
        }

        // Frame border (2.4) + ListBox padding (L10+R10=20) + 4px breathing room
        const double horizontalChromeDip = 26.4;
        // Header (34) + Frame border (2.4) + ListBox padding (T2+B10=12) + 4px breathing room
        const double verticalChromeDip = 52.4;

        double maxW = Math.Max(MinWidth, (work.Width / scale) - 16);
        double maxH = Math.Max(120, (work.Height / scale) - 16);

        var (fitW, fitH) = FitMath.ComputeFit(
            heights, tileW, curRect.Width / scale, MinWidth, maxW, maxH,
            horizontalChromeDip, verticalChromeDip);

        int newW = (int)Math.Ceiling(fitW * scale);
        int newH = (int)Math.Ceiling(fitH * scale);
        int newL = curRect.Left;
        int newT = curRect.Top;

        if (newL + newW > work.Right) newL = Math.Max(work.Left, work.Right - newW);
        if (newT + newH > work.Bottom) newT = Math.Max(work.Top, work.Bottom - newH);

        SetRect(new Rect32(newL, newT, newL + newW, newT + newH));
        UpdateGlassBackdrop();
        SaveGeometry();
    }

    private void EndMarquee()
    {
        if (_isMarqueeActive && ItemsList.IsMouseCaptured) ItemsList.ReleaseMouseCapture();
        _isMarqueePending = false;
        _isMarqueeActive = false;
        _marqueeInitialSelection = null;
        MarqueeBox.Visibility = Visibility.Collapsed;
    }

    private void UpdateMarqueeSelection(Point current)
    {
        double x = Math.Min(_marqueeStart.X, current.X);
        double y = Math.Min(_marqueeStart.Y, current.Y);
        double w = Math.Abs(current.X - _marqueeStart.X);
        double h = Math.Abs(current.Y - _marqueeStart.Y);

        Canvas.SetLeft(MarqueeBox, x);
        Canvas.SetTop(MarqueeBox, y);
        MarqueeBox.Width = w;
        MarqueeBox.Height = h;

        var box = new Rect(x, y, w, h);
        for (int i = 0; i < _items.Count; i++)
        {
            if (ItemsList.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem lbi) continue;
            var tl = lbi.TransformToAncestor(Body).Transform(new Point(0, 0));
            var itemRect = new Rect(tl, new Size(lbi.ActualWidth, lbi.ActualHeight));
            bool hit = box.IntersectsWith(itemRect);
            bool keep = _marqueeInitialSelection != null && _marqueeInitialSelection.Contains(_items[i]);
            bool shouldSelect = hit || keep;
            if (lbi.IsSelected != shouldSelect) lbi.IsSelected = shouldSelect;
        }
    }

    private void ShowPaneMenu(bool includeFolderActions)
    {
        bool folderOk = Directory.Exists(Config.FolderPath);

        using var menu = new NativeMenu();
        if (_manager.IsPaneSelected(this) && _manager.SelectedPaneCount >= 2)
        {
            var grp = menu.AddSubmenu($"선택한 {_manager.SelectedPaneCount}개 패널 일괄 작업");
            grp.Add(CmdGroupAlignLeft, "왼쪽 맞춤")
                .Add(CmdGroupAlignTop, "위쪽 맞춤")
                .Add(CmdGroupStackV, "세로로 깔끔하게 쌓기")
                .Add(CmdGroupStackH, "가로로 나란히 배치")
                .Separator()
                .Add(CmdGroupRoll, "모두 접기 (Roll-Up)")
                .Add(CmdGroupUnroll, "모두 펼치기")
                .Separator()
                .Add(CmdGroupLock, "모두 잠금")
                .Add(CmdGroupUnlock, "모두 잠금 해제")
                .Separator()
                .Add(CmdGroupClear, "다중 선택 해제");
            menu.Separator();
        }
        if (includeFolderActions)
        {
            menu.Add(CmdNewFolder, "새 폴더", enabled: folderOk)
                .Add(CmdPaste, "붙여넣기\tCtrl+V", enabled: folderOk && FileClipboard.HasFiles())
                .Add(CmdRefresh, "새로 고침\tF5")
                .Separator();
        }

        var sort = menu.AddSubmenu("정렬 기준");
        sort.Add(CmdSortBase + (int)SortMode.Name, "이름", Config.Sort == SortMode.Name)
            .Add(CmdSortBase + (int)SortMode.DateModified, "수정한 날짜", Config.Sort == SortMode.DateModified)
            .Add(CmdSortBase + (int)SortMode.Type, "유형", Config.Sort == SortMode.Type)
            .Add(CmdSortBase + (int)SortMode.Size, "크기", Config.Sort == SortMode.Size);

        int curIcon = _manager.Config.Settings.IconSize;
        var iconMenu = menu.AddSubmenu("아이콘 크기");
        iconMenu.Add(CmdIconSmall, "작게 (32px)", curIcon <= 36)
            .Add(CmdIconMedium, "보통 (46px)", curIcon > 36 && curIcon < 58)
            .Add(CmdIconLarge, "크게 (64px)", curIcon >= 58);

        menu.Add(CmdOpenFolder, "탐색기에서 열기", enabled: folderOk)
            .Separator()
            .Add(CmdRename, "박스 이름 바꾸기...")
            .Add(CmdChangeFolder, "연결 폴더 변경...")
            .Add(CmdMoveToVault, "보관 폴더로 이동 (바탕화면 정리)...", enabled: FolderTracker.CanMoveToVault(Config.FolderPath))
            .Add(CmdFitContent, "내용에 맞게 크기 조절", enabled: !Config.Locked)
            .Add(CmdRoll, Config.RolledUp ? "펼치기" : "접기 (제목만 표시)")
            .Add(CmdLock, "위치·크기 잠금", Config.Locked)
            .Separator()
            .Add(CmdNewPane, "새 박스 만들기...")
            .Add(CmdSettings, "DeskPane 설정...")
            .Add(CmdDelete, "이 박스 삭제");

        GetCursorPos(out var pt);
        _menuOpen = true;
        int cmd;
        try { cmd = menu.Show(_hwnd, pt.X, pt.Y); }
        finally { _menuOpen = false; }
        if (!IsMouseOver) HeaderButtons.Opacity = 0;

        switch (cmd)
        {
            case CmdNewFolder: CreateNewFolder(); break;
            case CmdPaste: Paste(); break;
            case CmdRefresh: Refresh(); break;
            case CmdOpenFolder:
                try { Process.Start(new ProcessStartInfo(Config.FolderPath!) { UseShellExecute = true }); }
                catch (Exception ex) { Log.Error(ex, "Open folder"); }
                break;
            case CmdRename:
            {
                var title = PromptDialog.Ask("박스 이름 바꾸기", null, Config.Title, -1,
                    t => string.IsNullOrWhiteSpace(t) ? "이름을 입력하세요." : null, anchor: this);
                if (title != null)
                {
                    SetTitle(title.Trim());
                    _manager.RequestSave();
                }
                break;
            }
            case CmdChangeFolder:
                ChangeFolder();
                break;
            case CmdMoveToVault:
                MoveFolderToVault();
                break;
            case CmdFitContent: FitToContent(); break;
            case CmdRoll: ToggleRoll(); break;
            case CmdLock:
                Config.Locked = !Config.Locked;
                ApplyLockState();
                _manager.RequestSave();
                break;
            case CmdNewPane: _manager.CreatePaneInteractive(); break;
            case CmdSettings: _manager.OpenSettings(); break;
            case CmdDelete: _manager.RemovePaneInteractive(this); break;
            case CmdIconSmall:
                _manager.Config.Settings.IconSize = 32;
                _manager.ApplyAppearanceAll();
                break;
            case CmdIconMedium:
                _manager.Config.Settings.IconSize = 46;
                _manager.ApplyAppearanceAll();
                break;
            case CmdIconLarge:
                _manager.Config.Settings.IconSize = 64;
                _manager.ApplyAppearanceAll();
                break;
            case CmdGroupAlignLeft: _manager.AlignSelectedPanes("Left"); break;
            case CmdGroupAlignTop: _manager.AlignSelectedPanes("Top"); break;
            case CmdGroupStackV: _manager.AlignSelectedPanes("StackV"); break;
            case CmdGroupStackH: _manager.AlignSelectedPanes("StackH"); break;
            case CmdGroupRoll: _manager.SetGroupRolledUp(true); break;
            case CmdGroupUnroll: _manager.SetGroupRolledUp(false); break;
            case CmdGroupLock: _manager.SetGroupLocked(true); break;
            case CmdGroupUnlock: _manager.SetGroupLocked(false); break;
            case CmdGroupClear: _manager.ClearPaneSelection(); break;
            case >= CmdSortBase and < CmdSortBase + 10:
                Config.Sort = (SortMode)(cmd - CmdSortBase);
                _manager.RequestSave();
                Refresh();
                break;
        }
    }

    private void ChangeFolder()
    {
        var path = PaneManager.PickFolder(Config.FolderPath);
        if (path == null) return;
        RebindFolder(path, updateTitleIfMatched: true);
    }

    private void MoveFolderToVault()
    {
        var src = Config.FolderPath;
        if (!FolderTracker.CanMoveToVault(src) || string.IsNullOrEmpty(src)) return;

        var vaultDir = FolderTracker.VaultDirectory;
        var folderName = System.IO.Path.GetFileName(src.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(folderName)) return;

        Directory.CreateDirectory(vaultDir);
        var uniqueName = FileNameRules.UniqueName(vaultDir, folderName);
        var dest = System.IO.Path.Combine(vaultDir, uniqueName);

        bool ok = PromptDialog.Confirm(
            "보관 폴더로 이동",
            $"'{folderName}' 폴더를 아래 보관 폴더로 이동합니다.\n패널 연결은 자동으로 유지되며 바탕화면이 깔끔해집니다.\n\n이동 위치:\n{dest}",
            "이동", anchor: this);
        if (!ok) return;

        // Release our own FileSystemWatcher handle so Windows allows moving the folder cleanly.
        StopWatching();
        try
        {
            if (SameVolume(src, dest))
            {
                Directory.Move(src, dest);
                RebindFolder(dest, updateTitleIfMatched: false);
                Log.Info($"Moved pane folder to vault: '{src}' -> '{dest}'");
            }
            else
            {
                // Cross-volume fallback: let Windows Shell copy/move safely with progress UI.
                ShellFileOps.Move(_hwnd, new[] { src }, vaultDir);
                var expected = System.IO.Path.Combine(vaultDir, folderName);
                var checkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                int attempts = 0;
                checkTimer.Tick += (_, _) =>
                {
                    attempts++;
                    if (Directory.Exists(expected) && !Directory.Exists(src))
                    {
                        checkTimer.Stop();
                        RebindFolder(expected, updateTitleIfMatched: false);
                    }
                    else if (attempts >= 30)
                    {
                        checkTimer.Stop();
                        StartWatching();
                    }
                };
                checkTimer.Start();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"Move to vault failed: {src} -> {dest}");
            StartWatching();
            PromptDialog.Confirm("이동 실패", $"폴더를 이동할 수 없습니다.\n다른 프로그램이 폴더 내 파일을 사용 중인지 확인해 주세요.\n\n({ex.Message})", "확인", anchor: this);
        }
    }

    // ------------------------------------------------------------------
    // Drop target
    // ------------------------------------------------------------------

    private DragDropEffects ComputeDropEffect(DragEventArgs e, out string? target, out string[] files, out bool isReconnectFolder)
    {
        target = null;
        files = Array.Empty<string>();
        isReconnectFolder = false;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return DragDropEffects.None;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0) return DragDropEffects.None;

        // If the pane's folder is missing, dropping a single folder reconnects the pane to it!
        if (!Directory.Exists(Config.FolderPath))
        {
            if (dropped.Length == 1 && Directory.Exists(dropped[0]))
            {
                isReconnectFolder = true;
                files = dropped;
                target = dropped[0];
                return DragDropEffects.Link;
            }
            return DragDropEffects.None;
        }
        files = dropped;

        target = Config.FolderPath!;
        var over = ItemFromSource(e.OriginalSource);
        if (over is { IsFolder: true } && !dropped.Contains(over.Path, StringComparer.OrdinalIgnoreCase))
            target = over.Path;

        foreach (var f in dropped)
        {
            var full = f.TrimEnd('\\');
            if (string.Equals(target, full, StringComparison.OrdinalIgnoreCase)
                || target.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase))
                return DragDropEffects.None;
        }

        var dest = target;
        bool allInTarget = dropped.All(f => string.Equals(System.IO.Path.GetDirectoryName(f), dest, StringComparison.OrdinalIgnoreCase));

        DragDropEffects effect;
        if (e.KeyStates.HasFlag(DragDropKeyStates.ControlKey)) effect = DragDropEffects.Copy;
        else if (e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey)) effect = DragDropEffects.Move;
        else effect = SameVolume(dropped[0], target) ? DragDropEffects.Move : DragDropEffects.Copy;

        if (allInTarget && effect == DragDropEffects.Move) return DragDropEffects.None;

        if ((e.AllowedEffects & effect) == 0)
        {
            effect = (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy
                : (e.AllowedEffects & DragDropEffects.Move) != 0 && !allInTarget ? DragDropEffects.Move
                : DragDropEffects.None;
        }
        return effect;
    }

    private static bool SameVolume(string a, string b) =>
        string.Equals(System.IO.Path.GetPathRoot(a), System.IO.Path.GetPathRoot(b), StringComparison.OrdinalIgnoreCase);

    private void OnDragEnterPane(object sender, DragEventArgs e)
    {
        _dragOver = true;
        _collapseTimer.Stop();
        if (Config.RolledUp && !_tempExpanded) _expandTimer.Start();
        OnDragOverPane(sender, e);
    }

    private void OnDragOverPane(object sender, DragEventArgs e)
    {
        e.Effects = ComputeDropEffect(e, out _, out _, out _);
        DropHighlight.Visibility = e.Effects == DragDropEffects.None ? Visibility.Collapsed : Visibility.Visible;
        e.Handled = true;
    }

    private void OnDragLeavePane(object sender, DragEventArgs e)
    {
        _dragOver = false;
        DropHighlight.Visibility = Visibility.Collapsed;
        if (_tempExpanded) _collapseTimer.Start();
    }

    private void OnDropPane(object sender, DragEventArgs e)
    {
        _dragOver = false;
        DropHighlight.Visibility = Visibility.Collapsed;
        e.Handled = true;

        var effect = ComputeDropEffect(e, out var target, out var files, out bool isReconnectFolder);
        if (effect == DragDropEffects.None || target == null) return;

        if (isReconnectFolder)
        {
            RebindFolder(target, updateTitleIfMatched: false);
            e.Effects = DragDropEffects.Link;
            if (_tempExpanded) _collapseTimer.Start();
            return;
        }

        var dest = target;
        bool allInTarget = files.All(f => string.Equals(System.IO.Path.GetDirectoryName(f), dest, StringComparison.OrdinalIgnoreCase));
        if (effect == DragDropEffects.Move)
        {
            ShellFileOps.Move(_hwnd, files, target);
            e.Effects = DragDropEffects.None;
        }
        else
        {
            ShellFileOps.Copy(_hwnd, files, target, renameOnCollision: allInTarget);
            e.Effects = DragDropEffects.Copy;
        }

        if (_tempExpanded) _collapseTimer.Start();
    }
}
