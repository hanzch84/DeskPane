using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using DeskPane.Core;
using DeskPane.Interop;
using DeskPane.Views;
using Microsoft.Win32;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Services;

/// <summary>Owns all pane windows, Auto-Sort engine, Peek overlay, Settings window and persistence.</summary>
internal sealed class PaneManager
{
    private readonly List<PaneWindow> _windows = new();
    private readonly HashSet<PaneWindow> _selectedPanes = new();
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _healthTimer;
    private readonly DispatcherTimer _displayTimer;
    private readonly AutoSortEngine _autoSort;
    private readonly Func<(bool QuickHideOk, bool PeekOk)> _reloadHotkeys;
    private readonly Action<bool> _setPeekEscape;
    private SettingsWindow? _settingsWindow;
    private FileSystemWatcher? _themeWatcher;
    private bool _wasHiddenBeforePeek;
    private CancellationTokenSource? _liveCts;
    private Thread? _liveThread;
    private int _liveUiPending;
    private int _dragPauseCount;
    private int _burstVersion;
    private int _healthTickCount;
    private IntPtr _lastLiveHwnd;
    private string _lastStaticStamp = string.Empty;
    private string _currentDisplayKey = string.Empty;
    private volatile IReadOnlyList<Rect32> _livePaneRects = Array.Empty<Rect32>();
    private volatile IntPtr[] _livePaneHwnds = Array.Empty<IntPtr>();

    public AppConfig Config { get; }
    public AutoSortEngine AutoSort => _autoSort;
    public bool IsHidden { get; private set; }
    public bool IsPeeking { get; private set; }
    public bool IsShuttingDown { get; private set; }

