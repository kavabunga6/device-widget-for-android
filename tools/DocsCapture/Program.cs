using System.Reflection;
using AndroidWidget.CompanionHost;
using AndroidWidget.Desktop;
using AndroidWidget.Protocol;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QRCoder;

// Render production views on a headless Skia surface. No desktop lifetime, real phone,
// user settings, ADB executable, pairing listener, or system clipboard is involved.
var output = args.Length > 0 ? Path.GetFullPath(args[0]) :
    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "images"));
var light = args.Skip(1).Contains("--light");
var narrow = args.Skip(1).Contains("--narrow");
var large = args.Skip(1).Contains("--large-text");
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
    main.UpdateDevice(phone with { Locked = true, ScreenOn = false });
    Save(main, "locked-card");
    main.UpdateDevice(phone);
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
    ApplySize(settings);
    settings.Show();
    Save(settings, "settings");
    runtime.Settings.Update(options => options with { BatteryAlerts = true });
    Dispatcher.UIThread.RunJobs();
    settings.FindControl<ScrollViewer>("ContentScroller")!.ScrollToEnd();
    Save(settings, "battery-alerts");
    settings.Navigate(SettingsPage.Connections);
    Save(settings, "connections");
    settings.Navigate(SettingsPage.Mini);
    Save(settings, "mini-settings");
    settings.Navigate(SettingsPage.Actions);
    Save(settings, "action-settings");
    settings.Navigate(SettingsPage.Hotkeys);
    Save(settings, "hotkeys");
    settings.Navigate(SettingsPage.Media);
    Save(settings, "media-settings");
    settings.Close();
    Capture(new ScreenRecordingWindow(runtime.Settings, phone.Name, "Видео / Device Widget / Android_15-32-04.mkv"),
        "screen-recording");
    CaptureEventLog(sample.FullName);
    runtime.Settings.Update(options => options with
    {
        FavoriteFolders = new() { [phone.Key] = ["/sdcard/DCIM/Camera", "/sdcard/Download", "/sdcard/Documents/Проекты"] }
    });
    var browser = new RemoteFilesWindow(adb, phone.Serial, "/sdcard", runtime.Settings, phone.Key);
    ApplySize(browser);
    browser.Show();
    Dispatcher.UIThread.RunJobs();
    browser.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "FavoriteFoldersButton")
        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Save(browser, "file-browser");
    browser.Close();
    var identity = new DeviceIdentity("sample", phone.Name, "Google", phone.Name, "15", 35);
    var devices = (IDictionary<string, CompanionDeviceState>)typeof(CompanionHostService)
        .GetField("_devices", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime.Host)!;
    devices[identity.InstallationId] = new CompanionDeviceState(identity, true, DateTimeOffset.UtcNow,
        ClientTag: phone.Key, SupportsSharing: true);
    Capture(new ExchangeWindow(runtime, phone, "https://example.org/notes"), "exchange");
    devices.Clear();
    var offer = typeof(CompanionShareRequest).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
    CompanionShareRequest Request(string? text, params CompanionShareFile[] files) =>
        (CompanionShareRequest)offer.Invoke([identity, phone.Key, text, files, CancellationToken.None]);
    Capture(new ExchangeWindow(runtime, Request(null, new("Презентация.pdf", 2549710), new("Схема.png", 584013))),
        "receive-files");
    Capture(new ExchangeWindow(runtime, Request("https://example.org/notes")), "receive-text");
    if (args.Contains("--hover"))
    {
        runtime.Settings.Update(options => options with
        {
            IncomingFilesFolder = "Документы / Материалы проекта / Входящие / Файлы с телефона"
        });
        var custom = new ExchangeWindow(runtime, Request(null,
            new CompanionShareFile("Рабочие материалы · Презентация за декабрь.pdf", 2549710)));
        custom.FindControl<TextBlock>("Problem")!.Text = "Папка недоступна. Нажмите «Изменить…» и выберите другую.";
        custom.FindControl<TextBlock>("Problem")!.IsVisible = true;
        custom.Height = custom.MinHeight;
        Capture(custom, "receive-folder");
    }
    Capture(new CompanionWindow(runtime, phone), "companion-pairing");
    CaptureScreenshotBubble(runtime, phone);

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

