using AndroidWidget.CompanionHost;
using AndroidWidget.Core;
using AndroidWidget.Protocol;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AndroidWidget.Desktop;

internal sealed partial class CompanionWindow : Window
{
    private readonly DesktopRuntime _runtime;
    private readonly PortableAdbDevice _device;
    private string Serial => _runtime.AdbError is null &&
        _runtime.Devices.FirstOrDefault(d => d.Key == _device.Key && d.Authorized) is { } current
            ? current.Serial : throw new InvalidOperationException("Сначала подключите телефон.");
    private readonly CancellationTokenSource _lifetime = new();
    private CompanionPackageStatus _package = new(DesktopCompanionState.Unknown);
    private bool _paired;
    private bool _connected;
    private bool _busy;
    private readonly DispatcherTimer _codeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private PairingSession? _pairing;

    public CompanionWindow(DesktopRuntime runtime, PortableAdbDevice device)
    {
        _runtime = runtime;
        _device = device;
        InitializeComponent();
        _codeTimer.Tick += (_, _) => CheckPairingLink();
        SetBusy(true);
        VersionText.Text = ProductVersion.ProductLabel;
        DeviceNameText.Text = device.Name;
        RefreshPairingState();
        RenderHostStatus();
        _runtime.CompanionDeviceChanged += Runtime_CompanionDeviceChanged;
        Opened += Window_Opened;
        Closed += Window_Closed;
    }

    private async void Window_Opened(object? sender, EventArgs e) => await RefreshStateAsync();

