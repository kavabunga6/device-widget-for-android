using AndroidWidget.CompanionHost;
using AndroidWidget.Core;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VisualExtensions = Avalonia.VisualExtensions;

namespace AndroidWidget.Desktop;

public sealed partial class MainWindow : Window
{
    private const double PhoneWindowWidth = 258;
    private const double PhoneWindowHeight = 392;
    private const double DrawerWidth = 326;
    private const double DrawerPopupVerticalMargin = 8;
    private const double NotificationWidth = 352;
    private const int MiniDragThreshold = 4;
    private readonly DesktopRuntime _runtime;
    private readonly PortableAdbService _adb;
    private readonly DesktopSettingsStore _settings;
    private readonly string _deviceKey;
    private CancellationTokenSource? _adbOperation;
    private readonly Dictionary<Guid, Border> _bubbleViews = [];
    private static readonly IBrush OnlineBrush = new SolidColorBrush(Color.FromRgb(45, 178, 126)).ToImmutable();
    private static readonly IBrush OfflineBrush = new SolidColorBrush(Color.FromRgb(224, 90, 99)).ToImmutable();
    private bool _closed;
    private long _statusUntil;
    private TransferQueueWindow? _transfersWindow;
    private RemoteFilesWindow? _fileWindow;
    private RecentPhotosWindow? _photosWindow;
    private ExchangeWindow? _exchangeWindow;
    private readonly List<NotificationBubble> _notificationBubbles = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _notificationTimers = [];
    private bool _recordingUiActive;
    private bool _drawerOpen;
    private bool _drawerOnLeft;
    private bool _miniMode;
    private string? _miniConfiguration;
    private readonly Dictionary<string, Button> _tiles;
    private string? _actionConfiguration;
    private bool _showLockOverlay;
    private bool _miniPointerDown;
    private bool _miniPointerDragged;
    private bool _restoringWindowState;
    private PixelPoint _miniPointerStart;
    private PixelPoint _miniWindowStart;
    private PixelPoint? _miniReturnPosition;
    private PortableAdbDevice? _activeDevice;
    private NotificationHistoryWindow? _notificationHistoryWindow;


    public MainWindow() : this(new DesktopRuntime(),
        new PortableAdbDevice("design", "Android", string.Empty, string.Empty, null, false, "device", true, false))
    {
    }

    internal MainWindow(DesktopRuntime runtime, PortableAdbDevice device)
    {
        _runtime = runtime;
        _adb = runtime.Adb;
        _settings = runtime.Settings;
        _deviceKey = device.Key;
        _activeDevice = device;
        InitializeComponent();
        _tiles = ActionTiles.Children.OfType<Button>().ToDictionary(tile => (string)tile.Tag!, StringComparer.Ordinal);
        ActionDrawerPopup.PlacementTarget = PhoneShell;
        NotificationPopup.PlacementTarget = PhoneShell;
        PhoneShell.AddHandler(ContextRequestedEvent, PhoneShell_ContextRequested,
            RoutingStrategies.Bubble, handledEventsToo: true);
        PositionChanged += (_, _) => UpdateActionDrawerLayoutIfOpen();
        SizeChanged += (_, _) => UpdateActionDrawerLayoutIfOpen();
        ScalingChanged += (_, _) => UpdateActionDrawerLayoutIfOpen();
        Screens.Changed += Screens_Changed;
        ApplySettings();
        UpdateEventsDot();
        UpdateCompanionBadge();
        _settings.Changed += Settings_Changed;
        ProductVersionText.Text = ProductVersion.ProductLabel;
        _runtime.NotificationReceived += HandleNotification;
        _runtime.Notifications.Changed += RuntimeNotifications_Changed;
        _runtime.EventPosted += EventPosted;
        _runtime.StatusChanged += RuntimeStatusChanged;
        Opened += (_, _) =>
        {
            ApplySelectedDevice();
        };
        Deactivated += (_, _) => ToggleDrawer(false);
        Closing += (_, _) => PersistWindowState();
        Closed += (_, _) =>
        {
            _closed = true;
            _adbOperation?.Cancel();
            _adbOperation = null;
            _notificationBubbles.Clear();
            _bubbleViews.Clear();
            foreach (var image in _bubbleImages.Values) image.Dispose();
            _bubbleImages.Clear();
            ExternalBubblePanel.Children.Clear();
            _settings.Changed -= Settings_Changed;
            _runtime.NotificationReceived -= HandleNotification;
            _runtime.Notifications.Changed -= RuntimeNotifications_Changed;
            _runtime.EventPosted -= EventPosted;
            _runtime.StatusChanged -= RuntimeStatusChanged;
            Screens.Changed -= Screens_Changed;
            _notificationHistoryWindow?.Close();
            ActionDrawerPopup.IsOpen = false;
            NotificationPopup.IsOpen = false;
            foreach (var timer in _notificationTimers.Values)
            {
                timer.Cancel();
                timer.Dispose();
            }
            _notificationTimers.Clear();
        };
    }

    private void Settings_Changed(object? sender, EventArgs e) => ApplySettings();

    private async Task RefreshAdbAsync()
    {
        await _runtime.RefreshAsync();
        if (_runtime.AdbError is not null)
            SetStatus($"ADB: {FriendlyToolError(_runtime.AdbError, "adb")}", true);
        if (_runtime.Devices.FirstOrDefault(device => device.Key == _deviceKey) is { } current)
            UpdateDevice(current);
    }

    private void ApplySelectedDevice() => ApplyDevice(_activeDevice);

    internal void UpdateDevice(PortableAdbDevice device)
    {
        if (_closed || device.Key != _deviceKey)
            return;
        if (!device.Authorized || _activeDevice?.Serial != device.Serial || _activeDevice.TransportId != device.TransportId)
            InvalidateTransport();
        _activeDevice = device;
        ApplySelectedDevice();
    }

    private void InvalidateTransport()
    {
        _adbOperation?.Cancel();
        _fileWindow?.Close();
        _photosWindow?.Close();
        _exchangeWindow?.Close();
        _transfersWindow?.CloseDestination();
    }

    internal void CloseForDisconnect() => Close();

    internal void CloseForExit() => Close();

    internal void PlaceInSlot(int index)
    {
        var screen = Screens.Primary;
        if (screen is null)
            return;
        var offset = (int)Math.Round(28 * screen.Scaling) * Math.Max(0, index);
        var width = (int)Math.Ceiling(PhoneWindowWidth * screen.Scaling);
        var height = (int)Math.Ceiling(PhoneWindowHeight * screen.Scaling);
        Position = new PixelPoint(
            Math.Max(screen.WorkingArea.X, screen.WorkingArea.Right - width - offset),
            Math.Max(screen.WorkingArea.Y, screen.WorkingArea.Bottom - height - offset));
    }

