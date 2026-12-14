using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;

namespace AndroidWidget.Desktop;

internal sealed partial class SettingsWindow
{
    private sealed record ShortcutPhone(string? Id, string Title)
    {
        public override string ToString() => Title;
    }

    private readonly Dictionary<string, Button> _shortcutKeys = [];
    private ShortcutPhone[] _phoneChoices = [];
    private DesktopHotkeys? _hotkeys;
    private string? _editingKey;
    private bool _changingTarget;

    private void SetupShortcutSettings()
    {
        _hotkeys = (Application.Current as App)?.Hotkeys;
        if (_hotkeys is not null) _hotkeys.StatusChanged += ShortcutRegistrationChanged;
        Closed += (_, _) =>
        {
            if (_hotkeys is not null) _hotkeys.StatusChanged -= ShortcutRegistrationChanged;
        };
        if (OperatingSystem.IsLinux())
            HotkeysHint.Text = "Здесь показаны рекомендуемые клавиши. В Linux выберите и подтвердите сочетания в системном диалоге.";
        foreach (var (id, title, _) in ShortcutBinding.Commands)
        {
            if (_shortcutKeys.Count != 0) KeyBindingsPanel.Children.Add(Rule());
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 10,
                Margin = new Thickness(0, 7)
            };
            var key = new Button
            {
                Width = 160,
                Classes = { "panelAction" },
                [Grid.ColumnProperty] = 1,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            key.Click += (_, _) =>
            {
                var old = _editingKey;
                StopEditingShortcut();
                if (old == id) return;
                _editingKey = id;
                key.Focus();
                _hotkeys?.SetEditing(true);
                key.Classes.Add("soft");
                key.Content = "Новое сочетание";
                FeedbackPanel.IsVisible = false;
            };
            key.LostFocus += (_, _) =>
            {
                if (_editingKey == id) StopEditingShortcut();
            };
            _shortcutKeys.Add(id, key);
            row.Children.Add(new TextBlock
            {
                Text = title,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
            row.Children.Add(key);
            KeyBindingsPanel.Children.Add(row);
        }
        AddHandler(KeyDownEvent, CaptureShortcut, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => StopEditingShortcut();
    }

    private void CaptureShortcut(object? sender, KeyEventArgs e)
    {
        if (_editingKey is not { } id) return;
        if (e.Key == Key.Tab)
        {
            StopEditingShortcut();
            return;
        }
        e.Handled = true;
        if (e.Key == Key.Escape)
        {
            StopEditingShortcut();
            FeedbackPanel.IsVisible = false;
            return;
        }
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        var remove = e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None;
        if (!remove && !ShortcutBinding.IsValid(e.Key, e.KeyModifiers))
        {
            ShowFeedback("Выберите Ctrl или Alt с F1–F11. Для буквы или цифры используйте Ctrl и Shift либо Ctrl и Alt.");
            return;
        }
        var label = remove ? "" : new ShortcutBinding(id, e.Key, e.KeyModifiers).Label;
        var conflict = ShortcutBinding.Resolve(_store.Current).FirstOrDefault(c => c.Id != id && c.Label == label);
        if (conflict is not null)
        {
            ShowFeedback($"Такое сочетание уже назначено команде «{ShortcutBinding.TitleOf(conflict.Id)}».");
            return;
        }
        var map = new Dictionary<string, string>(_store.Current.Hotkeys ?? [], StringComparer.Ordinal) { [id] = label };
        _store.Update(current => current with { Hotkeys = map });
        FeedbackPanel.IsVisible = false;
        StopEditingShortcut();
    }

    private void StopEditingShortcut()
    {
        if (_editingKey is not { } id) return;
        _editingKey = null;
        _shortcutKeys[id].Classes.Remove("soft");
        _hotkeys?.SetEditing(false);
        RenderBindings();
    }

    private void RenderBindings()
    {
        var current = ShortcutBinding.Resolve(_store.Current);
        foreach (var (id, button) in _shortcutKeys)
        {
            if (id == _editingKey) continue;
            var text = current.FirstOrDefault(c => c.Id == id)?.Label ?? "Не задано";
            if (button.Content as string == text) continue;
            button.Content = text;
            AutomationProperties.SetName(button, $"{ShortcutBinding.TitleOf(id)}, {text}. Изменить сочетание");
        }
    }

    private void ShortcutRegistrationChanged(object? sender, EventArgs e)
    {
        HotkeyStatus.IsVisible = _store.Current.EnableHotkeys && _hotkeys?.Status is not null;
        HotkeyStatus.Text = _hotkeys?.Status;
    }

    private void RenderShortcuts()
    {
        RenderBindings();
        ShortcutRegistrationChanged(this, EventArgs.Empty);
        var selected = _store.Current.HotkeyDevice;
        var phones = _runtime.Devices.Where(d => d.Authorized).ToArray();
        var choices = new List<ShortcutPhone> { new(null, "Автовыбор") };
        foreach (var device in phones)
        {
            var name = phones.Count(d => d.Name == device.Name) > 1
                ? $"{device.Key[^Math.Min(device.Key.Length, 5)..]} · {device.Name}" : device.Name;
            choices.Add(new(device.Key, name));
        }
        if (selected is not null && choices.All(choice => choice.Id != selected))
            choices.Add(new(selected, "Сейчас отключён"));
        if (phones.Length > 1 && selected is null)
            HotkeysScope.Text = "Выберите телефон для команд";
        else HotkeysScope.Text = "Работают во всех приложениях";
        if (!OperatingSystem.IsLinux())
            HotkeysHint.Text = selected is null ? "Автовыбор работает, когда подключён один телефон."
                : "Команды доступны, пока виджет запущен.";
        ToolTip.SetTip(HotkeyTarget, selected is null ? "Только когда подключён один телефон" :
            choices.First(item => item.Id == selected).Title);
        if (_phoneChoices.SequenceEqual(choices) && (HotkeyTarget.SelectedItem as ShortcutPhone)?.Id == selected) return;
        _changingTarget = true;
        try
        {
            _phoneChoices = choices.ToArray();
            HotkeyTarget.ItemsSource = _phoneChoices;
            HotkeyTarget.SelectedItem = _phoneChoices.First(item => item.Id == selected);
        }
        finally { _changingTarget = false; }
    }

    internal void ShowTargetHint() => ShowFeedback(_store.Current.HotkeyDevice is null
        ? "Подключено несколько устройств. Выберите телефон для команд."
        : "Выбранный телефон отключён. Подключите его или выберите другое устройство.");

    private void HotkeyTarget_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _changingTarget || HotkeyTarget.SelectedItem is not ShortcutPhone target) return;
        FeedbackPanel.IsVisible = false;
        _store.Update(current => current with { HotkeyDevice = target.Id });
    }

    private void ResetHotkeys_Click(object? sender, RoutedEventArgs e)
    {
        StopEditingShortcut();
        FeedbackPanel.IsVisible = false;
        _store.Update(current => current with { Hotkeys = null });
    }
}
