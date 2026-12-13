using System.Text.Json;

namespace AndroidWidget.Desktop;

internal sealed record DesktopNotificationItem(
    Guid Id,
    string Message,
    long PostedAtUnixMilliseconds,
    string? DeviceKey = null,
    string? DeviceName = null,
    string? Kind = null,
    bool IsError = false,
    Guid? OperationId = null);

internal sealed class DesktopNotificationState
{
    public int Version { get; set; }
    public List<DesktopNotificationItem> Items { get; set; } = [];
}

internal enum DesktopNotificationChangeKind
{
    Added,
    Read,
    Removed,
    Pruned,
    Cleared,
    SaveFailed
}

internal sealed record DesktopNotificationChange(DesktopNotificationChangeKind Kind, Guid? ItemId = null);

internal sealed class DesktopNotificationStore
{
    internal const int CurrentVersion = 3;
    private const int MaximumItems = 200;
    private const int MaximumMessageLength = 4096;
    private const long MinimumUnixMilliseconds = -62135596800000;
    private const long MaximumUnixMilliseconds = 253402300799999;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _path;
    private DesktopNotificationState _state;

    public DesktopNotificationStore(string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AndroidWidget");
        _path = Path.Combine(directory, "widget-notification-history.json");
        (_state, var migrated) = Load(_path);
        if (migrated)
            Persist();
    }

    public event EventHandler<DesktopNotificationChange>? Changed;
    public bool SaveFailed { get; private set; }

    public Guid? Add(string message, string? deviceKey = null, string? deviceName = null,
        string? kind = null, bool isError = false, Guid? operationId = null)
    {
        var normalized = NormalizeMessage(message);
        if (normalized is null)
            return null;
        var id = Guid.NewGuid();
        lock (_gate)
        {
            if (operationId.HasValue && _state.Items.Any(item => item.OperationId == operationId))
                return null;
            var previousItems = _state.Items.ToList();
            _state.Items.Insert(0, new DesktopNotificationItem(id, normalized,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), deviceKey, deviceName, kind, isError, operationId));
            if (_state.Items.Count > MaximumItems)
                _state.Items.RemoveRange(MaximumItems, _state.Items.Count - MaximumItems);
            if (!Persist())
            {
                _state.Items = previousItems;
                id = Guid.Empty;
            }
        }
        if (id == Guid.Empty)
        {
            Changed?.Invoke(this, new(DesktopNotificationChangeKind.SaveFailed));
            return null;
        }
        Changed?.Invoke(this, new DesktopNotificationChange(DesktopNotificationChangeKind.Added, id));
        return id;
    }

    public IReadOnlyList<DesktopNotificationItem> Snapshot()
    {
        lock (_gate)
            return _state.Items.ToArray();
    }

    public bool MarkRead(Guid id) => RemoveCore(id, DesktopNotificationChangeKind.Read);

    public bool Remove(Guid id) => RemoveCore(id, DesktopNotificationChangeKind.Removed);

    private bool RemoveCore(Guid id, DesktopNotificationChangeKind changeKind)
    {
        bool changed;
        lock (_gate)
        {
            var index = _state.Items.FindIndex(item => item.Id == id);
            changed = index >= 0;
            if (!changed)
                return false;
            var previous = _state.Items[index];
            _state.Items.RemoveAt(index);
            if (!Persist())
            {
                _state.Items.Insert(index, previous);
                return false;
            }
        }
        Changed?.Invoke(this, new DesktopNotificationChange(changeKind, id));
        return true;
    }

    public int Clear(IReadOnlySet<Guid>? ids = null)
    {
        int removed;
        lock (_gate)
        {
            removed = ids is null ? _state.Items.Count : _state.Items.Count(item => ids.Contains(item.Id));
            if (removed == 0)
                return 0;
            var previousItems = _state.Items;
            _state.Items = ids is null ? [] : previousItems.Where(item => !ids.Contains(item.Id)).ToList();
            if (!Persist())
            {
                _state.Items = previousItems;
                return 0;
            }
        }
        Changed?.Invoke(this, new DesktopNotificationChange(ids is null ? DesktopNotificationChangeKind.Cleared : DesktopNotificationChangeKind.Pruned));
        return removed;
    }

    private bool Persist()
    {
        string? temporaryPath = null;
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            temporaryPath = Path.Combine(directory, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_state, JsonOptions));
            File.Move(temporaryPath, _path, overwrite: true);
            temporaryPath = null;
            SaveFailed = false;
            return true;
        }
        catch
        {
            SaveFailed = true;
            // Mutations are committed only after the replacement file is safely written.
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                    // A stale temporary file is harmless and can be replaced on the next write.
                }
            }
        }
    }

    private static (DesktopNotificationState State, bool Migrated) Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return (CreateEmptyState(), false);
            var state = JsonSerializer.Deserialize<DesktopNotificationState>(File.ReadAllText(path)) ??
                        CreateEmptyState();
            var migrated = state.Version != CurrentVersion;
            var items = new List<DesktopNotificationItem>(MaximumItems);
            var ids = new HashSet<Guid>();
            foreach (var item in state.Items ?? [])
            {
                if (item is null ||
                    item.PostedAtUnixMilliseconds is < MinimumUnixMilliseconds or > MaximumUnixMilliseconds ||
                    NormalizeMessage(item.Message) is not { } message)
                {
                    migrated = true;
                    continue;
                }
                var id = item.Id;
                if (id == Guid.Empty || !ids.Add(id))
                {
                    do id = Guid.NewGuid();
                    while (!ids.Add(id));
                    migrated = true;
                }
                if (!string.Equals(message, item.Message, StringComparison.Ordinal))
                    migrated = true;
                items.Add(item with { Id = id, Message = message });
                if (items.Count == MaximumItems)
                {
                    if ((state.Items?.Count ?? 0) > MaximumItems)
                        migrated = true;
                    break;
                }
            }
            state.Version = CurrentVersion;
            state.Items = items;
            return (state, migrated);
        }
        catch
        {
            return (CreateEmptyState(), false);
        }
    }

    private static DesktopNotificationState CreateEmptyState() =>
        new() { Version = CurrentVersion };

    private static string? NormalizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;
        var normalized = message.Trim();
        return normalized.Length <= MaximumMessageLength ? normalized : normalized[..MaximumMessageLength];
    }
}
