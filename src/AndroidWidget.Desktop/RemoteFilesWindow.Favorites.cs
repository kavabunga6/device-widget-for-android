using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AndroidWidget.Desktop;

internal sealed partial class RemoteFilesWindow
{
    private const int FavoriteLimit = 100;
    private const string StoragePrefix = "/sdcard/";
    private readonly Button _favoriteToggle = new()
    {
        Width = 36,
        FontSize = 19,
        Padding = new Thickness(0),
        Classes = { "panelAction" }
    };
    private readonly Button _favoriteFolders = new()
    {
        Name = "FavoriteFoldersButton",
        Classes = { "panelAction" },
        Padding = new Thickness(12, 0)
    };
    private readonly ScrollViewer _favoritesPanel = new()
    {
        IsVisible = false,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private DesktopSettingsStore? _settings;
    private string _deviceKey = "";
    private string[] _favorites = [];

    private void InitializeFavorites(DesktopSettingsStore settings, string deviceKey, Grid pathBar, Grid root)
    {
        _settings = settings;
        _deviceKey = deviceKey;
        _favoriteToggle[Grid.ColumnProperty] = 1;
        _favoriteFolders[Grid.ColumnProperty] = 2;
        _favoritesPanel[Grid.RowProperty] = 3;
        pathBar.Children.Add(_favoriteToggle);
        pathBar.Children.Add(_favoriteFolders);
        root.Children.Add(_favoritesPanel);
        _favoriteToggle.Click += (_, _) => ToggleCurrentFolder();
        _favoriteFolders.Click += (_, _) => ShowFavorites(!_favoritesPanel.IsVisible);
        Opened += (_, _) =>
        {
            _favorites = ReadFavorites();
            settings.Changed += OnSettingsChanged;
        };
        Closed += (_, _) => settings.Changed -= OnSettingsChanged;
    }

    // Validate saved paths locally. Never probe a folder just because it is a favorite.
    private static bool IsFavoritePath(string? path) => path is "/sdcard" ||
        (path is { Length: <= 4096 } && path.StartsWith(StoragePrefix, StringComparison.Ordinal) &&
         !path.Any(char.IsControl) && !path.Contains('\\') &&
         path[StoragePrefix.Length..].Split('/').All(segment => segment is not ("" or "." or "..")));

    private string[] ReadFavorites() =>
        (_settings?.Current.FavoriteFolders?.GetValueOrDefault(_deviceKey) ?? [])
            .Take(FavoriteLimit).Where(IsFavoritePath).Distinct(StringComparer.Ordinal).ToArray();

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        var folders = ReadFavorites();
        if (_favorites.SequenceEqual(folders)) return;
        _favorites = folders;
        if (_favoritesPanel.IsVisible)
        {
            var hadFocus = _favoritesPanel.IsKeyboardFocusWithin;
            RenderFavorites();
            if (hadFocus) _favoriteFolders.Focus();
        }
        UpdateActions();
    }

