using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;

namespace AndroidWidget.Desktop;

internal sealed partial class SettingsWindow
{
    private string? _drawerConfig;
    private readonly Dictionary<string, Grid> _actionRows = [];

    private void RenderDrawerOptions()
    {
        var ordered = DrawerAction.Ordered(_store.Current);
        var visible = DrawerAction.Visible(_store.Current);
        var config = string.Join('|', ordered.Select(item => item.Id)) + ":" + string.Join('|', visible);
        if (_drawerConfig == config) return;
        _drawerConfig = config;
        DrawerOptions.Children.Clear();
        _actionRows.Clear();
        for (var index = 0; index < ordered.Length; index++)
        {
            var action = ordered[index];
            if (index > 0) DrawerOptions.Children.Add(Rule());
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("28,*,36,36,52"),
                ColumnSpacing = 4,
                Margin = new Thickness(0, 5)
            };
            var enabled = visible.Contains(action.Id);
            var position = new TextBlock
            {
                Text = (index + 1).ToString(),
                Classes = { "hint" },
                VerticalAlignment = VerticalAlignment.Center
            };
            var title = new TextBlock
            {
                Text = action.Title,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                [Grid.ColumnProperty] = 1
            };
            title.Classes.Set("subtle", !enabled);
            var up = MoveButton(action, -1, index > 0);
            var down = MoveButton(action, 1, index < ordered.Length - 1);
            var toggle = new ToggleSwitch
            {
                IsChecked = enabled,
                IsEnabled = !enabled || visible.Length > 1,
                [Grid.ColumnProperty] = 4
            };
            AutomationProperties.SetName(toggle, $"Показывать «{action.Title}»");
            ToolTip.SetTip(toggle, toggle.IsEnabled ? (enabled ? "Скрыть" : "Показать") : "Оставьте хотя бы одно действие");
            toggle.IsCheckedChanged += (_, _) =>
            {
                if (_lifetime.IsCancellationRequested) return;
                var hidden = ordered.Select(a => a.Id).Except(visible).ToHashSet(StringComparer.Ordinal);
                if (toggle.IsChecked == true) hidden.Remove(action.Id);
                else hidden.Add(action.Id);
                _store.Update(current => current with { HiddenActions = hidden.ToArray() });
                FocusRow(action.Id, 4);
            };
            row.Children.Add(position);
            row.Children.Add(title);
            row.Children.Add(up);
            row.Children.Add(down);
            row.Children.Add(toggle);
            _actionRows[action.Id] = row;
            DrawerOptions.Children.Add(row);
        }
    }

    private Button MoveButton(DrawerAction action, int step, bool enabled)
    {
        var up = step < 0;
        var button = new Button
        {
            Classes = { "tool" },
            IsEnabled = enabled,
            Content = Glyph(up ? "M5 14 L12 7 L19 14" : "M5 10 L12 17 L19 10", 18),
            [Grid.ColumnProperty] = up ? 2 : 3
        };
        var label = up ? "Переместить выше" : "Переместить ниже";
        ToolTip.SetTip(button, label);
        AutomationProperties.SetName(button, $"{label} · {action.Title}");
        button.Click += (_, _) =>
        {
            var order = DrawerAction.Ordered(_store.Current).Select(item => item.Id).ToArray();
            var index = Array.IndexOf(order, action.Id);
            var target = index + step;
            if (index < 0 || target < 0 || target >= order.Length) return;
            (order[index], order[target]) = (order[target], order[index]);
            _store.Update(current => current with { ActionOrder = order });
            FocusRow(action.Id, up ? 2 : 3);
        };
        return button;
    }

    private void FocusRow(string id, int column)
    {
        if (!_actionRows.TryGetValue(id, out var row)) return;
        var control = row.Children[column];
        if (!control.IsEnabled) control = row.Children[2].IsEnabled ? row.Children[2] : row.Children[3];
        control.Focus(NavigationMethod.Tab);
        control.BringIntoView();
    }

    private void ResetDrawer_Click(object? sender, RoutedEventArgs e) =>
        _store.Update(current => current with { ActionOrder = null, HiddenActions = null });
}
