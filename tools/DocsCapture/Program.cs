using System.Reflection;
using AndroidWidget.Desktop;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using QRCoder;

// Render production views on a headless Skia surface. No desktop lifetime, real phone,
// user settings, ADB executable, pairing listener, or system clipboard is involved.
var output = args.Length > 0 ? Path.GetFullPath(args[0]) :
    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "images"));
var light = args.Skip(1).Contains("--light");
Directory.CreateDirectory(output);
AppBuilder.Configure<App>().UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();
Application.Current!.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;

var sample = Directory.CreateTempSubdirectory("widget-capture-");
var adb = new PortableAdbService(SampleCommand, TimeProvider.System);
var runtime = new DesktopRuntime(sample.FullName, adb, action => Dispatcher.UIThread.Post(action));
try
{
    runtime.Settings.Update(options => options with
    {
        Theme = light ? "Light" : "Dark",
        ScreenshotFolder = "Изображения / Device Widget",
        RecordingFolder = "Видео / Device Widget",
        PhotoImportFolder = "Изображения / Камера",
        NotifyNewPhotos = false
    });
    runtime.RefreshAsync().GetAwaiter().GetResult();
    var phone = runtime.Devices.Single();
    runtime.Settings.Remember(new WirelessTarget("192.0.2.14:37312", "sample-wifi", DeviceName: phone.Name,
        DeviceKey: phone.Key));
    runtime.Notifications.Add("Презентация.pdf · Файл передан", phone.Key, phone.Name, "Передачи");
    runtime.Notifications.Add("Не удалось сохранить снимок. Проверьте свободное место в папке.",
        "other-phone", "Pixel 8", "Снимки", isError: true);
    runtime.Notifications.Add("Импортировано · IMG_0534.jpg", phone.Key, phone.Name, "Фото");

    var main = new MainWindow(runtime, phone);
    main.Show();
    Save(main, "main-card");
    var popup = main.FindControl<Popup>("ActionDrawerPopup")!;
    var content = popup.Child;
    popup.Child = null;
    var drawer = new Window { Width = 326, Height = 544, Background = Avalonia.Media.Brushes.Transparent, Content = content };
    foreach (var style in main.Styles.ToArray())
    {
        main.Styles.Remove(style);
        drawer.Styles.Add(style);
    }
    Capture(drawer, "actions-menu");
    main.Close();

    runtime.Settings.SaveDeviceWindowState(phone.Key, new DesktopDeviceWindowState(0, 0, 120, 188, true));
    var mini = new MainWindow(runtime, phone);
    mini.RestoreSavedWindowState();
    Capture(mini, "mini-widget");
    var settings = new SettingsWindow(runtime, () => { }, () => { }, SettingsPage.General);
    settings.Show();
    Save(settings, "settings");
    settings.Navigate(SettingsPage.Connections);
    Save(settings, "connections");
    settings.Navigate(SettingsPage.Mini);
    Save(settings, "mini-settings");
    settings.Navigate(SettingsPage.Media);
    Save(settings, "media-settings");
    settings.Close();
    Capture(new ScreenRecordingWindow(runtime.Settings, phone.Name, "Видео / Device Widget / Android_15-32-04.mkv"),
        "screen-recording");
    CaptureEventLog(sample.FullName);
    Capture(new RemoteFilesWindow(adb, phone.Serial), "file-browser");
    Capture(new CompanionWindow(runtime, phone), "companion-pairing");

    var queue = new TransferQueueWindow(runtime, phone.Key);
    queue.Show();
    var update = typeof(TransferQueueWindow).GetMethod("UpdateRow", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException("TransferQueueWindow.UpdateRow");
    foreach (var (name, state, message) in new[]
    {
        ("Презентация.pdf", DesktopTransferState.Completed, "Файл передан"),
        ("Фотоархив.zip", DesktopTransferState.Failed, "Нет связи. Подключите телефон и повторите передачу."),
        ("Видео.mp4", DesktopTransferState.Running, "56%")
    })
    {
        var item = new DesktopTransferSnapshot(Guid.NewGuid(), phone.Serial, name, name, false, state, 0.56,
            message, DateTimeOffset.Now, 52428800, state == DesktopTransferState.Running ? 1572864 : 0, phone.Key, phone.Name);
        update.Invoke(queue, [item]);
    }
    typeof(TransferQueueWindow).GetMethod("RefreshActions", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(queue, null);
    Save(queue, "transfer-queue");
    queue.Close();

    // Deliberately encode inert text, never an Android pairing credential.
    var wireless = new WirelessAdbWindow(runtime);
    using var data = new MemoryStream(PngByteQRCodeHelper.GetQRCode("Device Widget / demo", QRCodeGenerator.ECCLevel.Q, 12));
    using var image = new Bitmap(data);
    wireless.FindControl<Image>("QrImage")!.Source = image;
    wireless.FindControl<TextBlock>("QrPlaceholder")!.IsVisible = false;
    wireless.FindControl<TextBlock>("CountdownText")!.Text = "Осталось 01:45";
    wireless.FindControl<TextBlock>("StatusText")!.Text = "Ожидаю сканирования QR-кода…";
    CaptureBody(wireless, "wireless-debugging");
}
finally
{
    var disposal = runtime.DisposeAsync().AsTask();
    while (!disposal.IsCompleted)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Yield();
    }
    disposal.GetAwaiter().GetResult();
    sample.Delete(recursive: true);
}

void CaptureEventLog(string sampleDirectory)
{
    var time = new DateTimeOffset(2026, 12, 14, 14, 31, 47, TimeSpan.Zero);
    DesktopNotificationItem Entry(int secondsAgo, string message, string kind, bool other = false, bool error = false) =>
        new(Guid.NewGuid(), message, time.AddSeconds(-secondsAgo).ToUnixTimeMilliseconds(),
            other ? "other" : "sample", other ? "Pixel 8" : "Pixel 9 Pro", kind, error);

    var history = new DesktopNotificationState
    {
        Version = DesktopNotificationStore.CurrentVersion,
        Items =
        [
            Entry(0, "Компаньон обновлён до 0.1.15", "Приложения"),
            Entry(32, "Презентация.pdf · Файл передан", "Передачи"),
            Entry(75, "Скриншот сохранён · Screenshot_172958.png", "Снимки", other: true),
            Entry(98, "Не удалось сохранить снимок. Недостаточно места.", "Снимки", other: true, error: true),
            Entry(152, "Видео сохранено · Android_17-26-03.mkv", "Записи"),
            Entry(245, "Импортировано · IMG_0534.jpg", "Фото"),
            Entry(248, "Импортировано · IMG_0533.jpg", "Фото"),
            Entry(380, "Маршрут.gpx · Файл передан", "Передачи", other: true),
            Entry(556, "Билеты.pdf · Файл передан", "Передачи", other: true)
        ]
    };
    var directory = Directory.CreateDirectory(Path.Combine(sampleDirectory, "events"));
    File.WriteAllText(Path.Combine(directory.FullName, "widget-notification-history.json"),
        System.Text.Json.JsonSerializer.Serialize(history));
    Capture(new NotificationHistoryWindow(new DesktopNotificationStore(directory.FullName)), "widget-events");
}

void Capture(Window window, string name)
{
    window.Show();
    try { Save(window, name); }
    finally { window.Close(); }
}

// Skip the pairing window’s Opened handler, which would start a QR session.
void CaptureBody(Window window, string name)
{
    var content = window.Content;
    window.Content = null;
    var frame = new Window
    {
        Content = content,
        Width = window.Width,
        Height = window.Height,
        Background = window.Background
    };
    foreach (var style in window.Styles.ToArray())
    {
        window.Styles.Remove(style);
        frame.Styles.Add(style);
    }
    Capture(frame, name);
    window.Close();
}

void Save(Window window, string name)
{
    Dispatcher.UIThread.RunJobs();
    using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException($"Missing frame for {name}");
    frame.Save(Path.Combine(output, name + ".png"), PngBitmapEncoderOptions.Default);
    Console.WriteLine($"{name} · {frame.PixelSize}");
}

static Task<PortableCommandResult> SampleCommand(IReadOnlyList<string> args, CancellationToken token)
{
    token.ThrowIfCancellationRequested();
    var output = args switch
    {
        ["devices", "-l"] => "List of devices attached\nsample-usb device model:Pixel transport_id:1\n" +
            "192.0.2.14:37312 device model:Pixel transport_id:2\n",
        ["-s", _, "shell", var query] when query.StartsWith("getprop") => "Google\nPixel 9 Pro\n15\nsample-usb\n",
        ["-s", _, "shell", var query] when query.StartsWith("dumpsys battery") => "level: 72\nmInteractive=true\n",
        ["-s", _, "shell", "ls", ..] => "DCIM/\nDocuments/\nDownload/\nMovies/\nMusic/\nPictures/\nRecordings/\nЗаметки.txt\n",
        ["-s", _, "shell", "pm", "path", _] => "package:sample\n",
        ["-s", _, "shell", "dumpsys", "package", _] => "versionCode=7 minSdk=26\nversionName=0.1.11\n",
        _ => throw new InvalidOperationException("Unsupported capture command")
    };
    return Task.FromResult(new PortableCommandResult(0, output, ""));
}
