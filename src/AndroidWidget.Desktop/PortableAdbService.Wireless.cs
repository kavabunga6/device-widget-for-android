using System.Net;
using System.Text.RegularExpressions;

namespace AndroidWidget.Desktop;

internal sealed record WirelessTarget(string Endpoint, string? Service = null, string? Serial = null,
    string? DeviceName = null, string? DeviceKey = null);
internal sealed record WirelessResult(bool Connected, string Message, WirelessTarget? Target = null, bool Paired = false);

internal sealed partial class PortableAdbService
{
    internal static bool IsValidEndpoint(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length is < 3 or > 320 || value.Any(char.IsWhiteSpace)) return false;
        var separator = value.LastIndexOf(':');
        if (separator <= 0 || !ushort.TryParse(value[(separator + 1)..], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var port) || port == 0) return false;
        var host = value[..separator];
        return host[0] != '-' && (Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 ||
            host.StartsWith('[') && host.EndsWith(']') && IPAddress.TryParse(host, out _));
    }

    private static string EndpointHost(string endpoint) => endpoint[..endpoint.LastIndexOf(':')];

    public async Task<PortableCommandResult> PairAsync(string endpoint, string code, CancellationToken token)
    {
        if (!IsValidEndpoint(endpoint)) return new(1, "", "Проверьте адрес сопряжения.");
        if (!Regex.IsMatch(code, "^[a-zA-Z0-9]{6,64}$")) return new(1, "", "Проверьте код сопряжения.");
        var result = await RunAsync(["pair", endpoint, code], token, TimeSpan.FromSeconds(45));
        if (!result.IsSuccess) return result;
        return result.Output.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase)
            ? result : new(1, "", "Сопряжение не подтверждено. Проверьте код и порт на телефоне.");
    }

    private async Task<WirelessTarget[]> DiscoverAsync(string serviceType, CancellationToken token)
    {
        var result = await RunAsync(["mdns", "services"], token, CommandTimeout);
        if (!result.IsSuccess) return [];
        var targets = new List<WirelessTarget>();
        foreach (var line in result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = Regex.Split(line.Trim(), @"\s+");
            if (parts.Length >= 3 && parts[1].TrimEnd('.') == serviceType && IsValidEndpoint(parts[2]))
                targets.Add(new(parts[2], parts[0]));
        }
        return targets.ToArray();
    }

    internal static bool Matches(WirelessTarget target, string serial) =>
        string.Equals(target.Endpoint, serial, StringComparison.OrdinalIgnoreCase) ||
        (target.Serial is not null && target.Serial.Equals(serial, StringComparison.Ordinal)) ||
        (target.Service is not null && IsServiceSerial(target.Service, serial));

    private static bool IsServiceSerial(string service, string serial) =>
        serial.TrimEnd('.').Equals(service + "._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase);

    internal static bool IsConnected(WirelessTarget target, PortableAdbDevice device) =>
        device.Wireless && device.Authorized &&
        (target.DeviceKey is not null ? target.DeviceKey == device.Key : Matches(target, device.Serial));

    public async Task<WirelessResult> ConnectAsync(WirelessTarget target, CancellationToken token,
        bool rediscover = false)
    {
        if (!IsValidEndpoint(target.Endpoint) && target.Service is null) return new(false, "Укажите адрес и порт подключения.");
        if (rediscover || target.Service is null)
        {
            if (rediscover && target.Service is { } name)
            {
                var ready = (await ListDevicesAsync(token)).FirstOrDefault(d =>
                    d.Wireless && d.Authorized && IsServiceSerial(name, d.Serial));
                if (ready is not null)
                    return new(true, "Устройство подключено по Wi-Fi ADB", target with { Serial = ready.Serial });
            }
            var services = await DiscoverAsync("_adb-tls-connect._tcp", token);
            var active = target.Service is null
                ? services.FirstOrDefault(x => x.Endpoint == target.Endpoint)
                : services.FirstOrDefault(x => string.Equals(x.Service, target.Service, StringComparison.OrdinalIgnoreCase));
            if (active is not null) target = active with { DeviceName = target.DeviceName, DeviceKey = target.DeviceKey };
            else if (rediscover && target.Service is not null)
                return new(false, "Телефон пока не найден в сети. Проверьте беспроводную отладку.", target);
        }
        if (!IsValidEndpoint(target.Endpoint))
            return new(false, "Адрес подключения пока не найден. Проверьте беспроводную отладку.", target);
        var attempt = await RunAsync(["connect", target.Endpoint], token, TimeSpan.FromSeconds(12));
        string? status = null;
        for (var i = 0; i < 6; i++)
        {
            var match = (await ListDevicesAsync(token)).Where(d => d.Wireless && Matches(target, d.Serial))
                .OrderByDescending(d => d.Authorized).FirstOrDefault();
            if (match is { Authorized: true })
                return new(true, "Устройство подключено по Wi-Fi ADB", target with { Serial = match.Serial });
            status = match?.StateLabel;
            if (i < 5) await Task.Delay(TimeSpan.FromMilliseconds(750), _clock, token);
        }
        return new(false, status ?? (attempt.IsSuccess
            ? "ADB не подтвердил подключение. Проверьте порт беспроводной отладки."
            : attempt.Message), target);
    }

    public async Task<WirelessResult> PairQrAsync(string serviceName, string password, Action<string> status,
        CancellationToken token)
    {
        if (!Regex.IsMatch(serviceName, "^[a-zA-Z0-9._-]{1,80}$") ||
            !Regex.IsMatch(password, "^[a-zA-Z0-9]{8,64}$"))
            return new(false, "Некорректные данные QR-сопряжения.");
        var start = _clock.GetTimestamp();
        while (_clock.GetElapsedTime(start) < TimeSpan.FromMinutes(2))
        {
            token.ThrowIfCancellationRequested();
            var service = (await DiscoverAsync("_adb-tls-pairing._tcp", token))
                .FirstOrDefault(candidate => candidate.Service == serviceName);
            if (service is not null)
            {
                status("Телефон найден. Выполняю сопряжение…");
                var paired = await PairAsync(service.Endpoint, password, token);
                if (!paired.IsSuccess) return new(false, paired.Message);
                status("Сопряжено. Ищу адрес подключения…");
                var host = EndpointHost(service.Endpoint);
                var guid = Regex.Match(paired.Output, @"\[guid=([^\]]+)\]").Groups[1].Value.TrimEnd('.');
                return await CompletePairingAsync(host, guid.Length > 0 ? guid : null, status, token);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(1500), _clock, token);
        }
        return new(false, "Телефон не найден. Обновите QR-код или используйте ручное сопряжение.");
    }

    private async Task<WirelessResult> CompletePairingAsync(string host, string? guid, Action<string> status,
        CancellationToken token)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        waiting.CancelAfter(TimeSpan.FromSeconds(30));
        var start = _clock.GetTimestamp();
        var ct = waiting.Token;
        WirelessTarget? target = guid is null ? null : new("", guid);
        try
        {
            while (_clock.GetElapsedTime(start) < TimeSpan.FromSeconds(30))
            {
                ct.ThrowIfCancellationRequested();
                var found = (await DiscoverAsync("_adb-tls-connect._tcp", ct))
                    .Where(x => EndpointHost(x.Endpoint) == host).ToArray();
                var candidate = guid is null ? (found.Length == 1 ? found[0] : null)
                    : found.FirstOrDefault(x => string.Equals(x.Service, guid, StringComparison.OrdinalIgnoreCase));
                if (candidate is not null) target = candidate;

                // Android can register the paired service with the ADB server before mDNS lists its port.
                if (guid is not null)
                {
                    var automatic = (await ListDevicesAsync(ct)).FirstOrDefault(d =>
                        d.Authorized && d.Wireless && IsServiceSerial(guid, d.Serial));
                    if (automatic is not null)
                        return new(true, "Устройство подключено по Wi-Fi ADB",
                            new(candidate?.Endpoint ?? "", guid, automatic.Serial), Paired: true);
                }
                if (candidate is not null)
                {
                    status("Сопряжено. Проверяю подключение через ADB…");
                    var result = await ConnectAsync(candidate, ct);
                    if (result.Connected) return result with { Paired = true };
                }
                await Task.Delay(TimeSpan.FromMilliseconds(1500), _clock, ct);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (InvalidOperationException) { }
        return new(false, target is null
            ? "Сопряжено. Введите адрес с основного экрана беспроводной отладки."
            : "Сопряжено. Повторите подключение или введите адрес с основного экрана беспроводной отладки.",
            target, Paired: true);
    }
}
