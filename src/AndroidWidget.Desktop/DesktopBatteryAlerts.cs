namespace AndroidWidget.Desktop;

// Fed by normal status updates only. A short USB/Wi-Fi handoff must not reset a crossing.
internal sealed class DesktopBatteryAlerts(TimeProvider? clock = null)
{
    private const int Hysteresis = 3;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Level> _levels = new(StringComparer.Ordinal);

    public void Clear() => _levels.Clear();

    public void ForgetInactive()
    {
        var cutoff = _clock.GetUtcNow().AddMinutes(-30);
        foreach (var (key, level) in _levels)
            if (level.Updated < cutoff) _levels.Remove(key);
    }

    public string? Observe(PortableAdbDevice device, DesktopSettings settings)
    {
        if (!settings.BatteryAlerts || !device.Authorized || device.StatusUnavailable ||
            device.BatteryPercent is not int percent || percent is < 0 or > 100)
            return null;

        var low = settings.LowBatteryPercent;
        var high = settings.HighBatteryPercent;
        var now = _clock.GetUtcNow();
        if (!_levels.TryGetValue(device.Key, out var level))
        {
            // Connecting or enabling alerts establishes a baseline, never a notification.
            _levels[device.Key] = new(percent, device.IsCharging, percent > low, percent < high, now);
            return null;
        }

        var crossedLow = level.LowArmed && level.Percent > low && percent <= low;
        var crossedHigh = level.HighArmed && level.Percent < high && percent >= high;
        _levels[device.Key] = new(percent, device.IsCharging,
            percent >= low + Hysteresis || (level.LowArmed && percent > low),
            percent <= high - Hysteresis || (level.HighArmed && percent < high), now);

        if (crossedLow && device.IsCharging is not true)
            return $"Низкий заряд · {percent}%";
        // The system can switch to NOT_CHARGING on the very sample that reaches a charge limit.
        if (crossedHigh && (device.IsCharging is not false || level.Charging is true))
            return $"Заряд достиг {percent}%";
        return null;
    }

    private readonly record struct Level(int Percent, bool? Charging, bool LowArmed, bool HighArmed, DateTimeOffset Updated);
}
