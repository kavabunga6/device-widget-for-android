using Avalonia.Input;
using Tmds.DBus.Protocol;

namespace AndroidWidget.Desktop;

internal sealed class LinuxHotkeys(Action<string> pressed, Action<string?> report) : IGlobalHotkeys
{
    private const string Portal = "org.freedesktop.portal.Desktop";
    private const string Desktop = "/org/freedesktop/portal/desktop";
    private const string Shortcuts = "org.freedesktop.portal.GlobalShortcuts";
    private const string Request = "org.freedesktop.portal.Request";
    private const string Session = "org.freedesktop.portal.Session";
    private const string Unavailable = "Глобальные сочетания недоступны. Нужен портал XDG GlobalShortcuts.";
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(10);

    private ShortcutBinding[] _bindings = [];
    private CancellationTokenSource? _stop;
    private Task _worker = Task.CompletedTask;
    private bool _disposed;

    public void Apply(IReadOnlyList<ShortcutBinding> bindings)
    {
        if (_disposed || _bindings.SequenceEqual(bindings)) return;
        _bindings = bindings.ToArray();
        Replace(_bindings);
        if (_bindings.Length == 0) report(null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Replace([]);
    }

    // Only one BindShortcuts call is allowed per session. Finish closing the old
    // request and session before asking the desktop for another set of shortcuts.
    private void Replace(ShortcutBinding[] bindings)
    {
        var previous = _worker;
        var retired = _stop;
        retired?.Cancel();
        var next = _stop = bindings.Length == 0 ? null : new CancellationTokenSource();
        _worker = Task.Run(async () =>
        {
            await previous;
            retired?.Dispose();
            if (next is null || next.IsCancellationRequested) return;
            try { await RunAsync(bindings, next.Token); }
            catch (Exception ex)
            {
                if (next.IsCancellationRequested) return;
                report(ex switch
                {
                    UnauthorizedAccessException or DBusErrorReplyException
                    { ErrorName: "org.freedesktop.DBus.Error.AccessDenied" or "org.freedesktop.portal.Error.NotAllowed" }
                        => "Доступ к сочетаниям не предоставлен. Включите их заново для повторной попытки.",
                    TimeoutException => "Нет ответа от портала Linux. Выключите и снова включите горячие клавиши.",
                    OperationCanceledException => "Сеанс сочетаний завершён системой. Включите горячие клавиши заново.",
                    _ => Unavailable
                });
            }
        });
    }

    private async Task RunAsync(ShortcutBinding[] bindings, CancellationToken stop)
    {
        using var bus = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException());
        await bus.ConnectAsync().AsTask().WaitAsync(CallLimit, stop);
        var version = await bus.CallMethodAsync(VersionQuery(bus),
            static (message, _) => message.GetBodyReader().ReadVariantValue().GetUInt32()).WaitAsync(CallLimit, stop);
        if (version == 0) throw new InvalidOperationException();

        using var owner = await bus.WatchNameOwnerAsync(Portal).WaitAsync(CallLimit, stop);
        var sender = owner.GetCurrentOwner() ?? throw new InvalidOperationException();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, owner.GetOwnerChangedCancellationToken(sender));
        var token = lifetime.Token;
        var client = (bus.UniqueName ?? throw new InvalidOperationException()).TrimStart(':').Replace('.', '_');
        var sessionToken = $"widget_{Guid.NewGuid():N}";
        var session = $"{Desktop}/session/{client}/{sessionToken}";
        using var closed = await bus.WatchSignalAsync(sender, session, Session, "Closed",
            (Notification signal) =>
            {
                if (signal.IsCompletion) return;
                try { lifetime.Cancel(); }
                catch (ObjectDisposedException) { }
            }, ObserverFlags.None, emitOnCapturedContext: false).AsTask().WaitAsync(CallLimit, token);

        var created = await RequestAsync("CreateSession");
        var handle = created["session_handle"];
        var actual = handle.Type == VariantValueType.String ? handle.GetString() : handle.GetObjectPathAsString();
        if (actual != session) throw new InvalidOperationException();
        try
        {
            var allowed = bindings.Select(binding => binding.Id).ToHashSet(StringComparer.Ordinal);
            var held = new HashSet<string>();
            var active = new HashSet<string>();
            var registered = false;
            var rule = new MatchRule { Type = MessageType.Signal, Sender = sender, Path = Desktop, Interface = Shortcuts };
            using var observer = await bus.AddMatchAsync(rule, ReadSignal, (Notification<ShortcutEvent> notification) =>
            {
                if (!notification.HasValue || token.IsCancellationRequested) return;
                var signal = notification.Value;
                if (signal.Session != session) return;
                lock (held)
                {
                    if (!registered || token.IsCancellationRequested) return;
                    if (signal.Bound is not null) UpdateBindings(signal.Bound);
                    else if (signal.Id is { } id && active.Contains(id))
                    {
                        if (!signal.Pressed) held.Remove(id);
                        else if (held.Add(id)) pressed(id);
                    }
                }
            }, emitOnCapturedContext: false, flags: ObserverFlags.None).AsTask().WaitAsync(CallLimit, token);

            // Older portals restore previously accepted bindings and may prompt
            // on every bind. Version 2 requires binding the new session.
            string[] bound = [];
            if (version == 1) bound = ReadBindings(await RequestAsync("ListShortcuts"));
            if (!allowed.SetEquals(bound)) bound = ReadBindings(await RequestAsync("BindShortcuts"));
            lock (held)
            {
                token.ThrowIfCancellationRequested();
                registered = true;
                UpdateBindings(bound);
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, token);

            void UpdateBindings(string[] ids)
            {
                active.Clear();
                active.UnionWith(ids.Where(allowed.Contains));
                held.IntersectWith(active);
                report(active.Count == allowed.Count ? null :
                    $"В Linux назначено {active.Count} из {allowed.Count} сочетаний. Проверьте системные настройки.");
            }
        }
        finally { await CloseAsync(bus, sender, session, Session); }

