using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AndroidWidget.Desktop;

internal sealed record DesktopDiagnostics(DateTimeOffset CapturedAt, long MemoryBytes, int Threads,
    int? Handles, int? DiskHandles, int? Gdi, int? User, long Launches, long Timeouts, long StopFailures,
    int Commands, bool Tracking, long CommandCount, TimeSpan CommandTime, int ActiveTransfers, int TotalTransfers)
{
    public static DesktopDiagnostics Capture(DesktopRuntime runtime, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        long memory;
        int threads;
        int? handles = null, disk = null, gdi = null, user = null;
        using (var process = Process.GetCurrentProcess())
        {
            memory = process.WorkingSet64;
            threads = process.Threads.Count;
            if (OperatingSystem.IsWindows())
            {
                handles = Optional(() => process.HandleCount);
                (gdi, user, disk) = WindowsCounts(process, handles, token);
            }
            else if (OperatingSystem.IsLinux() && Directory.Exists("/proc/self/fd"))
                handles = Optional(() => Directory.EnumerateFileSystemEntries("/proc/self/fd").Count());
        }
        token.ThrowIfCancellationRequested();
        var transfers = runtime.Transfers.Snapshot;
        var adb = runtime.Adb;
        return new(DateTimeOffset.Now, memory, threads, handles, disk, gdi, user, adb.Launches,
            adb.Timeouts, adb.StopFailures, adb.InFlight, adb.Tracking, adb.CommandCount, adb.CommandTime,
            transfers.Count(t => t.CanCancel), transfers.Count);
    }

    public IEnumerable<(string Label, string Value, string Delta)> Compare(DesktopDiagnostics first)
    {
        static (string, string, string) Row(string label, long? value, long? initial, string unit = "")
        {
            var delta = value - initial;
            return (label, value is null ? "—" : $"{value}{unit}", delta is null ? "—" : $"{delta:+0;-0;0}");
        }
        yield return Row("Память", MemoryBytes / 1048576, first.MemoryBytes / 1048576, " МБ");
        yield return Row("Потоки", Threads, first.Threads);
        if (OperatingSystem.IsWindows())
        {
            yield return Row("Все дескрипторы (HANDLE)", Handles, first.Handles);
            yield return Row("Дисковые дескрипторы", DiskHandles, first.DiskHandles);
            yield return Row("GDI", Gdi, first.Gdi);
            yield return Row("USER", User, first.User);
        }
        else if (Handles is not null) yield return Row("Дескрипторы", Handles, first.Handles);
        yield return ("Режим ADB", Tracking ? "Отслеживание" : "Опрос", "—");
        yield return Row("Запуски ADB", Launches, first.Launches);
        yield return Row("Команды в работе", Commands, first.Commands);
        var count = CommandCount - first.CommandCount;
        var mean = count > 0 ? $"{(CommandTime - first.CommandTime).TotalMilliseconds / count:N0} мс" : "—";
        yield return ("Среднее время команды", mean, "—");
        yield return Row("Тайм-ауты", Timeouts, first.Timeouts);
        yield return Row("Ошибки остановки", StopFailures, first.StopFailures);
        yield return Row("Активные передачи", ActiveTransfers, first.ActiveTransfers);
        yield return Row("Передачи в списке", TotalTransfers, first.TotalTransfers);
    }

    private static int? Optional(Func<int?> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException
            or EntryPointNotFoundException or DllNotFoundException or NotSupportedException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static (int? Gdi, int? User, int? Disk) WindowsCounts(Process process, int? total, CancellationToken token) =>
        (Optional(() => GuiCount(process.SafeHandle, 0)),
         Optional(() => GuiCount(process.SafeHandle, 1)),
         Optional(() => CountDiskHandles(process.SafeHandle, total, token)));

    [SupportedOSPlatform("windows")]
    private static int? GuiCount(SafeProcessHandle process, uint flags)
    {
        var count = GetGuiResources(process, flags);
        return count == 0 && Marshal.GetLastPInvokeError() != 0 ? null : (int)count;
    }

    // Only the current process. The optional ProcessHandleTable query returns numeric
    // values, with no object names, paths, cloned process, or owned handle copies.
    // Reject unsupported responses rather than interpreting a partial or changed layout.
    [SupportedOSPlatform("windows")]
    private static int? CountDiskHandles(SafeProcessHandle process, int? total, CancellationToken token)
    {
        const int maxHandles = 65536;
        const uint processHandleTable = 58, fileTypeDisk = 1;
        if (total is not (> 0 and <= maxHandles)) return null;
        var values = new uint[Math.Min(total.Value + 128, maxHandles)];
        var capacity = (uint)values.Length * sizeof(uint);
        var status = NtQueryInformationProcess(process, processHandleTable, values, capacity, out var length);
        if (status != 0 || length == 0 || length > capacity || length % sizeof(uint) != 0)
            return null;

        var count = 0;
        var started = Stopwatch.GetTimestamp();
        foreach (var value in values.AsSpan(0, (int)(length / sizeof(uint))))
        {
            token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromMilliseconds(500)) return null;
            // A handle may close between the query and classification. Never close or
            // duplicate these borrowed values. GetFileType ignores stale/non-file handles.
            if (value == 0 || value > int.MaxValue) return null;
            if (GetFileType((nint)value) == fileTypeDisk) count++;
        }
        return count;
    }

    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern uint GetGuiResources(SafeProcessHandle process, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(nint handle);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, uint infoClass,
        [Out] uint[] values, uint bufferSize, out uint bytesWritten);
}
