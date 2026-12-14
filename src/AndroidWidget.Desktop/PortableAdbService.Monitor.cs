using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using AndroidWidget.Protocol;

namespace AndroidWidget.Desktop;

internal sealed partial class PortableAdbService
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(8);
    private readonly ConcurrentDictionary<string, DeviceInfo> _properties = new(StringComparer.Ordinal);
    private volatile bool _tracking;
    public bool Tracking => _tracking;

    // Treat stdout as invalidation signals. Always read a complete snapshot after an event:
    // chunks may contain partial or multiple frames, including a zero-length device list.
    public async Task WatchDevicesAsync(Action invalidate, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var info = new ProcessStartInfo(_tools.Adb)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                info.ArgumentList.Add("track-devices");
                using var process = new Process { StartInfo = info };
                if (!process.Start()) throw new IOException("ADB tracker did not start.");
                Interlocked.Increment(ref _launches);
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var stdout = process.StandardOutput;
                using var stderr = process.StandardError;
                var error = stderr.BaseStream.CopyToAsync(Stream.Null, lifetime.Token);
                Task<int>? pending = null;
                try
                {
                    var buffer = new byte[4096];
                    lifetime.CancelAfter(TimeSpan.FromSeconds(15));
                    while (!token.IsCancellationRequested)
                    {
                        // Cancellation may not interrupt a read on a redirected Windows pipe.
                        // Release the wait first so that finally can stop our client and close the pipe.
                        pending = stdout.BaseStream.ReadAsync(buffer.AsMemory(), lifetime.Token).AsTask();
                        if (await pending.WaitAsync(lifetime.Token).ConfigureAwait(false) == 0) break;
                        pending = null;
                        lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                        _tracking = true;
                        invalidate();
                    }
                }
                finally
                {
                    _tracking = false;
                    lifetime.Cancel();
                    await StopClientAsync(process).ConfigureAwait(false);
                    if (pending is not null) _ = ObserveAsync(pending);
                    _ = ObserveAsync(error);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) { Trace.WriteLine($"ADB tracker: {ex.GetType().Name}"); }
            if (token.IsCancellationRequested) break;
            invalidate();
            try { await Task.Delay(TimeSpan.FromMinutes(1), token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task<IReadOnlyList<PortableAdbDevice>> ListDevicesAsync(CancellationToken token)
    {
        var result = await RunAsync(["devices", "-l"], token, TimeSpan.FromSeconds(10));
        if (!result.IsSuccess) throw new InvalidOperationException(result.Message);
        return result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).Where(line => !line.StartsWith("List of devices") && !line.StartsWith('*'))
            .Select(ParseDevice).OfType<PortableAdbDevice>().DistinctBy(device => device.Serial).ToArray();
    }

    private static PortableAdbDevice? ParseDevice(string line)
    {
        var parts = Regex.Split(line, @"\s+");
        if (parts.Length < 2 || parts[1] is not ("device" or "offline" or "unauthorized" or "recovery"
            or "sideload" or "bootloader" or "authorizing" or "no" or "rescue")) return null;
        var model = parts.FirstOrDefault(part => part.StartsWith("model:", StringComparison.OrdinalIgnoreCase))?[6..]
            ?.Replace('_', ' ') ?? "Android";
        var wireless = parts[0].Contains(':') || parts[0].Contains("._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase);
        var transportId = parts.FirstOrDefault(part => part.StartsWith("transport_id:", StringComparison.Ordinal))?[13..];
        return new(parts[0], model, "", "", null, wireless, parts[1], true, false, TransportId: transportId);
    }

    public async Task<PortableAdbDevice[]> DescribeAsync(IReadOnlyList<PortableAdbDevice> transports,
        CancellationToken token)
    {
        var connected = transports.Where(d => d.Authorized).Select(d => d.Serial).ToHashSet(StringComparer.Ordinal);
        foreach (var old in _properties.Keys.Where(key => !connected.Contains(key))) _properties.TryRemove(old, out _);
        return await Task.WhenAll(transports.Select(async d =>
        {
            if (!d.Authorized) return d;
            if (!_properties.TryGetValue(d.Serial, out var info) || info.TransportId != d.TransportId)
            {
                var result = await RunDeviceAsync(d.Serial, ["shell",
                    "getprop ro.product.manufacturer; getprop ro.product.model; getprop ro.build.version.release; getprop ro.serialno"],
                    token, CommandTimeout);
                if (!result.IsSuccess) return d;
                var lines = result.Output.Replace("\r", "").Split('\n', StringSplitOptions.TrimEntries);
                if (lines.Length < 4) return d;
                info = new(lines[0], lines[1], lines[2], ValidHardwareSerial(lines[3]) ? lines[3] : null, d.TransportId);
                _properties[d.Serial] = info;
            }
            return d with
            {
                Name = string.IsNullOrWhiteSpace(info.Model) ? d.Name : info.Model,
                Manufacturer = info.Manufacturer,
                AndroidVersion = info.AndroidVersion,
                HardwareSerial = info.Serial
            };
        }));
    }

    internal static PortableAdbDevice[] Identify(PortableAdbDevice[] transports)
    {
        var identified = new List<PortableAdbDevice>();
        foreach (var group in transports.GroupBy(d => d.HardwareSerial, StringComparer.Ordinal))
        {
            var members = group.ToArray();
            if (group.Key is null || members.Any(d => !d.Wireless && d.Serial != group.Key) ||
                members.Any(d => d.Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase)) ||
                members.Select(d => (d.Manufacturer, d.Name)).Distinct().Count() != 1 ||
                members.Count(d => d.Wireless) > 1 || members.Count(d => !d.Wireless) > 1)
            {
                identified.AddRange(members.Select(d => d with { HardwareSerial = null }));
                continue;
            }
            foreach (var member in members)
                identified.Add(member with
                {
                    DeviceKey = "android-" + LocalMedia.Hash(group.Key),
                    HasBothTransports = members.Length > 1
                });
        }
        return identified.ToArray();
    }

    private static bool ValidHardwareSerial(string value) =>
        value.Length is >= 4 and <= 128 && IsValidSerial(value) &&
        value.ToLowerInvariant() is not ("unknown" or "null" or "none" or "0123456789abcdef" or "1234567890") &&
        value.Distinct().Count() > 1;

    public async Task<PortableAdbDevice> ReadStatusAsync(PortableAdbDevice device,
        DeviceStatusMessage? companion, CancellationToken token, bool requireUnlockedEvidence = false)
    {
        if (!device.Authorized) return device;
        if (companion is not null && !requireUnlockedEvidence)
            return device with
            {
                BatteryPercent = companion.BatteryPercent,
                IsCharging = companion.IsCharging,
                ScreenOn = companion.IsScreenOn,
                Locked = companion.IsLocked
            };

        const string query = "dumpsys battery | grep -E 'level:|status:'; " +
            "dumpsys power | grep -E 'mWakefulness=|Display Power: state=|mInteractive=|mScreenOn='; " +
            "dumpsys window policy | grep -E 'mShowingLockscreen|mKeyguardShowing|isStatusBarKeyguard|keyguardShowing|mInputRestricted|showing='; true";
        var result = await RunDeviceAsync(device.Serial, ["shell", query], token, CommandTimeout);
        if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.Output)) return device with { StatusUnavailable = true };
        var match = Regex.Match(result.Output, @"(?m)^\s*level:\s*(\d+)");
        int? battery = match.Success && int.TryParse(match.Groups[1].Value, out var value) && value <= 100 ? value : null;
        // Android BatteryManager status: CHARGING, FULL, DISCHARGING, NOT_CHARGING.
        bool? charging = Regex.Match(result.Output, @"(?m)^\s*status:\s*(\d+)").Groups[1].Value switch
        {
            "2" or "5" => true,
            "3" or "4" => false,
            _ => null
        };
        var off = Regex.IsMatch(result.Output,
            @"mWakefulness=Asleep|Display Power:\s*state=OFF|mInteractive=false|mScreenOn=false", RegexOptions.IgnoreCase);
        var locked = Regex.IsMatch(result.Output,
            @"mShowingLockscreen=true|mKeyguardShowing=true|isStatusBarKeyguard=true|keyguardShowing=true|mInputRestricted=true|\bshowing=true",
            RegexOptions.IgnoreCase);
        // A missing "locked" flag is not an affirmative answer. Refuse direct input on
        // Android builds where the system status dump cannot establish both conditions.
        if (requireUnlockedEvidence)
        {
            var interactive = Regex.IsMatch(result.Output,
                @"mWakefulness=Awake\b|Display Power:\s*state=ON\b|mInteractive=true\b|mScreenOn=true\b", RegexOptions.IgnoreCase);
            var unlocked = Regex.IsMatch(result.Output,
                @"\b(mShowingLockscreen|mKeyguardShowing|isStatusBarKeyguard|keyguardShowing|mInputRestricted|showing)=false\b",
                RegexOptions.IgnoreCase);
            if (!interactive || !unlocked) return device with { StatusUnavailable = true };
        }
        return device with { BatteryPercent = battery, IsCharging = charging, ScreenOn = !off, Locked = locked };
    }

    private sealed record DeviceInfo(string Manufacturer, string Model, string AndroidVersion, string? Serial, string? TransportId);
}