    internal bool RestoreSavedWindowState()
    {
        var state = _settings.GetDeviceWindowState(_deviceKey) ??
            _settings.GetDeviceWindowState(_activeDevice?.Serial ?? _deviceKey);
        if (state is null)
            return false;

        WindowStartupLocation = WindowStartupLocation.Manual;
        _restoringWindowState = true;
        try
        {
            SetMiniMode(state.IsMini);
            var fallbackWidth = state.IsMini ? 120 : PhoneWindowWidth;
            var fallbackHeight = state.IsMini ? 188 : PhoneWindowHeight;
            var width = ValidWindowDimension(state.Width, fallbackWidth);
            var height = ValidWindowDimension(state.Height, fallbackHeight);
            SetWindowSize(width, height);
            var restoredPosition = ClampToWorkingArea(new PixelPoint(state.Left, state.Top), width, height);
            Position = restoredPosition;
            _miniReturnPosition = state.MiniLeft is int miniLeft && state.MiniTop is int miniTop
                ? ClampToWorkingArea(new PixelPoint(miniLeft, miniTop), 120, 188)
                : state.IsMini
                    ? restoredPosition
                    : null;
            RenderNotifications();
        }
        finally
        {
            _restoringWindowState = false;
        }
        return true;
    }

    private void ApplyDevice(PortableAdbDevice? device)
    {
        if (device is null)
        {
            AndroidGlyph.IsVisible = true;
            LockedGlyph.IsVisible = AsleepGlyph.IsVisible = false;
            _showLockOverlay = false;
            UpdateLockOverlays();
            DeviceIconBorder.Classes.Set("idle", true);
            DeviceNameText.Text = "Устройство не найдено";
            ConnectionText.Text = "Подключите USB и разрешите отладку";
            BatteryText.Text = "—";
            BatteryPanel.IsVisible = false;
            DropHintText.Text = "Ожидаю Android по ADB";
            MiniDeviceNameText.Text = "Android";
            MiniConnectionText.Text = "ADB не подключён";
            MiniBatteryText.Text = "—";
            MiniDetailText.Text = "Ожидаю устройство";
            MiniStatusDot.Fill = new SolidColorBrush(Color.FromRgb(105, 115, 142));
            return;
        }

        DeviceNameText.Text = device.Name;
        // A locked display still allows operations over an authorised, connected transport.
        _showLockOverlay = !device.Authorized;
        UpdateLockOverlays();
        FullLockTitle.Text = device.AdbState == "unauthorized" ? "Требуется авторизация" : "Нет связи";
        FullLockHint.Text = device.StateLabel;
        MiniLockTitle.Text = device.AdbState == "unauthorized" ? "Разрешите ADB" : "Нет связи";
        DeviceIconBorder.Classes.Set("idle", !device.Authorized || device.Locked || !device.ScreenOn);
        LockedGlyph.IsVisible = device.Locked;
        AsleepGlyph.IsVisible = !device.Locked && !device.ScreenOn;
        AndroidGlyph.IsVisible = !device.Locked && device.ScreenOn;
        ConnectionText.Text = $"{(device.Wireless ? "Wi-Fi" : "USB")} / ADB" +
                              (string.IsNullOrWhiteSpace(device.AndroidVersion)
                                  ? string.Empty
                                  : $" · Android {device.AndroidVersion}");
        BatteryText.Text = device.BatteryPercent is int battery ? $"{battery}%" : "—";
        BatteryPanel.IsVisible = device.BatteryPercent is not null;
        BatteryFill.Width = Math.Clamp(device.BatteryPercent ?? 0, 0, 100) * 0.16;
        UpdateBatteryColor();
        DropHintText.Text = "Отправить файлы";
        MiniDeviceNameText.Text = device.Name;
        MiniConnectionText.Text = device.Wireless ? "Wi-Fi / ADB" : "USB / ADB";
        MiniBatteryText.Text = BatteryText.Text;
        if (Environment.TickCount64 >= _statusUntil)
            MiniDetailText.Text = !device.Authorized ? device.StateLabel
                : device.Locked ? "Телефон заблокирован"
                : !device.ScreenOn ? "Экран выключен"
                : "Готов к работе";
        SetRecordingUi(_adb.IsRecording(device.Key));
        RuntimeStatusChanged(null, EventArgs.Empty);
    }

    private void RuntimeStatusChanged(object? sender, EventArgs e)
    {
        if (_closed || _activeDevice is not { } device) return;
        var error = _runtime.AdbError is not null || !device.Authorized || device.StatusUnavailable;
        UpdateCompanionBadge();
        HealthDot.Fill = error ? OfflineBrush : OnlineBrush;
        MiniStatusDot.Fill = error ? OfflineBrush : OnlineBrush;
        if (_runtime.AdbError is not null)
        {
            InvalidateTransport();
            ConnectionText.Text = "ADB · данные устарели";
            MiniConnectionText.Text = "Нет связи с ADB";
        }
        if (_statusUntil > Environment.TickCount64) return;
        SetStatus(_runtime.AdbError is not null ? "ADB недоступен · откройте «Подключения»"
            : !device.Authorized || device.StatusUnavailable ? device.StateLabel
            : _recordingUiActive ? "Идёт запись экрана"
            : device.Locked ? "Телефон заблокирован"
            : !device.ScreenOn ? "Экран телефона выключен"
            : device.HasBothTransports ? $"USB и Wi-Fi · выбран {(device.Wireless ? "Wi-Fi" : "USB")}"
            : "Готов к работе", error, sticky: false);
    }

    private void ToggleDrawer(bool? open = null)
    {
        var shouldOpen = open ?? !_drawerOpen;
        if (shouldOpen == _drawerOpen)
            return;

        if (shouldOpen)
        {
            UpdateActionDrawerLayout();
            _drawerOpen = true;
            ActionDrawerPopup.IsOpen = true;
            RenderNotifications();
            return;
        }

        _drawerOpen = false;
        ActionDrawerPopup.IsOpen = false;
        RenderNotifications();
    }

