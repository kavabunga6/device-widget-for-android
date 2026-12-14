using AndroidWidget.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AndroidWidget.Desktop;

internal enum SettingsPage { General, Connections, Mini, Actions, Hotkeys, Media, Diagnostics }

internal sealed partial class SettingsWindow : Window
{
    private static readonly string[] Presets = ["Performance", "Balanced", "Quality"];
    private readonly DesktopRuntime _runtime;
    private readonly DesktopSettingsStore _store;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Action _wireless;
    private readonly Action _history;
    private readonly Control[] _pages;
    private readonly ComboBox[] _slots;
    private readonly int[] _durations;
    private SettingsPage _page;
    private bool _syncing = true;

    internal SettingsWindow(DesktopRuntime runtime, Action wireless, Action history, SettingsPage page)
    {
        _runtime = runtime;
        _store = runtime.Settings;
        _wireless = wireless;
        _history = history;
        InitializeComponent();
        VersionText.Text = ProductVersion.Label;
        _pages = [GeneralPage, ConnectionsPage, MiniPage, ActionsPage, HotkeysPage, MediaPage, DiagnosticsPage];
        _slots = [MiniFirst, MiniSecond, MiniThird];
        _durations = new[] { 5, 10, 15, 30, 60, _store.Current.NotificationDurationSeconds }.Distinct().Order().ToArray();
        DurationCombo.ItemsSource = _durations.Select(x => $"{x} с").ToArray();
        PresetCombo.ItemsSource = new[] { "Быстрее", "Баланс", "Выше качество" };
        LowBattery.ItemsSource = Enumerable.Range(1, 9).Select(x => $"{x * 5}%").ToArray();
        HighBattery.ItemsSource = Enumerable.Range(10, 11).Select(x => $"{x * 5}%").ToArray();
        LowBattery.SelectionChanged += BatteryLevelChanged;
        HighBattery.SelectionChanged += BatteryLevelChanged;
        SetupShortcutSettings();
        foreach (var slot in _slots)
        {
            slot.ItemsSource = MiniAction.Options;
            slot.SelectionChanged += ActionChanged;
        }
        foreach (var toggle in new[] { AutoStartToggle, TopmostToggle, EcoToggle, NotificationsToggle,
                     ReconnectToggle, NotifyPhotosToggle, AutoImportToggle, ImportScreensToggle, GuideToggle,
                     BatteryToggle, HotkeysToggle })
            toggle.IsCheckedChanged += SettingChanged;
        SyncSettings();
        UpdateEventCount();
        // Keep the title and resize grip accessible on a small or scaled desktop.
        if (Screens.Primary is { } primary && primary.Scaling > 0 && primary.WorkingArea.Height > 0)
        {
            Width = Math.Max(MinWidth, Math.Min(Width, primary.WorkingArea.Width / primary.Scaling - 24));
            Height = Math.Max(MinHeight, Math.Min(Height, primary.WorkingArea.Height / primary.Scaling - 24));
        }
        UpdateLayoutMode(Width);
        SizeChanged += (_, e) => UpdateLayoutMode(e.NewSize.Width);
        Navigation.SelectedIndex = (int)page;
        Navigation.SelectionChanged += (_, _) => SelectPage();
        SelectPage();
        _runtime.StatusChanged += StatusChanged;
        _runtime.CompanionDeviceChanged += CompanionChanged;
        _store.Changed += SettingsChanged;
        _runtime.Notifications.Changed += NotificationsChanged;
        Closed += (_, _) =>
        {
            _runtime.StatusChanged -= StatusChanged;
            _runtime.CompanionDeviceChanged -= CompanionChanged;
            _store.Changed -= SettingsChanged;
            _runtime.Notifications.Changed -= NotificationsChanged;
            StopEditingShortcut();
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
    }

    private void UpdateLayoutMode(double width)
    {
        var compact = width < 696;
        if (Classes.Contains("compact") == compact) return;
        Classes.Set("compact", compact);
        Sidebar.Width = compact ? 68 : 204;
        Header.Margin = compact ? new Thickness(16, 0, 10, 0) : new Thickness(24, 0, 16, 0);
    }

    internal void Navigate(SettingsPage page)
    {
        if (!_lifetime.IsCancellationRequested)
            Navigation.SelectedIndex = (int)page;
    }

    private void SelectPage()
    {
        var selected = Navigation.SelectedIndex;
        if (selected < 0 || selected >= _pages.Length || _lifetime.IsCancellationRequested) return;
        StopEditingShortcut();
        _page = (SettingsPage)selected;
        for (var i = 0; i < _pages.Length; i++)
            _pages[i].IsVisible = selected == i;
        PageTitle.Text = Avalonia.Automation.AutomationProperties.GetName((Control)Navigation.SelectedItem!);
        Title = $"{PageTitle.Text} · Настройки Device Widget";
        ContentScroller.Offset = default;
        FeedbackPanel.IsVisible = false;
        RefreshButton.IsVisible = _page is SettingsPage.Connections or SettingsPage.Diagnostics;
        RenderCurrentPage();
        if (_page == SettingsPage.Diagnostics) _ = UpdateCacheAsync(clean: false);
    }

    private void SettingsChanged(object? sender, EventArgs e)
    {
        if (_lifetime.IsCancellationRequested) return;
        SyncSettings();
        RenderCurrentPage();
    }

    private void StatusChanged(object? sender, EventArgs e) => RenderCurrentPage();

    private void RenderCurrentPage()
    {
        if (_lifetime.IsCancellationRequested) return;
        SaveWarning.IsVisible = _store.SaveFailed;
        switch (_page)
        {
            case SettingsPage.Connections: RenderConnections(); break;
            case SettingsPage.Diagnostics: RenderAdb(); break;
            case SettingsPage.Mini: RenderMiniStatus(); break;
            case SettingsPage.Actions: RenderDrawerOptions(); break;
            case SettingsPage.Hotkeys: RenderShortcuts(); break;
        }
    }

    private void SyncSettings()
    {
        _syncing = true;
        try
        {
            var settings = _store.Current;
            Topmost = settings.Topmost;
            TopmostToggle.IsChecked = settings.Topmost;
            ThemeChoice.SelectedIndex = settings.Theme == "Light" ? 0 : 1;
            AutoStartToggle.IsChecked = settings.AutoStart;
            EcoToggle.IsChecked = settings.EcoMode;
            NotificationsToggle.IsChecked = settings.ShowNotifications;
            DurationCombo.SelectedIndex = Array.IndexOf(_durations, settings.NotificationDurationSeconds);
            DurationRow.IsEnabled = settings.ShowNotifications;
            ReconnectToggle.IsChecked = settings.ReconnectWifi;
            NotifyPhotosToggle.IsChecked = settings.NotifyNewPhotos;
            AutoImportToggle.IsChecked = settings.AutoImportPhotos;
            GuideToggle.IsChecked = settings.ShowScreenRecordingGuide;
            ImportScreensToggle.IsChecked = settings.ImportScreenshots;
            BatteryToggle.IsChecked = settings.BatteryAlerts;
            BatteryLevels.IsVisible = settings.BatteryAlerts;
            LowBattery.SelectedIndex = settings.LowBatteryPercent / 5 - 1;
            HighBattery.SelectedIndex = settings.HighBatteryPercent / 5 - 10;
            HotkeysToggle.IsChecked = settings.EnableHotkeys;
            var preset = Array.IndexOf(Presets, settings.ScrcpyPreset);
            PresetCombo.SelectedIndex = preset < 0 ? 1 : preset;
            SetFolder(ScreenshotFolderText, settings.ScreenshotFolder);
            SetFolder(RecordingFolderText, settings.RecordingFolder);
            SetFolder(PhotoFolderText, settings.PhotoImportFolder);
            var actions = MiniAction.Resolve(settings.MiniActions);
            for (var i = 0; i < _slots.Length; i++) _slots[i].SelectedItem = actions[i];
            RenderPreview(actions);
        }
        finally { _syncing = false; }

        static void SetFolder(SelectableTextBlock field, string path)
        {
            if (field.Text == path) return;
            field.Text = path;
            ToolTip.SetTip(field, path);
        }
    }

    private void NotificationsChanged(object? sender, DesktopNotificationChange e) =>
        Dispatcher.UIThread.Post(UpdateEventCount);

    private void UpdateEventCount()
    {
        if (_lifetime.IsCancellationRequested) return;
        var count = _runtime.Notifications.Snapshot().Count;
        EventCountBadge.IsVisible = count > 0;
        EventCount.Text = count.ToString();
    }

    private void Theme_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _lifetime.IsCancellationRequested || ThemeChoice.SelectedIndex < 0) return;
        var light = ThemeChoice.SelectedIndex == 0;
        _store.Update(current => current with { Theme = light ? "Light" : "Dark" });
        if (Application.Current is { } app)
            app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
    }

    private void SettingChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncing || _lifetime.IsCancellationRequested || sender is not ToggleSwitch toggle) return;
        if (toggle == AutoStartToggle)
        {
            FeedbackPanel.IsVisible = false;
            if (!_store.SetAutoStart(toggle.IsChecked == true, out var error))
            {
                SyncSettings();
                ShowFeedback(error ?? "Не удалось изменить автозапуск.");
            }
            return;
        }
        _store.Update(settings => settings with
        {
            Topmost = TopmostToggle.IsChecked == true,
            ShowNotifications = NotificationsToggle.IsChecked == true,
            EcoMode = EcoToggle.IsChecked == true,
            ReconnectWifi = ReconnectToggle.IsChecked == true,
            NotifyNewPhotos = NotifyPhotosToggle.IsChecked == true,
            AutoImportPhotos = AutoImportToggle.IsChecked == true,
            ImportScreenshots = ImportScreensToggle.IsChecked == true,
            BatteryAlerts = BatteryToggle.IsChecked == true,
            EnableHotkeys = HotkeysToggle.IsChecked == true,
            ShowScreenRecordingGuide = GuideToggle.IsChecked == true
        });
    }

    private void BatteryLevelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _lifetime.IsCancellationRequested || LowBattery.SelectedIndex < 0 ||
            HighBattery.SelectedIndex < 0) return;
        _store.Update(current => current with
        {
            LowBatteryPercent = (LowBattery.SelectedIndex + 1) * 5,
            HighBatteryPercent = (HighBattery.SelectedIndex + 10) * 5
        });
    }

    private void DurationCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var index = DurationCombo.SelectedIndex;
        if (_syncing || index < 0 || index >= _durations.Length) return;
        _store.Update(current => current with { NotificationDurationSeconds = _durations[index] });
    }

    private void PresetCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var index = PresetCombo.SelectedIndex;
        if (_syncing || index < 0 || index >= Presets.Length) return;
        _store.Update(current => current with { ScrcpyPreset = Presets[index] });
    }

    private void ActionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _lifetime.IsCancellationRequested || sender is not ComboBox { SelectedItem: MiniAction chosen } slot) return;
        var ids = _slots.Select(x => (x.SelectedItem as MiniAction)?.Id ?? "").ToArray();
        // Reusing a shortcut swaps it with the edited slot so the other action is not lost.
        if (chosen.Id.Length > 0)
        {
            var index = Array.IndexOf(_slots, slot);
            for (var i = 0; i < ids.Length; i++)
                if (i != index && ids[i] == chosen.Id)
                    ids[i] = MiniAction.Resolve(_store.Current.MiniActions)[index].Id;
        }
        _store.Update(current => current with { MiniActions = ids });
    }

    private void ResetActions_Click(object? sender, RoutedEventArgs e) =>
        _store.Update(current => current with { MiniActions = null });

    private string? _previewConfiguration;

    private void RenderPreview(MiniAction[] actions)
    {
        var key = string.Join('|', actions.Select(a => a.Id));
        if (key == _previewConfiguration) return;
        _previewConfiguration = key;
        MiniPreview.Children.Clear();
        var icons = new[] { SlotFirst, SlotSecond, SlotThird };
        for (var i = 0; i < actions.Length; i++)
        {
            var action = actions[i];
            icons[i].Child = Glyph(action.Id == "" ? "M6 12 H18" : action.Glyph, 18);
            icons[i].Opacity = action.Id == "" ? 0.5 : 1;
            ToolTip.SetTip(icons[i], $"Кнопка {i + 1}");
            if (action.Id == "") continue;
            var keycap = new Border { Classes = { "miniKey" }, Child = Glyph(action.Glyph, 16) };
            ToolTip.SetTip(keycap, action.Title);
            MiniPreview.Children.Add(keycap);
        }
    }

    private void RenderMiniStatus()
    {
        var device = _runtime.AdbError is null ? _runtime.Devices.FirstOrDefault(d => d.Authorized) : null;
        MiniPhone.Text = device?.Name ?? "Android";
        MiniLink.Text = device is null ? "Нет связи" : device.Wireless ? "Wi-Fi / ADB" : "USB / ADB";
        MiniCharge.Text = device?.BatteryPercent is { } battery ? $"{battery}%" : "—";
        MiniHint.Text = device is null ? "Предпросмотр" : device.StatusUnavailable ? "Нет данных" :
            device.Locked ? "Заблокирован" : !device.ScreenOn ? "Экран выключен" : "Готов к работе";
    }

    private static Viewbox Glyph(string geometry, int size) => new()
    {
        Width = size,
        Height = size,
        Child = new Canvas
        {
            Width = 24,
            Height = 24,
            Children = { new Avalonia.Controls.Shapes.Path { Classes = { "icon" }, Data = Geometry.Parse(geometry) } }
        }
    };

    private async void ScreenshotFolderButton_Click(object? sender, RoutedEventArgs e) =>
        await PickFolderAsync("Папка для скриншотов", (s, path) => s with { ScreenshotFolder = path });

    private async void RecordingFolderButton_Click(object? sender, RoutedEventArgs e) =>
        await PickFolderAsync("Папка для записей экрана", (s, path) => s with { RecordingFolder = path });

    private async void PhotoFolderButton_Click(object? sender, RoutedEventArgs e) =>
        await PickFolderAsync("Папка для фотографий с телефона", (s, path) => s with { PhotoImportFolder = path });

    private async Task PickFolderAsync(string title, Func<DesktopSettings, string, DesktopSettings> update)
    {
        try
        {
            FeedbackPanel.IsVisible = false;
            var path = await DesktopFolderPicker.PickAsync(StorageProvider, title);
            if (path is not null && !_lifetime.IsCancellationRequested)
                _store.Update(current => update(current, path));
        }
        catch (Exception ex) { if (!_lifetime.IsCancellationRequested) ShowFeedback(ex.Message); }
    }

    private void ShowFeedback(string message)
    {
        Feedback.Text = message;
        ToolTip.SetTip(Feedback, message);
        FeedbackPanel.IsVisible = true;
    }

    private void DismissFeedback_Click(object? sender, RoutedEventArgs e) => FeedbackPanel.IsVisible = false;

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }

    private void ResizeGrip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginResizeDrag(WindowEdge.SouthEast, e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.Tab && (e.KeyModifiers & ~KeyModifiers.Shift) == KeyModifiers.Control)
        {
            var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1;
            var index = (Navigation.SelectedIndex + step + _pages.Length) % _pages.Length;
            Navigation.SelectedIndex = index;
            if (Navigation.SelectedItem is ListBoxItem item) item.Focus(NavigationMethod.Tab);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            Close();
        }
    }

    private void History_Click(object? sender, RoutedEventArgs e) => _history();
    private void LicensesButton_Click(object? sender, RoutedEventArgs e) =>
        new LicensesWindow { Topmost = Topmost }.ShowDialog(this);

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();
}
