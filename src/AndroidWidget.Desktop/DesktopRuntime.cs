using System.Diagnostics;
using AndroidWidget.CompanionHost;
using AndroidWidget.Protocol;
using Avalonia.Threading;

namespace AndroidWidget.Desktop;

internal sealed record WidgetEvent(string DeviceKey, string Message, Guid? HistoryId, string? Path,
    bool Error, bool RecordingEnded = false, bool ImportedScreenshot = false);

internal sealed partial class DesktopRuntime : IAsyncDisposable
{
    private DispatcherTimer? _timer;
    private readonly CancellationTokenSource _lifetime = new();
    private sealed record PhotoSession(CancellationTokenSource Source, string Serial, string? TransportId, Task Work);
    private readonly HashSet<string> _companionUpdates = new(StringComparer.Ordinal);
    private sealed record CompanionCheck(PortableAdbDevice Device, CancellationTokenSource Source, Task Work);
    private readonly List<CompanionCheck> _companionChecks = [];
    private readonly Dictionary<string, long> _reverseAttempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PhotoSession> _photoSessions = new(StringComparer.Ordinal);
    private readonly DesktopBatteryAlerts _battery = new();
    private DesktopSettings _previousSettings;
    private Task? _watch;
    private Task? _refresh;
    private Task? _reconnect;
    private Task? _startup;
    private long _nextRefresh;
    private long _nextPhotos;
    private long _nextDiscovery;
    private long _nextReconnect;
    private bool _discover = true;
    private int _dirty;
    private int _wirelessSessions;
    private int _retryIndex;
    private bool _stopping;

    public DesktopRuntime(string? dataRoot = null)
        : this(dataRoot, new PortableAdbService(), action => Dispatcher.UIThread.Post(action)) { }

    internal DesktopRuntime(string? dataRoot, PortableAdbService adb, Action<Action> post)
    {
        dataRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AndroidWidget");
        Settings = new DesktopSettingsStore(dataRoot);
        _previousSettings = Settings.Current;
        Notifications = new DesktopNotificationStore(dataRoot);
        Adb = adb;
        Companion = new DesktopCompanionInstaller(Adb);
        Photos = new DesktopPhotoMonitor(Adb);
        Transfers = new DesktopTransferQueue(Adb);
        var dataDirectory = Path.Combine(dataRoot, "companion-v1");
        Host = new CompanionHostService(new CompanionHostOptions(dataDirectory));
        Host.DeviceChanged += (_, state) => CompanionDeviceChanged?.Invoke(this, state);
        Host.NotificationReceived += (_, notification) => NotificationReceived?.Invoke(this, notification);
        Photos.PhotoDetected += (_, e) => Publish(e.Device.Key, e.Device.Name, e.Message,
            e.IsScreenshot ? "Снимки" : "Фото", e.IsError, e.LocalPath, notify: e.Notify,
            importedScreenshot: e.IsScreenshot && !e.IsError && e.LocalPath is not null);
        Transfers.Finished += (_, item) => post(() =>
            Publish(item.DeviceKey, item.DeviceName, $"{item.Name} · {item.Message}",
                item.IsApk ? "Приложения" : "Передачи", item.State == DesktopTransferState.Failed,
                item.State == DesktopTransferState.Completed && !item.IsApk ? item.LocalPath : null, item.Id));
        Adb.RecordingEnded += (_, e) => post(() =>
            Publish(e.Device.Key, e.Device.Name, e.Saved
                ? $"Видео сохранено · {Path.GetFileName(e.OutputPath)}" : e.Error!,
                "Записи", !e.Saved, e.Saved ? e.OutputPath : null, recordingEnded: true));
        Settings.Changed += SettingsChanged;
        Host.ShareRequested += ShareRequested;
    }

