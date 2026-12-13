using System.Threading.Channels;
using AndroidWidget.Core.Tools;
using AndroidWidget.Desktop;

internal static class DesktopScenarios
{
    private static readonly PortableAdbDevice Phone = new("serial-a", "Pixel", "Google", "15",
        72, false, "device", true, false, HardwareSerial: "serial-a");
    private static readonly PortableCommandResult Success = new(0, "", "");

    public static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("widget-offline-");
        try
        {
            await TransfersAsync(temp.FullName);
            await ReattachAsync(temp.FullName);
            await DiagnosticsAsync(temp.FullName);
            await ImportAsync(temp.FullName);
            await SaveAsync(temp.FullName);
            await WirelessAsync();
            Navigation();
            AdbPath(temp.FullName);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task TransfersAsync(string folder)
    {
        var client = new Uploads();
        await using var queue = new DesktopTransferQueue(client);
        var finished = Channel.CreateUnbounded<DesktopTransferSnapshot>();
        queue.Finished += (_, entry) => finished.Writer.TryWrite(entry);
        var source = Path.Combine(folder, "local.jpg");
        var first = queue.Enqueue(Phone, source);
        await client.Started.Task;
        var queued = queue.Enqueue(Phone, source);
        queue.Cancel(queued);
        Check((await finished.Reader.ReadAsync()).State == DesktopTransferState.Cancelled, "pending cancellation lost");
        queue.Cancel(first);
        client.Complete.TrySetResult(Success); // ADB confirmed success at the same time as the cancel request.
        var sent = await finished.Reader.ReadAsync();
        Check(sent.Id == first && sent.State == DesktopTransferState.Completed, "acknowledged transfer was lost");
        client.Progress!.Report(0.65);
        Check(queue.Snapshot.Single(t => t.Id == first).Progress == 1, "late progress revived a completed job");
        queue.SetRoutes([]);
        var failed = queue.Enqueue(Phone, source);
        Check((await finished.Reader.ReadAsync()).State == DesktopTransferState.Failed, "missing route accepted");
        queue.SetRoutes([Phone]);
        Check(queue.Retry(failed, Phone) && !queue.Retry(failed, Phone), "retry duplicated a failed job");
        Check((await finished.Reader.ReadAsync()).State == DesktopTransferState.Completed, "retry failed");
        for (var i = 0; i < 53; i++)
        {
            queue.Enqueue(Phone, source);
            await finished.Reader.ReadAsync();
        }
        Check(queue.Snapshot.Count == 50 && queue.Snapshot.All(t => !t.CanCancel), "history was not bounded");
        queue.ClearCompleted(Phone.Key);
        Check(queue.Snapshot.Count == 0, "queue did not clear");
    }

    private static async Task DiagnosticsAsync(string folder)
    {
        var adb = new PortableAdbService((_, _) => throw new InvalidOperationException("Unexpected ADB call"),
            TimeProvider.System);
        await using var runtime = new DesktopRuntime(folder, adb, action => action());
        // Exercise the real collector on a worker, not a pre-populated table of sample values.
        var first = await Task.Run(() => DesktopDiagnostics.Capture(runtime));
        var second = await Task.Run(() => DesktopDiagnostics.Capture(runtime));
        Check(first.Threads > 0 && second.MemoryBytes > 0, "missing diagnostic sample");
        Check(first.Launches == 0 && second.Launches == 0, "diagnostics launched ADB");
        var partial = second with { DiskHandles = null, Gdi = null, User = null };
        var rows = partial.Compare(first).ToArray();
        Check(rows.Any(row => row.Label == "Память" && row.Value != "—"), "partial counters hid memory");
        if (OperatingSystem.IsWindows())
        {
            Check(second.Handles is > 0, "missing Windows handle count");
            Check(rows.Any(row => row.Label == "Дисковые дескрипторы" && row.Value == "—" && row.Delta == "—"),
                "unavailable disk counts must not look like a drop to zero");
        }

        try
        {
            DesktopDiagnostics.Capture(runtime, new CancellationToken(canceled: true));
            throw new InvalidOperationException("closed window did not cancel diagnostic sample");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task ReattachAsync(string folder)
    {
        var messages = Channel.CreateUnbounded<Action>();
        var adb = new PortableAdbService((_, _) => Task.FromResult(Success), TimeProvider.System);
        await using var runtime = new DesktopRuntime(folder, adb, action => messages.Writer.TryWrite(action));
        var queue = runtime.Transfers;
        queue.SetRoutes([Phone]);
        var first = queue.Enqueue(Phone, Path.Combine(folder, "one.txt"));
        (await messages.Reader.ReadAsync())();
        var item = runtime.Notifications.Snapshot().Single();
        Check(item.OperationId == first && runtime.Notifications.MarkRead(item.Id), "read failed");
        queue.SetRoutes([]);
        queue.SetRoutes([Phone]);
        var next = queue.Enqueue(Phone, Path.Combine(folder, "two.txt"));
        (await messages.Reader.ReadAsync())();
        Check(!messages.Reader.TryPeek(out _), "reattach replayed a completed transfer");
        var history = new DesktopNotificationStore(folder);
        var retained = history.Snapshot().Single();
        Check(retained.OperationId == next && retained.DeviceKey == Phone.Key && retained.Kind == "Передачи",
            "wrong event after reconnect or metadata lost on disk");
        var other = history.Add("event", "other", "Other", "Фото");
        Check(history.Clear(new HashSet<Guid> { retained.Id }) == 1 && history.Snapshot().Single().Id == other,
            "filtered cleanup removed an unrelated event");
        var blocker = Path.Combine(folder, "not-a-directory");
        await File.WriteAllTextAsync(blocker, "");
        var blocked = new DesktopNotificationStore(blocker);
        Check(blocked.Add("write") is null && blocked.SaveFailed && blocked.Snapshot().Count == 0,
            "failed save was treated as successful");
    }

    private static async Task ImportAsync(string folder)
    {
        var client = new Camera();
        var clock = new FastClock();
        var monitor = new DesktopPhotoMonitor(client, clock);
        var options = DesktopSettings.Default with { AutoImportPhotos = true, PhotoImportFolder = folder };
        Task Scan() => monitor.CheckAsync(Phone, options, CancellationToken.None);
        await Scan();
        Check(client.Attempts.Count == 0, "existing photos were imported");
        client.Count += 15;
        await Scan();
        Check(client.Attempts.Count == 10, "missing batch limit");
        await Scan();
        Check(client.Attempts.Count == 15 && client.Attempts.Distinct().Count() == 15, "batch remainder or backoff lost");
        clock.Advance(TimeSpan.FromMinutes(1));
        await Scan();
        await Scan();
        Check(client.Attempts.Count == 16 && client.Attempts[0] == client.Attempts[^1],
            "first failed photo was not retried exactly once");
        Check(client.Attempts.All(p => monitor.GetStatus(Phone.Key, p) == "Сохранено"), "saved status missing");
    }

    private static async Task SaveAsync(string folder)
    {
        var path = Path.Combine(folder, "capture.png");
        await File.WriteAllTextAsync(path, "existing");
        static async Task<PortableCommandResult> Write(string file, CancellationToken ct)
        {
            await File.WriteAllTextAsync(file, "incomplete", ct);
            return Success;
        }
        var invalid = await LocalMedia.SaveAsync(path, Write, default, requirePng: true);
        Check(!invalid.IsSuccess && !Directory.EnumerateFiles(folder, "*.part").Any(), "invalid PNG remained");
        var other = await LocalMedia.SaveAsync(path, Write, default);
        Check(other.IsSuccess && path != other.Output && await File.ReadAllTextAsync(path) == "existing",
            "existing file overwritten");
    }

    private static async Task WirelessAsync()
    {
        var clock = new FastClock();
        var online = false;
        var adb = new PortableAdbService((args, _) =>
        {
            var output = args[0] switch
            {
                "mdns" => "studio-fake _adb-tls-pairing._tcp. 192.0.2.1:1024\n" +
                          "serial-a _adb-tls-connect._tcp. 192.0.2.1:2048\n",
                "pair" => "Successfully paired to 192.0.2.1:1024 [guid=serial-a]",
                "connect" => "connected to 192.0.2.1:2048",
                "devices" => "List of devices attached\nserial-a device model:Pixel transport_id:1\n" +
                             "192.0.2.9:2048 device model:Pixel transport_id:2\n" +
                             (online ? "serial-a._adb-tls-connect._tcp. device model:Pixel transport_id:3\n"
                                     : "192.0.2.1:2048 unauthorized transport_id:4\n"),
                _ => throw new InvalidOperationException("unexpected ADB invocation")
            };
            return Task.FromResult(new PortableCommandResult(0, output, ""));
        }, clock);
        var paired = await adb.PairQrAsync("studio-fake", "ABCDEFGH", _ => { }, default);
        Check(paired.Paired && !paired.Connected && paired.Target is not null,
            "a paired but unauthorized device was reported as connected");
        online = true;
        var ready = await adb.ConnectAsync(paired.Target!, default, rediscover: true);
        Check(ready.Connected && ready.Target?.Serial == "serial-a._adb-tls-connect._tcp.",
            "mDNS transport did not reconnect");
        var wifi = Phone with { Wireless = true, Serial = ready.Target!.Serial! };
        Check(PortableAdbService.Identify([Phone, wifi]).Select(d => d.Key).Distinct().Count() == 1,
            "same physical phone not merged");
        Check(PortableAdbService.Identify([Phone, wifi with { HardwareSerial = null }])
            .Select(d => d.Key).Distinct().Count() == 2, "model alone merged two devices");
        Check(PortableAdbService.Identify([Phone, wifi, wifi with { Serial = "other" }])
            .Select(d => d.Key).Distinct().Count() == 3, "ambiguous group was merged");
    }

    private static void Navigation()
    {
        var navigation = new RemoteNavigation();
        var slow = navigation.Begin();
        var fast = navigation.Begin();
        Check(navigation.TryCommit(fast, "/sdcard/Camera", "/sdcard/Camera", false, out _),
            "latest folder not applied");
        Check(!navigation.TryCommit(slow, "/sdcard/Download", null, false, out _) &&
            navigation.Path == "/sdcard/Camera", "late directory response replaced current content");
        Check(navigation.TryCommit(navigation.Begin(), "/sdcard", null, true, out var selection) &&
            selection == "/sdcard/Camera", "back navigation lost selection");
    }

    private static void AdbPath(string folder)
    {
        var configured = Environment.GetEnvironmentVariable("ADB");
        try
        {
            var path = Path.Combine(folder, "local adb");
            File.WriteAllText(path, "");
            Environment.SetEnvironmentVariable("ADB", path);
            Check(SystemAdbResolver.Find() == path, "explicit ADB path not preferred");
        }
        finally { Environment.SetEnvironmentVariable("ADB", configured); }
    }

    private sealed class Uploads : ITransferClient
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<PortableCommandResult> Complete { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IProgress<double>? Progress { get; private set; }

        public Task<PortableCommandResult> PushAsync(string serial, string localPath, IProgress<double>? progress,
            CancellationToken token)
        {
            Progress = progress;
            Started.TrySetResult();
            return Complete.Task;
        }

        public Task<PortableCommandResult> InstallAsync(string serial, string apkPath, CancellationToken token) =>
            throw new InvalidOperationException("unexpected APK install");
    }

    private sealed class Camera : IPhotoClient
    {
        public int Count { get; set; } = 1;
        public List<string> Attempts { get; } = [];
        public Task<IReadOnlyList<PortableRemoteEntry>> ListDirectoryAsync(string serial, string path,
            CancellationToken token, bool newestFirst = false) =>
            Task.FromResult<IReadOnlyList<PortableRemoteEntry>>(Enumerable.Range(1, Count)
                .Select(i => new PortableRemoteEntry($"{i}.jpg", $"{path}/{i}.jpg", false)).ToArray());

        public Task<PortableCommandResult> DownloadFileAsync(string serial, string remotePath, string folder,
            CancellationToken token, bool allowEmpty = false)
        {
            Attempts.Add(remotePath);
            return Task.FromResult(Attempts.Count == 1 ? new PortableCommandResult(1, "", "busy")
                : Success with { Output = Path.Combine(folder, Path.GetFileName(remotePath)) });
        }
    }

    private sealed class FastClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Check(period == Timeout.InfiniteTimeSpan && dueTime > TimeSpan.Zero, "expected one-shot delay");
            Advance(dueTime);
            return System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }
}
