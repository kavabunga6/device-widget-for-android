using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AndroidWidget.Desktop;

internal sealed record NotificationHistoryRow(Guid Id, DateTimeOffset PostedAt, string Device, string Message,
    bool IsError, bool ShowDevice)
{
    public string Date => PostedAt.ToString("dd.MM");
    public string Time => PostedAt.ToString("HH:mm:ss");
    public string Marker => IsError ? "!" : ">";
    public string FullText => $"{Date} {Time} {Marker} {Device}  {Message}";
    public string AutomationName => $"Отметить прочитанным: {Date} {Time}, {Device}. {(IsError ? "Ошибка. " : "")}{Message}";
    public string DeleteAutomationName => $"Удалить запись: {Message}";
}

internal sealed partial class NotificationHistoryWindow : Window
{
    private readonly DesktopNotificationStore _store;
    private readonly ObservableCollection<NotificationHistoryRow> _rows = [];
    private bool _applyingLocalChange;

    private sealed record SourceChoice(string? Key, string Name)
    {
        public override string ToString() => Name;
    }

    private bool _changingFilters;
    private readonly string? _initialKey;

    public NotificationHistoryWindow(DesktopNotificationStore store, string? initialKey = null)
    {
        _store = store;
        _initialKey = initialKey;
        InitializeComponent();
        SizeChanged += (_, e) => Classes.Set("compact", e.NewSize.Width < 600);
        HistoryItems.ItemsSource = _rows;
        _store.Changed += Store_Changed;
        Closed += (_, _) => _store.Changed -= Store_Changed;
        UpdateFilters(firstLoad: true);
        DeviceFilter.SelectionChanged += FilterChanged;
        KindFilter.SelectionChanged += FilterChanged;
        Reload();
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }

