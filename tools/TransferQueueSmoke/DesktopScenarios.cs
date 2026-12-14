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
            await ImportScreenshotsAsync(temp.FullName);
            BatteryAlerts();
            await DirectInputStatusAsync();
            ShortcutSettings(temp.FullName);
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

    private static async Task DirectInputStatusAsync()
    {
        var dump = "level: 66\nstatus: 2\n";
        var adb = new PortableAdbService((args, _) =>
        {
            Check(args is ["-s", "serial-a", "shell", var query] && query.StartsWith("dumpsys battery"),
                "input status should only read system state");
            return Task.FromResult(Success with { Output = dump });
        }, TimeProvider.System);
        async Task<bool> Allowed()
        {
            var status = await adb.ReadStatusAsync(Phone, null, default, requireUnlockedEvidence: true);
            return !status.Locked && !status.StatusUnavailable && status.ScreenOn;
        }
        Check(!await Allowed(), "battery alone allowed direct input");
        dump += "mInteractive=true\n";
        Check(!await Allowed(), "active display without a lock status allowed input");
        dump += "mKeyguardShowing=false\n";
        Check(await Allowed(), "unlocked status missing");
        dump += "mInputRestricted=true\n";
        Check(!await Allowed(), "contradictory status allowed input");
        dump = "mInteractive=false\nshowing=false\n";
        Check(!await Allowed(), "sleeping display allowed input");
    }

    private static void ShortcutSettings(string root)
    {
        var folder = Path.Combine(root, "shortcut-settings");
        var store = new DesktopSettingsStore(folder);
        Check(!store.Current.EnableHotkeys && !store.Current.ImportScreenshots && !store.Current.BatteryAlerts,
            "optional actions must start disabled");
        var second = Phone with { Serial = "serial-b", DeviceKey = "other" };
        Check(ShortcutBinding.SelectPhone([Phone, second], null) is null &&
            ShortcutBinding.SelectPhone([Phone, second], second.Key) == second &&
            ShortcutBinding.SelectPhone([Phone], second.Key) is null &&
            ShortcutBinding.SelectPhone([Phone, second with { AdbState = "unauthorized" }], null) == Phone,
            "ambiguous or missing shortcut target");
        store.Update(settings => settings with
        {
            ActionOrder = ["files", "gone", "files", "capture"],
            HiddenActions = ["screen", "record"],
            Hotkeys = new() { ["show"] = "Ctrl+Shift+P", ["capture"] = "Ctrl+Shift+P", ["files"] = "", ["send"] = "Z" },
            HotkeyDevice = second.Key,
            IncomingFilesFolder = folder,
            FavoriteFolders = new() { [Phone.Key] = ["/sdcard/Download"] }
        });
        var restored = new DesktopSettingsStore(folder).Current;
        var bindings = ShortcutBinding.Resolve(restored);
        Check(bindings.Length == 3 && bindings[0] is { Id: "show", Label: "Ctrl+Shift+P" } &&
            restored.HotkeyDevice == second.Key, "duplicate, invalid or disabled shortcut restored");
        var visible = DrawerAction.Visible(restored);
        Check(visible[0] == "files" && visible[1] == "capture" && visible.Length == DrawerAction.Defaults.Length - 2 &&
            !visible.Contains("record") && DrawerAction.Visible(restored, recording: true).Contains("record"),
            "drawer order, visibility or stop-recording action lost");
        Check(restored.IncomingFilesFolder == folder, "incoming folder lost on restart");
        Check(restored.FavoriteFolders?.GetValueOrDefault(Phone.Key) is ["/sdcard/Download"] &&
            !restored.FavoriteFolders.ContainsKey(second.Key), "favorites leaked between phones");
    }

    private static void BatteryAlerts()
    {
        var clock = new FastClock();
        var battery = new DesktopBatteryAlerts(clock);
        var settings = DesktopSettings.Default with { BatteryAlerts = true };
        var locked = Phone with { Locked = true, ScreenOn = false };
        bool Fires(int? level, bool? charging = null) =>
            battery.Observe(locked with { BatteryPercent = level, IsCharging = charging }, settings) is not null;

        Check(!Fires(79, true) && Fires(80, false), "charge limit stopped before high alert");
        Check(!Fires(80, true) && !Fires(79, true) && !Fires(80, true), "high threshold repeated");
        Check(!Fires(77) && !Fires(null) && Fires(82), "high crossing lost after hysteresis");
        Check(Fires(15, false) && !Fires(16) && !Fires(14), "low threshold repeated");
        Check(!Fires(18) && !Fires(14, true), "low alert while charging");
        Check(battery.Observe(locked with { DeviceKey = "other", BatteryPercent = 80 }, settings) is null,
            "a second phone reused the first phone's battery state");
        battery.Clear();
        Check(!Fires(14), "enabling alerts posted an old low level");
        clock.Advance(TimeSpan.FromMinutes(31));
        battery.ForgetInactive();
        Check(!Fires(85), "stale status produced a crossing on reconnection");
    }

    private static async Task ImportScreenshotsAsync(string folder)
    {
        const string pictures = DesktopPhotoMonitor.PicturesScreenshots;
        const string dcim = DesktopPhotoMonitor.DcimScreenshots;
        const string old = pictures + "/Earlier.png";
        const string fresh = dcim + "/Тест с телефона.png";
        var parsed = PortableAdbService.ParseMediaSnapshots([pictures, dcim],
            $"{old}\0{pictures}/bad\nname.jpg\0{pictures}/../wrong.jpg\0ok\0{fresh}\0ok", default);
        Check(parsed[0].Paths?.SetEquals([old]) == true && parsed[1].Paths is null,
            "a malformed path or unterminated marker was accepted");

        var clock = new FastClock();
        var listing = $"{old}\0ok\0missing\0";
        var attempts = 0;
        var scans = 0;
        var adb = new PortableAdbService((args, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (args is ["-s", _, "shell", var query] && query.Contains(pictures) && query.Contains(dcim) &&
                !query.Contains(DesktopPhotoMonitor.Camera))
            {
                scans++;
                return Task.FromResult(Success with { Output = listing });
            }
            if (args is ["-s", _, "pull", fresh, var stagingPath])
            {
                attempts++;
                if (attempts == 1) File.WriteAllText(stagingPath, "incomplete PNG");
                else File.WriteAllBytes(stagingPath, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
                return Task.FromResult(Success);
            }
            throw new InvalidOperationException("unexpected photo command");
        }, clock);
        var monitor = new DesktopPhotoMonitor(adb, clock);
        var events = new List<DesktopPhotoEvent>();
        monitor.PhotoDetected += (_, e) => events.Add(e);
        var settings = DesktopSettings.Default with
        {
            ImportScreenshots = true,
            NotifyNewPhotos = false,
            AutoImportPhotos = false,
            ScreenshotFolder = folder
        };
        var phone = Phone with { Locked = true, ScreenOn = false };
        Task Scan() => monitor.CheckAsync(phone, settings, default);

        var existing = Path.Combine(folder, Path.GetFileName(fresh));
        await File.WriteAllTextAsync(existing, "keep");
        await Scan();
        Check(scans == 1 && attempts == 0 && events.Count == 0, "old screenshots imported");
        listing = $"{old}\0ok\0{fresh}\0ok\0";
        await Scan();
        await Scan();
        Check(scans == 3 && attempts == 1 && events is [{ IsScreenshot: true, IsError: true }],
            "initially missing folder, incomplete PNG or retry delay mishandled");
        monitor.RetainDevices([]);
        clock.Advance(TimeSpan.FromMinutes(1));
        phone = phone with { TransportId = "new" };
        await Scan();
        await Scan();
        Check(attempts == 2 && events.Count == 2 && events[1] is { IsScreenshot: true, IsError: false, LocalPath: { } path }
            && File.Exists(path) && path != existing && File.ReadAllText(existing) == "keep" &&
            !events[1].Message.Contains(Path.GetFileName(fresh)), "retry, collision, privacy or duplicate guard failed");

        var off = settings with { ImportScreenshots = false };
        monitor.SettingsChanged(settings, off);
        await monitor.CheckAsync(phone, off, default);
        monitor.SettingsChanged(off, settings);
        listing = $"{old}\0ok\0{fresh}\0{dcim}/while-off.png\0ok\0";
        await Scan();
        Check(scans == 6 && attempts == 2 && events.Count == 2, "disabled source did work or replayed old files");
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
