using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AndroidWidget.Desktop;

internal enum DesktopCompanionState { Unavailable, NotInstalled, Installed, UpdateAvailable, Unknown }

internal sealed record CompanionVersion(long Code, string? Name)
{
    public string Label => string.IsNullOrWhiteSpace(Name) || Name == "null" ? $"сборка {Code}" : Name;
}

internal sealed record CompanionPackageStatus(DesktopCompanionState State, CompanionVersion? Installed = null);

internal sealed class DesktopCompanionInstaller(PortableAdbService adb)
{
    private const string PackageName = "dev.androidwidget.companion";
    private const string ApkResource = "AndroidWidget.Desktop.Bundled.DeviceWidget-Companion.apk";
    private const string VersionResource = "AndroidWidget.Desktop.Bundled.companion-version.properties";

    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(8);
    private readonly ConcurrentDictionary<string, byte> _installing = new();
    public CompanionVersion? Bundled { get; } = ReadBundledVersion();

    public async Task<CompanionPackageStatus> GetStateAsync(string serial, CancellationToken token)
    {
        var path = await adb.RunDeviceAsync(serial, ["shell", "pm", "path", PackageName], token, QueryTimeout);
        if (!path.Output.TrimStart().StartsWith("package:", StringComparison.Ordinal))
        {
            if (path.ExitCode is not (0 or 1) || !string.IsNullOrWhiteSpace(path.Message))
                return new(DesktopCompanionState.Unknown);
            return new(Bundled is null ? DesktopCompanionState.Unavailable : DesktopCompanionState.NotInstalled);
        }
        if (!path.IsSuccess) return new(DesktopCompanionState.Unknown);
        token.ThrowIfCancellationRequested();
        var dump = await adb.RunDeviceAsync(serial, ["shell", "dumpsys", "package", PackageName], token, QueryTimeout);
        var match = Regex.Match(dump.Output, @"\bversionCode=(\d+)\b", RegexOptions.CultureInvariant);
        if (!dump.IsSuccess || !long.TryParse(match.Groups[1].Value, out var code) || code <= 0)
            return new(DesktopCompanionState.Installed); // Opening is safe, replacing an unknown version isn't.
        var name = Regex.Match(dump.Output, @"\bversionName=([^\s]+)", RegexOptions.CultureInvariant);
        return new(Bundled is not null && code < Bundled.Code
            ? DesktopCompanionState.UpdateAvailable : DesktopCompanionState.Installed,
            new CompanionVersion(code, name.Groups[1].Value));
    }

    public async Task<(CompanionPackageStatus Status, string? Error)> InstallOrUpdateAsync(
        string deviceKey, string serial, CompanionPackageStatus expected, CancellationToken token)
    {
        if (Bundled is null) return (expected, "В сборке нет APK компаньона.");
        if (!_installing.TryAdd(deviceKey, 0)) return (expected, "На этом телефоне уже идёт установка.");
        try
        {
            // The same phone may also be open via Settings, USB or Wi-Fi. Recheck before writing.
            var current = await GetStateAsync(serial, token);
            if (current != expected || current.State is not (DesktopCompanionState.NotInstalled or DesktopCompanionState.UpdateAvailable))
                return (current, "Состояние компаньона изменилось. Проверьте версию на телефоне.");

            var apk = await Task.Run(ExtractApk, token);
            token.ThrowIfCancellationRequested();
            var install = await adb.InstallAsync(serial, apk, token);
            token.ThrowIfCancellationRequested();
            if (!install.IsSuccess || install.Output.Contains("Failure [", StringComparison.OrdinalIgnoreCase) ||
                install.Error.Contains("Failure [", StringComparison.OrdinalIgnoreCase))
                return (current, InstallError(install));

            var after = await GetStateAsync(serial, token);
            if (after.Installed?.Code != Bundled.Code)
                return (after, "Не удалось подтвердить версию после установки. Проверьте телефон.");
            return (after, null);
        }
        finally
        {
            _installing.TryRemove(deviceKey, out _);
        }
    }