    private void ResizeGrip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginResizeDrag(WindowEdge.SouthEast, e);
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.C && e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)
                 && e.Source is Control { DataContext: NotificationHistoryRow row })
        {
            e.Handled = true;
            _ = CopyLineAsync(row);
        }
    }

    private void Store_Changed(object? sender, DesktopNotificationChange e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (!_applyingLocalChange) ApplyStoreChange(e);
        }
        else
            Dispatcher.UIThread.Post(() => ApplyStoreChange(e));
    }

    private void ClearButton_Click(object? sender, RoutedEventArgs e)
    {
        _applyingLocalChange = true;
        int removed;
        try
        {
            removed = _store.Clear(_rows.Select(row => row.Id).ToHashSet());
        }
        finally
        {
            _applyingLocalChange = false;
        }
        if (removed == 0 && _store.SaveFailed)
        {
            ShowSaveError();
            return;
        }
        _rows.Clear();
        UpdateFilters();
        StatusText.Text = removed == 0 ? "Уже пусто" : $"Очищено: {removed}";
        UpdateState(preserveStatus: true);
        Dispatcher.UIThread.Post(() => EmptyState.Focus());
    }

    private void LogLine_Click(object? sender, RoutedEventArgs e) => RemoveRow(sender, _store.MarkRead);

    private void DeleteNotification_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RemoveRow(sender, _store.Remove);
    }

    private async void CopyLine_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: NotificationHistoryRow row })
            await CopyLineAsync(row);
    }

    private async Task CopyLineAsync(NotificationHistoryRow row)
    {
        try
        {
            if (Clipboard is not { } clipboard)
            {
                StatusText.Text = "Буфер обмена недоступен";
                return;
            }
            await clipboard.SetTextAsync(row.FullText);
            StatusText.Text = "Строка скопирована";
        }
        catch (Exception)
        {
            StatusText.Text = "Не удалось скопировать строку";
        }
        finally
        {
            if (_store.SaveFailed) ShowSaveError();
        }
    }

    private void RemoveRow(object? sender, Func<Guid, bool> remove)
    {
        if (sender is not Button { DataContext: NotificationHistoryRow row })
            return;
        var previousIndex = _rows.IndexOf(row);
        _applyingLocalChange = true;
        try
        {
            if (!remove(row.Id))
            {
                if (_store.SaveFailed) ShowSaveError();
                else Reload();
                return;
            }
        }
        finally
        {
            _applyingLocalChange = false;
        }
        _rows.Remove(row);
        UpdateFilters();
        UpdateState();
        Dispatcher.UIThread.Post(() => FocusAfterRemoval(previousIndex));
    }

    private void FocusAfterRemoval(int previousIndex)
    {
        if (_rows.Count == 0)
        {
            EmptyState.Focus();
            return;
        }
        var container = HistoryItems.ContainerFromIndex(Math.Clamp(previousIndex, 0, _rows.Count - 1));
        var button = container?.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(candidate => candidate.Classes.Contains("logLine"));
        (button ?? ClearButton).Focus();
    }

    private void FilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changingFilters) Reload();
    }

    private void UpdateFilters(bool firstLoad = false)
    {
        var previous = DeviceFilter.SelectedItem as SourceChoice;
        var key = firstLoad ? _initialKey : previous?.Key;
        _changingFilters = true;
        try
        {
            var choices = _store.Snapshot().Where(item => item.DeviceKey is not null)
                .DistinctBy(item => item.DeviceKey)
                .Select(item => new SourceChoice(item.DeviceKey, OneLine(item.DeviceName ?? "Android"))).ToList();
            if (key is not null && choices.All(c => c.Key != key))
                choices.Add(new SourceChoice(key, previous?.Name ?? "Этот телефон"));
            var duplicates = choices.GroupBy(c => c.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            foreach (var choice in choices.ToArray())
                if (duplicates.Contains(choice.Name))
                    choices[choices.IndexOf(choice)] = choice with { Name = $"{choice.Name} · {LocalMedia.Hash(choice.Key!)[..4]}" };
            choices.Insert(0, new(null, "Все устройства"));
            DeviceFilter.ItemsSource = choices;
            DeviceFilter.SelectedIndex = Math.Max(0, choices.FindIndex(c => c.Key == key));
            if (firstLoad)
            {
                KindFilter.ItemsSource = new[] { "Все события", "Ошибки", "Передачи", "Приложения", "Фото", "Снимки", "Записи", "Заряд" };
                KindFilter.SelectedIndex = 0;
            }
        }
        finally { _changingFilters = false; }
    }

    private bool Matches(DesktopNotificationItem item) =>
        (DeviceFilter.SelectedItem is not SourceChoice { Key: { } key } || item.DeviceKey == key) &&
        (KindFilter.SelectedIndex switch
        {
            <= 0 => true,
            1 => item.IsError,
            _ => item.Kind == KindFilter.SelectedItem as string
        });

    private void Reload()
    {
        _rows.Clear();
        foreach (var item in _store.Snapshot().Where(Matches))
            _rows.Add(CreateRow(item));
        UpdateState();
    }

    private void ApplyStoreChange(DesktopNotificationChange change)
    {
        switch (change.Kind)
        {
            case DesktopNotificationChangeKind.SaveFailed:
                ShowSaveError();
                return;
            case DesktopNotificationChangeKind.Added when change.ItemId is { } addedId:
                var snapshot = _store.Snapshot();
                var added = snapshot.FirstOrDefault(item => item.Id == addedId);
                UpdateFilters();
                if (added is not null && Matches(added) && _rows.All(row => row.Id != addedId))
                    _rows.Insert(0, CreateRow(added));
                var retainedIds = snapshot.Select(item => item.Id).ToHashSet();
                for (var index = _rows.Count - 1; index >= 0; index--)
                    if (!retainedIds.Contains(_rows[index].Id))
                        _rows.RemoveAt(index);
                break;
            case DesktopNotificationChangeKind.Read or DesktopNotificationChangeKind.Removed
                when change.ItemId is { } removedId:
                if (_rows.FirstOrDefault(row => row.Id == removedId) is { } removed)
                    _rows.Remove(removed);
                UpdateFilters();
                break;
            default:
                UpdateFilters();
                Reload();
                return;
        }
        UpdateState();
    }

    // Normalize the display only. A pasted path or multi-line ADB error must stay one log entry.
    private static string OneLine(string text) => Regex.Replace(text, @"[\p{Cc}\u2028\u2029]+", " ");

    private NotificationHistoryRow CreateRow(DesktopNotificationItem item) =>
        new(item.Id, DateTimeOffset.FromUnixTimeMilliseconds(item.PostedAtUnixMilliseconds).ToLocalTime(),
            OneLine(item.DeviceName ?? (item.DeviceKey is null ? "Виджет" : "Android")), OneLine(item.Message),
            item.IsError, DeviceFilter.SelectedIndex <= 0);

    private void ShowSaveError() => StatusText.Text = "Не удалось сохранить историю событий";

    private void UpdateState(bool preserveStatus = false)
    {
        var filtered = DeviceFilter.SelectedIndex > 0 || KindFilter.SelectedIndex > 0;
        var count = _store.Snapshot().Count;
        SubtitleText.Text = filtered ? $"Показано {_rows.Count} из {count}" : $"Событий: {_rows.Count}";
        ClearButton.Content = filtered ? "Убрать видимые" : "Очистить";
        ClearButton.IsEnabled = _rows.Count > 0;
        EmptyState.Text = count == 0 ? "Пока нет событий" : "Нет событий по выбранным фильтрам";
        EmptyState.IsVisible = _rows.Count == 0;
        if (_store.SaveFailed) ShowSaveError();
        else if (!preserveStatus) StatusText.Text = _rows.Count > 0 ? "Клик по строке отмечает её прочитанной" : "";
    }
}
