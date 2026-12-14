using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Input;

namespace AndroidWidget.Desktop;

// A message-only window has no surface or taskbar entry. No keyboard hook, timer,
// foreground polling, or hidden widget instance is needed when all cards are closed.
[SupportedOSPlatform("windows")]
internal sealed class WindowsHotkeys(Action<string> pressed, Action<string?> report) : IGlobalHotkeys
{
    private const uint HotkeyMessage = 0x0312;
    private const uint NoRepeat = 0x4000;
    private readonly Dictionary<int, string> _commands = [];
    private WindowCallback? _callback;
    private nint _handle;
    private int _nextId;

    public void Apply(IReadOnlyList<ShortcutBinding> bindings)
    {
        UnregisterAll();
        if (bindings.Count == 0)
        {
            Dispose();
            report(null);
            return;
        }
        if (_handle == 0)
        {
            _callback = WindowMessage;
            _handle = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0);
            if (_handle == 0 || !SetWindowSubclass(_handle, _callback, 1, 0))
            {
                Dispose();
                report("Windows не удалось подключить горячие клавиши.");
                return;
            }
        }
        var failed = new List<string>();
        foreach (var binding in bindings)
        {
            var key = binding.Key;
            var vk = key switch
            {
                >= Key.A and <= Key.Z => 0x41 + ((int)key - (int)Key.A),
                >= Key.D0 and <= Key.D9 => 0x30 + ((int)key - (int)Key.D0),
                >= Key.F1 and <= Key.F11 => 0x70 + ((int)key - (int)Key.F1),
                _ => 0
            };
            var modifiers = NoRepeat;
            if (binding.Modifiers.HasFlag(KeyModifiers.Alt)) modifiers |= 1;
            if (binding.Modifiers.HasFlag(KeyModifiers.Control)) modifiers |= 2;
            if (binding.Modifiers.HasFlag(KeyModifiers.Shift)) modifiers |= 4;
            _nextId = _nextId % 0xBFFF + 1;
            if (vk != 0 && RegisterHotKey(_handle, _nextId, modifiers, (uint)vk))
                _commands.Add(_nextId, binding.Id);
            else failed.Add(binding.Label);
        }
        report(failed.Count == 0 ? null : $"Заняты или недоступны в Windows — {string.Join(", ", failed)}.");
    }

    private nint WindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == HotkeyMessage && _commands.TryGetValue((int)wParam, out var command))
        {
            pressed(command);
            return 0;
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void UnregisterAll()
    {
        foreach (var id in _commands.Keys) UnregisterHotKey(_handle, id);
        _commands.Clear();
    }

    public void Dispose()
    {
        if (_handle == 0) return;
        UnregisterAll();
        if (_callback is not null) RemoveWindowSubclass(_handle, _callback, 1);
        DestroyWindow(_handle);
        _handle = 0;
        _callback = null;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowCallback(nint hwnd, uint msg, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("comctl32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetWindowSubclass(nint hwnd, WindowCallback callback, nuint id, nuint data);
    [DllImport("comctl32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool RemoveWindowSubclass(nint hwnd, WindowCallback callback, nuint id);
    [DllImport("comctl32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam);
}
