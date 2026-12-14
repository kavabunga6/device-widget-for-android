using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AndroidWidget.Desktop;

internal sealed record PortableAdbDevice(string Serial, string Name, string Manufacturer,
    string AndroidVersion, int? BatteryPercent, bool Wireless, string AdbState, bool ScreenOn, bool Locked,
    string? HardwareSerial = null, string? DeviceKey = null, bool HasBothTransports = false, string? TransportId = null,
    bool StatusUnavailable = false, bool? IsCharging = null)
{
    public bool Authorized => AdbState == "device";
    public string Key => DeviceKey ?? Serial;
    public string StateLabel => AdbState switch
    {
        "device" when StatusUnavailable => "Статус недоступен",
        "device" => "Подключено",
        "unauthorized" => "Разрешите отладку на телефоне",
        "offline" => "Нет связи с телефоном",
        "authorizing" => "Ожидаю разрешения на телефоне",
        "no" => "Нет доступа к USB-устройству",
        _ => $"ADB · {AdbState}"
    };
}
internal sealed record PortableCommandResult(int ExitCode, string Output, string Error)
{
    public bool IsSuccess => ExitCode == 0;
    public string Message => string.IsNullOrWhiteSpace(Error) ? Output.Trim() : Error.Trim();
}
internal sealed record PortableBinaryResult(PortableCommandResult Command, byte[] Data);
internal sealed record PortableRemoteEntry(string Name, string Path, bool IsDirectory)
{
    public override string ToString() => IsDirectory ? $"📁 {Name}" : $"📄 {Name}";
}
internal sealed record PortableRecordingEnded(PortableAdbDevice Device, string OutputPath, bool Saved, string? Error);