        async Task<Dictionary<string, VariantValue>> RequestAsync(string member)
        {
            var requestToken = $"widget_{Guid.NewGuid():N}";
            var path = $"{Desktop}/request/{client}/{requestToken}";
            var response = new TaskCompletionSource<Dictionary<string, VariantValue>>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Subscribe before making the call. A portal can reply before the method returns.
            using var watcher = await bus.WatchSignalAsync(sender, path, Request, "Response",
                static (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return (Code: reader.ReadUInt32(), Fields: reader.ReadDictionaryOfStringToVariantValue());
                },
                signal =>
                {
                    if (!signal.HasValue) response.TrySetException(new InvalidOperationException());
                    else if (signal.Value.Code == 0) response.TrySetResult(signal.Value.Fields);
                    else if (signal.Value.Code == 1) response.TrySetException(new UnauthorizedAccessException());
                    else response.TrySetException(new InvalidOperationException());
                }, ObserverFlags.EmitOnReaderFailed, emitOnCapturedContext: false).AsTask().WaitAsync(CallLimit, token);
            token.ThrowIfCancellationRequested();
            try
            {
                var message = RequestMessage(bus, sender, member, requestToken, sessionToken, session, bindings);
                var request = await bus.CallMethodAsync(message, static (reply, _) =>
                    reply.GetBodyReader().ReadObjectPathAsString()).WaitAsync(CallLimit, token);
                if (request != path) throw new InvalidOperationException();
                var limit = member == "BindShortcuts" ? TimeSpan.FromMinutes(3) : CallLimit;
                return await response.Task.WaitAsync(limit, token);
            }
            finally
            {
                if (!response.Task.IsCompleted) await CloseAsync(bus, sender, path, Request);
            }
        }
    }

    private static async Task CloseAsync(DBusConnection bus, string sender, string path, string type)
    {
        try
        {
            MessageBuffer message;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(sender, path, type, "Close");
                message = writer.CreateMessage();
            }
            await bus.CallMethodAsync(message).WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (Exception) { /* Closing the private bus connection also releases portal resources. */ }
    }

    private static MessageBuffer VersionQuery(DBusConnection bus)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Portal, Desktop, "org.freedesktop.DBus.Properties", "Get", "ss");
        writer.WriteString(Shortcuts);
        writer.WriteString("version");
        return writer.CreateMessage();
    }

    private static MessageBuffer RequestMessage(DBusConnection bus, string sender, string member,
        string requestToken, string sessionToken, string session, ShortcutBinding[] bindings)
    {
        var signature = member switch
        {
            "CreateSession" => "a{sv}",
            "ListShortcuts" => "oa{sv}",
            _ => "oa(sa{sv})sa{sv}"
        };
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(sender, Desktop, Shortcuts, member, signature);
        var options = new Dictionary<string, VariantValue> { ["handle_token"] = requestToken };
        if (member == "CreateSession") options["session_handle_token"] = sessionToken;
        else writer.WriteObjectPath(session);
        if (member == "BindShortcuts")
        {
            var items = writer.WriteArrayStart(DBusType.Struct);
            foreach (var binding in bindings)
            {
                writer.WriteStructureStart();
                writer.WriteString(binding.Id);
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["description"] = ShortcutBinding.TitleOf(binding.Id),
                    ["preferred_trigger"] = Trigger(binding)
                });
            }
            writer.WriteArrayEnd(items);
            writer.WriteString("");
        }
        writer.WriteDictionary(options);
        return writer.CreateMessage();
    }

    private static string Trigger(ShortcutBinding binding)
    {
        var key = binding.Key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)binding.Key - (int)Key.D0).ToString(),
            >= Key.A and <= Key.Z => binding.Key.ToString().ToLowerInvariant(),
            _ => binding.Key.ToString()
        };
        return (binding.Modifiers.HasFlag(KeyModifiers.Control) ? "CTRL+" : "") +
               (binding.Modifiers.HasFlag(KeyModifiers.Alt) ? "ALT+" : "") +
               (binding.Modifiers.HasFlag(KeyModifiers.Shift) ? "SHIFT+" : "") + key;
    }

    private static string[] ReadBindings(Dictionary<string, VariantValue> result)
    {
        var items = result["shortcuts"];
        var ids = new List<string>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items.GetItem(i);
            if (IsAssigned(item.GetItem(1).GetDictionary<string, VariantValue>()))
                ids.Add(item.GetItem(0).GetString());
        }
        return ids.ToArray();
    }

    private static bool IsAssigned(Dictionary<string, VariantValue> properties) =>
        !properties.TryGetValue("trigger_description", out var trigger) || !string.IsNullOrWhiteSpace(trigger.GetString());

    private readonly record struct ShortcutEvent(string Session, string? Id, bool Pressed, string[]? Bound);

    private static ShortcutEvent ReadSignal(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        var member = message.MemberAsString;
        if (member is "Activated" or "Deactivated")
            return new(reader.ReadObjectPathAsString(), reader.ReadString(), member == "Activated", null);
        if (member != "ShortcutsChanged") return default;
        var session = reader.ReadObjectPathAsString();
        var ids = new List<string>();
        var array = reader.ReadArrayStart(DBusType.Struct);
        while (reader.HasNext(array))
        {
            reader.AlignStruct();
            var id = reader.ReadString();
            if (IsAssigned(reader.ReadDictionaryOfStringToVariantValue())) ids.Add(id);
        }
        return new(session, null, false, ids.ToArray());
    }
}
