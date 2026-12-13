using AndroidWidget.CompanionHost;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AndroidWidget.Desktop;

internal sealed partial class SettingsWindow
{
    private sealed record DeviceRowState(string Key, string Name, string AndroidVersion, string State,
        bool Authorized, bool Available, bool Wireless, bool Both, bool PreferWifi, string Companion);

    private DeviceRowState[] _devices = [];
    private (WirelessTarget Target, bool? Connected)[] _targets = [];
    private bool _connecting;
    private bool _changingTransport;

    private void CompanionChanged(object? sender, CompanionDeviceState e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_page == SettingsPage.Connections && !_lifetime.IsCancellationRequested)
                RenderConnections();
        });

    private void RenderConnections()
    {
        var settings = _store.Current;
        var error = _runtime.AdbError is not null;
        var devices = _runtime.Devices.Select(d => new DeviceRowState(
            d.Key, d.Name, d.AndroidVersion, d.StateLabel, d.Authorized, d.Authorized && !d.StatusUnavailable,
            d.Wireless, d.HasBothTransports, settings.PreferWifi?.GetValueOrDefault(d.Key) == true,
            d.Authorized && _runtime.HasCompanionUpdate(d.Key) ? $"Доступно обновление до {_runtime.Companion.Bundled?.Label}" :
            _runtime.HostError is not null ? "Служба недоступна" :
            _runtime.IsCompanionConnected(d) ? "Подключён" :
            _runtime.PairingTag(d) is not null ? "Нет связи" : "Нет сопряжения")).ToArray();

        DevicesLabel.Text = devices.Length > 0 && !error ? $"Устройства · {devices.Length}" : "Устройства";
        DeviceHintPanel.IsVisible = devices.Length == 0 || error;
        TroubleshootButton.IsVisible = error;
        DiagnosticShortcut.IsVisible = !error;
        HintTitle.Text = error ? "ADB недоступен" : _runtime.LastRefresh is null ? "Ищу устройства…" : "Телефон не подключён";
        DeviceHint.Text = error ? "Проверьте состояние ADB и обновите список устройств." :
            "Включите отладку на телефоне. Подключите его по USB или отсканируйте QR-код для Wi-Fi.";
        LastDevice.IsVisible = _runtime.LastDeviceName is not null;
        LastDevice.Text = $"Последнее устройство · {_runtime.LastDeviceName}";
        if (!_changingTransport && !_devices.SequenceEqual(devices))
        {
            _devices = devices;
            DeviceList.Children.Clear();
            foreach (var device in devices) DeviceList.Children.Add(DeviceRow(device));
        }
        DeviceList.IsVisible = devices.Length > 0 && !error;
        HostStatus.IsVisible = _runtime.HostError is not null;
        HostStatus.Text = $"Служба компаньона недоступна · {_runtime.HostError}";

        var targets = (settings.KnownWireless ?? []).Select(x => (x, error ? (bool?)null : _runtime.Transports.Any(d =>
            PortableAdbService.IsConnected(x, d)))).ToArray();
        if (!_targets.SequenceEqual(targets))
        {
            _targets = targets;
            WirelessList.Children.Clear();
            foreach (var (target, connected) in _targets)
            {
                if (WirelessList.Children.Count > 0) WirelessList.Children.Add(Rule());
                WirelessList.Children.Add(WirelessRow(target, connected));
            }
        }
        WirelessList.IsVisible = targets.Length > 0;
        WirelessList.IsEnabled = !_connecting;
        AddWifiButton.IsEnabled = !_connecting && !error;
        WifiStatus.Text = targets.Length == 0 ? "Здесь появятся устройства, подключённые по Wi-Fi." :
            error ? null :
            !settings.ReconnectWifi || _targets.All(entry => entry.Target.Service is null)
                ? "Подключение вручную." : _targets.All(entry => entry.Connected == true) ? null :
            _runtime.WirelessStatus ?? "Ожидаю появления телефона в сети.";
        WifiStatus.IsVisible = !string.IsNullOrEmpty(WifiStatus.Text);
    }

    private static Border Rule() => new() { Classes = { "rule" } };

    private Control DeviceRow(DeviceRowState device)
    {
        var title = device.Name;
        if (_devices.Count(d => d.Name == device.Name) > 1)
            title += $" · {LocalMedia.Hash(device.Key)[..4]}";
        var connection = device.Wireless ? "Wi-Fi" : "USB";
        var version = string.IsNullOrWhiteSpace(device.AndroidVersion) ? "" : $" · Android {device.AndroidVersion}";
        var heading = new TextBlock
        {
            Text = title,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeight.SemiBold,
            FontSize = 17
        };
        ToolTip.SetTip(heading, title);
        var status = new TextBlock
        {
            Text = device.Available ? $"{device.State} · {connection}{version}" : $"{connection} · {device.State}",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Classes = { device.Available ? "connected" : "problem" }
        };
        var body = new StackPanel
        {
            Children =
            {
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                    ColumnSpacing = 12,
                    Margin = new Thickness(0, 14),
                    Children =
                    {
                        new Border
                        {
                            Classes = { "miniSlot" }, Width = 42, Height = 46, CornerRadius = new CornerRadius(12),
                            Child = Glyph("M8 2 H16 Q19 2 19 5 V19 Q19 22 16 22 H8 Q5 22 5 19 V5 Q5 2 8 2 M10 18 H14", 24)
                        },
                        new StackPanel
                        {
                            [Grid.ColumnProperty] = 1, Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
                            Children = { heading, status }
                        }
                    }
                }
            }
        };
        var card = new Border { Classes = { "group" }, Child = body };
        if (!device.Authorized) return card;
        if (device.Both)
        {
            var select = new ComboBox
            {
                ItemsSource = new[] { "USB", "Wi-Fi" },
                SelectedIndex = device.PreferWifi ? 1 : 0
            };
            AutomationProperties.SetName(select, $"Основное подключение · {title}");
            select.SelectionChanged += async (_, _) =>
            {
                if (select.SelectedIndex < 0 || _lifetime.IsCancellationRequested || _changingTransport) return;
                // Keep the drop-down attached until it has finished accepting the selection.
                _changingTransport = true;
                DeviceList.IsEnabled = false;
                try
                {
                    _store.SetPreferredTransport(device.Key, select.SelectedIndex == 1);
                    await _runtime.RefreshAsync();
                }
                finally
                {
                    _changingTransport = false;
                    if (!_lifetime.IsCancellationRequested)
                    {
                        DeviceList.IsEnabled = true;
                        RenderCurrentPage();
                    }
                }
            };
            AddSetting("Основное подключение", "При одновременной связи по USB и Wi-Fi", select);
        }
        var open = new Button { Classes = { "panelAction" }, Content = "Открыть" };
        AutomationProperties.SetName(open, $"Открыть компаньон · {title}");
        open.Click += (_, _) =>
        {
            var current = _runtime.Devices.FirstOrDefault(d => d.Key == device.Key && d.Authorized);
            if (current is not null && _runtime.AdbError is null)
                new CompanionWindow(_runtime, current) { Topmost = Topmost }.ShowDialog(this);
        };
        AddSetting("Компаньон", device.Companion, open);
        return card;

        void AddSetting(string label, string hint, Control control)
        {
            control[Grid.ColumnProperty] = 1;
            control.VerticalAlignment = VerticalAlignment.Center;
            body.Children.Add(Rule());
            body.Children.Add(new Grid
            {
                Classes = { "setting" },
                ColumnDefinitions = new ColumnDefinitions("*,124"),
                Children =
                {
                    new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Classes = { "label" }, Text = label },
                            new TextBlock { Classes = { "hint" }, Text = hint }
                        }
                    },
                    control
                }
            });
        }
    }

    private Control WirelessRow(WirelessTarget target, bool? connected)
    {
        var title = new TextBlock
        {
            Text = target.DeviceName ?? (target.Endpoint.Length > 0 ? target.Endpoint : target.Service),
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(title, target.Endpoint.Length > 0 ? target.Endpoint : target.Service);
        var state = new TextBlock
        {
            Text = connected is null ? "Статус недоступен" : connected.Value ? "Подключено" :
                target.Service is null ? "Только вручную" : "Нет связи",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Classes = { connected == true ? "connected" : "subtle" }
        };
        var connect = new Button
        {
            Classes = { "panelAction", "soft" },
            [Grid.ColumnProperty] = 1,
            Content = "Подключить",
            IsVisible = connected == false,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(connect, $"Подключить · {title.Text}");
        connect.Click += async (_, _) => await ConnectAsync(target);
        var forget = new Button
        {
            Classes = { "panelAction", "plain" },
            [Grid.ColumnProperty] = 2,
            Content = "Забыть",
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(forget, $"Забыть · {title.Text}");
        ToolTip.SetTip(forget, "Удалить адрес из виджета. Сопряжение на телефоне сохранится.");
        forget.Click += (_, _) =>
        {
            ConnectionFeedback.IsVisible = false;
            _runtime.ForgetWireless(target);
        };
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8,
            Children =
            {
                new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { title, state } },
                connect, forget
            }
        };
    }

    private async Task ConnectAsync(WirelessTarget target)
    {
        if (_connecting || _lifetime.IsCancellationRequested || _runtime.AdbError is not null) return;
        _connecting = true;
        WirelessList.IsEnabled = AddWifiButton.IsEnabled = false;
        _runtime.SetWirelessDialog(true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        try
        {
            SetConnectionFeedback("Восстанавливаю Wi-Fi…");
            var result = await _runtime.Adb.ConnectAsync(target, token, rediscover: target.Service is not null);
            result = await _runtime.AcceptWirelessAsync(result, token);
            SetConnectionFeedback(result.Message, !result.Connected);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            SetConnectionFeedback("ADB не ответил вовремя. Повторите подключение.", true);
        }
        catch (Exception ex) { SetConnectionFeedback(ex.Message, true); }
        finally
        {
            _runtime.SetWirelessDialog(false);
            _connecting = false;
            if (!_lifetime.IsCancellationRequested) RenderCurrentPage();
        }
    }

    private void SetConnectionFeedback(string message, bool error = false)
    {
        if (_lifetime.IsCancellationRequested) return;
        ConnectionFeedback.Text = message;
        ConnectionFeedback.IsVisible = true;
        ConnectionFeedback.Classes.Set("problem", error);
        ToolTip.SetTip(ConnectionFeedback, message);
    }

    private async void Refresh_Click(object? sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        if (!_connecting) ConnectionFeedback.IsVisible = false;
        try { await _runtime.RefreshAsync(); }
        finally { if (!_lifetime.IsCancellationRequested) RefreshButton.IsEnabled = true; }
    }

    private void Diagnostics_Click(object? sender, RoutedEventArgs e) => Navigate(SettingsPage.Diagnostics);
    private void Wireless_Click(object? sender, RoutedEventArgs e)
    {
        ConnectionFeedback.IsVisible = false;
        _wireless();
    }
}