    public PaneManager(AppConfig config, Func<(bool QuickHideOk, bool PeekOk)> reloadHotkeys, Action<bool> setPeekEscape)
    {
        Config = config;
        _reloadHotkeys = reloadHotkeys;
        _setPeekEscape = setPeekEscape;
        _autoSort = new AutoSortEngine(config);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); ConfigStore.Save(Config); };

        _healthTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _healthTimer.Tick += (_, _) =>
        {
            _healthTickCount++;
            if (_healthTickCount % 6 == 0) // Every 3s: desktop Z-order health check
                foreach (var w in _windows.ToList()) w.EnsureAttached();
            CheckWallpaperTransitions();
        };

        _displayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _displayTimer.Tick += (_, _) =>
        {
            _displayTimer.Stop();
            ApplyDisplayChange();
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void Start()
    {
        if (Config.Panes.Count == 0) CreateDefaultPanes();
        foreach (var pane in Config.Panes.ToList()) Open(pane);
        _healthTimer.Start();
        _autoSort.Reload();
        StartThemeWatcher();
        _currentDisplayKey = GetDisplayTopologyKey();
        if (!string.IsNullOrEmpty(_currentDisplayKey) && !Config.LayoutSnapshots.ContainsKey(_currentDisplayKey))
            RecordCurrentLayoutSnapshot();
        _lastStaticStamp = LiquidGlassRenderer.GetStaticWallpaperStamp();
        LiquidGlassRenderer.Instance.DetectLiveWallpaper(out _);
        _lastLiveHwnd = LiquidGlassRenderer.Instance.LiveWallpaperHwnd;
        SyncLiveWallpaperLoop();
        Log.Info($"Started with {Config.Panes.Count} pane(s) on display '{_currentDisplayKey}'");
    }

    private void CreateDefaultPanes()
    {
        var downloads = KnownFolders.Downloads;
        var pane = new PaneConfig
        {
            Title = "다운로드",
            FolderPath = downloads,
            Sort = SortMode.DateModified,
        };
        if (FolderTracker.TryCaptureIdentity(downloads, out var root, out var serial, out var fileId))
        {
            pane.FolderRoot = root;
            pane.VolumeSerial = serial;
            pane.FileId = fileId;
        }
        var r = SuggestRect(primary: true);
        pane.X = r.Left; pane.Y = r.Top; pane.Width = r.Width; pane.Height = r.Height;
        Config.Panes.Add(pane);
        RequestSave();
    }

    private PaneWindow Open(PaneConfig pane)
    {
        var w = new PaneWindow(this, pane);
        _windows.Add(w);
        w.Show();
        if (IsHidden) w.Hide();
        return w;
    }

    public void OnPaneClosed(PaneWindow w, bool intentional)
    {
        _windows.Remove(w);
        _selectedPanes.Remove(w);
        if (intentional || IsShuttingDown || !Config.Panes.Contains(w.Config)) return;

        Log.Info($"Pane '{w.Config.Title}' closed unexpectedly; recreating");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!IsShuttingDown && Config.Panes.Contains(w.Config)) Open(w.Config);
        };
        timer.Start();
    }

    public void OnExplorerRestarted()
    {
        Log.Info("Explorer restarted; re-attaching panes");
        foreach (var delay in new[] { 500, 2000, 5000 })
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delay) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                foreach (var w in _windows.ToList()) w.Reattach();
            };
            timer.Start();
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => OnDisplayChanged();

    public void OnDisplayChanged() =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _displayTimer.Stop();
            _displayTimer.Start();
        });

    public void RecordCurrentLayoutSnapshot()
    {
        if (string.IsNullOrEmpty(_currentDisplayKey) || _windows.Count == 0) return;
        var entries = new List<PaneLayoutEntry>(_windows.Count);
        foreach (var w in _windows)
        {
            var r = w.GetExpandedRect();
            entries.Add(new PaneLayoutEntry
            {
                PaneId = w.Config.Id,
                X = r.Left,
                Y = r.Top,
                Width = r.Width,
                Height = r.Height,
            });
        }
        Config.LayoutSnapshots[_currentDisplayKey] = entries;
    }

    private void ApplyDisplayChange()
    {
        if (IsShuttingDown) return;

        string newKey = GetDisplayTopologyKey();
        bool topologyChanged = !string.IsNullOrEmpty(newKey)
            && !string.Equals(newKey, _currentDisplayKey, StringComparison.Ordinal);

        if (topologyChanged)
        {
            Log.Info($"Display topology changed: '{_currentDisplayKey}' -> '{newKey}'");
            _currentDisplayKey = newKey;

            var panes = _windows.ToList();
            if (panes.Count > 0)
            {
                if (Config.LayoutSnapshots.TryGetValue(newKey, out var snapshot) && snapshot.Count > 0)
                {
                    // Restore exact remembered layout for this resolution!
                    var byId = snapshot.ToDictionary(s => s.PaneId, StringComparer.OrdinalIgnoreCase);
                    foreach (var w in panes)
                    {
                        if (byId.TryGetValue(w.Config.Id, out var e) && e.Width >= 100 && e.Height >= 32)
                            w.ApplyDisplayLayout(new Rect32(e.X, e.Y, e.X + e.Width, e.Y + e.Height));
                    }
                }
                else if (panes.Any(w => !w.IsFullyOnSomeMonitor()))
                {
                    // Unseen resolution: shift all panes together as a rigid block (zero overlap!)
                    // without overwriting the previous resolution's saved snapshot.
                    var (work, scale) = GetPrimaryWorkArea();
                    var currentRects = panes.Select(w => w.GetExpandedRect()).ToList();
                    var fitted = GroupLayoutMath.FitPanesIntoWorkArea(currentRects, work.ToRect32(), (int)Math.Round(16 * scale));
                    for (int i = 0; i < panes.Count; i++)
                        panes[i].ApplyDisplayLayout(fitted[i]);
                }
                RequestSave();
            }
        }

        // Re-attach to desktop & recapture wallpaper at the new resolution immediately + follow Windows redraw.
        LiquidGlassRenderer.Instance.InvalidateWallpaper();
        UpdateLivePaneSnapshot();
        foreach (var w in _windows.ToList())
        {
            w.Reattach();
            w.ApplyAppearance();
        }
        TriggerWallpaperTransitionBurst();
    }

    private void StartThemeWatcher()
    {
        try
        {
            var themesDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Themes");
            if (!Directory.Exists(themesDir)) return;

            var w = new FileSystemWatcher(themesDir, "TranscodedWallpaper*")
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
            };
            FileSystemEventHandler onChanged = (_, _) =>
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(OnWallpaperChanged);
            w.Changed += onChanged;
            w.Created += onChanged;
            w.Renamed += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(OnWallpaperChanged);
            w.EnableRaisingEvents = true;
            _themeWatcher = w;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Theme watcher failed");
        }
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.Desktop || Config.Settings.Theme == AppTheme.System)
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(OnWallpaperChanged);
        }
    }

    /// <summary>
    /// Runs a short 1.2s background capture burst (~12fps) so panes smoothly crossfade in lockstep
    /// with Windows 11's wallpaper transition animation, then return to 0% CPU.
    /// </summary>
    public void OnWallpaperChanged()
    {
        if (IsShuttingDown) return;
        _lastStaticStamp = LiquidGlassRenderer.GetStaticWallpaperStamp();
        TriggerWallpaperTransitionBurst();
    }

    private void TriggerWallpaperTransitionBurst()
    {
        if (IsShuttingDown || Config.Settings.Blur) return;

        UpdateLivePaneSnapshot();
        LiquidGlassRenderer.Instance.ResetFrameHash();
        int version = Interlocked.Increment(ref _burstVersion);

        System.Threading.Tasks.Task.Run(async () =>
        {
            // Sample immediately, then follow Windows 11's ~800ms crossfade smoothly at ~80ms steps.
            // On the final frame, refresh the full-screen blur buffer so dragging panes anywhere
            // matches the new wallpaper/fit style (Fill, Fit, Tile, Center, Stretch, Span).
            var delays = new[] { 0, 80, 80, 80, 100, 120, 140, 180, 220, 260, 320 };
            for (int i = 0; i < delays.Length; i++)
            {
                if (delays[i] > 0) await System.Threading.Tasks.Task.Delay(delays[i]).ConfigureAwait(false);
                if (IsShuttingDown || Volatile.Read(ref _burstVersion) != version) return;
                if (Volatile.Read(ref _dragPauseCount) > 0 || _liveCts != null) return;

                var rects = _livePaneRects;
                if (IsHidden) continue;

                bool isFinal = i == delays.Length - 1;
                if (rects.Count == 0 && !isFinal) continue;

                if (LiquidGlassRenderer.Instance.CaptureLiveFrame(
                        rects,
                        Config.Settings.BlurRadius,
                        fullBlur: isFinal,
                        allowDarkPaneRegion: true))
                {
                    DispatchLiveGlassUpdate();
                }
            }
        });
    }

    private void DispatchLiveGlassUpdate()
    {
        if (Volatile.Read(ref _dragPauseCount) > 0) return;
        if (Interlocked.CompareExchange(ref _liveUiPending, 1, 0) != 0) return;

        var app = System.Windows.Application.Current;
        if (app == null)
        {
            Interlocked.Exchange(ref _liveUiPending, 0);
            return;
        }

        app.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            try
            {
                if (Volatile.Read(ref _dragPauseCount) > 0) return;
                UpdateLivePaneSnapshot();
                foreach (var w in _windows.ToList()) w.RefreshLiveGlass();
            }
            finally
            {
                Interlocked.Exchange(ref _liveUiPending, 0);
            }
        });
    }

    private void CheckWallpaperTransitions()
    {
        if (Volatile.Read(ref _dragPauseCount) > 0) return;

        // Also catch resolution/display topology changes even if a display driver skipped WM_DISPLAYCHANGE.
        string curDisplayKey = GetDisplayTopologyKey();
        if (!string.IsNullOrEmpty(curDisplayKey) && !string.IsNullOrEmpty(_currentDisplayKey)
            && !string.Equals(curDisplayKey, _currentDisplayKey, StringComparison.Ordinal))
        {
            ApplyDisplayChange();
            return;
        }

        LiquidGlassRenderer.Instance.DetectLiveWallpaper(out _);
        IntPtr curLiveHwnd = LiquidGlassRenderer.Instance.LiveWallpaperHwnd;
        string curStaticStamp = LiquidGlassRenderer.GetStaticWallpaperStamp();

        bool liveHwndChanged = curLiveHwnd != _lastLiveHwnd;
        bool staticChanged = !string.Equals(curStaticStamp, _lastStaticStamp, StringComparison.Ordinal);

        if (liveHwndChanged || staticChanged)
        {
            Log.Info($"Wallpaper transition detected (liveHwnd: 0x{_lastLiveHwnd:X}->0x{curLiveHwnd:X}, staticChanged={staticChanged})");
            _lastLiveHwnd = curLiveHwnd;
            _lastStaticStamp = curStaticStamp;
            SyncLiveWallpaperLoop();
            TriggerWallpaperTransitionBurst();
            return;
        }

        SyncLiveWallpaperLoop();
    }

    // ---- Commands ----------------------------------------------------

    public void ToggleHidden()
    {
        if (IsPeeking) SetPeek(false);
        SetHidden(!IsHidden);
    }

    public void SetHidden(bool hidden)
    {
        IsHidden = hidden;
        foreach (var w in _windows)
        {
            if (hidden) w.FadeOut();
            else w.FadeIn();
        }
    }

    public void TogglePeek() => SetPeek(!IsPeeking);

    /// <summary>Dismisses Peek overlay or multi-pane selection when clicking outside DeskPane.</summary>
    public void OnGlobalMouseDown(POINT pt)
    {
        if (!IsPeeking && _selectedPanes.Count == 0) return;
        var clicked = WindowFromPoint(pt);
        var root = clicked != IntPtr.Zero ? GetAncestor(clicked, GA_ROOT) : IntPtr.Zero;
        bool clickedPane = root != IntPtr.Zero && _windows.Any(w => w.Hwnd == root);
        if (clickedPane) return;

        if (IsPeeking) SetPeek(false);
        if (_selectedPanes.Count > 0) ClearPaneSelection();
    }

    // ---- Multi-Pane Selection & Group Actions ------------------------

    public int SelectedPaneCount => _selectedPanes.Count;
    public bool IsPaneSelected(PaneWindow w) => _selectedPanes.Contains(w);
    public IReadOnlyList<PaneWindow> GetSelectedPanes() => _selectedPanes.Where(w => w.IsVisible).ToList();

    public void TogglePaneSelection(PaneWindow w)
    {
        if (_selectedPanes.Remove(w))
            w.SetGroupSelected(false);
        else
        {
            _selectedPanes.Add(w);
            w.SetGroupSelected(true);
        }
    }

    public void ClearPaneSelection()
    {
        if (_selectedPanes.Count == 0) return;
        foreach (var w in _selectedPanes.ToList()) w.SetGroupSelected(false);
        _selectedPanes.Clear();
    }

    public void SetGroupRolledUp(bool rolledUp)
    {
        foreach (var w in GetSelectedPanes())
        {
            if (w.Config.RolledUp != rolledUp) w.ToggleRoll();
        }
    }

    public void SetGroupLocked(bool locked)
    {
        foreach (var w in GetSelectedPanes())
        {
            if (w.Config.Locked != locked) w.SetLocked(locked);
        }
        RequestSave();
    }

    public void AlignSelectedPanes(string mode)
    {
        var panes = GetSelectedPanes().Where(w => !w.Config.Locked).ToList();
        if (panes.Count < 2) return;

        var rects = panes.Select(w => w.GetRect()).ToList();
        int gap = (int)Math.Round(8 * panes[0].DpiScaleValue);

        switch (mode)
        {
            case "Left":
            {
                var aligned = GroupLayoutMath.AlignLeft(rects);
                for (int i = 0; i < panes.Count; i++) panes[i].MoveToRectAndSave(aligned[i]);
                break;
            }
            case "Top":
            {
                var aligned = GroupLayoutMath.AlignTop(rects);
                for (int i = 0; i < panes.Count; i++) panes[i].MoveToRectAndSave(aligned[i]);
                break;
            }
            case "StackV":
            {
                var stacked = GroupLayoutMath.StackVertically(rects, gap);
                foreach (var (idx, rect) in stacked) panes[idx].MoveToRectAndSave(rect);
                break;
            }
            case "StackH":
            {
                var stacked = GroupLayoutMath.StackHorizontally(rects, gap);
                foreach (var (idx, rect) in stacked) panes[idx].MoveToRectAndSave(rect);
                break;
            }
        }
    }

    public IReadOnlyList<Rect32> GetUnselectedRects(IReadOnlyCollection<PaneWindow> movingGroup) =>
        _windows.Where(w => !movingGroup.Contains(w) && w.IsVisible).Select(w => w.GetRect()).ToList();

    public void SetPeek(bool active)
    {
        if (IsPeeking == active) return;
        IsPeeking = active;
        _setPeekEscape(active);

        if (active)
        {
            _wasHiddenBeforePeek = IsHidden;
            if (IsHidden) SetHidden(false);
            foreach (var w in _windows) w.SetPeek(true);
        }
        else
        {
            foreach (var w in _windows) w.SetPeek(false);
            if (_wasHiddenBeforePeek) SetHidden(true);
        }
    }

    public void OpenSettings()
    {
        if (_settingsWindow != null && _settingsWindow.IsLoaded)
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(this);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    public void ApplyAppearanceAll()
    {
        foreach (var w in _windows) w.ApplyAppearance();
        SyncLiveWallpaperLoop();
        RequestSave();
    }

    public void RefreshWallpaperNow()
    {
        LiquidGlassRenderer.Instance.InvalidateWallpaper();
        LiquidGlassRenderer.Instance.DetectLiveWallpaper(out _);
        ApplyAppearanceAll();
    }

    public void SyncLiveWallpaperLoop()
    {
        if (IsShuttingDown) return;

        UpdateLivePaneSnapshot();

        var mode = Config.Settings.LiveWallpaper;
        bool detected = LiquidGlassRenderer.Instance.DetectLiveWallpaper(out var desc);
        bool shouldRun = !Config.Settings.Blur && mode switch
        {
            LiveWallpaperMode.AlwaysOn => true,
            LiveWallpaperMode.Auto => detected,
            _ => false,
        };

        if (shouldRun && _liveCts == null)
        {
            Log.Info($"Starting live wallpaper glass loop ({mode}, {Config.Settings.LiveWallpaperFps}fps, {desc})");
            var cts = new CancellationTokenSource();
            _liveCts = cts;
            _liveThread = new Thread(() => LiveCaptureWorker(cts))
            {
                IsBackground = true,
                Name = "DeskPane.LiveWallpaper",
            };
            _liveThread.Start();
        }
        else if (!shouldRun && _liveCts != null)
        {
            StopLiveLoop();
        }
    }

    private void StopLiveLoop()
    {
        var cts = _liveCts;
        _liveCts = null;
        if (cts != null)
        {
            // Cancel only; the worker thread disposes cts safely in its own finally block
            // so ct.WaitHandle.WaitOne never throws ObjectDisposedException.
            try { cts.Cancel(); } catch { }
        }
        _liveThread = null;
    }

    private void UpdateLivePaneSnapshot()
    {
        var visible = _windows.Where(w => w.IsVisible && w.Hwnd != IntPtr.Zero).ToList();
        _livePaneRects = visible.Select(w => w.GetRect()).ToList();
        _livePaneHwnds = visible.Select(w => w.Hwnd).ToArray();
    }

    public void BeginDragPause() => Interlocked.Increment(ref _dragPauseCount);

    public void EndDragPause()
    {
        if (Interlocked.Decrement(ref _dragPauseCount) <= 0)
        {
            Interlocked.Exchange(ref _dragPauseCount, 0);
            UpdateLivePaneSnapshot();
            LiquidGlassRenderer.Instance.ResetFrameHash();
        }
    }

    private void LiveCaptureWorker(CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var sw = Stopwatch.StartNew();
        try
        {
            while (!ct.IsCancellationRequested && !IsShuttingDown)
            {
                long frameStart = sw.ElapsedMilliseconds;
                int targetFps = Math.Clamp(Config.Settings.LiveWallpaperFps, 10, 60);
                int intervalMs = Math.Max(16, 1000 / targetFps);

                try
                {
                    var rects = _livePaneRects;
                    if (Volatile.Read(ref _dragPauseCount) > 0)
                    {
                        intervalMs = 50;
                    }
                    else if (!IsHidden && rects.Count > 0 && !IsOccludedByForeground(rects, _livePaneHwnds))
                    {
                        bool changed = LiquidGlassRenderer.Instance.CaptureLiveFrame(rects, Config.Settings.BlurRadius);
                        if (changed) DispatchLiveGlassUpdate();
                    }
                    else
                    {
                        intervalMs = 100;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "LiveWallpaper loop");
                    intervalMs = 500;
                }

                int elapsed = (int)(sw.ElapsedMilliseconds - frameStart);
                int sleep = Math.Max(4, intervalMs - elapsed);
                if (ct.WaitHandle.WaitOne(sleep)) break;
            }
        }
        catch (ObjectDisposedException)
        {
            // Shutdown race; safe to ignore.
        }
        finally
        {
            cts.Dispose();
        }
    }

    /// <summary>True when an opaque foreground app completely covers all visible panes (auto-pause for games/maximized apps).</summary>
    private bool IsOccludedByForeground(IReadOnlyList<Rect32> paneRects, IntPtr[] paneHwnds)
    {
        if (IsPeeking) return false;
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || IsIconic(fg) || !IsWindowVisible(fg)) return false;

        // Desktop itself or one of our own windows -> never occluded.
        if (DesktopAttacher.IsDesktopSurface(fg, out _)) return false;
        for (int i = 0; i < paneHwnds.Length; i++)
            if (paneHwnds[i] == fg) return false;

        if (!GetWindowRect(fg, out var fgR)) return false;
        var union = GroupLayoutMath.BoundingBox(paneRects);
        return fgR.Left <= union.Left && fgR.Top <= union.Top
            && fgR.Right >= union.Right && fgR.Bottom >= union.Bottom;
    }

    public (bool QuickHideOk, bool PeekOk) ReloadHotkeys()
    {
        RequestSave();
        return _reloadHotkeys();
    }

    public void ReloadAutoSort()
    {
        _autoSort.Reload();
        RequestSave();
    }

    public int RunAutoSortNow() => _autoSort.SortNow();

    public void CreatePaneInteractive()
    {
        var path = PickFolder(null);
        if (path == null) return;
        CreatePaneForFolder(path);
    }

    public void CreatePaneForFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;

        var normalized = path.Length > 3 ? path.TrimEnd('\\', '/') : path;
        var existing = _windows.FirstOrDefault(w =>
            string.Equals(w.Config.FolderPath?.TrimEnd('\\', '/'), normalized.TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            if (IsHidden) SetHidden(false);
            if (existing.Config.RolledUp) existing.ToggleRoll();
            existing.Refresh();
            return;
        }

        var pane = new PaneConfig { Title = FolderTitle(normalized), FolderPath = normalized };
        if (FolderTracker.TryCaptureIdentity(normalized, out var root, out var serial, out var fileId))
        {
            pane.FolderRoot = root;
            pane.VolumeSerial = serial;
            pane.FileId = fileId;
        }
        var r = SuggestRect(primary: false);
        pane.X = r.Left; pane.Y = r.Top; pane.Width = r.Width; pane.Height = r.Height;
        Config.Panes.Add(pane);

        if (IsHidden) SetHidden(false);
        Open(pane);
        RequestSave();
    }

    public void RemovePaneInteractive(PaneWindow w)
    {
        bool ok = PromptDialog.Confirm(
            $"'{w.Config.Title}' 박스 삭제",
            "바탕화면에서 박스만 제거됩니다.\n연결된 폴더와 파일은 그대로 유지됩니다.",
            "삭제", anchor: w);
        if (!ok) return;

        Config.Panes.Remove(w.Config);
        w.CloseIntentionally();
        RequestSave();
    }

    public void SetBlur(bool enabled)
    {
        Config.Settings.Blur = enabled;
        ApplyAppearanceAll();
    }

    public void SetQuickHide(bool enabled)
    {
        Config.Settings.QuickHideOnDesktopDoubleClick = enabled;
        RequestSave();
    }

    public void RequestSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void Shutdown()
    {
        IsShuttingDown = true;
        StopLiveLoop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _autoSort.Dispose();
        _themeWatcher?.Dispose();
        _themeWatcher = null;
        _healthTimer.Stop();
        _saveTimer.Stop();
        _settingsWindow?.Close();
        ConfigStore.Save(Config);
        foreach (var w in _windows.ToList()) w.CloseIntentionally();
        LiquidGlassRenderer.Instance.Dispose();
    }

    // ---- Helpers -----------------------------------------------------

    public IReadOnlyList<Rect32> GetOtherRects(PaneWindow self) =>
        _windows.Where(w => !ReferenceEquals(w, self) && w.IsVisible).Select(w => w.GetRect()).ToList();

    public Rect32 SuggestRect(bool primary = true)
    {
        RECT work;
        double scale;
        if (primary)
        {
            (work, scale) = GetPrimaryWorkArea();
        }
        else
        {
            GetCursorPos(out var pt);
            var mon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(mon, ref mi);
            work = mi.rcWork;
            scale = GetDpiForMonitor(mon, 0, out var dpi, out _) == 0 ? dpi / 96.0 : 1.0;
        }

        int w = (int)(420 * scale), h = (int)(300 * scale), margin = (int)(24 * scale);
        int cascade = (int)(36 * scale) * (_windows.Count % 6);

        int x, y;
        if (primary)
        {
            x = work.Right - w - margin - cascade;
            y = work.Top + margin + cascade;
        }
        else
        {
            x = work.Left + (work.Width - w) / 2 + cascade;
            y = work.Top + (work.Height - h) / 2 + cascade;
        }
        x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - w));
        y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - h));
        return new Rect32(x, y, x + w, y + h);
    }

    public static string? PickFolder(string? initial)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "박스에 연결할 폴더를 선택하세요",
            Multiselect = false,
        };
        if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial)) dlg.InitialDirectory = initial;
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }

    public static string FolderTitle(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "새 박스";
        var trimmed = path.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }
}

internal static class KnownFolders
{
    private static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    public static string Downloads
    {
        get
        {
            var id = DownloadsId;
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var ptr) == 0)
            {
                try { return Marshal.PtrToStringUni(ptr)!; }
                finally { Marshal.FreeCoTaskMem(ptr); }
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }
}
