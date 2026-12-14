using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AndroidWidget.Desktop;

public sealed partial class App : Application
{
    private readonly Dictionary<string, MainWindow> _windows = new(StringComparer.Ordinal);
    private DesktopRuntime? _runtime;
    private TrayIcon? _trayIcon;
    private WirelessAdbWindow? _wirelessAdbWindow;
    private NotificationHistoryWindow? _historyWindow;
    private SettingsWindow? _settingsWindow;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private bool _exitRequested;
    internal DesktopHotkeys? Hotkeys { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _runtime = new DesktopRuntime();
            RequestedThemeVariant = _runtime.Settings.Current.Theme == "Light"
                ? ThemeVariant.Light
                : ThemeVariant.Dark;
            _runtime.DevicesChanged += Runtime_DevicesChanged;
            Hotkeys = new DesktopHotkeys(_runtime.Settings, RunShortcut);
            desktop.Exit += (_, _) =>
            {
                Hotkeys?.Dispose();
                DisposeTrayIcon();
            };
            CreateTrayIcon();
            _ = _runtime.StartAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void Runtime_DevicesChanged(object? sender, IReadOnlyList<PortableAdbDevice> devices) =>
        Dispatcher.UIThread.Post(() => SynchronizeWindows(devices));

    private void SynchronizeWindows(IReadOnlyList<PortableAdbDevice> devices)
    {
        if (_exitRequested || _runtime is null)
            return;
        var connected = devices.Select(device => device.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in _windows.Keys.Where(serial => !connected.Contains(serial)).ToList())
        {
            var window = _windows[stale];
            _windows.Remove(stale);
            window.CloseForDisconnect();
        }

        foreach (var device in devices)
        {
            if (_windows.TryGetValue(device.Key, out var existing))
            {
                existing.UpdateDevice(device);
                continue;
            }
            var window = new MainWindow(_runtime, device);
            window.Closed += (_, _) => _windows.Remove(device.Key);
            _windows.Add(device.Key, window);
            var restored = window.RestoreSavedWindowState();
            window.Show();
            if (!restored)
                window.PlaceInSlot(_windows.Count - 1);
        }

        if (_trayIcon is not null)
            _trayIcon.ToolTipText = devices.Count == 0
                ? "Device Widget · устройств нет"
                : devices.Count == 1
                    ? $"Device Widget · {devices[0].Name}"
                    : $"Device Widget · устройств: {devices.Count}";
    }

    private void CreateTrayIcon()
    {
        var menu = new NativeMenu();
        menu.Items.Add(CreateMenuItem("Показать виджеты", (_, _) => ShowWidgets()));
        menu.Items.Add(CreateMenuItem("Настройки и подключения", (_, _) => ShowSettings(SettingsPage.Connections)));
        menu.Items.Add(CreateMenuItem("События виджета", (_, _) => ShowHistory()));
        menu.Items.Add(CreateMenuItem("Подключить по Wi-Fi ADB", (_, _) => ShowWirelessAdb()));
        menu.Items.Add(CreateMenuItem("Обновить устройства", async (_, _) =>
        {
            if (_runtime is not null)
                await _runtime.RefreshAsync();
        }));
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(CreateMenuItem("Выход", (_, _) => RequestExitApplication()));

        using var iconStream = AssetLoader.Open(new Uri("avares://DeviceWidget/Assets/AppIcon.png"));
        _trayIcon = new TrayIcon
        {
            Icon = new WindowIcon(iconStream),
            ToolTipText = "Device Widget · устройств нет",
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => ShowWidgets();
    }

    private static NativeMenuItem CreateMenuItem(string header, EventHandler handler)
    {
        var item = new NativeMenuItem { Header = header };
        item.Click += handler;
        return item;
    }

    private void ShowWidgets()
    {
        if (_windows.Count == 0)
        {
            ShowSettings(SettingsPage.Connections);
            return;
        }

        foreach (var window in _windows.Values)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Show();
            window.Activate();
        }
    }

    private void RunShortcut(string id)
    {
        if (_exitRequested || _runtime is null) return;
        if (id == "show")
        {
            ShowWidgets();
            return;
        }

        // Do not guess the destination of a file or clipboard when phones share a PC.
        var target = _runtime.Settings.Current.HotkeyDevice;
        if (_runtime.AdbError is not null || !_runtime.Devices.Any(d => d.Authorized))
        {
            ShowSettings(SettingsPage.Connections);
            return;
        }
        var selected = ShortcutBinding.SelectPhone(_runtime.Devices, target);
        if (selected is null)
        {
            ShowSettings(SettingsPage.Hotkeys);
            _settingsWindow?.ShowTargetHint();
            return;
        }
        if (_windows.TryGetValue(selected.Key, out var window)) window.RunShortcut(id);
        else ShowSettings(SettingsPage.Connections);
    }

    internal void ShowWirelessAdb() => OpenSingle(ref _wirelessAdbWindow,
        runtime => new WirelessAdbWindow(runtime), () => _wirelessAdbWindow = null);

    internal void ShowSettings(SettingsPage page = SettingsPage.General)
    {
        if (_exitRequested || _runtime is null) return;
        _settingsWindow?.Navigate(page);
        OpenSingle(ref _settingsWindow, runtime => new SettingsWindow(runtime, ShowWirelessAdb, ShowHistory, page),
            () => _settingsWindow = null);
    }

    private void ShowHistory() => OpenSingle(ref _historyWindow,
        runtime => new NotificationHistoryWindow(runtime.Notifications), () => _historyWindow = null);

    private void OpenSingle<T>(ref T? instance, Func<DesktopRuntime, T> create, Action reset) where T : Window
    {
        if (_exitRequested || _runtime is null) return;
        if (instance is null)
        {
            instance = create(_runtime);
            instance.Closed += (_, _) => reset();
        }
        instance.Topmost = _runtime.Settings.Current.Topmost;
        if (instance.WindowState == WindowState.Minimized) instance.WindowState = WindowState.Normal;
        instance.Show();
        instance.Activate();
    }

    private void RequestExitApplication()
    {
        if (_exitRequested)
            return;
        _exitRequested = true;
        Hotkeys?.Dispose();
        _ = ExitAfterTrayMenuDismissalAsync();
    }

    private async Task ExitAfterTrayMenuDismissalAsync()
    {
        // Native tray menus dismiss after their click callback returns. Keeping the
        // dispatcher alive briefly prevents an orphaned popup on every desktop OS.
        await Task.Delay(TimeSpan.FromMilliseconds(150));
        try
        {
            DisposeTrayIcon();
            _settingsWindow?.Close();
            _historyWindow?.Close();
            _wirelessAdbWindow?.Close();
            _wirelessAdbWindow = null;
            foreach (var window in _windows.Values.ToList())
                window.CloseForExit();
            _windows.Clear();
            if (_runtime is not null)
            {
                _runtime.DevicesChanged -= Runtime_DevicesChanged;
                await _runtime.DisposeAsync();
                _runtime = null;
            }
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"Device Widget shutdown cleanup failed: {exception}");
        }
        finally
        {
            _desktop?.Shutdown();
        }
    }

    private void DisposeTrayIcon()
    {
        if (_trayIcon is null)
            return;
        _trayIcon.IsVisible = false;
        _trayIcon.Menu = null;
        _trayIcon.Dispose();
        _trayIcon = null;
    }
}
