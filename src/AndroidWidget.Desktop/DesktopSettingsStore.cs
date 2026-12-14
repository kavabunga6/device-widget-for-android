using System.Text.Json;

namespace AndroidWidget.Desktop;

internal sealed record DesktopSettings(
    string Theme,
    bool AutoStart,
    bool ShowNotifications,
    int NotificationDurationSeconds,
    string ScreenshotFolder,
    string RecordingFolder,
    string ScrcpyPreset,
    bool NotifyNewPhotos,
    bool AutoImportPhotos,
    string PhotoImportFolder,
    bool ShowScreenRecordingGuide,
    bool Topmost,
    Dictionary<string, DesktopDeviceWindowState>? DeviceWindows = null,
    bool EcoMode = false,
    bool ReconnectWifi = true,
    WirelessTarget[]? KnownWireless = null,
    Dictionary<string, bool>? PreferWifi = null,
    string[]? MiniActions = null,
    string? LastDeviceName = null,
    Dictionary<string, string[]>? FavoriteFolders = null,
    bool ImportScreenshots = false,
    bool BatteryAlerts = false,
    int LowBatteryPercent = 15,
    int HighBatteryPercent = 80,
    string[]? ActionOrder = null,
    string[]? HiddenActions = null,
    bool EnableHotkeys = false,
    Dictionary<string, string>? Hotkeys = null,
    string? HotkeyDevice = null,
    string? IncomingFilesFolder = null)
{
    public static DesktopSettings Default => new(
        "Dark",
        false,
        true,
        10,
        DefaultFolder(Environment.SpecialFolder.MyPictures, "Device Widget"),
        DefaultFolder(Environment.SpecialFolder.MyVideos, "Device Widget"),
        "Balanced",
        true,
        false,
        DefaultFolder(Environment.SpecialFolder.MyPictures, "Device Widget Imports"),
        true,
        true);

    private static string DefaultFolder(Environment.SpecialFolder folder, string child)
    {
        var root = Environment.GetFolderPath(folder);
        if (string.IsNullOrWhiteSpace(root))
            root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(root, child);
    }
}

internal sealed record DesktopDeviceWindowState(
    int Left,
    int Top,
    double Width,
    double Height,
    bool IsMini,
    int? MiniLeft = null,
    int? MiniTop = null);

internal sealed class DesktopSettingsStore
{
    private readonly string _path;

    public DesktopSettingsStore(string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AndroidWidget");
        _path = Path.Combine(directory, "desktop-settings.json");
        Current = Load(_path);
    }

    public DesktopSettings Current { get; private set; }
    public bool SaveFailed { get; private set; }
    public event EventHandler? Changed;

    public void Update(Func<DesktopSettings, DesktopSettings> update)
    {
        Current = update(Current);
        Persist();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public DesktopDeviceWindowState? GetDeviceWindowState(string serial)
    {
        if (Current.DeviceWindows is null)
            return null;
        return Current.DeviceWindows.GetValueOrDefault(serial);
    }

    public void SaveDeviceWindowState(string serial, DesktopDeviceWindowState state)
    {
        var states = Current.DeviceWindows is null
            ? new Dictionary<string, DesktopDeviceWindowState>(StringComparer.Ordinal)
            : new Dictionary<string, DesktopDeviceWindowState>(Current.DeviceWindows, StringComparer.Ordinal);
        if (states.TryGetValue(serial, out var existing) && existing == state)
            return;
        states[serial] = state;
        Current = Current with { DeviceWindows = states };
        Persist();
    }

    public void RememberDevice(string name)
    {
        if (Current.LastDeviceName == name) return;
        Current = Current with { LastDeviceName = name };
        Persist();
    }

    public void Remember(WirelessTarget target)
    {
        if (Current.KnownWireless?.FirstOrDefault() == target) return;
        Update(current => current with
        {
            KnownWireless = new[] { target }.Concat((current.KnownWireless ?? [])
                .Where(x => (target.DeviceKey is null || x.DeviceKey != target.DeviceKey) &&
                    (target.Endpoint.Length == 0 || x.Endpoint != target.Endpoint) &&
                    (target.Service is null || x.Service != target.Service)))
                .Take(10).ToArray()
        });
    }

    public void SetPreferredTransport(string deviceKey, bool wifi)
    {
        var preferences = new Dictionary<string, bool>(Current.PreferWifi ?? [], StringComparer.Ordinal)
        {
            [deviceKey] = wifi
        };
        Update(current => current with { PreferWifi = preferences });
    }

    private void Persist()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(Current, new JsonSerializerOptions
            {
                WriteIndented = true
            }));
            File.Move(temporary, _path, true);
            SaveFailed = false;
        }
        catch
        {
            // Settings still apply for the current session if persistence is unavailable.
            SaveFailed = true;
        }
    }

    public bool SetAutoStart(bool enabled, out string? error)
    {
        if (!DesktopAutoStart.TrySet(enabled, out error))
            return false;
        Update(current => current with { AutoStart = enabled });
        return true;
    }

    private static DesktopSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return DesktopSettings.Default;
            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<DesktopSettings>(json) ?? DesktopSettings.Default;
            using var document = JsonDocument.Parse(json);
            return settings with
            {
                ShowScreenRecordingGuide = !document.RootElement.TryGetProperty(nameof(DesktopSettings.ShowScreenRecordingGuide), out _) ||
                    settings.ShowScreenRecordingGuide,
                NotificationDurationSeconds = Math.Clamp(settings.NotificationDurationSeconds, 1, 120),
                LowBatteryPercent = settings.LowBatteryPercent is >= 5 and <= 45 && settings.LowBatteryPercent % 5 == 0
                    ? settings.LowBatteryPercent : 15,
                HighBatteryPercent = settings.HighBatteryPercent is >= 50 and <= 100 && settings.HighBatteryPercent % 5 == 0
                    ? settings.HighBatteryPercent : 80,
                KnownWireless = (settings.KnownWireless ?? []).Where(target => target is { Endpoint: not null } &&
                    (PortableAdbService.IsValidEndpoint(target.Endpoint) || (target.Endpoint == "" && !string.IsNullOrEmpty(target.Service))))
                    .Take(10).ToArray()
            };
        }
        catch
        {
            return DesktopSettings.Default;
        }
    }
}
