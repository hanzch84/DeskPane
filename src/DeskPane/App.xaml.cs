using System;
using System.Threading;
using System.Windows;
using DeskPane.Core;
using DeskPane.Interop;
using DeskPane.Services;

namespace DeskPane;

public partial class App : Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private PaneManager? _manager;
    private TrayIcon? _tray;
    private MessageWindow? _messageWindow;
    private DesktopDoubleClickHook? _hook;
    private bool _cleanedUp;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var addPanePath = ShellRegistration.ParseAddPaneArg(e.Args);

        _mutex = new Mutex(true, @"Local\DeskPane.SingleInstance", out _ownsMutex);
        if (!_ownsMutex)
        {
            if (addPanePath != null)
            {
                ShellRegistration.TryForwardAddPane(addPanePath);
            }
            else
            {
                MessageBox.Show("DeskPane이 이미 실행 중입니다.\n작업 표시줄 트레이 아이콘을 확인하세요.", "DeskPane",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Dispatcher");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error(args.ExceptionObject as Exception, "AppDomain");

        var config = ConfigStore.Load();
        if (config.Settings.ExplorerContextMenu)
            ShellRegistration.SetContextMenu(true);

        _messageWindow = new MessageWindow();
        _manager = new PaneManager(
            config,
            () => _messageWindow.RegisterHotkeys(config.Settings.QuickHideHotkey, config.Settings.PeekHotkey),
            active => _messageWindow.SetPeekEscapeActive(active));

        _messageWindow.QuickHidePressed += () => _manager.ToggleHidden();
        _messageWindow.PeekPressed += () => _manager.TogglePeek();
        _messageWindow.PeekEscapePressed += () => _manager.SetPeek(false);
        _messageWindow.ExplorerRestarted += () => _manager.OnExplorerRestarted();
        _messageWindow.WallpaperChanged += () => _manager.OnWallpaperChanged();
        _messageWindow.DisplayChanged += () => _manager.OnDisplayChanged();
        _messageWindow.AddPaneRequested += path => Dispatcher.BeginInvoke(() => _manager.CreatePaneForFolder(path));
        _messageWindow.RegisterHotkeys(config.Settings.QuickHideHotkey, config.Settings.PeekHotkey);

        _hook = new DesktopDoubleClickHook(
            () =>
            {
                if (config.Settings.QuickHideOnDesktopDoubleClick)
                    _manager.ToggleHidden();
            },
            pt => _manager.OnGlobalMouseDown(pt));
        _hook.Install();

        _tray = new TrayIcon(_manager, _messageWindow.Handle, ExitApplication);
        _manager.Start();
        if (addPanePath != null)
            _manager.CreatePaneForFolder(addPanePath);
    }

    private void ExitApplication()
    {
        Cleanup();
        Shutdown();
    }

    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        _manager?.Shutdown();
        _tray?.Dispose();
        _hook?.Dispose();
        _messageWindow?.Dispose();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        Cleanup();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        if (_ownsMutex) _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
