using System.Security.Cryptography;
using AndroidWidget.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using QRCoder;

namespace AndroidWidget.Desktop;

internal sealed partial class WirelessAdbWindow : Window
{
    private readonly DesktopRuntime _runtime;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _qrSession;
    private Bitmap? _qrBitmap;
    private WirelessTarget? _pendingTarget;
    private readonly DispatcherTimer _countdown = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset _deadline;
    private bool _busy;
    private bool _opened;

    public WirelessAdbWindow(DesktopRuntime runtime)
    {
        _runtime = runtime;
        InitializeComponent();
        VersionText.Text = ProductVersion.ProductLabel;
        _countdown.Tick += (_, _) => RenderCountdown();
        Opened += Window_Opened;
        Closed += Window_Closed;
    }

    private async void Window_Opened(object? sender, EventArgs e)
    {
        if (_opened) return;
        _opened = true;
        _runtime.SetWirelessDialog(true);
        await StartQrPairingAsync();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        if (_opened) _runtime.SetWirelessDialog(false);
        _opened = false;
        StopQr();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void StopQr(string message = "Поиск остановлен")
    {
        _countdown.Stop();
        var session = _qrSession;
        _qrSession = null;
        session?.Cancel();
        QrImage.Source = null;
        _qrBitmap?.Dispose();
        _qrBitmap = null;
        QrPlaceholder.IsVisible = true;
        StopQrButton.IsVisible = false;
        CountdownText.Text = message;
    }

    private void StopQrButton_Click(object? sender, RoutedEventArgs e)
    {
        StopQr();
        SetStatus("Можно создать новый QR-код или подключиться вручную.");
    }

    private void RenderCountdown()
    {
        var seconds = Math.Max(0, (int)Math.Ceiling((_deadline - DateTimeOffset.UtcNow).TotalSeconds));
        CountdownText.Text = $"Осталось {seconds / 60:00}:{seconds % 60:00}";
    }

    private async void NewQrButton_Click(object? sender, RoutedEventArgs e) => await StartQrPairingAsync();

    private async Task StartQrPairingAsync()
    {
        if (_busy || !_opened) return;
        StopQr();
        SetPending(null);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _qrSession = session;
        var outcome = "Поиск завершён";
        try
        {
            var serviceName = $"studio-{RandomText(10)}";
            var password = RandomText(16);
            var payload = $"WIFI:T:ADB;S:{serviceName};P:{password};;";
            using var stream = new MemoryStream(PngByteQRCodeHelper.GetQRCode(payload, QRCodeGenerator.ECCLevel.Q, 12));
            QrImage.Source = _qrBitmap = new Bitmap(stream);
            QrPlaceholder.IsVisible = false;
            StopQrButton.IsVisible = true;
            _deadline = DateTimeOffset.UtcNow.AddMinutes(2);
            session.CancelAfter(TimeSpan.FromMinutes(2));
            RenderCountdown();
            _countdown.Start();
            SetStatus("Ожидаю сканирования QR-кода…");
            var result = await _runtime.Adb.PairQrAsync(serviceName, password, message =>
            {
                if (_qrSession == session && !session.IsCancellationRequested) SetStatus(message);
            }, session.Token);
            if (_qrSession != session) return;
            result = await _runtime.AcceptWirelessAsync(result, session.Token);
            if (_qrSession != session) return;
            outcome = result.Connected ? "Подключено" : result.Paired ? "Сопряжено" : "Поиск завершён";
            if (result.Paired && !result.Connected) SetPending(result.Target);
            SetStatus(result.Message, !result.Connected);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
            outcome = "Срок действия истёк";
            if (_qrSession == session) SetStatus("Время истекло. Если сопряжение состоялось, введите адрес подключения.", true);
        }
        catch (Exception ex)
        {
            if (_qrSession == session) SetStatus(ex.Message, true);
        }
        finally
        {
            if (_qrSession == session) StopQr(outcome);
        }
    }

    private static string RandomText(int length)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return string.Create(length, alphabet, static (span, chars) =>
        {
            for (var index = 0; index < span.Length; index++)
                span[index] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        });
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private async void PairButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var endpoint = PairEndpointText.Text?.Trim() ?? "";
        if (!PortableAdbService.IsValidEndpoint(endpoint))
        {
            SetStatus("Проверьте адрес и порт сопряжения.", true);
            return;
        }
        var code = (PairCodeText.Text ?? string.Empty).Trim();
        if (code.Length != 6 || code.Any(character => !char.IsAsciiDigit(character)))
        {
            SetStatus("Код сопряжения должен состоять из шести цифр.", true);
            return;
        }

        try
        {
            StopQr();
            SetPending(null);
            SetBusy(true, "Выполняю защищённое сопряжение…");
            var result = await _runtime.Adb.PairAsync(endpoint, code, _lifetime.Token);
            SetStatus(result.IsSuccess
                ? "Сопряжение выполнено ✓ Теперь укажите адрес подключения с основного экрана беспроводной отладки."
                : result.Message, !result.IsSuccess);
            if (result.IsSuccess && _opened)
            {
                CountdownText.Text = "Сопряжено";
                PairCodeText.Clear();
                ConnectEndpointText.Focus();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void ConnectButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var endpoint = ConnectEndpointText.Text?.Trim() ?? "";
        if (!PortableAdbService.IsValidEndpoint(endpoint))
        {
            SetStatus("Проверьте адрес и порт подключения.", true);
            return;
        }

        await ConnectAsync(new WirelessTarget(endpoint));
    }

    private void SetPending(WirelessTarget? target)
    {
        _pendingTarget = target;
        RetryButton.IsVisible = target is not null;
        if (target is not null && string.IsNullOrWhiteSpace(ConnectEndpointText.Text))
            ConnectEndpointText.Text = target.Endpoint;
    }

    private async void RetryButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!_busy && _pendingTarget is { } target) await ConnectAsync(target, retry: true);
    }

    private async Task ConnectAsync(WirelessTarget target, bool retry = false)
    {
        StopQr(retry ? "Сопряжено" : "Поиск остановлен");
        try
        {
            SetBusy(true, "Подключаю устройство…");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            var token = timeout.Token;
            var attempt = await _runtime.Adb.ConnectAsync(target, token, rediscover: retry);
            var result = await _runtime.AcceptWirelessAsync(attempt, token);
            if (result.Connected)
            {
                SetPending(null);
                CountdownText.Text = "Подключено";
            }
            SetStatus(result.Message, !result.Connected);
        }
        catch (OperationCanceledException)
        {
            if (_opened) SetStatus("ADB не ответил вовремя. Проверьте адрес и повторите подключение.", true);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        NewQrButton.IsEnabled = !busy;
        RetryButton.IsEnabled = !busy;
        PairButton.IsEnabled = !busy;
        ConnectButton.IsEnabled = !busy;
        PairEndpointText.IsEnabled = !busy;
        PairCodeText.IsEnabled = !busy;
        ConnectEndpointText.IsEnabled = !busy;
        if (status is not null)
            SetStatus(status);
    }

    private void SetStatus(string message, bool error = false)
    {
        StatusText.Text = message;
        ToolTip.SetTip(StatusText, message);
        StatusText.Classes.Set("error", error);
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();
}
