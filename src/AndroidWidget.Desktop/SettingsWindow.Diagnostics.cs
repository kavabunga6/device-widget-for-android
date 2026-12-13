using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace AndroidWidget.Desktop;

internal sealed partial class SettingsWindow
{
    private DesktopDiagnostics? _baseline;
    private bool _readingCache;
    private bool _sampling;

    private void RenderAdb()
    {
        var online = _runtime.AdbError is null;
        AdbMode.Text = !online ? "Ошибка" : _runtime.Adb.Tracking ? "Отслеживание" : "Периодический опрос";
        AdbMode.Classes.Set("problem", !online);
        AdbMode.Classes.Set("connected", online);
        AdbStatus.IsVisible = _runtime.LastRefresh is not null;
        if (_runtime.LastRefresh is { } time)
            AdbStatus.Text = $"Обновлено в {time:HH:mm:ss} · {_runtime.LastDuration.TotalMilliseconds:N0} мс";
        var path = _runtime.Adb.CurrentAdbPath;
        AdbPath.Text = path ?? (online ? "Поиск ADB…" : "Путь не найден");
        ToolTip.SetTip(AdbPath, path);
        AdbError.IsVisible = !online;
        AdbError.Text = _runtime.AdbError;
    }

    private async void Sample_Click(object? sender, RoutedEventArgs e)
    {
        if (_sampling || _lifetime.IsCancellationRequested) return;
        _sampling = true;
        var token = _lifetime.Token;
        SampleButton.IsEnabled = ResetButton.IsEnabled = false;
        SampleError.IsVisible = false;
        try
        {
            var sample = await Task.Run(() => DesktopDiagnostics.Capture(_runtime, token), token);
            if (!token.IsCancellationRequested) ShowMetrics(sample);
        }
        catch (Exception ex)
        {
            if (_lifetime.IsCancellationRequested) return;
            SampleError.Text = $"Не удалось получить показатели. {ex.Message}";
            SampleError.IsVisible = true;
        }
        finally
        {
            _sampling = false;
            if (!token.IsCancellationRequested)
            {
                SampleButton.IsEnabled = true;
                ResetButton.IsEnabled = _baseline is not null;
            }
        }
    }

    private void ShowMetrics(DesktopDiagnostics sample)
    {
        var first = _baseline ??= sample;
        SampleHint.Text = first == sample
            ? $"Первый замер в {sample.CapturedAt:HH:mm:ss}. Нажмите «Сравнить» через некоторое время."
            : $"Относительно первого замера в {first.CapturedAt:HH:mm:ss}. Обновлено в {sample.CapturedAt:HH:mm:ss}.";
        SampleButton.Content = "Сравнить";
        Metrics.Children.Clear();
        var rows = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 18, RowSpacing = 6 };
        AddRow("Показатель", "Сейчас", "Разница", header: true);
        foreach (var (label, value, delta) in sample.Compare(first)) AddRow(label, value, delta);
        Metrics.Children.Add(Rule());
        Metrics.Children.Add(rows);
        Metrics.IsVisible = true;

        void AddRow(string label, string value, string delta, bool header = false)
        {
            var row = rows.RowDefinitions.Count;
            rows.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var cells = new[] { label, value, delta };
            for (var col = 0; col < cells.Length; col++)
            {
                var cell = new TextBlock
                {
                    Text = cells[col],
                    FontSize = header ? 12 : 13,
                    FontWeight = !header && col == 1 ? FontWeight.SemiBold : FontWeight.Normal,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = col == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                    [Grid.ColumnProperty] = col,
                    [Grid.RowProperty] = row
                };
                if (header || col == 2) cell.Classes.Add("subtle");
                rows.Children.Add(cell);
            }
        }
    }

    private void Reset_Click(object? sender, RoutedEventArgs e)
    {
        _baseline = null;
        Metrics.Children.Clear();
        Metrics.IsVisible = SampleError.IsVisible = ResetButton.IsEnabled = false;
        SampleButton.Content = "Снять показатели";
        SampleHint.Text = "Сравнение сброшено. Снимите показатели, чтобы начать заново.";
    }

    private async void Clean_Click(object? sender, RoutedEventArgs e) => await UpdateCacheAsync(clean: true);

    private async Task UpdateCacheAsync(bool clean)
    {
        if (_readingCache) return;
        _readingCache = true;
        CleanButton.IsEnabled = false;
        try
        {
            var bytes = await Task.Run(() => clean ? PreviewCache.Clean(expiredOnly: false) : PreviewCache.Measure());
            if (_lifetime.IsCancellationRequested) return;
            CacheStatus.Text = bytes < 0 ? "Не удалось открыть папку временных файлов." :
                bytes == 0 ? clean ? "Кэш очищен." : "Временных копий нет." :
                $"{bytes / 1048576d:N2} МБ · " + (clean ? "Остались занятые файлы." : "Копии хранятся до суток, общий лимит 256 МБ.");
            CleanButton.IsEnabled = bytes > 0;
        }
        catch (Exception ex)
        {
            if (!_lifetime.IsCancellationRequested) CacheStatus.Text = ex.Message;
        }
        finally { _readingCache = false; }
    }
}