internal sealed partial class PortableAdbService : ITransferClient, IPhotoClient
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Encoding Windows1251 = CreateWindows1251();
    private readonly DesktopToolResolver _tools = new();

    public Task<PortableCommandResult> PushAsync(string serial, string localPath, CancellationToken token) =>
        PushAsync(serial, localPath, null, token);

    public async Task<PortableCommandResult> PushAsync(string serial, string localPath, IProgress<double>? progress,
        CancellationToken token)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(localPath));
        if (string.IsNullOrEmpty(name)) return new(1, "", "Выберите файл или папку, а не корень диска.");
        var remote = $"/sdcard/Download/{name}";
        var size = progress is not null && File.Exists(localPath) ? new FileInfo(localPath).Length : 0;
        var observer = size >= 1024 * 1024 ? new TransferProgress(progress!) : null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var monitor = observer is null ? Task.CompletedTask
            : ObservePushAsync(serial, remote, size, observer, lifetime.Token);
        try
        {
            return await RunAsync(["-s", serial, "push", localPath, remote], token,
                TimeSpan.FromMinutes(10), observer ?? progress).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            await monitor.ConfigureAwait(false);
        }
    }

    // Some clients suppress terminal progress on a redirected pipe. Check only a long-running file,
    // require increasing sizes and stop polling as soon as the client supplies its own percentage.
    private async Task ObservePushAsync(string serial, string remote, long size, TransferProgress observer,
        CancellationToken token)
    {
        long previous = -1;
        try
        {
            while (!observer.Reported)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                if (observer.Reported) break;
                var result = await RunDeviceAsync(serial, ["shell", "stat", "-c", "%s",
                    DesktopCompanionInstaller.QuoteForRemoteShell(remote)], token, TimeSpan.FromSeconds(3))
                    .ConfigureAwait(false);
                if (!result.IsSuccess || !long.TryParse(result.Output.Trim(), out var bytes)) continue;
                if (previous >= 0 && bytes > previous && bytes < size && !observer.Reported)
                    observer.Estimate((double)bytes / size);
                previous = bytes;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Trace.WriteLine($"Transfer progress: {ex.GetType().Name}"); }
    }

    private sealed class TransferProgress(IProgress<double> sink) : IProgress<double>
    {
        private volatile bool _reported;
        public bool Reported => _reported;
        public void Estimate(double value) => sink.Report(value);
        public void Report(double value)
        {
            if (value > 0) _reported = true;
            sink.Report(value);
        }
    }

    public Task<PortableCommandResult> RunDeviceAsync(string serial, IEnumerable<string> arguments,
        CancellationToken token, TimeSpan? timeout = null) =>
        RunAsync(["-s", serial, .. arguments], token, timeout ?? TimeSpan.FromSeconds(30));

    public async Task<IReadOnlyList<PortableRemoteEntry>> ListDirectoryAsync(string serial, string path,
        CancellationToken token, bool newestFirst = false)
    {
        var result = await RunDeviceAsync(serial, ["shell", "ls", newestFirst ? "-1Apt" : "-1Ap",
            "--", DesktopCompanionInstaller.QuoteForRemoteShell(path)], token);
        if (!result.IsSuccess)
            throw new InvalidOperationException(result.Message);
        var entries = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(name => name.TrimEnd('/') is not ("" or "." or "..") && !name.TrimEnd('/').Contains('/'))
            .Select(rawName =>
            {
                var directory = rawName.EndsWith('/');
                var cleanName = rawName.TrimEnd('/');
                return new PortableRemoteEntry(RepairUtf8Mojibake(cleanName), $"{path.TrimEnd('/')}/{cleanName}", directory);
            });
        if (newestFirst) return entries.ToList();
        return entries.OrderByDescending(entry => entry.IsDirectory)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Encoding CreateWindows1251()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static string RepairUtf8Mojibake(string value)
    {
        var originalScore = MojibakeScore(value);
        if (originalScore < 2)
            return value;
        try
        {
            var repaired = StrictUtf8.GetString(Windows1251.GetBytes(value));
            return MojibakeScore(repaired) <= originalScore - 2 ? repaired : value;
        }
        catch (EncoderFallbackException)
        {
            return value;
        }
        catch (DecoderFallbackException)
        {
            return value;
        }
    }

    private static int MojibakeScore(string value)
    {
        var score = 0;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] is 'Р' or 'С')
                score++;
            else if (value[index] == 'в' && index + 1 < value.Length && value[index + 1] is >= '\u0400' and <= '\u04ff')
                score++;
        }
        return score;
    }

    public Task<PortableCommandResult> PullAsync(string serial, string remotePath, string localPath,
        CancellationToken token) =>
        RunAsync(["-s", serial, "pull", remotePath, localPath], token, TimeSpan.FromMinutes(15));

    public Task<PortableCommandResult> DownloadFileAsync(string serial, string remotePath, string folder,
        CancellationToken token, bool allowEmpty = false)
    {
        var target = Path.Combine(folder, LocalMedia.SafeName(Path.GetFileName(remotePath)));
        return LocalMedia.SaveAsync(target, (path, ct) => PullAsync(serial, remotePath, path, ct),
            token, allowEmpty: allowEmpty);
    }

    public Task<PortableCommandResult> InstallAsync(string serial, string apkPath, CancellationToken token) =>
        RunAsync(["-s", serial, "install", "-r", apkPath], token, TimeSpan.FromMinutes(10));

    public Task<PortableCommandResult> SendTextAsync(string serial, string text, CancellationToken token)
    {
        if (text.Length > 1000)
            return Task.FromResult(new PortableCommandResult(1, "", "В буфере больше 1000 символов. Скопируйте часть текста."));
        if (text.Any(char.IsControl) || text.Contains("%s", StringComparison.Ordinal))
            return Task.FromResult(new PortableCommandResult(1, "", "ADB не поддерживает переносы строк, управляющие символы и %s."));
        return RunAsync(["-s", serial, "shell", "input", "text",
            DesktopCompanionInstaller.QuoteForRemoteShell(text)], token, TimeSpan.FromSeconds(30));
    }

    public Task<PortableCommandResult> TogglePowerAsync(string serial, CancellationToken token) =>
        RunAsync(["-s", serial, "shell", "input", "keyevent", "26"], token,
            TimeSpan.FromSeconds(15));

    public PortableCommandResult StartShell(string serial)
    {
        if (!IsValidSerial(serial))
            return new PortableCommandResult(1, "", "Некорректный serial устройства.");
        try
        {
            ProcessStartInfo info;
            if (OperatingSystem.IsMacOS())
            {
                info = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                info.ArgumentList.Add("-a");
                info.ArgumentList.Add("Terminal");
                info.ArgumentList.Add("--args");
                info.ArgumentList.Add(_tools.Adb);
                info.ArgumentList.Add("-s");
                info.ArgumentList.Add(serial);
                info.ArgumentList.Add("shell");
            }
            else if (OperatingSystem.IsWindows())
            {
                info = new ProcessStartInfo(_tools.Adb) { UseShellExecute = true };
                info.ArgumentList.Add("-s");
                info.ArgumentList.Add(serial);
                info.ArgumentList.Add("shell");
            }
            else
            {
                info = new ProcessStartInfo("x-terminal-emulator") { UseShellExecute = false };
                info.ArgumentList.Add("-e");
                info.ArgumentList.Add(_tools.Adb);
                info.ArgumentList.Add("-s");
                info.ArgumentList.Add(serial);
                info.ArgumentList.Add("shell");
            }
            using var process = Process.Start(info);
            return new PortableCommandResult(0, "ADB shell открыт", "");
        }
        catch (Exception ex)
        {
            return new PortableCommandResult(1, "", $"Не удалось открыть терминал: {ex.Message}");
        }
    }

    private static bool IsValidSerial(string serial) => Regex.IsMatch(serial, @"\A[a-zA-Z0-9._:-]+\z") ||
        (serial.StartsWith('[') && IsValidEndpoint(serial));

    private static IReadOnlyList<string> PresetArguments(string preset) => preset switch
    {
        "Quality" => ["--max-size=2560", "--video-bit-rate=16M", "--max-fps=60"],
        "Performance" or "LowLatency" => ["--max-size=1280", "--video-bit-rate=4M", "--max-fps=30", "--video-buffer=0"],
        "Presentation" => ["--max-size=1920", "--video-bit-rate=10M", "--max-fps=30", "--stay-awake"],
        _ => ["--max-size=1920", "--video-bit-rate=8M", "--max-fps=60"]
    };

}
