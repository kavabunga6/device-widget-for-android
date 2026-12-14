using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AndroidWidget.Desktop;

internal sealed class TransferQueueWindow : Window
{
    private readonly DesktopRuntime _runtime;
    private readonly string _key;
    private readonly DesktopTransferQueue _queue;
    private readonly StackPanel _items = new() { Spacing = 8 };
    private readonly Dictionary<Guid, TransferRow> _rows = [];
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _retry = ActionButton("Повторить неудачные");
    private readonly Button _clear = ActionButton("Очистить завершённые");
    private RemoteFilesWindow? _destinationWindow;
    private bool _closed;

    public TransferQueueWindow(DesktopRuntime runtime, string deviceKey)
    {
        _runtime = runtime;
        _key = deviceKey;
        _queue = runtime.Transfers;
        Classes.Add("panelWindow");
        Title = "Передачи · Device Widget";
        using var icon = AssetLoader.Open(new Uri("avares://DeviceWidget/Assets/AppIcon.png"));
        Icon = new WindowIcon(icon);
        Width = 516;
        Height = 470;
        MinWidth = 454;
        MinHeight = 310;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var tools = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, [Grid.RowProperty] = 1 };
        _retry.Classes.Add("soft");
        _status.Classes.Add("subtle");
        tools.Children.Add(_retry);
        _clear[Grid.ColumnProperty] = 1;
        tools.Children.Add(_clear);
        _retry.Click += (_, _) =>
        {
            foreach (var row in _rows.Values.Where(x => x.Item.State == DesktopTransferState.Failed).ToArray())
                Retry(row);
        };
        _clear.Click += (_, _) => _queue.ClearCompleted(_key);
        _status[Grid.RowProperty] = 3;
        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            RowSpacing = 12,
            Margin = new Thickness(18),
            Children =
            {
                new TextBlock { Text = "Очередь передач", FontSize = 21, FontWeight = FontWeight.SemiBold },
                tools,
                new ScrollViewer { Content = _items, [Grid.RowProperty] = 2 },
                _status
            }
        };
        _queue.Changed += OnChange;
        _queue.Removed += OnRemoved;
        Closed += (_, _) =>
        {
            _closed = true;
            _queue.Changed -= OnChange;
            _queue.Removed -= OnRemoved;
        };
        foreach (var entry in _queue.Snapshot.Where(x => x.DeviceKey == _key).Reverse())
            UpdateRow(entry);
        RefreshActions();
    }

    private void OnChange(object? sender, TransferUpdate update)
    {
        if (update.Item.DeviceKey != _key && update.Removed.Count == 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            if (update.Item.DeviceKey == _key) UpdateRow(update.Item);
            Remove(update.Removed);
            RefreshActions();
        });
    }

    private void OnRemoved(object? sender, IReadOnlyList<Guid> ids) => Dispatcher.UIThread.Post(() =>
    {
        if (_closed) return;
        Remove(ids);
        RefreshActions();
    });

    private void Remove(IReadOnlyList<Guid> ids)
    {
        foreach (var id in ids)
            if (_rows.Remove(id, out var row)) _items.Children.Remove(row.View);
    }

    private void UpdateRow(DesktopTransferSnapshot entry)
    {
        if (!_rows.TryGetValue(entry.Id, out var row))
        {
            row = new TransferRow(entry);
            row.Action.Click += (_, _) =>
            {
                if (row.Item.CanCancel) _queue.Cancel(row.Item.Id);
                else if (row.Item.State == DesktopTransferState.Completed && !row.Item.IsApk)
                    OpenDestination();
                else Retry(row);
            };
            _rows.Add(entry.Id, row);
            _items.Children.Insert(0, row.View);
        }
        row.Render(entry);
    }

    internal void CloseDestination() => _destinationWindow?.Close();

    private PortableAdbDevice? CurrentDevice()
    {
        var device = _runtime.AdbError is null
            ? _runtime.Devices.FirstOrDefault(d => d.Key == _key && d.Authorized)
            : null;
        if (device is null) _status.Text = "Сначала подключите телефон.";
        return device;
    }

    private void OpenDestination()
    {
        if (CurrentDevice() is not { } device) return;
        if (_destinationWindow is { } current)
        {
            if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
            current.Activate();
            return;
        }
        var files = _destinationWindow = new RemoteFilesWindow(_runtime.Adb, device.Serial, "/sdcard/Download",
            _runtime.Settings, device.Key)
        {
            Topmost = Topmost
        };
        files.Closed += (_, _) => _destinationWindow = null;
        files.Show(this);
    }

    private void Retry(TransferRow row)
    {
        if (CurrentDevice() is not { } device) return;
        if (!File.Exists(row.Item.LocalPath) && !Directory.Exists(row.Item.LocalPath))
        {
            _status.Text = $"Исходный файл больше недоступен · {row.Item.Name}";
            return;
        }
        if (_queue.Retry(row.Item.Id, device)) row.Action.IsEnabled = false;
    }

    private void RefreshActions()
    {
        _retry.IsEnabled = _rows.Values.Any(r => r.Item.State == DesktopTransferState.Failed);
        _clear.IsEnabled = _rows.Values.Any(r => !r.Item.CanCancel);
        _status.Text = _rows.Count == 0 ? "Передач пока нет" :
            $"В работе · {_rows.Values.Count(r => r.Item.CanCancel)}    Всего · {_rows.Count}";
    }

    private static Button ActionButton(string caption) => new()
    {
        Content = caption,
        Classes = { "panelAction" }
    };

    private sealed class TransferRow
    {
        public DesktopTransferSnapshot Item { get; private set; }
        public Button Action { get; } = ActionButton("Отмена");
        public Border View { get; }
        private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Height = 4 };

        public TransferRow(DesktopTransferSnapshot item)
        {
            Item = item;
            Action.VerticalAlignment = VerticalAlignment.Center;
            Action[Grid.ColumnProperty] = 1;
            var name = new TextBlock
            {
                Text = item.Name,
                FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(name, item.LocalPath);
            View = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,112"),
                    ColumnSpacing = 12,
                    Children =
                    {
                        new StackPanel { Spacing = 6, Children = { name, _detail, _progress } },
                        Action
                    }
                }
            };
            View.Classes.Add("panelCard");
        }

        public void Render(DesktopTransferSnapshot item)
        {
            Item = item;
            _detail.Text = item.Message;
            _detail.Classes.Set("problem", item.State == DesktopTransferState.Failed);
            _detail.Classes.Set("connected", item.State == DesktopTransferState.Completed);
            Action.Classes.Set("soft", item.State is DesktopTransferState.Failed or DesktopTransferState.Cancelled);
            if (item.BytesPerSecond > 0 && item.TotalBytes is { } total && item.Progress is { } progress)
            {
                var remaining = Math.Ceiling((1 - progress) * total / item.BytesPerSecond);
                _detail.Text += $" · {item.BytesPerSecond / 1048576:N1} МБ/с · ≈ {remaining:N0} с";
            }
            _progress.IsIndeterminate = item.State == DesktopTransferState.Running && item.Progress is null;
            _progress.Value = item.Progress ?? 0;
            _progress.IsVisible = item.CanCancel;
            Action.IsVisible = item.State != DesktopTransferState.Completed || !item.IsApk;
            Action.Content = item.CanCancel ? "Отмена" :
                item.State == DesktopTransferState.Completed ? "На телефоне" : "Повторить";
            ToolTip.SetTip(Action, item.State == DesktopTransferState.Completed ? item.Destination : null);
        }
    }
}