    public DesktopSettingsStore Settings { get; }
    public DesktopNotificationStore Notifications { get; }
    public PortableAdbService Adb { get; }
    public DesktopCompanionInstaller Companion { get; }
    public DesktopPhotoMonitor Photos { get; }
    public DesktopTransferQueue Transfers { get; }
    public CompanionHostService Host { get; }
    public IReadOnlyList<PortableAdbDevice> Devices { get; private set; } = [];
    public IReadOnlyList<PortableAdbDevice> Transports { get; private set; } = [];
    public string? HostError { get; private set; }
    public string? AdbError { get; private set; }
    public string? WirelessStatus { get; private set; }
    public string? LastDeviceName => Settings.Current.LastDeviceName;
    public DateTimeOffset? LastRefresh { get; private set; }
    public TimeSpan LastDuration { get; private set; }

    public event EventHandler<IReadOnlyList<PortableAdbDevice>>? DevicesChanged;
    public event EventHandler<CompanionDeviceState>? CompanionDeviceChanged;
    public event EventHandler<CompanionNotification>? NotificationReceived;
    public event EventHandler<WidgetEvent>? EventPosted;
    public event EventHandler? StatusChanged;

    public void Publish(string key, string name, string message, string kind, bool error = false,
        string? path = null, Guid? operationId = null, bool recordingEnded = false, bool notify = true,
        bool importedScreenshot = false)
    {
        var id = Notifications.Add(message, key, name, kind, error, operationId);
        if (!_stopping && (notify || Notifications.SaveFailed) && (id is not null || Notifications.SaveFailed))
            EventPosted?.Invoke(this, new(key, message, id, path, error, recordingEnded, importedScreenshot));
    }

    public Task StartAsync() => _startup ??= StartCoreAsync();