    private void Window_Closed(object? sender, EventArgs e)
    {
        _runtime.CompanionDeviceChanged -= Runtime_CompanionDeviceChanged;
        _codeTimer.Stop();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private async Task RefreshStateAsync()
    {
        try
        {
            SetBusy(true, "Проверяю компаньон…");
            _package = await _runtime.Companion.GetStateAsync(Serial, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            _runtime.ReportCompanionStatus(_device.Key, _package);
            RefreshPairingState();
            RenderState();
            RenderHostStatus();
            SetStatus(string.Empty);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _package = new(DesktopCompanionState.Unknown);
            RenderState();
            SetStatus(ex.Message, true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RenderState()
    {
        var state = _package.State;
        var bundled = _runtime.Companion.Bundled;
        var installed = _package.Installed;
        var hasApp = state is DesktopCompanionState.Installed or DesktopCompanionState.UpdateAvailable;
        var showBuild = installed is not null && bundled is not null &&
            installed.Label == bundled.Label && installed.Code != bundled.Code;
        string VersionLabel(CompanionVersion version) =>
            showBuild ? $"{version.Label} · сборка {version.Code}" : version.Label;
        PackageVersionText.Text = installed is not null ? $"На телефоне {VersionLabel(installed)}"
            : hasApp ? "Версия на телефоне неизвестна" : "Компаньон на телефоне";
        BundleText.Text = bundled is not null ? $"В виджете {VersionLabel(bundled)}" : "В сборке нет APK";
        CompanionStateText.Text = state switch
        {
            DesktopCompanionState.UpdateAvailable => "Доступно обновление",
            DesktopCompanionState.NotInstalled or DesktopCompanionState.Unavailable => "Не установлен",
            DesktopCompanionState.Installed when installed is null => "Проверка обновлений недоступна",
            DesktopCompanionState.Installed when bundled is not null && installed.Code > bundled.Code => "На телефоне версия новее",
            DesktopCompanionState.Installed when _connected => "Подключён",
            DesktopCompanionState.Installed when _paired => "Сопряжён · ожидает подключения",
            DesktopCompanionState.Installed => "Требуется сопряжение",
            _ => "Не удалось проверить установку"
        };
        CompanionStateText.Classes.Set("connected", state == DesktopCompanionState.UpdateAvailable ||
            _connected && state == DesktopCompanionState.Installed && installed is not null);
        CompanionActionButton.Content = state switch
        {
            DesktopCompanionState.Installed => _paired ? "Открыть" : "Сопрячь",
            DesktopCompanionState.UpdateAvailable => "Обновить",
            DesktopCompanionState.NotInstalled => "Установить",
            _ => "Повторить"
        };
        CompanionActionButton.IsEnabled = !_busy;
        NewCodeButton.IsEnabled = !_busy && hasApp;
        OpenInstalledButton.IsVisible = state == DesktopCompanionState.UpdateAvailable;
        OpenInstalledButton.IsEnabled = !_busy;
        OpenInstalledButton.Content = _paired ? "Открыть" : "Сопрячь";
    }

    private async void CompanionActionButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        try
        {
            if (_package.State is DesktopCompanionState.Unknown or DesktopCompanionState.Unavailable)
            {
                await RefreshStateAsync();
                return;
            }
            RefreshPairingState();
            var token = _lifetime.Token;
            var serial = Serial;
            if (sender != OpenInstalledButton &&
                _package.State is (DesktopCompanionState.NotInstalled or DesktopCompanionState.UpdateAvailable))
            {
                var updating = _package.State == DesktopCompanionState.UpdateAvailable;
                SetBusy(true, updating ? "Обновляю компаньон…" : "Устанавливаю компаньон…");
                var (package, error) = await _runtime.Companion.InstallOrUpdateAsync(_device.Key, serial, _package, token);
                token.ThrowIfCancellationRequested();
                _package = package;
                _runtime.ReportCompanionStatus(_device.Key, package);
                RenderState();
                if (error is not null)
                {
                    SetStatus(error, true);
                    return;
                }
                var version = package.Installed!.Label;
                var message = updating ? $"Компаньон обновлён до {version}" : $"Компаньон {version} установлен";
                _runtime.Publish(_device.Key, _device.Name, message, "Приложения", notify: false);
                RefreshPairingState();
                if (updating)
                {
                    // Only resume an existing pairing. A new pair requires a separate click.
                    SetStatus(message);
                    if (_paired)
                    {
                        var open = await _runtime.Companion.OpenSavedAsync(serial, token);
                        if (!open.IsSuccess)
                            SetStatus($"{message}. Для восстановления связи нажмите «Открыть».", true);
                    }
                    return;
                }
            }

            SetBusy(true, _paired ? "Восстанавливаю связь…" : "Создаю ссылку сопряжения…");
            if (!_paired)
            {
                var result = await CreateAndOpenPairingAsync();
                SetStatus(result.IsSuccess ? "Ссылка открыта на телефоне." : result.Message, !result.IsSuccess);
                return;
            }

            var response = await _runtime.Companion.OpenSavedAsync(serial, token);
            if (!response.IsSuccess) { SetStatus(response.Message, true); return; }
            await WaitForCompanionConnectionAsync(TimeSpan.FromSeconds(6));
            RefreshPairingState();
            SetStatus(_connected ? "Компаньон подключён." :
                "Связь пока не восстановлена. Проверьте компаньон на телефоне. Новый код нужен только при потере сопряжения.",
                !_connected);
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

    private async void NewCodeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        try
        {
            SetBusy(true, "Создаю одноразовый код…");
            var opened = await CreateAndOpenPairingAsync();
            SetStatus(opened.IsSuccess
                ? "Ссылка открыта в компаньоне на телефоне ✓"
                : $"Не удалось открыть на телефоне: {opened.Message}", !opened.IsSuccess);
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

    private async void CopyPairingButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!CheckPairingLink() || GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        try
        {
            var pairing = _pairing!;
            await clipboard.SetTextAsync(pairing.Uri);
            if (_pairing == pairing && CheckPairingLink()) PairingHintText.Text = "Ссылка скопирована";
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private void Runtime_CompanionDeviceChanged(object? sender, CompanionDeviceState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetime.IsCancellationRequested || !_runtime.BelongsTo(_device, state.ClientTag)) return;
            var wasConnected = _connected;
            RefreshPairingState();
            CheckPairingLink();
            if (!_busy && !wasConnected && _connected) SetStatus("Компаньон подключён.");
            RenderHostStatus();
            RenderState();
        });
    }

    private async Task<PortableCommandResult> CreateAndOpenPairingAsync()
    {
        if (_runtime.HostError is not null)
            return new PortableCommandResult(1, "", $"Локальная служба недоступна: {_runtime.HostError}");

        var serial = Serial;
        var token = _lifetime.Token;
        var reverse = await _runtime.Companion.PrepareReverseAsync(serial, ProtocolConstants.DefaultPort, token);
        if (!reverse.IsSuccess) return reverse;
        token.ThrowIfCancellationRequested();

        var pairing = _runtime.Host.CreatePairingSession(_device.Key, "127.0.0.1");
        _pairing = pairing;
        PairCodeText.Text = $"{pairing.Code[..3]} {pairing.Code[3..]}";
        PairingUriText.Text = pairing.Uri;
        CopyPairingButton.IsEnabled = true;
        PairingHintText.Text = $"Код действует до {pairing.ExpiresAt.ToLocalTime():HH:mm:ss}";
        _codeTimer.Start();
        return await _runtime.Companion.OpenPairingAsync(serial, pairing.Uri, token);
    }

    private bool CheckPairingLink()
    {
        if (_pairing is not { } pairing) return false;
        if (_runtime.Host.IsPairingActive(_device.Key, pairing.Code)) return true;
        _codeTimer.Stop();
        _pairing = null;
        PairCodeText.Text = "— — —   — — —";
        PairingUriText.Text = string.Empty;
        CopyPairingButton.IsEnabled = false;
        PairingHintText.Text = pairing.ExpiresAt <= DateTimeOffset.UtcNow
            ? "Срок действия кода истёк." : "Одноразовая ссылка больше не действует.";
        return false;
    }

    private async Task WaitForCompanionConnectionAsync(TimeSpan timeout)
    {
        var expiresAt = DateTimeOffset.UtcNow.Add(timeout);
        while (!_connected && DateTimeOffset.UtcNow < expiresAt)
            await Task.Delay(TimeSpan.FromMilliseconds(100), _lifetime.Token);
    }

    private void RefreshPairingState()
    {
        _paired = _runtime.PairingTag(_device) is not null;
        _connected = _runtime.IsCompanionConnected(_device);
    }

    private void RenderHostStatus()
    {
        var status = _runtime.Host.Devices.FirstOrDefault(d => d.IsConnected && _runtime.BelongsTo(_device, d.ClientTag))?.Status;
        HostStatusText.Classes.Set("problem", _runtime.HostError is not null);
        HostStatusText.Classes.Set("connected", _connected && status?.HasNotificationAccess == true);
        HostStatusText.Text = _runtime.HostError is not null
            ? $"Локальная служба недоступна · {_runtime.HostError}"
            : _connected && status is not null
                ? status.HasNotificationAccess ? "Доступ к уведомлениям разрешён." : "Доступ к уведомлениям выключен на телефоне."
                : _paired ? "Связь можно восстановить без нового кода." : "При подключении подтвердите запросы на телефоне.";
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        if (status is not null)
            SetStatus(status);
        if (busy)
        {
            CompanionActionButton.IsEnabled = false;
            OpenInstalledButton.IsEnabled = false;
            NewCodeButton.IsEnabled = false;
        }
        else if (!_lifetime.IsCancellationRequested)
            RenderState();
    }

    private void SetStatus(string message, bool error = false)
    {
        StatusText.Text = message;
        ToolTip.SetTip(StatusText, message);
        StatusText.Classes.Set("problem", error);
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();
}
