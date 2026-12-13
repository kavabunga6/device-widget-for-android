using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AndroidWidget.Desktop;

internal sealed class PhotoSizeLimitException() : IOException("Снимок слишком большой для просмотра. Скачайте оригинал.");

internal sealed partial class PortableAdbService
{
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<PortableCommandResult>>? _runCommand;
    private readonly TimeProvider _clock;

    public PortableAdbService() : this(null, TimeProvider.System) { }

    internal PortableAdbService(Func<IReadOnlyList<string>, CancellationToken, Task<PortableCommandResult>>? runCommand,
        TimeProvider clock)
    {
        _runCommand = runCommand;
        _clock = clock;
    }

    private long _launches;
    private long _commandCount;
    private long _commandTicks;
    public long CommandCount => Interlocked.Read(ref _commandCount);
    public TimeSpan CommandTime => TimeSpan.FromTicks(Interlocked.Read(ref _commandTicks));
    private int _inFlight;
    private long _timeouts;
    private long _stopFailures;
    public long Launches => Interlocked.Read(ref _launches);
    public int InFlight => Volatile.Read(ref _inFlight);
    public long Timeouts => Interlocked.Read(ref _timeouts);
    public long StopFailures => Interlocked.Read(ref _stopFailures);
    public string? CurrentAdbPath => _tools.CurrentAdb;

    private Task<PortableCommandResult> RunAsync(IEnumerable<string> arguments,
        CancellationToken cancellationToken, TimeSpan timeout, IProgress<double>? progress = null) =>
        _runCommand?.Invoke(arguments.ToArray(), cancellationToken) ??
        Task.Run(() => ExecuteAsync(_tools.Adb, arguments, cancellationToken, timeout, progress, null),
            cancellationToken);

    private async Task<PortableCommandResult> ExecuteAsync(string executable, IEnumerable<string> arguments,
        CancellationToken cancellationToken, TimeSpan timeout, IProgress<double>? progress, Stream? binary, int binaryLimit = 128 * 1024 * 1024)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(timeout);
        var token = lifetime.Token;
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) return new(1, "", "Не удалось запустить клиент ADB.");
        }
        catch (Exception ex)
        {
            _tools.InvalidateAdb();
            return new(1, "", ex.Message);
        }
        Interlocked.Increment(ref _launches);
        Interlocked.Increment(ref _inFlight);
        var started = Stopwatch.GetTimestamp();
        using var stdout = process.StandardOutput;
        using var stderr = process.StandardError;
        Task? work = null;
        try
        {
            var output = binary is null ? ReadTextAsync(stdout, progress, token)
                : CopyBinaryAsync(stdout.BaseStream, binary, binaryLimit, token);
            var error = ReadTextAsync(stderr, progress, token);
            var exit = process.WaitForExitAsync(token);
            work = Task.WhenAll(exit, output, error);
            // A failed reader (disk full, oversized response) must also stop the writer.
            _ = CancelOnFailureAsync(output, lifetime);
            _ = CancelOnFailureAsync(error, lifetime);
            // Bound the entire exchange, including EOF on inherited pipes.
            await work.WaitAsync(token).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            lifetime.Cancel();
            await StopClientAsync(process).ConfigureAwait(false);
            if (work is not null)
            {
                try { await work.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (Exception) { _ = ObserveAsync(work); }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var cause = work?.Exception?.GetBaseException() ?? ex;
            if (cause is OperationCanceledException)
            {
                Interlocked.Increment(ref _timeouts);
                return new(-2, "", "Превышено время ожидания ADB.");
            }
            return new(1, "", cause.Message);
        }
        finally
        {
            Interlocked.Add(ref _commandTicks, Stopwatch.GetElapsedTime(started).Ticks);
            Interlocked.Increment(ref _commandCount);
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private static async Task CancelOnFailureAsync(Task read, CancellationTokenSource owner)
    {
        try { await read.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch
        {
            try { owner.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private static async Task ObserveAsync(Task work)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception ex) { Trace.WriteLine($"ADB I/O: {ex.GetType().Name}"); }
    }

    private async Task StopClientAsync(Process process)
    {
        try
        {
            // The local ADB server may be shared with Android Studio or other applications.
            if (process.HasExited) return;
            process.Kill(entireProcessTree: false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _stopFailures);
            Trace.WriteLine($"ADB stop: {ex.GetType().Name}");
        }
    }

    private static async Task<string> CopyBinaryAsync(Stream source, Stream destination, int limit, CancellationToken token)
    {
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (destination.Length + read > limit)
                throw new IOException("Снимок слишком большой.");
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        return string.Empty;
    }

    private static async Task<string> ReadTextAsync(StreamReader reader, IProgress<double>? progress,
        CancellationToken token)
    {
        const int maxLength = 16 * 1024 * 1024;
        var output = new StringBuilder();
        var buffer = new char[4096];
        var tail = string.Empty;
        int read;
        while ((read = await reader.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (progress is null && output.Length + read > maxLength)
                throw new IOException("Ответ ADB слишком большой. Откройте папку с меньшим числом файлов.");
            output.Append(buffer, 0, read);
            if (progress is null) continue;
            if (output.Length > 16384) output.Remove(0, output.Length - 8192);
            var candidate = tail + new string(buffer, 0, read);
            foreach (Match match in Regex.Matches(candidate, @"(?:^|[\r\n]|\[)\s*(\d{1,3})%"))
                if (int.TryParse(match.Groups[1].Value, out var percent))
                    progress.Report(Math.Clamp(percent / 100d, 0, 1));
            tail = candidate.Length <= 16 ? candidate : candidate[^16..];
        }
        return output.ToString();
    }

    public Task<PortableCommandResult> ScreenshotAsync(string serial, string outputPath, CancellationToken token) =>
        LocalMedia.SaveAsync(outputPath, async (path, ct) =>
        {
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous);
            return await Task.Run(() => ExecuteAsync(_tools.Adb,
                ["-s", serial, "exec-out", "screencap", "-p"], ct, TimeSpan.FromSeconds(30), null, file), ct);
        }, token, requirePng: true);

    // Limit the remote read as well as the local buffer. A gallery must not pull the entire DCIM folder.
    public async Task<byte[]> ReadPhotoAsync(string serial, string remotePath, int limit, CancellationToken token)
    {
        if (limit is <= 0 or > 32 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var output = new MemoryStream();
        var result = await Task.Run(() => ExecuteAsync(_tools.Adb, ["-s", serial, "exec-out", "head", "-c",
            (limit + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            remotePath], token, TimeSpan.FromSeconds(25), null, output, limit + 1), token);
        if (!result.IsSuccess) throw new IOException(result.Message);
        if (output.Length > limit) throw new PhotoSizeLimitException();
        return output.ToArray();
    }

    public async Task<PortableBinaryResult> ScreenshotBytesAsync(string serial, CancellationToken token)
    {
        await using var output = new MemoryStream();
        var result = await Task.Run(() => ExecuteAsync(_tools.Adb, ["-s", serial, "exec-out", "screencap", "-p"],
            token, TimeSpan.FromSeconds(30), null, output), token);
        return new(result, result.IsSuccess ? output.ToArray() : []);
    }
}
