using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AndroidWidget.CompanionHost;
using AndroidWidget.Protocol;

var dataDirectory = Path.Combine(Path.GetTempPath(), $"android-widget-smoke-{Guid.NewGuid():N}");
Directory.CreateDirectory(dataDirectory);

try
{
    var port = ReserveAvailablePort();
    await using var host = new CompanionHostService(new CompanionHostOptions(dataDirectory, port));
    var notificationCount = 0;
    var devices = new ConcurrentDictionary<string, CompanionDeviceState>(StringComparer.Ordinal);
    var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var closed = 0;
    host.DeviceChanged += (_, state) =>
    {
        if (state.IsConnected) devices[state.Identity.InstallationId] = state;
        else if (Interlocked.Increment(ref closed) == 2) disconnected.TrySetResult();
    };
    host.NotificationReceived += (_, _) => Interlocked.Increment(ref notificationCount);

    await host.StartAsync();
    var first = host.CreatePairingSession("adb-serial-first");
    var second = host.CreatePairingSession("adb-serial-second");
    Ensure(first.Code != second.Code && host.IsPairingActive("adb-serial-first", first.Code),
        "creating a code for another phone revoked the first code");
    await RunTlsClientAsync(port, first, "smoke-device-0001", "first");
    Ensure(!host.IsPairingActive("adb-serial-first", first.Code), "pairing code is still usable");
    var folder = Path.Combine(dataDirectory, "incoming");
    Directory.CreateDirectory(folder);
    await File.WriteAllTextAsync(Path.Combine(folder, "_photo.txt"), "keep");
    var receipts = new ConcurrentQueue<Task<CompanionShareResult>>();
    host.ShareRequested += (_, request) =>
    {
        if (request.Text is not null)
            receipts.Enqueue(ExchangeTextAsync(host, request));
        else if (request.Files[0].Name == "refused.txt")
            _ = request.RejectAsync();
        else
            receipts.Enqueue(request.AcceptAsync(folder));
    };
    await RunTlsClientAsync(port, second, "smoke-device-0002", "second");
    var results = await Task.WhenAll(receipts.ToArray()).WaitAsync(TimeSpan.FromSeconds(5));
    Ensure(results is [{ Success: true }, { Success: true }, { Success: false }],
        "text, file or checksum handling failed");
    Ensure(File.ReadAllText(Path.Combine(folder, "_photo.txt")) == "keep" &&
        File.ReadAllText(Path.Combine(folder, "_photo (1).txt")) == "Кот" &&
        new FileInfo(Path.Combine(folder, "_NUL.txt")).Length == 0 &&
        Directory.GetFiles(folder).Length == 3, "share left a temporary file or replaced existing data");
    await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Ensure(host.Devices.All(d => !d.IsConnected && d.Status is null && d.LatestNotification is null),
        "disconnected sessions retained live data");
    Ensure(devices.Count == 2, "the second device replaced the first one");
    Ensure(devices["smoke-device-0001"].Status?.BatteryPercent == 73,
        "first device status was not preserved");
    Ensure(devices["smoke-device-0002"].Status?.BatteryPercent == 73,
        "second device status was not delivered");
    Ensure(devices["smoke-device-0001"].LatestNotification?.Preview == "Companion protocol works: first",
        "first device notification was not preserved");
    Ensure(devices["smoke-device-0002"].LatestNotification?.Preview == "Companion protocol works: second",
        "second device notification was not delivered");
    Ensure(devices["smoke-device-0001"].ClientTag == "adb-serial-first",
        "first device was not bound to its ADB serial");
    Ensure(devices["smoke-device-0002"].ClientTag == "adb-serial-second",
        "second device was not bound to its ADB serial");
    Ensure(!devices["smoke-device-0001"].SupportsSharing && devices["smoke-device-0002"].SupportsSharing,
        "sharing capability was not negotiated separately");
    Ensure(notificationCount == 2, "notification events were not delivered independently");
    Console.WriteLine("Companion host smoke (two independent devices): PASS");
}
finally
{
    Directory.Delete(dataDirectory, recursive: true);
}

static async Task<CompanionShareResult> ExchangeTextAsync(CompanionHostService host, CompanionShareRequest request)
{
    Ensure(request.Text == "Привет!\nС телефона 📱" && request.ClientTag == "adb-serial-second",
        "incorrect content or sender");
    var destination = host.Devices.Single(d => d.Identity == request.Identity);
    var stale = destination with { Identity = destination.Identity with { } };
    Ensure(!(await host.SendTextAsync(stale, "stale")).Success, "stale session allowed text delivery");
    var result = await host.SendTextAsync(destination, "Ответ с ПК\nhttps://example.org/");
    Ensure(result.Success, "text was not acknowledged");
    return await request.AcceptAsync(null);
}

static async Task RunTlsClientAsync(int port, PairingSession pairing, string installationId, string label)
{
    var pairingValues = ParseQuery(new Uri(pairing.Uri).Query);
    var startInfo = new ProcessStartInfo
    {
        FileName = "node",
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "client.mjs"));
    startInfo.ArgumentList.Add(port.ToString());
    startInfo.ArgumentList.Add(pairingValues["fingerprint"]);
    startInfo.ArgumentList.Add(pairing.Code);
    startInfo.ArgumentList.Add(installationId);
    startInfo.ArgumentList.Add(label);
    using var process = Process.Start(startInfo) ??
                        throw new InvalidOperationException("Unable to start Node TLS smoke client.");
    var outputTask = process.StandardOutput.ReadToEndAsync();
    var errorTask = process.StandardError.ReadToEndAsync();
    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
    catch (TimeoutException)
    {
        if (!process.HasExited) process.Kill();
        throw;
    }
    var output = await outputTask;
    var error = await errorTask;
    Ensure(process.ExitCode == 0, $"TLS client failed: {error}");
    Ensure(output.Contains("TLS client: PASS", StringComparison.Ordinal), "TLS client did not finish cleanly");
}

static int ReserveAvailablePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static Dictionary<string, string> ParseQuery(string query) => query.TrimStart('?')
    .Split('&', StringSplitOptions.RemoveEmptyEntries)
    .Select(part => part.Split('=', 2))
    .ToDictionary(part => Uri.UnescapeDataString(part[0]), part => Uri.UnescapeDataString(part[1]),
        StringComparer.Ordinal);

static void Ensure(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
