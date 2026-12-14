using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AndroidWidget.Desktop;

public sealed partial class MainWindow
{
    // Do not decode a whole burst of large photos at once, even on multiple phones.
    private static readonly SemaphoreSlim ScreenshotDecoder = new(1, 1);
    private readonly Dictionary<Guid, Bitmap> _bubbleImages = [];

    private Grid ScreenshotActions(Guid id, string path)
    {
        var preview = new Image { Stretch = Stretch.Uniform };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("52,*,*"),
            RowDefinitions = new RowDefinitions("32,32"),
            Margin = new Thickness(12, 0, 12, 12),
            ColumnSpacing = 6,
            RowSpacing = 6,
            [Grid.RowProperty] = 1
        };
        grid.Children.Add(new Border
        {
            Classes = { "photoMat" },
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = preview,
            [Grid.RowSpanProperty] = 2
        });

        Button AddButton(string label, string description, int column, int row)
        {
            var button = new Button
            {
                Content = label,
                Classes = { "panelAction" },
                MinHeight = 32,
                Padding = new Thickness(4, 0),
                FontSize = 12,
                [Grid.RowProperty] = row,
                [Grid.ColumnProperty] = column,
                [AutomationProperties.NameProperty] = description
            };
            ToolTip.SetTip(button, description);
            grid.Children.Add(button);
            return button;
        }

        var copy = AddButton("Копировать", "Скопировать скриншот в буфер обмена", 1, 0);
        var open = AddButton("Открыть", "Открыть скриншот в виджете", 2, 0);
        var save = AddButton("Сохранить…", "Сохранить копию в другую папку", 1, 1);
        var reveal = AddButton("В папку", "Показать скриншот в папке", 2, 1);
        copy.IsEnabled = open.IsEnabled = false;
        copy.Click += async (_, _) => await UseScreenshotAsync(path, copy, true);
        open.Click += async (_, _) => await UseScreenshotAsync(path, open, false);
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            try
            {
                var folder = await DesktopFolderPicker.PickAsync(StorageProvider, "Сохранить копию скриншота");
                if (_closed || folder is null) return;
                var result = await LocalMedia.SaveAsync(Path.Combine(folder, Path.GetFileName(path)), async (temp, token) =>
                {
                    await using var source = File.OpenRead(path);
                    await using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await source.CopyToAsync(file, token);
                    return new PortableCommandResult(0, "", "");
                }, CancellationToken.None);
                SetStatus(result.IsSuccess ? "Копия скриншота сохранена" : result.Message, !result.IsSuccess);
            }
            catch (Exception) { SetStatus("Не удалось сохранить копию скриншота", true); }
            finally { save.IsEnabled = true; }
        };
        reveal.Click += (_, _) =>
        {
            try { LocalMedia.Reveal(path); }
            catch (Exception) { SetStatus("Папка скриншотов недоступна", true); }
        };
        _ = LoadPreviewAsync(_notificationTimers[id].Token);
        return grid;

        async Task LoadPreviewAsync(CancellationToken token)
        {
            try
            {
                var image = await ReadScreenshotAsync(path, thumbnail: true, token);
                if (token.IsCancellationRequested || _closed) { image.Dispose(); return; }
                _bubbleImages.Add(id, image);
                preview.Source = image;
                copy.IsEnabled = open.IsEnabled = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception)
            {
                ToolTip.SetTip(grid, "Миниатюра недоступна. Оригинал сохранён в папке скриншотов.");
            }
        }
    }

    private static async Task<Bitmap> ReadScreenshotAsync(string path, bool thumbnail, CancellationToken token)
    {
        await ScreenshotDecoder.WaitAsync(token);
        try
        {
            return await Task.Run(() =>
            {
                using var source = File.OpenRead(path);
                if (source.Length is <= 0 or > 32 * 1024 * 1024)
                    throw new InvalidDataException("Слишком большой файл для просмотра.");
                var data = new byte[(int)source.Length];
                source.ReadExactly(data);
                token.ThrowIfCancellationRequested();
                return LocalMedia.DecodeImage(data, thumbnail);
            }, token);
        }
        finally { ScreenshotDecoder.Release(); }
    }

    private async Task UseScreenshotAsync(string path, Button button, bool copy)
    {
        button.IsEnabled = false;
        Bitmap? bitmap = null;
        try
        {
            bitmap = await ReadScreenshotAsync(path, thumbnail: false, CancellationToken.None);
            if (_closed) return;
            if (copy)
            {
                var clipboard = Clipboard ?? throw new InvalidOperationException();
                await clipboard.SetBitmapAsync(bitmap);
                await clipboard.FlushAsync();
                SetStatus("Скриншот скопирован в буфер обмена");
            }
            else
            {
                var area = Screens.ScreenFromWindow(this);
                var maxWidth = area is null ? 900 : area.WorkingArea.Width / area.Scaling * 0.8;
                var maxHeight = area is null ? 700 : area.WorkingArea.Height / area.Scaling * 0.8;
                var size = bitmap.PixelSize;
                var scale = Math.Min(1, Math.Min(maxWidth / size.Width, maxHeight / size.Height));
                var view = new Image { Source = bitmap, Stretch = Stretch.Uniform };
                var viewer = new Window
                {
                    Title = Path.GetFileName(path),
                    Icon = Icon,
                    Classes = { "panelWindow" },
                    Topmost = Topmost,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Content = view,
                    Width = Math.Max(240, size.Width * scale),
                    Height = Math.Max(160, size.Height * scale)
                };
                viewer.KeyDown += (_, e) => { if (e.Key == Key.Escape) viewer.Close(); };
                var displayed = bitmap;
                viewer.Closed += (_, _) => { view.Source = null; displayed.Dispose(); };
                viewer.Show(this);
                bitmap = null;
            }
        }
        catch (Exception)
        {
            SetStatus(copy ? "Не удалось скопировать скриншот" : "Не удалось открыть скриншот", true);
        }
        finally { bitmap?.Dispose(); button.IsEnabled = true; }
    }
}