    private bool UpdateActionDrawerHeight()
    {
        var targetTop = VisualExtensions.PointToScreen(PhoneShell, new Point(0, 0));
        var targetBottom = VisualExtensions.PointToScreen(PhoneShell,
            new Point(0, PhoneShell.Bounds.Height));
        var targetCenter = VisualExtensions.PointToScreen(PhoneShell,
            new Point(PhoneShell.Bounds.Width / 2, PhoneShell.Bounds.Height / 2));
        var screen = Screens.ScreenFromPoint(targetCenter) ??
                     Screens.ScreenFromPoint(targetBottom) ??
                     Screens.ScreenFromPoint(targetTop) ??
                     Screens.ScreenFromWindow(this) ??
                     Screens.Primary;
        if (screen is null)
        {
            ActionDrawer.MaxHeight = double.PositiveInfinity;
            return false;
        }

        var work = screen.WorkingArea;
        var anchorTop = Math.Clamp(targetTop.Y, work.Y, work.Bottom);
        var anchorBottom = Math.Clamp(targetBottom.Y, work.Y, work.Bottom);
        var availableDownPixels = Math.Max(0, work.Bottom - anchorTop);
        var availableUpPixels = Math.Max(0, anchorBottom - work.Y);
        var scale = Math.Max(0.1, screen.Scaling);
        var opensUp = availableUpPixels > availableDownPixels;
        var availablePixels = opensUp ? availableUpPixels : availableDownPixels;
        ActionDrawer.MaxHeight = Math.Max(1,
            Math.Floor(availablePixels / scale) - DrawerPopupVerticalMargin);
        return opensUp;
    }

    private void Screens_Changed(object? sender, EventArgs e) => UpdateActionDrawerLayoutIfOpen();

    private void UpdateActionDrawerLayoutIfOpen()
    {
        if (_drawerOpen) UpdateActionDrawerLayout();
        if (_notificationBubbles.Count > 0) RenderNotifications();
    }

    private void UpdateActionDrawerLayout()
    {
        _drawerOnLeft = ShouldOpenPopupOnLeft(DrawerWidth);
        var opensUp = UpdateActionDrawerHeight();
        ActionDrawerPopup.Placement = (_drawerOnLeft, opensUp) switch
        {
            (true, true) => PlacementMode.LeftEdgeAlignedBottom,
            (true, false) => PlacementMode.LeftEdgeAlignedTop,
            (false, true) => PlacementMode.RightEdgeAlignedBottom,
            _ => PlacementMode.RightEdgeAlignedTop
        };
    }