void CaptureScreenshotBubble(DesktopRuntime runtime, PortableAdbDevice phone)
{
    var card = new MainWindow(runtime, phone);
    card.Show();
    Dispatcher.UIThread.RunJobs();
    // Use the already rendered widget as an inert image in the imported screenshot notification.
    runtime.Publish(phone.Key, phone.Name, "Скриншот с телефона сохранён", "Снимки",
        path: Path.Combine(output, "main-card.png"), importedScreenshot: true);
    var panel = card.FindControl<StackPanel>("ExternalBubblePanel")!;
    var start = Environment.TickCount64;
    while (!panel.GetVisualDescendants().OfType<Image>().Any(image => image.Source is not null)
        && Environment.TickCount64 - start < 2000)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Yield();
    }
    var hover = args.Contains("--hover");
    if (hover)
    {
        runtime.Publish(phone.Key, phone.Name, "Получен файл · Презентация.pdf", "Передачи",
            path: Path.Combine(output, "main-card.png"));
        runtime.Publish(phone.Key, phone.Name, "Заряд достиг 80%", "Заряд");
        runtime.Publish(phone.Key, phone.Name,
            "Не удалось получить файл. Проверьте соединение и убедитесь, что папка доступна.", "Передачи", error: true);
        Dispatcher.UIThread.RunJobs();
    }
    var bubbles = card.FindControl<Popup>("NotificationPopup")!;
    bubbles.IsOpen = false;
    var content = bubbles.Child;
    bubbles.Child = null;
    var notices = new Window
    {
        Width = 352,
        Height = hover ? 434 : 142,
        Background = Avalonia.Media.Brushes.Transparent,
        Content = content
    };
    notices.Show();
    try
    {
        if (!hover)
        {
            // Show the dismiss action alongside the screenshot without obscuring its controls.
            Dispatcher.UIThread.RunJobs();
            var point = panel.TranslatePoint(new Point(24, 16), notices);
            if (point is not null) notices.MouseMove(point.Value);
            Save(notices, "screenshot-notice");
        }
        else
        {
            var bodies = panel.Children.OfType<Border>().ToArray();
            void Frame(string name)
            {
                Save(notices, name);
                foreach (var item in bodies)
                {
                    var close = item.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("bubbleDismiss"));
                    Console.WriteLine($"{name} · {item.Bounds} · close {close.Bounds} · opacity {close.Opacity}");
                }
            }
            notices.MouseMove(new Point(1, 1));
            Frame("notifications");
            for (var i = 0; i < bodies.Length; i++)
            {
                var point = bodies[i].TranslatePoint(new Point(24, 16), notices);
                if (point is not null) notices.MouseMove(point.Value);
                Frame($"notifications-{i}");
                var close = bodies[i].GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("bubbleDismiss"));
                var center = close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), notices);
                if (center is not null) notices.MouseMove(center.Value);
                Frame($"dismiss-{i}");
            }
        }
    }
    finally { notices.Close(); }
    card.Close();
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
            Entry(0, "Компаньон обновлён до 0.1.16", "Приложения"),
            Entry(12, "Заряд достиг 80%", "Заряд"),
            Entry(22, "Получен файл · Схема.png", "Передачи"),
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

void ApplySize(Window window)
{
    if (window is not (SettingsWindow or RemoteFilesWindow or ExchangeWindow)) return;
    if (narrow) window.Width = window.MinWidth;
    if (large) window.FontSize = 17;
}

void Capture(Window window, string name)
{
    ApplySize(window);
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
        ["-s", _, "shell", "dumpsys", "package", _] => "versionCode=10 minSdk=26\nversionName=0.1.16\n",
        _ => throw new InvalidOperationException("Unsupported capture command")
    };
    return Task.FromResult(new PortableCommandResult(0, output, ""));
}
