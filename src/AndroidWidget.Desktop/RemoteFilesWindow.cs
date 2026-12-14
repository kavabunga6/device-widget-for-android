using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;

namespace AndroidWidget.Desktop;

internal sealed partial class RemoteFilesWindow : Window
{
    private static readonly HashSet<string> PreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".gif", ".heic", ".avif", ".txt", ".log",
        ".mp3", ".wav", ".m4a", ".flac", ".mp4", ".mkv", ".mov", ".webm", ".pdf"
    };

    private readonly RemoteNavigation _location = new();
    private readonly Button _open;
    private readonly Button _download;
    private CancellationTokenSource? _navigation;
    private readonly Button _back;
    private readonly Button _up;

    private readonly PortableAdbService _adb;
    private readonly string _serial;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ListBox _entries = new();
    private readonly TextBlock _pathText = new();
    private readonly TextBlock _status = new();
    private bool _busy;

    public RemoteFilesWindow(PortableAdbService adb, string serial, string initialPath = "/sdcard",
        DesktopSettingsStore? settings = null, string? deviceKey = null)
    {
        _adb = adb;
        _serial = serial;
        Classes.Add("panelWindow");
        Title = "Файлы телефона";
        using var iconStream = AssetLoader.Open(new Uri("avares://DeviceWidget/Assets/AppIcon.png"));
        Icon = new WindowIcon(iconStream);
        Width = 620;
        Height = 560;
        MinWidth = 480;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto") };
        var title = new TextBlock { Text = "Файлы телефона", FontSize = 21, FontWeight = FontWeight.SemiBold };
        root.Children.Add(title);
        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*"),
            ColumnSpacing = 6,
            Margin = new Thickness(0, 14, 0, 10),
            [Grid.RowProperty] = 1
        };
        _back = Button("Назад", GoBackAsync);
        _up = Button("Вверх", GoUpAsync);
        var buttons = new[]
        {
            _back, _up, Button("Память", () => NavigateAsync("/sdcard")),
            Button("Камера", () => NavigateAsync(DesktopPhotoMonitor.Camera)),
            Button("Загрузки", () => NavigateAsync("/sdcard/Download"))
        };
        foreach (var button in buttons)
        {
            button[Grid.ColumnProperty] = toolbar.Children.Count;
            toolbar.Children.Add(button);
        }
        root.Children.Add(toolbar);
        _pathText.TextTrimming = TextTrimming.CharacterEllipsis;
        _pathText.VerticalAlignment = VerticalAlignment.Center;
        var pathBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 6,
            Margin = new Thickness(0, 0, 0, 10),
            [Grid.RowProperty] = 2,
            Children = { _pathText }
        };
        root.Children.Add(pathBar);
        KeyDown += async (_, e) =>
        {
            if (HandleFavoriteKey(e)) e.Handled = true;
            else if (e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Left or Key.Up)
            {
                e.Handled = true;
                await (e.Key == Key.Left ? GoBackAsync() : GoUpAsync());
            }
            else if (e.Key == Key.Enter && _entries.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                await OpenSelectedAsync();
            }
            else if (e.Key == Key.F5)
            {
                e.Handled = true;
                await NavigateAsync(_location.Path);
            }
        };
        _entries[Grid.RowProperty] = 3;
        _entries.Classes.Add("remote-files");
        _entries.DoubleTapped += async (_, _) => await OpenSelectedAsync();
        root.Children.Add(_entries);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        footer[Grid.RowProperty] = 4;
        _status.TextWrapping = TextWrapping.Wrap;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.FontSize = 12;
        _status.MaxLines = 3;
        _status.Margin = new Thickness(0, 0, 10, 0);
        _status.Classes.Add("subtle");
        _status.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(_status);
        _open = Button("Открыть", OpenSelectedAsync);
        _open[Grid.ColumnProperty] = 1;
        footer.Children.Add(_open);
        _download = Button("Скачать…", DownloadSelectedAsync);
        _download.Classes.Add("primary");
        _download[Grid.ColumnProperty] = 2;
        _download.Margin = new Thickness(8, 0, 0, 0);
        footer.Children.Add(_download);
        root.Children.Add(footer);
        if (settings is not null && !string.IsNullOrWhiteSpace(deviceKey))
            InitializeFavorites(settings, deviceKey, pathBar, root);
        Content = root;
        _entries.SelectionChanged += (_, _) => UpdateActions();
        UpdateActions();
        Opened += async (_, _) => await NavigateAsync(initialPath);
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
    }

    private static Button Button(string text, Func<Task> action)
    {
        var button = new Button { Content = text, Classes = { "panelAction" }, Padding = new Thickness(6, 0) };
        button.Click += async (_, _) => await action();
        return button;
    }

    private void UpdateActions()
    {
        var entry = _entries.SelectedItem as PortableRemoteEntry;
        var ready = !_busy && _navigation is null;
        UpdateFavoriteActions(ready);
        ready &= !_favoritesPanel.IsVisible;
        _entries.IsEnabled = ready;
        _back.IsEnabled = !_busy && _location.BackPath is not null;
        _up.IsEnabled = !_busy && _location.Path != "/sdcard";
        _download.IsEnabled = ready && entry is not null;
        var canOpen = entry is not null && (entry.IsDirectory || PreviewExtensions.Contains(Path.GetExtension(entry.Name)));
        _open.IsEnabled = ready && canOpen;
        ToolTip.SetTip(_open, entry is not null && !canOpen ? "Для этого формата доступно только скачивание"
            : entry is { IsDirectory: false } ? "Открыть временную копию в системном приложении" : "Открыть папку");
    }

    private void SetStatus(string message)
    {
        _status.Text = message;
        ToolTip.SetTip(_status, message);
    }

    private async Task NavigateAsync(string path, bool back = false)
    {
        if (_busy || _lifetime.IsCancellationRequested) return;
        _navigation?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _navigation = request;
        var generation = _location.Begin();
        var fromFavorites = _favoritesPanel.IsVisible;
        var selected = (_entries.SelectedItem as PortableRemoteEntry)?.Path;
        SetStatus("Загрузка…");
        UpdateActions();
        try
        {
            var entries = await _adb.ListDirectoryAsync(_serial, path, request.Token);
            if (request.IsCancellationRequested || !_location.TryCommit(generation, path, selected, back, out var restore))
                return;
            _pathText.Text = path;
            ToolTip.SetTip(_pathText, path);
            _entries.ItemsSource = entries;
            _entries.SelectedItem = entries.FirstOrDefault(e => e.Path == restore);
            if (_entries.SelectedItem is { } item) _entries.ScrollIntoView(item);
            if (_favoritesPanel.IsVisible) ShowFavorites(false);
            SetStatus(entries.Count == 0 ? "Папка пуста" : $"Элементов · {entries.Count}");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
            {
                var message = ex.Message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
                    ? "Нет доступа к папке. Проверьте разрешения и разблокируйте телефон."
                    : ex.Message.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase)
                        ? "Папка не найдена. Возможно, её удалили или переместили."
                        : ex.Message;
                SetStatus(message);
            }
        }
        finally
        {
            if (ReferenceEquals(_navigation, request))
            {
                _navigation = null;
                UpdateActions();
                if (fromFavorites && !_lifetime.IsCancellationRequested)
                {
                    if (_favoritesPanel.IsVisible) _favoriteFolders.Focus();
                    else _entries.Focus();
                }
            }
        }
    }

    private Task GoBackAsync() => _location.BackPath is { } path
        ? NavigateAsync(path, back: true) : Task.CompletedTask;

    private Task GoUpAsync()
    {
        if (_location.Path == "/sdcard")
            return Task.CompletedTask;
        var index = _location.Path.LastIndexOf('/');
        return NavigateAsync(index <= 0 ? "/sdcard" : _location.Path[..index]);
    }

    private async Task OpenSelectedAsync()
    {
        if (_entries.SelectedItem is not PortableRemoteEntry entry || _busy || _navigation is not null)
            return;
        if (entry.IsDirectory)
        {
            await NavigateAsync(entry.Path);
            return;
        }

        var extension = Path.GetExtension(entry.Name);
        if (!PreviewExtensions.Contains(extension))
        {
            SetStatus("Для этого формата доступно только скачивание");
            return;
        }

        _busy = true;
        UpdateActions();
        SetStatus($"Открываю {entry.Name}…");
        try
        {
            var token = _lifetime.Token;
            var localPath = PreviewCache.CreatePath(_serial, entry.Name);
            var result = await LocalMedia.SaveAsync(localPath,
                (file, ct) => _adb.PullAsync(_serial, entry.Path, file, ct), token);
            token.ThrowIfCancellationRequested();
            if (!result.IsSuccess)
                throw new InvalidOperationException(result.Message);
            DesktopFileLauncher.Open(result.Output);
            _ = Task.Run(() => PreviewCache.Clean(expiredOnly: true, keep: result.Output));
            SetStatus("Файл открыт из временной копии ✓");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
        finally
        {
            _busy = false;
            UpdateActions();
        }
    }

    private async Task DownloadSelectedAsync()
    {
        if (_entries.SelectedItem is not PortableRemoteEntry entry || _busy || _navigation is not null)
            return;
        _busy = true;
        UpdateActions();
        var token = _lifetime.Token;
        try
        {
            var root = await DesktopFolderPicker.PickAsync(StorageProvider, "Скачать с телефона");
            if (root is null || token.IsCancellationRequested) return;
            SetStatus("Скачивание…");
            if (entry.IsDirectory)
            {
                var destination = Path.Combine(root, LocalMedia.SafeName(entry.Name));
                if (Path.Exists(destination))
                {
                    SetStatus("Такая папка уже есть. Выберите другую папку назначения.");
                    return;
                }
                var result = await _adb.PullAsync(_serial, entry.Path, destination, token);
                SetStatus(result.IsSuccess ? $"Скачано · {entry.Name}" : result.Message);
            }
            else
            {
                var result = await _adb.DownloadFileAsync(_serial, entry.Path, root, token, allowEmpty: true);
                SetStatus(result.IsSuccess ? $"Скачано · {Path.GetFileName(result.Output)}" : result.Message);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { SetStatus(ex.Message); }
        finally { _busy = false; UpdateActions(); }
    }
}

// A request can finish after a later request, even if the ADB client accepted cancellation.
internal sealed class RemoteNavigation
{
    private readonly List<(string Path, string? Selection)> _history = [];
    private long _generation;
    public string Path { get; private set; } = "/sdcard";
    public string? BackPath => _history.Count == 0 ? null : _history[^1].Path;

    public long Begin() => ++_generation;

    public bool TryCommit(long generation, string path, string? selected, bool back, out string? restore)
    {
        restore = null;
        if (generation != _generation || (back && path != BackPath)) return false;
        if (back)
        {
            restore = _history[^1].Selection;
            _history.RemoveAt(_history.Count - 1);
        }
        else if (path == Path) restore = selected;
        else
        {
            if (_history.Count >= 100) _history.RemoveAt(0);
            _history.Add((Path, selected));
        }
        Path = path;
        return true;
    }
}
