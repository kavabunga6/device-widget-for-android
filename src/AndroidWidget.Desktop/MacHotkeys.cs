using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Input;

namespace AndroidWidget.Desktop;

[SupportedOSPlatform("macos")]
internal sealed class MacHotkeys(Action<string> pressed, Action<string?> report) : IGlobalHotkeys
{
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const uint Suite = 0x44576774; // 'DWgt'
    private const int NotHandled = -9874;
    private static readonly byte[] Letters =
        [0, 11, 8, 2, 14, 3, 5, 4, 34, 38, 40, 37, 46, 45, 31, 35, 12, 15, 1, 17, 32, 9, 13, 7, 16, 6];
    private static readonly byte[] Digits = [29, 18, 19, 20, 21, 23, 22, 26, 28, 25];
    private static readonly byte[] Functions = [122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103];
    private readonly Dictionary<uint, (string Command, nint Reference)> _registrations = [];
    private readonly HashSet<uint> _held = [];
    private EventCallback? _callback;
    private nint _handler;
    private uint _next;

    public void Apply(IReadOnlyList<ShortcutBinding> bindings)
    {
        UnregisterAll();
        if (bindings.Count == 0)
        {
            Dispose();
            report(null);
            return;
        }
        var target = GetApplicationEventTarget();
        if (_handler == 0)
        {
            _callback = Handle;
            // 'keyb' events kEventHotKeyPressed and kEventHotKeyReleased.
            EventSpec[] types = [new(0x6B657962, 5), new(0x6B657962, 6)];
            if (InstallEventHandler(target, _callback, 2, types, 0, out _handler) != 0)
            {
                _handler = 0;
                report("Не удалось подключить сочетания macOS.");
                return;
            }
        }
        var failed = new List<string>();
        foreach (var binding in bindings)
        {
            var code = binding.Key switch
            {
                >= Key.A and <= Key.Z => Letters[(int)binding.Key - (int)Key.A],
                >= Key.D0 and <= Key.D9 => Digits[(int)binding.Key - (int)Key.D0],
                _ => Functions[(int)binding.Key - (int)Key.F1]
            };
            uint mods = 0;
            if (binding.Modifiers.HasFlag(KeyModifiers.Control)) mods |= 1U << 12;
            if (binding.Modifiers.HasFlag(KeyModifiers.Alt)) mods |= 1U << 11;
            if (binding.Modifiers.HasFlag(KeyModifiers.Shift)) mods |= 1U << 9;
            var id = ++_next;
            if (RegisterEventHotKey(code, mods, new EventSpec(Suite, id), target, 0, out var reference) == 0)
                _registrations[id] = (binding.Id, reference);
            else failed.Add(binding.Label);
        }
        report(failed.Count == 0 ? null : $"Заняты или недоступны в macOS — {string.Join(", ", failed)}.");
    }

    private int Handle(nint nextHandler, nint ev, nint data)
    {
        // Only handle the direct object ('----', 'hkid') for this app's registrations.
        if (GetEventParameter(ev, 0x2D2D2D2D, 0x686B6964, 0, 8, 0, out var id) != 0 ||
            id.Group != Suite || !_registrations.TryGetValue(id.Number, out var action)) return NotHandled;
        if (GetEventKind(ev) == 6) _held.Remove(id.Number);
        else if (_held.Add(id.Number)) pressed(action.Command);
        return 0;
    }

    private void UnregisterAll()
    {
        foreach (var registration in _registrations.Values) UnregisterEventHotKey(registration.Reference);
        _registrations.Clear();
        _held.Clear();
    }

    public void Dispose()
    {
        UnregisterAll();
        if (_handler != 0) RemoveEventHandler(_handler);
        _handler = 0;
        _callback = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct EventSpec(uint group, uint number)
    {
        public readonly uint Group = group;
        public readonly uint Number = number;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EventCallback(nint next, nint ev, nint data);
    [DllImport(Carbon)] private static extern nint GetApplicationEventTarget();
    [DllImport(Carbon)]
    private static extern int InstallEventHandler(nint target, EventCallback callback,
        uint count, [In] EventSpec[] types, nint data, out nint handler);
    [DllImport(Carbon)] private static extern int RemoveEventHandler(nint handler);
    [DllImport(Carbon)]
    private static extern int RegisterEventHotKey(uint keyCode, uint modifiers, EventSpec id,
        nint target, uint options, out nint reference);
    [DllImport(Carbon)] private static extern int UnregisterEventHotKey(nint reference);
    [DllImport(Carbon)]
    private static extern int GetEventParameter(nint ev, uint name, uint type, nint actualType,
        uint size, nint actualSize, out EventSpec result);
    [DllImport(Carbon)] private static extern uint GetEventKind(nint ev);
}