    private bool HandleFavoriteKey(KeyEventArgs e)
    {
        if (_settings is null) return false;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.D)
        {
            if (_favoriteToggle.IsEnabled) ToggleCurrentFolder();
            return true;
        }
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.B)
        {
            if (_favoriteFolders.IsEnabled) ShowFavorites(!_favoritesPanel.IsVisible);
            return true;
        }
        if (e.Key != Key.Escape || !_favoritesPanel.IsVisible) return false;
        _navigation?.Cancel();
        ShowFavorites(false);
        return true;
    }

    private void ToggleCurrentFolder()
    {
        if (!_favoriteToggle.IsEnabled || _pathText.Text is not { } path) return;
        ChangeFavorite(path, !_favorites.Contains(path));
    }

    private void ChangeFavorite(string path, bool add)
    {
        if (_settings is null || _busy || _navigation is not null || !IsFavoritePath(path)) return;
        if (add && _favorites.Length >= FavoriteLimit)
        {
            SetStatus($"В избранном уже {FavoriteLimit} папок. Уберите одну, чтобы добавить новую.");
            return;
        }

        var folders = new Dictionary<string, string[]>(_settings.Current.FavoriteFolders ?? [], StringComparer.Ordinal);
        string[] updated = add ? [path, .. _favorites] : _favorites.Where(folder => folder != path).ToArray();
        if (updated.Length == 0) folders.Remove(_deviceKey);
        else folders[_deviceKey] = updated;
        _settings.Update(s => s with { FavoriteFolders = folders });
        SetStatus(_settings.SaveFailed ? "Не удалось сохранить избранное. Изменения действуют до выхода."
            : add ? "Папка добавлена в избранное" : "Папка убрана из избранного");
    }

    private void UpdateFavoriteActions(bool ready)
    {
        if (_settings is null) return;
        var saved = _pathText.Text is { } path && _favorites.Contains(path);
        _favoriteToggle.IsEnabled = ready && IsFavoritePath(_pathText.Text);
        var icon = saved ? "★" : "☆";
        if (_favoriteToggle.Content as string != icon)
        {
            var hint = saved ? "Убрать текущую папку из избранного" : "Добавить текущую папку в избранное";
            _favoriteToggle.Classes.Set("soft", saved);
            _favoriteToggle.Content = icon;
            AutomationProperties.SetName(_favoriteToggle, hint);
            ToolTip.SetTip(_favoriteToggle, $"{hint} · Ctrl+D");
        }
        _favoriteFolders.IsEnabled = _favoritesPanel.IsEnabled = ready;
        _favoriteFolders.Classes.Set("soft", _favoritesPanel.IsVisible);
        _favoriteFolders.Content = _favoritesPanel.IsVisible ? "К файлам"
            : _favorites.Length == 0 ? "Избранное" : $"Избранное · {_favorites.Length}";
        ToolTip.SetTip(_favoriteFolders, _favoritesPanel.IsVisible
            ? "Вернуться к файлам · Esc" : "Избранные папки на этом телефоне · Ctrl+B");
    }

    private void ShowFavorites(bool show)
    {
        _favoritesPanel.IsVisible = show;
        _entries.IsVisible = !show;
        _open.IsVisible = _download.IsVisible = !show;
        if (show)
        {
            _favoritesPanel.Offset = default;
            RenderFavorites();
            SetStatus("Избранные папки этого телефона");
        }
        else
        {
            _favoritesPanel.Content = null;
            SetStatus(string.IsNullOrEmpty(_pathText.Text) ? "Обновите список клавишей F5"
                : _entries.ItemCount == 0 ? "Папка пуста" : $"Элементов · {_entries.ItemCount}");
        }
        UpdateActions();
        if (show) _favoriteFolders.Focus();
        else if (_entries.IsEnabled) _entries.Focus();
    }

    private void RenderFavorites()
    {
        if (_favorites.Length == 0)
        {
            _favoritesPanel.Content = new TextBlock
            {
                Text = "Откройте папку и нажмите ☆ рядом с её путём или Ctrl+D.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12),
                Classes = { "subtle" }
            };
            return;
        }

        var rows = new StackPanel { Spacing = 6 };
        foreach (var path in _favorites)
        {
            var label = path == "/sdcard" ? "Память" : path[(path.LastIndexOf('/') + 1)..];
            var open = Button(label, () => NavigateAsync(path));
            open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            open.VerticalAlignment = VerticalAlignment.Stretch;
            open.Padding = new Thickness(12, 6);
            open.Classes.Set("soft", path == _location.Path);
            open.Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = path, FontSize = 12, Classes = { "subtle" }, TextTrimming = TextTrimming.CharacterEllipsis }
                }
            };
            AutomationProperties.SetName(open, $"Открыть папку {path}");
            ToolTip.SetTip(open, path);
            var remove = new Button
            {
                Content = "×",
                FontSize = 20,
                Width = 36,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Stretch,
                Classes = { "panelAction", "plain" },
                [Grid.ColumnProperty] = 1
            };
            ToolTip.SetTip(remove, "Убрать из избранного");
            AutomationProperties.SetName(remove, $"Убрать из избранного {path}");
            remove.Click += (_, _) => ChangeFavorite(path, false);
            rows.Children.Add(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 6,
                Children = { open, remove }
            });
        }
        _favoritesPanel.Content = rows;
    }
}