    private static string InstallError(PortableCommandResult result)
    {
        var detail = result.Output + "\n" + result.Error;
        if (detail.Contains("UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("signatures do not match", StringComparison.OrdinalIgnoreCase))
            return "Подписи различаются. Нужен APK с той же подписью. Установленный компаньон сохранён.";
        if (detail.Contains("VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase))
            return "На телефоне уже установлена более новая версия.";
        if (detail.Contains("USER_RESTRICTED", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("INSTALL_FAILED_ABORTED", StringComparison.OrdinalIgnoreCase))
            return "Установка отклонена. Подтвердите её на телефоне и проверьте разрешение установки по USB.";
        if (detail.Contains("INSUFFICIENT_STORAGE", StringComparison.OrdinalIgnoreCase))
            return "Для установки компаньона не хватает места на телефоне.";
        return string.IsNullOrWhiteSpace(result.Message) ? "Не удалось установить компаньон." : result.Message;
    }

    public async Task<PortableCommandResult> OpenSavedAsync(string serial, CancellationToken token)
    {
        var reverse = await PrepareReverseAsync(serial, AndroidWidget.Protocol.ProtocolConstants.DefaultPort, token);
        return reverse.IsSuccess ? await LaunchAsync(serial, token) : reverse;
    }

    public Task<PortableCommandResult> LaunchAsync(string serial, CancellationToken token) =>
        adb.RunDeviceAsync(serial, ["shell", "am", "start", "-W", "-n", $"{PackageName}/.MainActivity"], token);

    public Task<PortableCommandResult> PrepareReverseAsync(string serial, int port, CancellationToken token) =>
        adb.RunDeviceAsync(serial, ["reverse", $"tcp:{port}", $"tcp:{port}"], token);

    public async Task<PortableCommandResult> OpenPairingAsync(string serial, string uri, CancellationToken token)
    {
        Task<PortableCommandResult> OpenAsync(string activity) => adb.RunDeviceAsync(serial,
            ["shell", "am", "start", "-W", "-a", "android.intent.action.VIEW", "-d",
                QuoteForRemoteShell(uri), "-n", $"{PackageName}/.{activity}"], token);

        var opened = await OpenAsync("AdbPairingActivity");
        var output = opened.Output + "\n" + opened.Error;
        // Older companions only export MainActivity. Some Android builds return exit code 0
        // for an unknown activity, so inspect the shell response before deciding to retry.
        if (output.Contains("Error type 3", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Permission Denial", StringComparison.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            opened = await OpenAsync("MainActivity");
            output = opened.Output + "\n" + opened.Error;
        }
        if (!opened.IsSuccess || Regex.IsMatch(output, @"(?im)^\s*(Error[: ]|Exception|SecurityException)"))
            return new PortableCommandResult(1, "", "Не удалось открыть компаньон. Проверьте установку и вставьте ссылку вручную.");
        return new PortableCommandResult(0, "", "");
    }

    internal static string QuoteForRemoteShell(string value) => $"'{value.Replace("'", "'\\''")}'";

    private static string ExtractApk()
    {
        using var resource = typeof(DesktopCompanionInstaller).Assembly.GetManifestResourceStream(ApkResource)
            ?? throw new InvalidOperationException("APK компаньона отсутствует.");
        using var memory = new MemoryStream();
        resource.CopyTo(memory);
        var bytes = memory.ToArray();
        var expected = SHA256.HashData(bytes);
        var hash = Convert.ToHexString(expected).ToLowerInvariant()[..16];
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeviceWidget", "companion");
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, $"DeviceWidget-Companion-{hash}.apk");
        if (File.Exists(target))
        {
            using var existing = File.OpenRead(target);
            if (existing.Length == bytes.Length && SHA256.HashData(existing).AsSpan().SequenceEqual(expected))
                return target;
        }

        var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.part");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, target, overwrite: true);
        }
        finally { File.Delete(temp); }
        return target;
    }

    private static CompanionVersion? ReadBundledVersion()
    {
        var assembly = typeof(DesktopCompanionInstaller).Assembly;
        if (assembly.GetManifestResourceInfo(ApkResource) is null) return null;
        using var resource = assembly.GetManifestResourceStream(VersionResource);
        if (resource is null) return null;
        using var reader = new StreamReader(resource);
        int code = 0;
        string? name = null;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("VERSION_CODE=", StringComparison.Ordinal))
                int.TryParse(line["VERSION_CODE=".Length..], out code);
            if (line.StartsWith("VERSION_NAME=", StringComparison.Ordinal))
                name = line["VERSION_NAME=".Length..].Trim();
        }
        return code > 0 ? new CompanionVersion(code, name) : null;
    }
}
