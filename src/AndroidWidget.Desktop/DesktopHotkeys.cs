using Avalonia.Input;
using Avalonia.Threading;

namespace AndroidWidget.Desktop;

internal sealed record ShortcutBinding(string Id, Key Key, KeyModifiers Modifiers)
{
    internal static readonly (string Id, string Title, Key Key)[] Commands =
    [
        ("show", "Показать виджеты", Key.F1),
        ("capture", "Скриншот в буфер", Key.F2),
        ("screen", "Трансляция экрана", Key.F3),
        ("share", "Текст из буфера на телефон", Key.F4),
        ("send", "Отправить файлы", Key.F5),
        ("files", "Файлы телефона", Key.F6)
    ];

    internal static string TitleOf(string id) => Commands.First(c => c.Id == id).Title;

    internal static bool IsValid(Key key, KeyModifiers modifiers)
    {
        if ((modifiers & ~(KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Control)) != 0) return false;
        if (key is >= Key.F1 and <= Key.F11) return modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Alt);
        return (key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9) &&
               modifiers.HasFlag(KeyModifiers.Control) && (modifiers & (KeyModifiers.Alt | KeyModifiers.Shift)) != 0;
    }

    private static readonly Dictionary<string, Key> Keys = Enum.GetValues<Key>().Distinct()
        .Where(key => IsValid(key, KeyModifiers.Control | KeyModifiers.Shift))
        .ToDictionary(KeyLabel, StringComparer.Ordinal);

    private static string KeyLabel(Key key) => key is >= Key.D0 and <= Key.D9
        ? ((int)key - (int)Key.D0).ToString() : key.ToString();

    public string Label =>
        (Modifiers.HasFlag(KeyModifiers.Control) ? "Ctrl+" : "") +
        (Modifiers.HasFlag(KeyModifiers.Alt) ? "Alt+" : "") +
        (Modifiers.HasFlag(KeyModifiers.Shift) ? "Shift+" : "") + KeyLabel(Key);

    internal static PortableAdbDevice? SelectPhone(IEnumerable<PortableAdbDevice> devices, string? target)
    {
        var matches = devices.Where(device => device.Authorized && (target is null || target == device.Key))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal static ShortcutBinding[] Resolve(DesktopSettings settings)
    {
        var seen = new HashSet<(Key, KeyModifiers)>();
        var result = new List<ShortcutBinding>();
        foreach (var (id, _, defaultKey) in Commands)
        {
            var key = defaultKey;
            var mods = KeyModifiers.Control | KeyModifiers.Shift;
            if (settings.Hotkeys?.TryGetValue(id, out var value) == true)
            {
                if (string.IsNullOrEmpty(value) || value.Length > 30) continue;
                var parts = value.Split('+');
                if (!Keys.TryGetValue(parts[^1], out key)) continue;
                mods = KeyModifiers.None;
                foreach (var part in parts[..^1])
                    mods |= part switch
                    {
                        "Ctrl" => KeyModifiers.Control,
                        "Alt" => KeyModifiers.Alt,
                        "Shift" => KeyModifiers.Shift,
                        _ => KeyModifiers.Meta
                    };
                if (!IsValid(key, mods)) continue;
            }
            if (seen.Add((key, mods))) result.Add(new(id, key, mods));
        }
        return result.ToArray();
    }
}

internal interface IGlobalHotkeys : IDisposable
{
    void Apply(IReadOnlyList<ShortcutBinding> bindings);
}

// This service is only created by the real desktop lifetime. Rendering documentation
// or editing a setting unrelated to shortcuts must not register global keys.
internal sealed class DesktopHotkeys : IDisposable
{
    private readonly DesktopSettingsStore _settings;
    private readonly Action<string> _invoke;
    private IGlobalHotkeys? _backend;
    private ShortcutBinding[] _active = [];
    private bool _editing;
    private bool _closed;
    private int _generation;

    public string? Status { get; private set; }
    public event EventHandler? StatusChanged;

    public DesktopHotkeys(DesktopSettingsStore settings, Action<string> invoke)
    {
        _settings = settings;
        _invoke = invoke;
        settings.Changed += Changed;
        Refresh();
    }

    public void SetEditing(bool editing)
    {
        if (_closed || editing == _editing) return;
        _editing = editing;
        if (!OperatingSystem.IsLinux()) Refresh();
    }

    private void Changed(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (_closed) return;
        var settings = _settings.Current;
        var bindings = settings.EnableHotkeys && (!_editing || OperatingSystem.IsLinux())
            ? ShortcutBinding.Resolve(settings) : [];
        if (_active.SequenceEqual(bindings)) return;
        _active = bindings;
        var generation = ++_generation;
        try
        {
            _backend ??= OperatingSystem.IsWindows() ? new WindowsHotkeys(Pressed, Report)
                : OperatingSystem.IsMacOS() ? new MacHotkeys(Pressed, Report)
                : OperatingSystem.IsLinux() ? new LinuxHotkeys(Pressed, Report) : null;
            if (_backend is null) Report("Глобальные сочетания недоступны на этой системе.");
            else _backend.Apply(bindings);
        }
        catch (Exception)
        {
            if (_generation == generation) Report("Не удалось зарегистрировать горячие клавиши в системе.");
        }
    }

    private void Pressed(string id)
    {
        var generation = Volatile.Read(ref _generation);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed && !_editing && _generation == generation && _active.Any(binding => binding.Id == id))
                _invoke(id);
        });
    }

    private void Report(string? message)
    {
        var generation = Volatile.Read(ref _generation);
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || generation != _generation || Status == message) return;
            Status = message;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _settings.Changed -= Changed;
        try { _backend?.Dispose(); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Shortcut cleanup: {ex.GetType().Name}"); }
        _backend = null;
    }
}
