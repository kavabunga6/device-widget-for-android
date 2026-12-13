using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace AndroidWidget.Desktop;

internal sealed class RecentPhotosWindow : Window
{
    private const int PageSize = 12;
    private readonly DesktopRuntime _runtime;
    private readonly PortableAdbDevice _device;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<PhotoTile> _tiles = [];
    private readonly UniformGrid _gallery = new() { Columns = 3, VerticalAlignment = VerticalAlignment.Top };
    private readonly ScrollViewer _scroll = new();
    private readonly TextBlock _status = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        MaxLines = 3,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock _selection = new() { FontSize = 12 };
    private readonly Button _copy = ActionButton("В буфер");
    private readonly Button _download = ActionButton("Скачать…");
    private readonly Button _refresh = ActionButton("Обновить");
    private CancellationTokenSource? _loading;
    private bool _busy;

    public RecentPhotosWindow(DesktopRuntime runtime, PortableAdbDevice device)
    {
        _runtime = runtime;
        _device = device;
        Classes.Add("panelWindow");
        Title = $"Последние фото · {device.Name}";
        using var icon = AssetLoader.Open(new Uri("avares://DeviceWidget/Assets/AppIcon.png"));
        Icon = new WindowIcon(icon);
        Width = 616;
        Height = 598;
        MinWidth = 416;
        MinHeight = 350;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var tools = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 8,
            [Grid.RowProperty] = 4
        };
        foreach (var button in new[] { _refresh, _copy, _download })
        {
            button[Grid.ColumnProperty] = tools.Children.Count;
            tools.Children.Add(button);
        }
        _gallery.Margin = new Thickness(-4, 0, 4, 0);
        _scroll.Content = _gallery;
        _scroll[Grid.RowProperty] = 2;
        _selection[Grid.RowProperty] = 1;
        _status[Grid.RowProperty] = 3;
        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"),
            RowSpacing = 10,
            Margin = new Thickness(18),
            Children =
            {
                new TextBlock { Text = "Последние фото", FontSize = 21, FontWeight = FontWeight.SemiBold },
                _selection, _scroll, _status, tools
            }
        };
        _scroll.SizeChanged += (_, _) => _gallery.Columns = Math.Clamp((int)(_scroll.Bounds.Width / 172), 2, 6);
        _download.Classes.Add("primary");
        _selection.Classes.Add("subtle");
        _status.Classes.Add("subtle");
        _refresh.Click += async (_, _) => await LoadAsync();
        _copy.Click += async (_, _) => await UseSelectionAsync(copy: true);
        _download.Click += async (_, _) => await UseSelectionAsync(copy: false);
        _runtime.Photos.StateChanged += OnPhotoStateChanged;
        Opened += async (_, _) => await LoadAsync();
        Closed += (_, _) =>
        {
            _runtime.Photos.StateChanged -= OnPhotoStateChanged;
            _lifetime.Cancel();
            ClearTiles();
            _lifetime.Dispose();
        };
        UpdateSelection();
    }

    private static Button ActionButton(string caption) => new()
    {
        Classes = { "panelAction" },
        Content = caption
    };

    private string Serial => _runtime.Devices.FirstOrDefault(d => d.Authorized && d.Key == _device.Key)?.Serial
        ?? throw new InvalidOperationException("Сначала подключите телефон.");

    private async Task LoadAsync()
    {
        _loading?.Cancel();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _loading = session;
        var token = session.Token;
        ClearTiles();
        _scroll.Offset = default;
        UpdateSelection();
        _status.Text = "Читаю папку камеры…";
        try
        {
            var entries = await _runtime.Adb.ListDirectoryAsync(Serial, DesktopPhotoMonitor.Camera, token, newestFirst: true);
            token.ThrowIfCancellationRequested();
            foreach (var entry in entries.Where(e => !e.IsDirectory && DesktopPhotoMonitor.IsPhoto(e.Name)).Take(PageSize))
            {
                var tile = new PhotoTile(entry);
                tile.Select.IsCheckedChanged += (_, _) => UpdateSelection();
                _tiles.Add(tile);
                _gallery.Children.Add(tile.Select);
            }
            UpdateSelection();
            if (_tiles.Count == 0) { _status.Text = "В папке DCIM/Camera пока нет снимков."; return; }
            _status.Text = "Загружаю миниатюры…";
            long budget = 64 * 1024 * 1024;
            foreach (var tile in _tiles.ToArray())
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetExtension(tile.File.Name).ToLowerInvariant() is ".dng" or ".heic" or ".heif" || budget < 64 * 1024)
                {
                    tile.ShowFormat();
                    continue;
                }
                try
                {
                    var data = await _runtime.Adb.ReadPhotoAsync(Serial, tile.File.Path,
                        Math.Min(12 * 1024 * 1024, (int)budget), token);
                    budget -= data.Length;
                    token.ThrowIfCancellationRequested();
                    var bitmap = await Task.Run(() => Decode(data, thumbnail: true), token);
                    if (token.IsCancellationRequested) { bitmap.Dispose(); return; }
                    tile.Image.Source = bitmap;
                    tile.Placeholder.IsVisible = false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (ex is PhotoSizeLimitException) budget -= Math.Min(12 * 1024 * 1024, (int)budget);
                    tile.ShowFormat();
                }
            }
            if (!token.IsCancellationRequested && !_busy)
                _status.Text = "Выберите один снимок для буфера обмена или несколько для скачивания.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) _status.Text = ex.Message; }
        finally { if (ReferenceEquals(_loading, session)) _loading = null; }
    }

    private static Bitmap Decode(byte[] data, bool thumbnail)
    {
        using var stream = new MemoryStream(data, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            codec.Info.Width > 16384 || codec.Info.Height > 16384 ||
            (long)codec.Info.Width * codec.Info.Height > 50_000_000)
            throw new InvalidDataException("Снимок не удалось открыть. Скачайте оригинал.");
        using var media = new MemoryStream(data, writable: false);
        if (!thumbnail) return new Bitmap(media);
        return codec.Info.Width >= codec.Info.Height
            ? Bitmap.DecodeToWidth(media, Math.Min(codec.Info.Width, 320))
            : Bitmap.DecodeToHeight(media, Math.Min(codec.Info.Height, 320));
    }

    private async Task UseSelectionAsync(bool copy)
    {
        var selected = _tiles.Where(t => t.Select.IsChecked == true).ToArray();
        if (_busy || selected.Length == 0 || (copy && selected.Length != 1)) return;
        var token = _lifetime.Token;
        _busy = true;
        UpdateSelection();
        try
        {
            if (copy)
            {
                var clipboard = GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException("Буфер обмена недоступен.");
                _status.Text = "Копирую снимок…";
                var data = await _runtime.Adb.ReadPhotoAsync(Serial, selected[0].File.Path, 32 * 1024 * 1024, token);
                using var bitmap = await Task.Run(() => Decode(data, thumbnail: false), token);
                token.ThrowIfCancellationRequested();
                await clipboard.SetBitmapAsync(bitmap);
                await clipboard.FlushAsync();
                _status.Text = "Снимок скопирован в буфер обмена.";
                return;
            }

            var folder = await DesktopFolderPicker.PickAsync(StorageProvider, "Сохранить фото");
            if (folder is null || token.IsCancellationRequested) return;
            var saved = 0;
            string? lastError = null;
            foreach (var tile in selected)
            {
                token.ThrowIfCancellationRequested();
                if (!_runtime.Photos.TryReserve(_device.Key, tile.File.Path))
                {
                    lastError = "Часть снимков уже импортируется.";
                    continue;
                }
                _status.Text = $"Сохраняю {tile.File.Name}…";
                try
                {
                    var result = await _runtime.Adb.DownloadFileAsync(Serial, tile.File.Path, folder, token);
                    if (!result.IsSuccess) throw new IOException(result.Message);
                    saved++;
                    _runtime.Photos.NoteSaved(_device.Key, tile.File.Path);
                    tile.Select.IsChecked = false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { lastError = ex.Message; }
                finally { _runtime.Photos.Release(_device.Key, tile.File.Path); }
            }
            _status.Text = $"Сохранено фото · {saved} из {selected.Length}" + (lastError is null ? "" : $" · {lastError}");
            _runtime.Publish(_device.Key, _device.Name, _status.Text, "Фото", saved != selected.Length);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) _status.Text = ex.Message; }
        finally { _busy = false; if (!token.IsCancellationRequested) UpdateSelection(); }
    }

    private void OnPhotoStateChanged(object? sender, string key)
    {
        if (key == _device.Key) UpdateSelection();
    }

    private void UpdateSelection()
    {
        var count = _tiles.Count(t => t.Select.IsChecked == true);
        _selection.Text = $"DCIM/Camera   ·   Выбрано {count} из {_tiles.Count}";
        _copy.IsEnabled = !_busy && count == 1;
        _download.IsEnabled = !_busy && count > 0;
        _refresh.IsEnabled = !_busy;
        foreach (var tile in _tiles)
        {
            tile.Select.IsEnabled = !_busy;
            tile.SetStatus(_runtime.Photos.GetStatus(_device.Key, tile.File.Path));
        }
    }

    private void ClearTiles()
    {
        _gallery.Children.Clear();
        foreach (var tile in _tiles)
        {
            var bitmap = tile.Image.Source as Bitmap;
            tile.Image.Source = null;
            bitmap?.Dispose();
        }
        _tiles.Clear();
    }

    private sealed class PhotoTile
    {
        public PortableRemoteEntry File { get; }
        public ToggleButton Select { get; }
        public Image Image { get; } = new() { Stretch = Stretch.UniformToFill };
        public TextBlock Label { get; } = new()
        {
            Text = "…",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Classes = { "subtle" }
        };
        public StackPanel Placeholder { get; }
        private readonly TextBlock _state = new() { FontSize = 11, Foreground = Brushes.White };
        private readonly Border _badge;
        private readonly Border _check;

        public PhotoTile(PortableRemoteEntry file)
        {
            File = file;
            Placeholder = new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Avalonia.Controls.Shapes.Path
                    {
                        Data = Geometry.Parse("M3 3 H23 Q25 3 25 5 V19 Q25 21 23 21 H3 Q1 21 1 19 V5 Q1 3 3 3 Z " +
                            "M2 17 L9 10 15 16 19 12 25 18 M19 8 A1 1 0 1 1 17 8 A1 1 0 1 1 19 8"),
                        Width = 26, Height = 24, HorizontalAlignment = HorizontalAlignment.Center,
                        StrokeThickness = 1.6, Classes = { "photoPlaceholder" }
                    },
                    Label
                }
            };
            _badge = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#D11C2028")),
                CornerRadius = new CornerRadius(6),
                IsVisible = false,
                Margin = new Thickness(6),
                Padding = new Thickness(7, 3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = _state
            };
            _check = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                BorderThickness = new Thickness(1.5),
                BorderBrush = Brushes.White,
                IsVisible = false,
                Classes = { "photoCheck" },
                Child = new Avalonia.Controls.Shapes.Path
                {
                    Data = Geometry.Parse("M1 6 L5 10 12 2"),
                    Stroke = Brushes.White,
                    StrokeThickness = 2,
                    StrokeLineCap = PenLineCap.Round,
                    Width = 13,
                    Height = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Select = new ToggleButton
            {
                Classes = { "photoTile" },
                Margin = new Thickness(4),
                Padding = new Thickness(5),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new Grid
                {
                    RowDefinitions = new RowDefinitions("114,Auto"),
                    RowSpacing = 6,
                    Children =
                    {
                        new Border
                        {
                            Classes = { "photoMat" }, CornerRadius = new CornerRadius(7), ClipToBounds = true,
                            Child = new Grid { Children = { Image, Placeholder, _badge, _check } }
                        },
                        new TextBlock
                        {
                            Text = file.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                            HorizontalAlignment = HorizontalAlignment.Center, [Grid.RowProperty] = 1
                        }
                    }
                }
            };
            Select.IsCheckedChanged += (_, _) => _check.IsVisible = Select.IsChecked == true;
            ToolTip.SetTip(Select, file.Name);
            AutomationProperties.SetName(Select, file.Name);
        }

        public void SetStatus(string? status)
        {
            if (_state.Text == status) return;
            _state.Text = status;
            _badge.IsVisible = status is not null;
            AutomationProperties.SetName(Select, status is null ? File.Name : $"{File.Name}, {status}");
        }

        public void ShowFormat() => Label.Text = Path.GetExtension(File.Name).TrimStart('.').ToUpperInvariant();
    }
}
