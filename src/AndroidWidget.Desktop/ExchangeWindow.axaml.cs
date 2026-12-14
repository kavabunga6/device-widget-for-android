using AndroidWidget.CompanionHost;
using AndroidWidget.Protocol;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AndroidWidget.Desktop;

internal sealed partial class ExchangeWindow : Window
{
    private readonly DesktopRuntime _runtime;
    private readonly string _key;
    private readonly CompanionShareRequest? _request;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenRegistration _expiry;
    private bool _busy;
    private bool _answered;
    private bool _closed;
    private bool _finished;
    private string? _savedPath;
    private string? _incomingFolder;
    private bool _folderChanged;
    private DeviceIdentity? _displayedDestination;

    internal ExchangeWindow(DesktopRuntime runtime, PortableAdbDevice device, string? draft = null)
        : this(runtime, device.Key, device.Name)
    {
        // Keep one extra character, so a long keyboard paste can never be sent as a silently truncated message.
        Editor.MaxLength = ProtocolConstants.MaximumShareTextLength + 1;
        Editor.TextChanged += (_, _) =>
        {
            Problem.IsVisible = false;
            RenderTarget();
        };
        _runtime.StatusChanged += StatusChanged;
        _runtime.CompanionDeviceChanged += CompanionChanged;
        SetDraft(draft);
        RenderTarget();
        Opened += (_, _) => Editor.Focus();
    }