    private void DragHandle_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
            e.Handled = true;
        }
    }

    private void ResizeGrip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        BeginResizeDrag(WindowEdge.SouthEast, e);
        e.Handled = true;
    }

    private void PhoneShell_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsMiniButton(e.Source)) return;
        var point = e.GetCurrentPoint(this);
        if (_miniMode && point.Properties.IsLeftButtonPressed)
        {
            MiniContent_PointerPressed(MiniContent, e);
            return;
        }
        if (point.Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
            e.Handled = true;
        }
    }

    private void PhoneShell_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        Activate();
        if (_miniMode)
        {
            ToggleDrawer(false);
            MiniContent.ContextMenu?.Open(MiniContent);
        }
        else
            ToggleDrawer(true);
        e.Handled = true;
    }

    private void PhoneShell_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) || e.DataTransfer.Contains(DataFormat.Text)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void PhoneShell_Drop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        try
        {
            var files = e.DataTransfer.TryGetFiles()?.ToArray() ?? [];
            if (files.Length > 0)
            {
                try { QueuePaths(files.Select(file => file.TryGetLocalPath()).OfType<string>()); }
                finally { foreach (var file in files) file.Dispose(); }
            }
            else if (e.DataTransfer.TryGetText() is { } text && !string.IsNullOrWhiteSpace(text))
                OpenExchange(text);
        }
        catch (Exception) { SetStatus("Не удалось прочитать перетаскиваемые данные.", true); }
    }

    private void QueuePickedFiles(IReadOnlyList<IStorageFile> files, bool install)
    {
        try
        {
            if (_closed || files.Count == 0) return;
            var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
            QueuePaths(paths, install);
            if (paths.Length < files.Count) SetStatus("Для передачи нужны локальные файлы.", true);
        }
        finally
        {
            foreach (var file in files) file.Dispose();
        }
    }

    private void QueuePaths(IEnumerable<string> paths, bool? installApk = null)
    {
        if (SelectedAdbDevice() is not { } device)
            return;
        var accepted = 0;
        foreach (var path in paths.Where(path => File.Exists(path) || Directory.Exists(path)))
        {
            _runtime.Transfers.Enqueue(device, path, installApk);
            accepted++;
        }
        if (accepted > 0)
            SetStatus(accepted == 1 ? "Добавлено в очередь" : $"В очереди файлов: {accepted}");
    }

    private void EventPosted(object? sender, WidgetEvent item)
    {
        if (_closed || item.DeviceKey != _deviceKey) return;
        if (item.RecordingEnded) SetRecordingUi(_adb.IsRecording(_deviceKey));
        if (item.HistoryId is null) SetStatus("Не удалось сохранить событие виджета", true);
        else SetStatus(item.Message, item.Error);
        ShowBubble(item.Message, item.HistoryId, item.Path, item.ImportedScreenshot);
    }

    private void PhoneScreen_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ToggleDrawer();
            e.Handled = true;
        }
    }

    private static bool IsMiniButton(object? source) =>
        source is Visual visual && visual.GetSelfAndVisualAncestors().OfType<Button>().Any(b => b.Classes.Contains("favorite"));

    private void MiniContent_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsMiniButton(e.Source) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _miniPointerDown = true;
        _miniPointerDragged = false;
        _miniPointerStart = VisualExtensions.PointToScreen(this, e.GetPosition(this));
        _miniWindowStart = Position;
        e.Pointer.Capture(MiniContent);
        e.Handled = true;
    }

    private void MiniContent_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_miniPointerDown || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var current = VisualExtensions.PointToScreen(this, e.GetPosition(this));
        var deltaX = current.X - _miniPointerStart.X;
        var deltaY = current.Y - _miniPointerStart.Y;
        if (!_miniPointerDragged && Math.Abs(deltaX) < MiniDragThreshold && Math.Abs(deltaY) < MiniDragThreshold)
            return;
        _miniPointerDragged = true;
        Position = new PixelPoint(
            _miniWindowStart.X + deltaX,
            _miniWindowStart.Y + deltaY);
        e.Handled = true;
    }

    private void MiniContent_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_miniPointerDown)
            return;
        var openActions = !_miniPointerDragged && _miniMode;
        _miniPointerDown = false;
        _miniPointerDragged = false;
        e.Pointer.Capture(null);
        PersistWindowState();
        if (openActions)
        {
            Activate();
            ToggleDrawer();
        }
        e.Handled = true;
    }

    private void MiniModeButton_Click(object? sender, RoutedEventArgs e) => SetMiniMode(true);

    private void RestoreFromMiniMenu_Click(object? sender, RoutedEventArgs e) => SetMiniMode(false);

    private void OpenActionsFromMiniMenu_Click(object? sender, RoutedEventArgs e)
        => ToggleDrawer(true);

    private void SetMiniMode(bool mini)
    {
        if (mini == _miniMode)
            return;

        PixelPoint targetPosition;
        if (mini)
        {
            targetPosition = _miniReturnPosition ?? Position;
        }
        else
        {
            _miniReturnPosition = Position;
            targetPosition = GetExpansionPlacement(PhoneWindowWidth, PhoneWindowHeight).Position;
        }

        _miniMode = mini;
        _drawerOpen = false;
        ActionDrawerPopup.IsOpen = false;
        FullPhoneContent.IsVisible = !mini;
        MiniContent.IsVisible = mini;
        UpdateLockOverlays();
        RootLayout.Margin = mini ? new Thickness(0) : new Thickness(4);
        PhoneShell.Margin = mini ? new Thickness(3) : new Thickness(4);
        PhoneShell.CornerRadius = mini ? new CornerRadius(24) : new CornerRadius(39);
        PhoneShell.Width = mini ? 114 : 242;
        PhoneShell.Height = mini ? 182 : 376;
        SetWindowSize(mini ? 120 : PhoneWindowWidth, mini ? 188 : PhoneWindowHeight);
        Position = ClampToWorkingArea(
            targetPosition,
            mini ? 120 : PhoneWindowWidth,
            mini ? 188 : PhoneWindowHeight);
        RenderNotifications();
        Dispatcher.UIThread.Post(PersistWindowState, DispatcherPriority.Background);
    }

    private void UpdateLockOverlays()
    {
        FullLockOverlay.IsVisible = _showLockOverlay && !_miniMode;
        MiniLockOverlay.IsVisible = _showLockOverlay && _miniMode;
    }

    private void SetWindowSize(double width, double height)
    {
        MinWidth = 0;
        MinHeight = 0;
        MaxWidth = double.PositiveInfinity;
        MaxHeight = double.PositiveInfinity;
        Width = width;
        Height = height;
        MinWidth = Math.Max(96, width * 0.7);
        MinHeight = Math.Max(150, height * 0.7);
    }

    private void PersistWindowState()
    {
        if (_restoringWindowState || string.Equals(_deviceKey, "design", StringComparison.Ordinal))
            return;
        var fallbackWidth = _miniMode ? 120 : PhoneWindowWidth;
        var fallbackHeight = _miniMode ? 188 : PhoneWindowHeight;
        var width = ValidWindowDimension(Bounds.Width, fallbackWidth);
        var height = ValidWindowDimension(Bounds.Height, fallbackHeight);
        var miniPosition = _miniMode ? Position : _miniReturnPosition;
        _settings.SaveDeviceWindowState(_deviceKey, new DesktopDeviceWindowState(
            Position.X,
            Position.Y,
            width,
            height,
            _miniMode,
            miniPosition?.X,
            miniPosition?.Y));
    }

    private static double ValidWindowDimension(double value, double fallback) =>
        double.IsFinite(value) && value is >= 80 and <= 4096 ? value : fallback;

    private (PixelPoint Position, bool OpensLeft) GetExpansionPlacement(double targetWidth, double targetHeight)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
            return (Position, false);

        var work = screen.WorkingArea;
        var scale = screen.Scaling;
        var targetWidthPixels = (int)Math.Ceiling(targetWidth * scale);
        var targetHeightPixels = (int)Math.Ceiling(targetHeight * scale);
        var currentWidthPixels = (int)Math.Ceiling(Width * scale);
        var currentHeightPixels = (int)Math.Ceiling(Height * scale);
        var current = Position;

        var rightFits = current.X + targetWidthPixels <= work.Right;
        var leftX = current.X + currentWidthPixels - targetWidthPixels;
        var leftFits = leftX >= work.X;
        var roomRight = work.Right - current.X;
        var roomLeft = current.X + currentWidthPixels - work.X;
        var opensLeft = !rightFits && (leftFits || roomLeft > roomRight);
        var x = opensLeft ? leftX : current.X;

        var y = current.Y;
        if (y + targetHeightPixels > work.Bottom)
            y = current.Y + currentHeightPixels - targetHeightPixels;

        return (ClampToWorkingArea(new PixelPoint(x, y), targetWidth, targetHeight, screen), opensLeft);
    }

    private bool ShouldOpenPopupOnLeft(double popupWidth)
    {
        var topLeft = VisualExtensions.PointToScreen(PhoneShell, new Point(0, 0));
        var topRight = VisualExtensions.PointToScreen(PhoneShell, new Point(PhoneShell.Bounds.Width, 0));
        var center = VisualExtensions.PointToScreen(PhoneShell,
            new Point(PhoneShell.Bounds.Width / 2, PhoneShell.Bounds.Height / 2));
        var screen = Screens.ScreenFromPoint(center) ??
                     Screens.ScreenFromPoint(topLeft) ??
                     Screens.ScreenFromWindow(this) ??
                     Screens.Primary;
        if (screen is null)
            return false;

        var popupPixels = (int)Math.Ceiling(popupWidth * screen.Scaling);
        var roomRight = screen.WorkingArea.Right - Math.Max(topLeft.X, topRight.X);
        var roomLeft = Math.Min(topLeft.X, topRight.X) - screen.WorkingArea.X;
        return roomRight < popupPixels && roomLeft > roomRight;
    }

    private PixelPoint ClampToWorkingArea(PixelPoint position, double width, double height) =>
        ClampToWorkingArea(position, width, height, Screens.ScreenFromPoint(position) ?? Screens.ScreenFromWindow(this) ?? Screens.Primary);

    private static PixelPoint ClampToWorkingArea(
        PixelPoint position, double width, double height, Avalonia.Platform.Screen? screen)
    {
        if (screen is null)
            return position;

        var work = screen.WorkingArea;
        var widthPixels = (int)Math.Ceiling(width * screen.Scaling);
        var heightPixels = (int)Math.Ceiling(height * screen.Scaling);
        var maxX = Math.Max(work.X, work.Right - widthPixels);
        var maxY = Math.Max(work.Y, work.Bottom - heightPixels);
        return new PixelPoint(
            Math.Clamp(position.X, work.X, maxX),
            Math.Clamp(position.Y, work.Y, maxY));
    }

    private void SettingsButton_Click(object? sender, RoutedEventArgs e) => OpenSettings();

    internal void OpenSettings()
    {
        CloseTransientPopups();
        (Application.Current as App)?.ShowSettings();
    }

    private void Connections_Click(object? sender, RoutedEventArgs e)
    {
        CloseTransientPopups();
        (Application.Current as App)?.ShowSettings(SettingsPage.Connections);
    }

    private void RenderMiniActions()
    {
        var items = MiniAction.Resolve(_settings.Current.MiniActions);
        var configuration = string.Join('|', items.Select(item => item.Id));
        if (_miniConfiguration == configuration) return;
        _miniConfiguration = configuration;
        MiniActions.Children.Clear();
        foreach (var item in items.Where(i => i.Id.Length > 0))
        {
            var glyph = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(item.Glyph), Classes = { "favorite" } };
            var button = new Button
            {
                Classes = { "favorite" },
                Content = new Viewbox { Width = 16, Height = 16, Child = new Canvas { Width = 24, Height = 24, Children = { glyph } } }
            };
            AutomationProperties.SetName(button, item.Title);
            ToolTip.SetTip(button, item.Title);
            button.Click += (_, args) =>
            {
                args.Handled = true;
                switch (item.Id)
                {
                    case "capture": ScreenshotClipboardButton_Click(button, args); break;
                    case "send": SendFilesButton_Click(button, args); break;
                    case "screen": ScreenButton_Click(button, args); break;
                    case "events": NotificationsButton_Click(button, args); break;
                    case "photos": RecentPhotos_Click(button, args); break;
                    case "files": FilesButton_Click(button, args); break;
                    case "queue": TransfersButton_Click(button, args); break;
                    case "share": ClipboardButton_Click(button, args); break;
                }
            };
            MiniActions.Children.Add(button);
        }
        MiniActions.IsVisible = MiniActions.Children.Count > 0;
    }

    internal void RunShortcut(string id)
    {
        if (_closed || SelectedAdbDevice() is null || !IsEnabled) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        var args = new RoutedEventArgs(Button.ClickEvent);
        switch (id)
        {
            case "capture": ScreenshotClipboardButton_Click(this, args); break;
            case "screen": ScreenButton_Click(this, args); break;
            case "share":
                OpenExchange();
                _exchangeWindow?.PasteDraftFromClipboard();
                break;
            case "send": SendFilesButton_Click(this, args); break;
            case "files": FilesButton_Click(this, args); break;
        }
    }

    private void CustomizeDrawer_Click(object? sender, RoutedEventArgs e)
    {
        CloseTransientPopups();
        (Application.Current as App)?.ShowSettings(SettingsPage.Actions);
    }

    private void RenderActionTiles()
    {
        var visible = DrawerAction.Visible(_settings.Current, _recordingUiActive);
        var key = string.Join('|', visible);
        if (_actionConfiguration == key) return;
        _actionConfiguration = key;
        ActionTiles.Children.Clear();
        foreach (var id in visible)
            ActionTiles.Children.Add(_tiles[id]);
        UpdateActionDrawerLayoutIfOpen();
    }

    private void UpdateBatteryColor()
    {
        var settings = _settings.Current;
        var threshold = settings.BatteryAlerts ? settings.LowBatteryPercent : 15;
        BatteryFill.Classes.Set("low", _activeDevice?.BatteryPercent is { } level && level <= threshold);
    }

    private void ApplySettings()
    {
        UpdateBatteryColor();
        RenderActionTiles();
        RenderMiniActions();
        Topmost = _settings.Current.Topmost;
        PinButton.Classes.Set("active", Topmost);
        if (!_settings.Current.ShowNotifications) ClearBubbles();
        if (Application.Current is { } app)
            app.RequestedThemeVariant = _settings.Current.Theme == "Light"
                ? ThemeVariant.Light
                : ThemeVariant.Dark;
    }

    private void PinButton_Click(object? sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        _settings.Update(current => current with { Topmost = Topmost });
        SetStatus(Topmost ? "Виджет закреплён поверх окон" : "Режим «поверх окон» выключен");
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e)
    {
        CloseTransientPopups();
        PersistWindowState();
        ClearBubbles();
        Hide();
    }

    private void CloseTransientPopups()
    {
        // Avalonia popups are separate native windows. On macOS they can otherwise stay
        // above an owned dialog, so close them explicitly for consistent cross-platform z-order.
        _drawerOpen = false;
        ActionDrawerPopup.IsOpen = false;
        NotificationPopup.IsOpen = false;
    }

    private void CollapsePanel_Click(object? sender, RoutedEventArgs e) => ToggleDrawer(false);
    private async void RefreshButton_Click(object? sender, RoutedEventArgs e) => await RefreshAdbAsync();

    private void ScreenButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is not { } device)
            return;
        var result = _adb.StartScrcpy(device, preset: _settings.Current.ScrcpyPreset);
        SetStatus(result.IsSuccess ? "scrcpy запущен ✓" : FriendlyToolError(result.Message, "scrcpy"),
            !result.IsSuccess);
    }

    private async void RecordButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is not { } device)
            return;

        if (_recordingUiActive)
        {
            if (!_adb.IsRecording(device.Key))
            {
                SetRecordingUi(false);
                SetStatus("Запись уже завершена");
                return;
            }

            RecordButton.IsEnabled = false;
            SetStatus("Останавливаю запись…");
            var stopped = await _adb.StopRecordingAsync(device.Key);
            if (_closed) return;
            RecordButton.IsEnabled = true;
            if (!stopped.IsSuccess)
            {
                SetRecordingUi(_adb.IsRecording(device.Key));
                SetStatus(stopped.Message, true);
            }
            return;
        }

        if (_adb.IsRecording(device.Key))
        {
            SetRecordingUi(true);
            SetStatus("Запись уже идёт · нажмите «Остановить» для завершения");
            return;
        }

        string recordingPath;
        try { recordingPath = LocalMedia.CapturePath(_settings.Current.RecordingFolder, ".mkv"); }
        catch (Exception ex) { SetStatus($"Не удалось создать файл записи. {ex.Message}", true); return; }
        if (_settings.Current.ShowScreenRecordingGuide)
        {
            var reopenActions = _drawerOpen;
            CloseTransientPopups();
            var guide = new ScreenRecordingWindow(_settings, device.Name, recordingPath) { Topmost = Topmost };
            var confirmed = await guide.ShowDialog<bool?>(this);
            if (_closed || SelectedAdbDevice() is not { } current) return;
            device = current;
            if (reopenActions)
                ToggleDrawer(true);
            else
                RenderNotifications();
            if (confirmed != true)
            {
                SetStatus("Запись отменена");
                return;
            }
        }

        var result = _adb.StartScrcpy(device, recordingPath, _settings.Current.ScrcpyPreset);
        if (result.IsSuccess)
        {
            SetRecordingUi(true);
            _runtime.Publish(device.Key, device.Name, "Началась запись экрана", "Записи");
            if (!_runtime.Notifications.SaveFailed) SetStatus("Идёт запись · кнопка «Остановить» завершит и сохранит видео");
        }
        else
        {
            SetRecordingUi(false);
            SetStatus(result.Message, true);
        }
    }

    private void SetRecordingUi(bool active)
    {
        _recordingUiActive = active;
        RenderActionTiles();
        RecordButtonText.Text = active ? "Остановить" : "Запись";
        RecordStartIcon.IsVisible = !active;
        RecordStopIcon.IsVisible = active;
        RecordIconBorder.Background = new SolidColorBrush(active
            ? Color.FromRgb(221, 75, 67)
            : Color.FromRgb(195, 71, 85));
        ToolTip.SetTip(RecordButton, active
            ? "Остановить запись и сохранить MKV"
            : "Начать запись экрана в MKV");
    }

    private void FilesButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is not { } device)
            return;
        try
        {
            CloseTransientPopups();
            if (_fileWindow is not null) { RestoreWindow(_fileWindow); return; }
            var window = _fileWindow = new RemoteFilesWindow(_adb, device.Serial,
                settings: _settings, deviceKey: _deviceKey)
            { Topmost = Topmost };
            window.Closed += (_, _) => _fileWindow = null;
            window.Show(this);
            window.Activate();
        }
        catch (Exception ex)
        {
            SetStatus($"Не удалось открыть файлы телефона: {ex.Message}", true);
        }
    }

    private async void SendFilesButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is null)
            return;
        try
        {
            CloseTransientPopups();
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Отправить на Android",
                AllowMultiple = true
            });
            QueuePickedFiles(files, false);
        }
        catch (Exception ex)
        {
            SetStatus($"Не удалось выбрать файлы: {ex.Message}", true);
        }
    }

    private void TransfersButton_Click(object? sender, RoutedEventArgs e)
    {
        CloseTransientPopups();
        if (_transfersWindow is not null) { RestoreWindow(_transfersWindow); return; }
        var window = _transfersWindow = new TransferQueueWindow(_runtime, _deviceKey) { Topmost = Topmost };
        window.Closed += (_, _) => _transfersWindow = null;
        window.Show(this);
        window.Activate();
    }

    private static void RestoreWindow(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void RecentPhotos_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is not { } device) return;
        CloseTransientPopups();
        if (_photosWindow is not null) { RestoreWindow(_photosWindow); return; }
        var window = _photosWindow = new RecentPhotosWindow(_runtime, device) { Topmost = Topmost };
        window.Closed += (_, _) => _photosWindow = null;
        window.Show(this);
    }

    private void NotificationsButton_Click(object? sender, RoutedEventArgs e)
    {
        CloseTransientPopups();
        if (_notificationHistoryWindow is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var window = new NotificationHistoryWindow(_runtime.Notifications, _deviceKey)
        {
            Topmost = Topmost
        };
        _notificationHistoryWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_notificationHistoryWindow, window))
                _notificationHistoryWindow = null;
        };
        window.Show(this);
        window.Activate();
    }

    private async void ScreenshotButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is not { } device)
            return;
        string path;
        try { path = LocalMedia.CapturePath(_settings.Current.ScreenshotFolder, ".png"); }
        catch (Exception ex) { SetStatus($"Папка снимков недоступна. {ex.Message}", true); return; }
        await RunAdbOperationAsync(token => _adb.ScreenshotAsync(device.Serial, path, token), result =>
        {
            var message = result.IsSuccess ? $"Скриншот сохранён · {Path.GetFileName(result.Output)}" : result.Message;
            _runtime.Publish(device.Key, device.Name, message, "Снимки", !result.IsSuccess,
                result.IsSuccess ? result.Output : null);
        });
    }

    private async void ScreenshotClipboardButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is not { } device)
            return;
        var clipboard = GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            SetStatus("Системный буфер обмена недоступен", true);
            return;
        }

        _adbOperation?.Cancel();
        var current = _adbOperation = new CancellationTokenSource();
        try
        {
            SetStatus("Создаю скриншот…");
            var result = await _adb.ScreenshotBytesAsync(device.Serial, current.Token);
            if (_closed || current != _adbOperation) return;
            if (!result.Command.IsSuccess)
            {
                SetStatus(result.Command.Message, true);
                return;
            }
            if (!LocalMedia.IsCompletePng(result.Data))
            {
                SetStatus("Снимок получен не полностью. Попробуйте ещё раз.", true);
                return;
            }

            using var bitmap = await Task.Run(() => LocalMedia.DecodeImage(result.Data, thumbnail: false), current.Token);
            if (_closed || current != _adbOperation) return;
            await clipboard.SetBitmapAsync(bitmap);
            await clipboard.FlushAsync();
            if (!_closed && current == _adbOperation) SetStatus("Скриншот скопирован в буфер обмена ✓");
        }
        catch (OperationCanceledException)
        {
            if (!_closed && current == _adbOperation) SetStatus("Операция отменена");
        }
        catch (Exception ex)
        {
            if (current == _adbOperation) SetStatus($"Не удалось скопировать скриншот. {ex.Message}", true);
        }
        finally { ReleaseOperation(current); }
    }

    private async void InstallButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is null) return;
        CloseTransientPopups();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Установить APK",
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("Android package") { Patterns = ["*.apk"] }]
            });
            QueuePickedFiles(files, true);
        }
        catch (Exception ex) { SetStatus($"Не удалось выбрать APK. {ex.Message}", true); }
    }

    private void ShellButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is not { } device)
            return;
        var result = _adb.StartShell(device.Serial);
        SetStatus(result.IsSuccess ? "ADB shell открыт" : result.Message, !result.IsSuccess);
    }

    private void ClipboardButton_Click(object? sender, RoutedEventArgs e) => OpenExchange();

    private void OpenExchange(string? draft = null)
    {
        if (SelectedAdbDevice() is not { } device) return;
        CloseTransientPopups();
        if (_exchangeWindow is { } current)
        {
            current.SetDraft(draft);
            RestoreWindow(current);
            return;
        }
        try
        {
            var window = _exchangeWindow = new ExchangeWindow(_runtime, device, draft);
            window.Closed += (_, _) => _exchangeWindow = null;
            window.Show(this);
            window.Activate();
        }
        catch (Exception)
        {
            _exchangeWindow?.Close();
            _exchangeWindow = null;
            SetStatus("Не удалось открыть обмен с телефоном", true);
        }
    }

    private async void PowerButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is not { } device)
            return;
        await RunAdbOperationAsync(token => _adb.TogglePowerAsync(device.Serial, token),
            result => SetStatus(result.IsSuccess ? "Команда экрана отправлена ✓" : result.Message, !result.IsSuccess));
    }

    private void WirelessButton_Click(object? sender, RoutedEventArgs e)
    {
        CloseTransientPopups();
        (Application.Current as App)?.ShowWirelessAdb();
    }

    private void UpdateCompanionBadge()
    {
        var update = _runtime.AdbError is null && _activeDevice is { Authorized: true } &&
            _runtime.HasCompanionUpdate(_deviceKey);
        if (CompanionUpdateBadge.IsVisible == update) return;
        CompanionUpdateBadge.IsVisible = update;
        var hint = update ? $"Доступно обновление компаньона до {_runtime.Companion.Bundled?.Label}"
            : "Установить, обновить или подключить компаньон";
        ToolTip.SetTip(CompanionButton, hint);
        AutomationProperties.SetName(CompanionButton, update ? $"Компаньон. {hint}" : "Компаньон");
    }

    private void CompanionButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedAdbDevice() is not { } device)
            return;
        CloseTransientPopups();
        var window = new CompanionWindow(_runtime, device) { Topmost = Topmost };
        window.ShowDialog(this);
        window.Activate();
    }

    private PortableAdbDevice? SelectedAdbDevice(bool showError = true)
    {
        if (!_closed && _runtime.AdbError is null && _activeDevice is { Authorized: true } device)
            return device;
        if (showError)
            SetStatus("Сначала подключите и выберите Android-устройство", true);
        return null;
    }

    private async Task RunAdbOperationAsync(Func<CancellationToken, Task<PortableCommandResult>> operation,
        Action<PortableCommandResult> complete)
    {
        _adbOperation?.Cancel();
        var current = _adbOperation = new CancellationTokenSource();
        try
        {
            SetStatus("Выполняется…");
            var result = await operation(current.Token);
            if (!_closed && current == _adbOperation) complete(result);
        }
        catch (OperationCanceledException)
        {
            if (!_closed && current == _adbOperation) SetStatus("Операция отменена");
        }
        catch (Exception ex)
        {
            if (current == _adbOperation) SetStatus(ex.Message, true);
        }
        finally { ReleaseOperation(current); }
    }

    private void ReleaseOperation(CancellationTokenSource operation)
    {
        if (_adbOperation == operation) _adbOperation = null;
        operation.Dispose();
    }

    private void SetStatus(string message, bool error = false, bool sticky = true)
    {
        if (_closed) return;
        if (!sticky && StatusText.Text == message && !_miniMode && StatusText.Classes.Contains("problem") == error) return;
        if (sticky) _statusUntil = Environment.TickCount64 + (error ? 30_000 : 10_000);
        StatusText.Text = message;
        PanelStatusText.Text = message;
        StatusText.Classes.Set("problem", error);
        PanelStatusText.Classes.Set("problem", error);
        ToolTip.SetTip(StatusText, message);
        ToolTip.SetTip(PanelStatusText, message);
        if (_miniMode)
        {
            MiniDetailText.Text = sticky ? (error ? "Ошибка" : message) :
                _runtime.AdbError is not null || _activeDevice is not { Authorized: true } ? "Нет связи" :
                _activeDevice.StatusUnavailable ? "Нет данных" :
                _activeDevice.Locked ? "Заблокирован" :
                !_activeDevice.ScreenOn ? "Экран выключен" : "Готов к работе";
            ToolTip.SetTip(MiniDetailText, message);
        }
    }

    private void HandleNotification(object? sender, CompanionNotification received) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || _activeDevice is not { } device || !_runtime.BelongsTo(device, received.ClientTag)) return;
            ShowBubble($"{received.Notification.Title}: {received.Notification.Preview}".Trim(':', ' '), null, null);
        });

    private void ShowBubble(string message, Guid? historyItemId, string? path, bool importedScreenshot = false)
    {
        if (_closed || !IsVisible || !_settings.Current.ShowNotifications || string.IsNullOrWhiteSpace(message))
            return;
        var bubble = new NotificationBubble(Guid.NewGuid(), message, path, historyItemId, importedScreenshot);
        var timer = new CancellationTokenSource();
        _notificationTimers[bubble.Id] = timer;
        _notificationBubbles.Add(bubble);
        while (_notificationBubbles.Count > 5)
            RemoveNotification(_notificationBubbles[0].Id);
        RenderNotifications();
        _ = HideNotificationLaterAsync(bubble.Id, timer.Token);
    }

    private async Task HideNotificationLaterAsync(Guid id, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(_settings.Current.NotificationDurationSeconds), token);
            Dispatcher.UIThread.Post(() => RemoveNotification(id));
        }
        catch (OperationCanceledException) { }
    }

    private void RemoveNotification(Guid id)
    {
        if (_notificationTimers.Remove(id, out var timer))
        {
            timer.Cancel();
            timer.Dispose();
        }
        _notificationBubbles.RemoveAll(item => item.Id == id);
        RenderNotifications();
    }

    private void ClearBubbles()
    {
        foreach (var timer in _notificationTimers.Values)
        {
            timer.Cancel();
            timer.Dispose();
        }
        _notificationTimers.Clear();
        _notificationBubbles.Clear();
        RenderNotifications();
    }

    private void UpdateEventsDot() => NewEventsDot.IsVisible =
        _runtime.Notifications.Snapshot().Any(item => item.DeviceKey == _deviceKey);

    private void RuntimeNotifications_Changed(object? sender, DesktopNotificationChange change)
    {
        void ApplyChange()
        {
            if (_closed) return;
            UpdateEventsDot();
            if (change.Kind is DesktopNotificationChangeKind.Cleared or DesktopNotificationChangeKind.Pruned
                or DesktopNotificationChangeKind.Added)
            {
                var ids = _runtime.Notifications.Snapshot().Select(item => item.Id).ToHashSet();
                foreach (var bubble in _notificationBubbles.ToArray())
                    if (bubble.HistoryItemId is { } itemId && !ids.Contains(itemId)) RemoveNotification(bubble.Id);
                return;
            }
            if (change.ItemId is { } id &&
                change.Kind is DesktopNotificationChangeKind.Read or DesktopNotificationChangeKind.Removed)
                DismissWidgetNotification(id);
        }

        if (Dispatcher.UIThread.CheckAccess())
            ApplyChange();
        else
            Dispatcher.UIThread.Post(ApplyChange);
    }

    private void DismissWidgetNotification(Guid historyItemId)
    {
        var ids = _notificationBubbles.Where(item => item.HistoryItemId == historyItemId)
            .Select(item => item.Id).ToArray();
        foreach (var id in ids)
            RemoveNotification(id);
    }

    private void RenderNotifications()
    {
        if (_closed) return;
        foreach (var id in _bubbleViews.Keys.Where(id => _notificationBubbles.All(b => b.Id != id)).ToArray())
        {
            ExternalBubblePanel.Children.Remove(_bubbleViews[id]);
            _bubbleViews.Remove(id);
            if (_bubbleImages.Remove(id, out var image)) image.Dispose();
        }
        if (_notificationBubbles.Count == 0 || !IsVisible)
        {
            NotificationPopup.IsOpen = false;
            return;
        }
        var area = Screens.ScreenFromWindow(this);
        NotificationBubbleHost.MaxHeight = area is null ? 620 : Math.Max(140, area.WorkingArea.Height / area.Scaling - 24);
        var added = false;
        foreach (var bubble in _notificationBubbles)
        {
            if (_bubbleViews.ContainsKey(bubble.Id)) continue;
            var view = CreateBubble(bubble);
            _bubbleViews.Add(bubble.Id, view);
            ExternalBubblePanel.Children.Add(view);
            added = true;
        }

        var left = ShouldOpenPopupOnLeft(NotificationWidth);
        if (_drawerOpen)
        {
            var screen = Screens.ScreenFromWindow(this);
            var anchor = VisualExtensions.PointToScreen(PhoneShell,
                new Point(_drawerOnLeft ? PhoneShell.Bounds.Width : 0, 0));
            var space = screen is null ? 0 : _drawerOnLeft
                ? screen.WorkingArea.Right - anchor.X : anchor.X - screen.WorkingArea.X;
            if (screen is null || space < NotificationWidth * screen.Scaling)
            {
                // A popup flipped by the platform would cover the drawer controls.
                NotificationPopup.IsOpen = false;
                return;
            }
            left = !_drawerOnLeft;
        }
        NotificationPopup.Placement = left
            ? PlacementMode.LeftEdgeAlignedBottom
            : PlacementMode.RightEdgeAlignedBottom;
        NotificationPopup.IsOpen = true;
        if (added) Dispatcher.UIThread.Post(() =>
        {
            if (!_closed && NotificationPopup.IsOpen) BubbleScroll.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private Border CreateBubble(NotificationBubble bubble)
    {
        var messageButton = new Button
        {
            Padding = new Thickness(12, 9, 42, 9),
            MinHeight = bubble.Path is null ? 44 : 36,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Classes = { "bubbleMessage" },
            Content = new TextBlock
            {
                Text = bubble.Message,
                FontSize = 12.5,
                FontWeight = FontWeight.Medium,
                LineHeight = 17,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 4,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Classes = { "bubbleText" }
            },
            [AutomationProperties.NameProperty] = $"Прочитать уведомление: {bubble.Message}"
        };
        var closeButton = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 5, 0),
            CornerRadius = new CornerRadius(16),
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Classes = { "bubbleDismiss" },
            Content = new Canvas
            {
                Width = 14,
                Height = 14,
                Children =
                {
                    new Avalonia.Controls.Shapes.Path
                    {
                        Data = StreamGeometry.Parse("M 2,2 L 12,12 M 12,2 L 2,12"),
                        Classes = { "bubbleClose" },
                        StrokeThickness = 1.8,
                        StrokeLineCap = PenLineCap.Round
                    }
                }
            },
            [AutomationProperties.NameProperty] = $"Удалить уведомление: {bubble.Message}"
        };
        ToolTip.SetTip(messageButton, bubble.Message);
        ToolTip.SetTip(closeButton, "Удалить");
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };
        content.Children.Add(messageButton);
        if (bubble is { ImportedScreenshot: true, Path: { } screenshot })
            content.Children.Add(ScreenshotActions(bubble.Id, screenshot));
        else if (bubble.Path is { } path)
        {
            var reveal = new Button
            {
                Content = "Показать в папке",
                FontSize = 12,
                Classes = { "panelAction" },
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Margin = new Thickness(12, 0, 12, 10),
                MinHeight = 28,
                [Grid.RowProperty] = 1
            };
            reveal.Click += (_, _) =>
            {
                try { LocalMedia.Reveal(path); }
                catch (Exception ex) { SetStatus(ex.Message, true); }
            };
            content.Children.Add(reveal);
        }
        content.Children.Add(closeButton);
        var view = new Border
        {
            MinHeight = 46,
            CornerRadius = new CornerRadius(12, 12, 12, 4),
            Classes = { "bubble" },
            Child = content
        };

        messageButton.Click += (_, _) =>
        {
            if (bubble.HistoryItemId is { } historyItemId)
            {
                if (!_runtime.Notifications.MarkRead(historyItemId))
                    SetStatus("Не удалось сохранить прочтение", true);
            }
            else
            {
                RemoveNotification(bubble.Id);
            }
        };
        closeButton.Click += (_, e) =>
        {
            e.Handled = true;
            if (bubble.HistoryItemId is { } historyItemId)
            {
                if (!_runtime.Notifications.Remove(historyItemId))
                    SetStatus("Не удалось удалить событие", true);
            }
            else
            {
                RemoveNotification(bubble.Id);
            }
        };
        return view;
    }

    private static string FriendlyToolError(string message, string tool) =>
        message.Contains("No such file", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("cannot find", StringComparison.OrdinalIgnoreCase)
            ? $"{tool} не найден в PATH"
            : message;

    private sealed record NotificationBubble(
        Guid Id,
        string Message,
        string? Path,
        Guid? HistoryItemId,
        bool ImportedScreenshot);

}