    private async Task StartCoreAsync()
    {
        try { await Host.StartAsync(_lifetime.Token); }
        catch (Exception ex) { HostError = ex.Message; }
        if (_stopping) return;
        _ = Task.Run(() => PreviewCache.Clean(expiredOnly: true));
        await RefreshAsync();
        if (_stopping) return;
        _watch = Task.Run(() => Adb.WatchDevicesAsync(() => Interlocked.Exchange(ref _dirty, 1),
            _lifetime.Token));
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    private void SettingsChanged(object? sender, EventArgs e)
    {
        var settings = Settings.Current;
        if (_previousSettings.EcoMode != settings.EcoMode)
            _nextRefresh = _nextPhotos = _nextDiscovery = _nextReconnect = 0;
        if (_previousSettings.BatteryAlerts != settings.BatteryAlerts ||
            _previousSettings.LowBatteryPercent != settings.LowBatteryPercent ||
            _previousSettings.HighBatteryPercent != settings.HighBatteryPercent)
            _battery.Clear();
        if (_previousSettings.NotifyNewPhotos != settings.NotifyNewPhotos ||
            _previousSettings.AutoImportPhotos != settings.AutoImportPhotos ||
            _previousSettings.PhotoImportFolder != settings.PhotoImportFolder ||
            _previousSettings.ImportScreenshots != settings.ImportScreenshots ||
            _previousSettings.ScreenshotFolder != settings.ScreenshotFolder)
        {
            foreach (var session in _photoSessions.Values) session.Source.Cancel();
            Photos.SettingsChanged(_previousSettings, settings);
            _nextPhotos = _nextRefresh = 0;
        }
        if (!settings.ReconnectWifi) _automaticConnection?.Cancel();
        else if (!_previousSettings.ReconnectWifi) _nextReconnect = 0;
        _previousSettings = settings;
    }

    private void Tick()
    {
        if (_stopping || _refresh is { IsCompleted: false }) return;
        var now = Environment.TickCount64;
        var changed = Interlocked.Exchange(ref _dirty, 0) != 0;
        _discover |= changed || now >= _nextDiscovery;
        if (_discover || now >= _nextRefresh)
            _refresh = RefreshCoreAsync();
        if (_wirelessSessions == 0 && Settings.Current.ReconnectWifi && now >= _nextReconnect &&
            _reconnect is not { IsCompleted: false } && AdbError is null)
        {
            _nextReconnect = now + (Settings.Current.EcoMode ? 120_000 : 45_000);
            var missing = (Settings.Current.KnownWireless ?? [])
                .Where(x => x.Service is not null && !Transports.Any(d => PortableAdbService.IsConnected(x, d) ||
                    (d.AdbState == "unauthorized" && PortableAdbService.Matches(x, d.Serial)))).ToArray();
            if (missing.Length > 0)
            {
                _retryIndex %= missing.Length;
                _reconnect = ReconnectAsync(missing[_retryIndex++]);
            }
        }
    }

    public async Task RefreshAsync()
    {
        if (_stopping) return;
        // A manual refresh after pairing must see a snapshot newer than the running poll.
        _discover = true;
        if (_refresh is { IsCompleted: false } current) await current;
        if (!_stopping && _discover) _refresh = RefreshCoreAsync();
        if (_refresh is not null) await _refresh;
    }

    private async Task RefreshCoreAsync()
    {
        var start = Stopwatch.GetTimestamp();
        var token = _lifetime.Token;
        var eco = Settings.Current.EcoMode;
        var discover = _discover || AdbError is not null;
        _discover = false;
        try
        {
            var next = Transports;
            if (discover)
            {
                var raw = await Adb.ListDevicesAsync(token);
                var described = await Adb.DescribeAsync(raw, token);
                next = PortableAdbService.Identify(described);
                _nextDiscovery = Environment.TickCount64 +
                    (Adb.Tracking ? (eco ? 180_000 : 60_000) : (eco ? 15_000 : 5_000));
            }
            token.ThrowIfCancellationRequested();
            var selected = next.GroupBy(d => d.Key).Select(group =>
            {
                var preferWifi = Settings.Current.PreferWifi?.GetValueOrDefault(group.Key) == true;
                return group.OrderByDescending(d => d.Authorized).ThenByDescending(d => d.Wireless == preferWifi).First();
            }).ToArray();
            var states = await Task.WhenAll(selected.Select(d =>
                Adb.ReadStatusAsync(d, CompanionStatus(d), token)));
            token.ThrowIfCancellationRequested();
            var previous = Devices;
            Transports = next;
            Devices = states;
            Transfers.SetRoutes(states);
            if (states.Any(d => d.StatusUnavailable))
                _nextDiscovery = Math.Min(_nextDiscovery, Environment.TickCount64 + (eco ? 15_000 : 5_000));
            if (states.FirstOrDefault(d => d.Authorized && !previous.Any(p => p.Authorized && p.Key == d.Key)) is { } last)
                Settings.RememberDevice(last.Name);
            var recovered = AdbError is not null;
            AdbError = null;
            LastRefresh = DateTimeOffset.Now;
            if (recovered || !previous.SequenceEqual(states))
                DevicesChanged?.Invoke(this, Devices);
            foreach (var old in _reverseAttempts.Keys.Where(key => !states.Any(d => d.Serial == key && d.Authorized)).ToArray())
                _reverseAttempts.Remove(old);
            foreach (var (key, session) in _photoSessions.Where(p => p.Value.Work.IsCompleted).ToArray())
            {
                _photoSessions.Remove(key);
                if (session.Source.IsCancellationRequested) _nextPhotos = 0;
                session.Source.Dispose();
                await session.Work;
            }
            foreach (var (key, session) in _photoSessions)
                if (!states.Any(d => d.Authorized && d.Key == key && d.Serial == session.Serial &&
                    d.TransportId == session.TransportId))
                    session.Source.Cancel();
            Photos.RetainDevices(states.Select(d => d.Key));
            _battery.ForgetInactive();
            var checkPhotos = Environment.TickCount64 >= _nextPhotos;
            if (checkPhotos) _nextPhotos = Environment.TickCount64 + (eco ? 60_000 : 15_000);
            _companionUpdates.RemoveWhere(key => !states.Any(d => d.Authorized && d.Key == key));
            for (var index = _companionChecks.Count - 1; index >= 0; index--)
            {
                var check = _companionChecks[index];
                if (check.Work.IsCompleted)
                {
                    _companionChecks.RemoveAt(index);
                    check.Source.Dispose();
                }
                else if (!states.Any(d => SameTransport(d, check.Device)))
                    check.Source.Cancel();
            }
            var reverse = new List<Task>();
            foreach (var device in states.Where(d => d.Authorized))
            {
                if (_battery.Observe(device, Settings.Current) is { } alert)
                    Publish(device.Key, device.Name, alert, "Заряд");
                var attached = !previous.Any(d => SameTransport(d, device));
                if (attached && Companion.Bundled is not null)
                {
                    var check = CancellationTokenSource.CreateLinkedTokenSource(token);
                    check.CancelAfter(TimeSpan.FromSeconds(5));
                    _companionChecks.Add(new CompanionCheck(device, check, CheckCompanionAsync(device, check.Token)));
                }
                if (attached || checkPhotos)
                {
                    if (!_photoSessions.ContainsKey(device.Key) && DesktopPhotoMonitor.Enabled(Settings.Current))
                    {
                        var scan = CancellationTokenSource.CreateLinkedTokenSource(token);
                        _photoSessions[device.Key] = new(scan, device.Serial, device.TransportId,
                            Photos.CheckAsync(device, Settings.Current, scan.Token));
                    }
                }
                if (HostError is null && PairingTag(device) is not null &&
                    !IsCompanionConnected(device) &&
                    Environment.TickCount64 >= _reverseAttempts.GetValueOrDefault(device.Serial))
                {
                    _reverseAttempts[device.Serial] = Environment.TickCount64 + 90_000;
                    reverse.Add(RestoreReverseAsync(device.Serial, token));
                }
            }
            await Task.WhenAll(reverse);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AdbError = ex.Message;
            Transfers.SetRoutes([]);
            foreach (var session in _photoSessions.Values) session.Source.Cancel();
            _nextDiscovery = Environment.TickCount64 + (eco ? 15_000 : 5_000);
        }
        finally
        {
            LastDuration = Stopwatch.GetElapsedTime(start);
            _nextRefresh = Environment.TickCount64 + (eco ? 15_000 : 5_000);
            if (!_stopping) StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool SameTransport(PortableAdbDevice current, PortableAdbDevice expected) =>
        current.Authorized && current.Key == expected.Key && current.Serial == expected.Serial &&
        current.TransportId == expected.TransportId;

    public bool HasCompanionUpdate(string key) => _companionUpdates.Contains(key);

    public void ReportCompanionStatus(string key, CompanionPackageStatus package)
    {
        // A fresh reading in the dialog supersedes any pending one from device discovery.
        foreach (var check in _companionChecks.Where(check => check.Device.Key == key))
            check.Source.Cancel();
        SetCompanionUpdate(key, package);
    }

    private void SetCompanionUpdate(string key, CompanionPackageStatus package)
    {
        if (_stopping || !Devices.Any(d => d.Key == key && d.Authorized)) return;
        var changed = package.State == DesktopCompanionState.UpdateAvailable
            ? _companionUpdates.Add(key) : _companionUpdates.Remove(key);
        if (changed) StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    // Never block discovery, card rendering or subsequent refreshes on a package query.
    private async Task CheckCompanionAsync(PortableAdbDevice device, CancellationToken token)
    {
        try
        {
            var package = await Companion.GetStateAsync(device.Serial, token);
            if (!token.IsCancellationRequested && Devices.Any(d => SameTransport(d, device)))
                SetCompanionUpdate(device.Key, package);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Trace.WriteLine($"Companion version: {ex.GetType().Name}"); }
    }

    private async Task RestoreReverseAsync(string serial, CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        attempt.CancelAfter(TimeSpan.FromSeconds(6));
        try { await Companion.PrepareReverseAsync(serial, ProtocolConstants.DefaultPort, attempt.Token); }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        catch (Exception ex) { Trace.WriteLine($"ADB reverse: {ex.GetType().Name}"); }
    }

    public bool BelongsTo(PortableAdbDevice device, string? tag) => !string.IsNullOrEmpty(tag) &&
        (tag == device.Key || tag == device.Serial || tag == device.HardwareSerial ||
         Transports.Any(t => t.Key == device.Key && t.Serial == tag));

    public string? PairingTag(PortableAdbDevice device) =>
        new[] { device.Key, device.Serial, device.HardwareSerial }.OfType<string>()
            .Concat(Transports.Where(d => d.Key == device.Key).Select(d => d.Serial))
            .FirstOrDefault(Host.HasPairingForClient);

    public bool IsCompanionConnected(PortableAdbDevice device) =>
        Host.Devices.Any(d => d.IsConnected && BelongsTo(device, d.ClientTag));

    private DeviceStatusMessage? CompanionStatus(PortableAdbDevice device) =>
        Host.Devices.FirstOrDefault(d => d.IsConnected && BelongsTo(device, d.ClientTag) &&
            d.StatusUpdatedAt is { } updated && DateTimeOffset.UtcNow - updated < TimeSpan.FromSeconds(35))?.Status;

    private CancellationTokenSource? _automaticConnection;
    public void SetWirelessDialog(bool opened)
    {
        _wirelessSessions = Math.Max(0, _wirelessSessions + (opened ? 1 : -1));
        if (opened) _automaticConnection?.Cancel();
    }

    public void ForgetWireless(WirelessTarget target)
    {
        _automaticConnection?.Cancel();
        WirelessStatus = null;
        Settings.Update(s => s with { KnownWireless = (s.KnownWireless ?? []).Where(x => x != target).ToArray() });
    }

    public async Task<WirelessResult> AcceptWirelessAsync(WirelessResult result, CancellationToken token = default)
    {
        if (!result.Connected || result.Target is not { } target || _stopping) return result;
        token.ThrowIfCancellationRequested();
        await RefreshAsync().WaitAsync(token);
        token.ThrowIfCancellationRequested();
        var device = Transports.FirstOrDefault(d => d.Authorized && d.Wireless &&
            (target.Serial is null ? PortableAdbService.Matches(target, d.Serial) : d.Serial == target.Serial));
        if (_stopping || AdbError is not null || device is null)
            return result with { Connected = false, Message = "Устройство пока не появилось в списке ADB. Повторите подключение." };
        if (target.DeviceKey is not null && device.Key != target.DeviceKey)
            return new(false, "По этому адресу найден другой телефон. Откройте Wi-Fi ADB для нового подключения.");
        Settings.Remember(target with { DeviceName = device.Name, DeviceKey = device.Key });
        return result;
    }

    private async Task ReconnectAsync(WirelessTarget target)
    {
        using var auto = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        auto.CancelAfter(TimeSpan.FromSeconds(35));
        _automaticConnection = auto;
        try
        {
            WirelessStatus = "Восстанавливаю Wi-Fi…";
            var result = await Adb.ConnectAsync(target, auto.Token, rediscover: true);
            auto.Token.ThrowIfCancellationRequested();
            WirelessStatus = (await AcceptWirelessAsync(result, auto.Token)).Message;
        }
        catch (OperationCanceledException) { WirelessStatus = null; }
        catch (Exception ex) { WirelessStatus = ex.Message; }
        finally
        {
            _automaticConnection = null;
            if (!_stopping) StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_stopping) return;
        _stopping = true;
        _timer?.Stop();
        Settings.Changed -= SettingsChanged;
        _lifetime.Cancel();
        StopExchange();
        var stop = Adb.StopRecordingsAsync();
        var drain = Transfers.DisposeAsync().AsTask();
        try
        {
            var operations = new[] { _startup, _refresh, _watch, _reconnect, stop, drain }
                .OfType<Task>().Concat(_photoSessions.Values.Select(session => session.Work))
                .Concat(_companionChecks.Select(check => check.Work)).ToList();
            try { await Task.WhenAll(operations); }
            catch (OperationCanceledException) { }
        }
        finally
        {
            foreach (var session in _photoSessions.Values) session.Source.Dispose();
            _photoSessions.Clear();
            foreach (var check in _companionChecks) check.Source.Dispose();
            _companionChecks.Clear();
            await Host.DisposeAsync();
            _lifetime.Dispose();
        }
    }
}