    internal ExchangeWindow(DesktopRuntime runtime, CompanionShareRequest request)
        : this(runtime, runtime.Devices.FirstOrDefault(d => runtime.BelongsTo(d, request.ClientTag))?.Key ??
            request.ClientTag ?? request.Identity.InstallationId, request.Identity.DisplayName)
    {
        _request = request;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Alternative.IsVisible = PasteButton.IsVisible = Editor.IsVisible = false;
        Offer.IsVisible = true;
        CancelButton.Content = "Отклонить";
        _expiry = request.Lifetime.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (!_answered && !_closed) Close();
        }));
        if (request.Text is { } text)
        {
            Title = Heading.Text = IsWebLink(text) ? "Ссылка с телефона" : "Текст с телефона";
            PreviewButton.IsVisible = true;
            Counter.Text = $"{text.Length:N0} симв.";
            OfferItems.Children.Add(new TextBlock
            {
                Text = "Содержимое скрыто",
                Classes = { "subtle" },
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 30)
            });
            ConfirmButton.Content = "Скопировать";
            Hint.Text = "Текст попадёт в буфер обмена этого компьютера. Ссылки не открываются автоматически.";
        }
        else
        {
            Title = Heading.Text = "Файлы с телефона";
            foreach (var file in request.Files)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
                row.Children.Add(new TextBlock { Text = file.Name, TextWrapping = TextWrapping.Wrap, FontSize = 13 });
                row.Children.Add(new TextBlock
                {
                    Text = file.Size is { } bytes ? FormatBytes(bytes) : "—",
                    Classes = { "caption" },
                    VerticalAlignment = VerticalAlignment.Center,
                    [Grid.ColumnProperty] = 1
                });
                OfferItems.Children.Add(row);
            }
            Counter.Text = $"Файлов · {request.Files.Count}" + (TotalBytes is { } size ? $"   ·   {FormatBytes(size)}" : "");
            ShowFolder(runtime.Settings.Current.IncomingFilesFolder);
            FolderLabel.IsVisible = ChangeFolder.IsVisible = true;
            Hint.Text = "Файлы с совпадающими именами получат номер.";
            ConfirmButton.Content = "Сохранить";
        }
    }

    private ExchangeWindow(DesktopRuntime runtime, string key, string name)
    {
        _runtime = runtime;
        _key = key;
        InitializeComponent();
        Topmost = runtime.Settings.Current.Topmost;
        Peer.Text = name;
        ToolTip.SetTip(Peer, name);
        Closed += (_, _) =>
        {
            _closed = true;
            _runtime.StatusChanged -= StatusChanged;
            _runtime.CompanionDeviceChanged -= CompanionChanged;
            _expiry.Dispose();
            _stop.Cancel();
            _stop.Dispose();
            if (!_answered && _request is not null) _ = _request.RejectAsync();
            Editor.Text = null;
            OfferItems.Children.Clear();
        };
    }

    // A previous success is useful until the next transfer. Preserve active transfers and errors.
    internal bool IsReceiptFor(CompanionShareRequest request) =>
        _finished && !Problem.IsVisible && _request?.Identity.InstallationId == request.Identity.InstallationId;

    private long? TotalBytes => _request is not null && _request.Files.All(file => file.Size.HasValue)
        ? _request.Files.Sum(file => file.Size!.Value) : null;

    private static string FormatBytes(long value) => value switch
    {
        < 1024 => $"{value} Б",
        < 1024 * 1024 => $"{value / 1024d:N1} КБ",
        _ => $"{value / 1048576d:N1} МБ"
    };

    private static bool IsWebLink(string text) => !text.Any(char.IsWhiteSpace) && !text.Contains('\\') &&
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0;

    private PortableAdbDevice? CurrentDevice() => _runtime.AdbError is null
        ? _runtime.Devices.FirstOrDefault(d => d.Authorized && d.Key == _key) : null;

    private void CompanionChanged(object? sender, CompanionDeviceState state) => Dispatcher.UIThread.Post(RenderTarget);
    private void StatusChanged(object? sender, EventArgs args) => RenderTarget();

    private void RenderTarget()
    {
        if (_closed || _busy || _request is not null) return;
        var text = Editor.Text ?? "";
        var valid = !string.IsNullOrWhiteSpace(text) && text.Length <= ProtocolConstants.MaximumShareTextLength;
        var device = CurrentDevice();
        _displayedDestination = device is null ? null : _runtime.ShareDestination(device)?.Identity;
        var supported = _displayedDestination is not null;
        var unlocked = device is { Locked: false, ScreenOn: true, StatusUnavailable: false };
        var tooLong = text.Length > ProtocolConstants.MaximumShareTextLength;
        Counter.Text = tooLong ? "Превышен лимит" : $"{text.Length} / {ProtocolConstants.MaximumShareTextLength}";
        ConfirmButton.Content = supported ? "Отправить" : "Компаньон";
        ConfirmButton.IsEnabled = supported ? valid : device is not null;
        Alternative.IsEnabled = valid && unlocked;
        Hint.Text = tooLong ? "Лимит — 8192 символа. Разделите исходный текст на части и вставьте заново."
            : device is null ? "Нет связи с телефоном."
            : !supported ? "Для отправки подключите компаньон 0.1.16 или новее." +
                (unlocked ? " Через ADB можно ввести короткий текст в активное поле." : " Для ввода через ADB разблокируйте телефон.")
            : device.Locked ? "Телефон заблокирован. Текст можно будет открыть в компаньоне после разблокировки."
            : IsWebLink(text) ? "Откройте ссылку на телефоне в разделе «Входящие»."
            : "Текст появится в разделе «Входящие» компаньона. Ссылки можно открыть нажатием.";
    }

    internal void SetDraft(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || _closed || _busy || _request is not null) return;
        if (text.Length > ProtocolConstants.MaximumShareTextLength)
        {
            ShowError("Текст длиннее 8192 символов. Отправьте его по частям.");
            return;
        }
        if (!string.IsNullOrEmpty(Editor.Text))
        {
            ShowError("В окне уже есть текст. Очистите его перед новым перетаскиванием.");
            return;
        }
        Editor.Text = text;
        Editor.CaretIndex = text.Length;
        Problem.IsVisible = false;
    }

    private async void Paste_Click(object? sender, RoutedEventArgs e) => await PasteAsync(replaceSelection: true);

    internal async void PasteDraftFromClipboard() => await PasteAsync(replaceSelection: false);

    private async Task PasteAsync(bool replaceSelection)
    {
        if (_busy || _closed || _request is not null) return;
        if (!replaceSelection && !string.IsNullOrEmpty(Editor.Text))
        {
            ShowError("Здесь уже есть черновик. Для вставки используйте кнопку «Вставить из буфера».");
            return;
        }
        try
        {
            var text = Clipboard is null ? null : await Clipboard.TryGetTextAsync();
            if (_closed || _busy) return;
            if (string.IsNullOrEmpty(text)) { ShowError("В буфере обмена нет текста."); return; }
            var value = Editor.Text ?? "";
            if (!replaceSelection && value.Length != 0) return;
            var start = Math.Min(Editor.SelectionStart, Editor.SelectionEnd);
            var end = Math.Max(Editor.SelectionStart, Editor.SelectionEnd);
            if (value.Length - (end - start) + text.Length > ProtocolConstants.MaximumShareTextLength)
            {
                ShowError("Текст длиннее 8192 символов. Отправьте его по частям.");
                return;
            }
            Editor.SelectedText = text;
            Editor.Focus();
            Problem.IsVisible = false;
        }
        catch (Exception) { ShowError("Не удалось прочитать буфер обмена."); }
    }

    private void Preview_Click(object? sender, RoutedEventArgs e)
    {
        if (_request?.Text is not { } text) return;
        Offer.IsVisible = !Offer.IsVisible;
        Editor.IsReadOnly = true;
        Editor.IsVisible = !Offer.IsVisible;
        Editor.Text = Editor.IsVisible ? text : null;
        PreviewButton.Content = Editor.IsVisible ? "Скрыть" : "Показать";
    }

    private void ShowError(string message)
    {
        if (_closed) return;
        Problem.Text = message;
        ToolTip.SetTip(Problem, message);
        Problem.IsVisible = true;
    }

    private async void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        if (_closed || _busy) return;
        if (_finished) { Close(); return; }
        if (_request is null) await SendAsync(adb: false);
        else await ReceiveAsync(_request);
    }

    private async void Alternative_Click(object? sender, RoutedEventArgs e)
    {
        if (_savedPath is not null)
        {
            try { LocalMedia.Reveal(_savedPath); }
            catch (Exception) { ShowError("Папка больше недоступна."); }
        }
        else if (_request is null) await SendAsync(adb: true);
    }

    private async Task SendAsync(bool adb)
    {
        if (_busy || _closed || CurrentDevice() is not { } device) return;
        var target = _runtime.ShareDestination(device);
        if (!adb && !ReferenceEquals(target?.Identity, _displayedDestination))
        {
            ShowError("Подключение изменилось. Проверьте получателя.");
            RenderTarget();
            return;
        }
        if (!adb && target is null)
        {
            try
            {
                var setup = new CompanionWindow(_runtime, device) { Topmost = Topmost };
                await setup.ShowDialog(this);
            }
            catch (Exception) { ShowError("Не удалось открыть настройки компаньона."); }
            RenderTarget();
            return;
        }
        var text = Editor.Text;
        if (string.IsNullOrWhiteSpace(text) || text.Length > ProtocolConstants.MaximumShareTextLength) return;
        if (adb && (device.Locked || !device.ScreenOn || device.StatusUnavailable))
        {
            ShowError("Разблокируйте телефон и выберите поле ввода.");
            return;
        }
        if (adb && (text.Length > 1000 || text.Contains("%s", StringComparison.Ordinal)))
        {
            ShowError("ADB поддерживает до 1000 символов без сочетания %s. Используйте компаньон.");
            return;
        }
        if (adb && text.Any(c => c > 126 || c < 32))
        {
            ShowError("Для кириллицы и переноса строк используйте компаньон.");
            return;
        }
        SetBusy(true);
        Hint.Text = "Отправляю…";
        try
        {
            if (adb)
            {
                var token = _stop.Token;
                var status = await _runtime.Adb.ReadStatusAsync(device, null, token, requireUnlockedEvidence: true);
                if (_closed) return;
                if (status.StatusUnavailable)
                {
                    ShowError("Не удалось проверить блокировку экрана. Отправьте текст через компаньон.");
                    return;
                }
                if (status.Locked || !status.ScreenOn || CurrentDevice() is not { Locked: false, ScreenOn: true } current ||
                    current.Serial != device.Serial || current.TransportId != device.TransportId)
                {
                    ShowError("Проверьте подключение и разблокируйте телефон для ввода по ADB.");
                    return;
                }
                var result = await _runtime.Adb.SendTextAsync(device.Serial, text, token);
                if (!result.IsSuccess) { ShowError("Не удалось ввести текст по ADB. Проверьте поле ввода или используйте компаньон."); return; }
            }
            else
            {
                var result = await _runtime.Host.SendTextAsync(target!, text, _stop.Token);
                if (!result.Success) { ShowError(result.Error ?? "Нет подтверждения от телефона."); return; }
            }
            if (_closed) return;
            _runtime.Publish(device.Key, device.Name, adb ? "Текст передан для ввода по ADB" :
                IsWebLink(text) ? "Ссылка доставлена в компаньон" : "Текст доставлен в компаньон", "Передачи");
            Close();
        }
        catch (Exception) { ShowError("Не удалось отправить текст. Проверьте подключение."); }
        finally { if (!_closed) SetBusy(false); }
    }

    private void ShowFolder(string? folder)
    {
        _incomingFolder = folder;
        var label = folder ?? "Загрузки";
        FolderLabel.Text = label;
        ToolTip.SetTip(FolderLabel, $"Папка для сохранения · {label}");
    }

    private async void ChangeFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (_closed || _busy || _answered || _request is not { Text: null }) return;
        SetBusy(true);
        try
        {
            var start = _incomingFolder ?? await DesktopFolderPicker.DownloadsAsync(StorageProvider);
            if (_closed) return;
            var folder = await DesktopFolderPicker.PickAsync(StorageProvider, "Куда сохранить файлы с телефона", start);
            if (_closed || folder is null) return;
            ShowFolder(folder);
            _folderChanged = true;
            Hint.Text = "После сохранения виджет запомнит эту папку.";
        }
        catch (Exception) { ShowError("Не удалось выбрать папку. Выберите локальную папку."); }
        finally { if (!_closed) SetBusy(false); }
    }

    private async Task ReceiveAsync(CompanionShareRequest request)
    {
        if (request.Lifetime.IsCancellationRequested || _answered) return;
        SetBusy(true);
        try
        {
            string? directory = null;
            if (request.Text is { } text)
            {
                if (Clipboard is null) { ShowError("Буфер обмена недоступен."); return; }
                await Clipboard.SetTextAsync(text);
                await Clipboard.FlushAsync();
            }
            else
            {
                directory = _incomingFolder ?? await DesktopFolderPicker.DownloadsAsync(StorageProvider);
                if (directory is null || !Path.IsPathFullyQualified(directory) ||
                    !await Task.Run(() => Directory.Exists(directory)))
                {
                    ShowError("Папка недоступна. Нажмите «Изменить…» и выберите другую.");
                    return;
                }
            }
            if (_closed || request.Lifetime.IsCancellationRequested) return;
            _answered = true;
            CancelButton.Content = "Отмена";
            if (request.Text is null)
            {
                ChangeFolder.IsVisible = false;
                Progress.IsVisible = true;
                Progress.IsIndeterminate = TotalBytes is not > 0;
                Hint.Text = "Принимаю файлы…";
            }
            var result = await request.AcceptAsync(directory, new Progress<long>(ReportProgress), _stop.Token);
            if (_closed) return;
            var count = result.SavedFiles.Count;
            _savedPath = result.SavedFiles.FirstOrDefault();
            if (_folderChanged && count > 0 && directory is not null &&
                _runtime.Settings.Current.IncomingFilesFolder != directory)
            {
                _runtime.Settings.Update(settings => settings with { IncomingFilesFolder = directory });
                if (_runtime.Settings.SaveFailed)
                    ShowError("Папка выбрана только на этот сеанс. Не удалось сохранить настройки.");
            }
            var message = request.Text is not null ? "Текст с телефона скопирован"
                : count == 1 ? $"Получен файл · {Path.GetFileName(_savedPath)}" : $"Получено файлов · {count}";
            if (!result.Success) message = (count > 0 ? $"Сохранено файлов · {count}. " : "") +
                (result.Error ?? "Не удалось принять данные.");
            _runtime.Publish(_key, request.Identity.DisplayName, message, "Передачи", !result.Success, _savedPath);
            if (result.Success && request.Text is not null) { Close(); return; }
            Finish(message, result.Success);
        }
        catch (Exception)
        {
            if (!_closed)
            {
                var error = request.Text is null ? "Не удалось сохранить файлы." : "Не удалось скопировать текст.";
                if (_answered) Finish(error, false);
                else ShowError(error);
            }
        }
        finally { if (!_closed && !_answered) SetBusy(false); }
    }

    private void ReportProgress(long bytes)
    {
        if (_closed || _finished || !_answered) return;
        if (TotalBytes is > 0 and { } size)
        {
            Progress.Value = Math.Clamp((double)bytes / size, 0, 1);
            Hint.Text = $"{FormatBytes(bytes)} из {FormatBytes(size)}";
        }
        else Hint.Text = $"Получено · {FormatBytes(bytes)}";
    }

    private void Finish(string message, bool success)
    {
        _finished = true;
        SetBusy(false);
        Progress.IsVisible = Progress.IsIndeterminate = CancelButton.IsVisible = false;
        ConfirmButton.Content = "Готово";
        Hint.Text = success ? message : "";
        if (!success) ShowError(message);
        if (_savedPath is not null)
        {
            Alternative.Content = "В папку";
            Alternative.IsVisible = true;
            ToolTip.SetTip(Alternative, "Показать в папке");
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (busy) Problem.IsVisible = false;
        Editor.IsReadOnly = busy || _request is not null;
        ChangeFolder.IsEnabled = !busy;
        PasteButton.IsEnabled = Alternative.IsEnabled = ConfirmButton.IsEnabled = PreviewButton.IsEnabled = !busy;
        RenderTarget();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }

    private void Resize_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginResizeDrag(WindowEdge.SouthEast, e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape) { e.Handled = true; Close(); }
    }
}
