using System.Diagnostics;

namespace AndroidWidget.Desktop;

internal enum DesktopTransferState { Queued, Running, Completed, Failed, Cancelled }

internal sealed record DesktopTransferSnapshot(Guid Id, string Serial, string Name, string LocalPath, bool IsApk,
    DesktopTransferState State, double? Progress, string Message, DateTimeOffset CreatedAt, long? TotalBytes,
    double BytesPerSecond, string DeviceKey, string DeviceName)
{
    public bool CanCancel => State is DesktopTransferState.Queued or DesktopTransferState.Running;
    public string Destination => IsApk ? "Установка APK" : "/sdcard/Download";
}

internal sealed record TransferUpdate(DesktopTransferSnapshot Item, IReadOnlyList<Guid> Removed);

internal interface ITransferClient
{
    Task<PortableCommandResult> PushAsync(string serial, string localPath, IProgress<double>? progress,
        CancellationToken token);
    Task<PortableCommandResult> InstallAsync(string serial, string apkPath, CancellationToken token);
}

internal sealed class DesktopTransferQueue : IAsyncDisposable
{
    private const int HistoryLimit = 50;
    private readonly ITransferClient _adb;
    private readonly LinkedList<Job> _pending = new();
    private readonly Queue<Guid> _completed = new();
    private Dictionary<string, string>? _routes;
    private readonly Dictionary<Guid, Job> _jobs = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private Task? _worker;
    private bool _disposed;

    public DesktopTransferQueue(ITransferClient adb)
    {
        _adb = adb;
    }

    public event EventHandler<TransferUpdate>? Changed;
    public event EventHandler<DesktopTransferSnapshot>? Finished;
    public event EventHandler<IReadOnlyList<Guid>>? Removed;

    public IReadOnlyList<DesktopTransferSnapshot> Snapshot
    {
        get
        {
            lock (_gate)
                return _jobs.Values.OrderByDescending(job => job.CreatedAt).Select(job => job.Snapshot()).ToList();
        }
    }

    // Immutable snapshots are supplied by the UI. A worker never follows a bare address
    // to a different device. Once started, a job stays on its original transport.
    public void SetRoutes(IEnumerable<PortableAdbDevice> devices)
    {
        lock (_gate)
            _routes = devices.Where(d => d.Authorized).ToDictionary(d => d.Key, d => d.Serial, StringComparer.Ordinal);
    }

    public Guid Enqueue(PortableAdbDevice device, string path, bool? installApk = null)
    {
        var fullPath = Path.GetFullPath(path);
        var job = new Job(device, fullPath, installApk ??
            Path.GetExtension(fullPath).Equals(".apk", StringComparison.OrdinalIgnoreCase));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _worker ??= Task.Run(ProcessAsync);
            _jobs.Add(job.Id, job);
            job.Node = _pending.AddLast(job);
            Changed?.Invoke(this, new(job.Snapshot(), []));
            _signal.Release();
        }
        return job.Id;
    }

    public bool Retry(Guid id, PortableAdbDevice device)
    {
        lock (_gate)
        {
            if (_disposed || !_jobs.TryGetValue(id, out var job) || job.Device.Key != device.Key ||
                !device.Authorized || job.State is not (DesktopTransferState.Cancelled or DesktopTransferState.Failed))
                return false;

            // Replace the previous attempt in the queue. Its original event remains in history.
            RemoveCompleted([id]);
            Enqueue(device, job.Path, job.IsApk);
            return true;
        }
    }

    public void Cancel(Guid id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job) || !job.Active) return;
            job.Cancellation.Cancel();
            if (job.State == DesktopTransferState.Queued)
                Finish(job, DesktopTransferState.Cancelled, "Отменено");
        }
    }

    public void ClearCompleted(string deviceKey)
    {
        lock (_gate)
        {
            var ids = _jobs.Values.Where(j => j.Device.Key == deviceKey && !j.Active).Select(j => j.Id).ToArray();
            RemoveCompleted(ids);
        }
    }

    private void RemoveCompleted(Guid[] ids)
    {
        if (ids.Length == 0) return;
        foreach (var id in ids) _jobs.Remove(id);
        var kept = _completed.Where(_jobs.ContainsKey).ToArray();
        _completed.Clear();
        foreach (var id in kept) _completed.Enqueue(id);
        Removed?.Invoke(this, ids);
    }

    private async Task ProcessAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            try { await _signal.WaitAsync(_lifetime.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            Job job;
            lock (_gate)
            {
                if (_disposed || _pending.First is not { } node) continue;
                job = node.Value;
                _pending.RemoveFirst();
                job.Node = null;
                if (_routes is not null)
                {
                    if (!_routes.TryGetValue(job.Device.Key, out var serial))
                    {
                        Finish(job, DesktopTransferState.Failed, "Нет связи. Подключите телефон и повторите передачу.");
                        continue;
                    }
                    job.Serial = serial;
                }
                job.State = DesktopTransferState.Running;
                job.Started = Stopwatch.GetTimestamp();
                job.Message = job.IsApk ? "Установка APK…" : "Передача…";
                Changed?.Invoke(this, new(job.Snapshot(), []));
            }
            try
            {
                if (!job.IsApk && File.Exists(job.Path))
                {
                    var length = new FileInfo(job.Path).Length;
                    lock (_gate) job.TotalBytes = length;
                }
                var token = job.Cancellation.Token;
                var result = job.IsApk
                    ? await _adb.InstallAsync(job.Serial, job.Path, token).ConfigureAwait(false)
                    : await _adb.PushAsync(job.Serial, job.Path,
                        new InlineProgress(value => Report(job, value)), token).ConfigureAwait(false);
                Finish(job, result.IsSuccess ? DesktopTransferState.Completed : DesktopTransferState.Failed,
                    result.IsSuccess ? (job.IsApk ? "Приложение установлено" : "Файл передан") : result.Message);
            }
            catch (OperationCanceledException) { Finish(job, DesktopTransferState.Cancelled, "Отменено"); }
            catch (Exception ex) { Finish(job, DesktopTransferState.Failed, ex.Message); }
        }
    }

    private void Report(Job job, double progress)
    {
        lock (_gate)
        {
            if (job.State != DesktopTransferState.Running || job.Cancellation.IsCancellationRequested ||
                !(progress is >= 0 and <= 1) || progress <= job.Progress || Stopwatch.GetElapsedTime(job.LastReport).TotalMilliseconds < 200)
                return;
            job.LastReport = Stopwatch.GetTimestamp();
            job.Progress = progress;
            job.Message = $"{progress:P0}";
            Changed?.Invoke(this, new(job.Snapshot(), []));
        }
    }

    private void Finish(Job job, DesktopTransferState state, string message)
    {
        lock (_gate)
        {
            if (!job.Active) return;
            if (job.Node is not null)
            {
                _pending.Remove(job.Node);
                job.Node = null;
            }
            if (job.Cancellation.IsCancellationRequested && state != DesktopTransferState.Completed)
            {
                state = DesktopTransferState.Cancelled;
                message = "Отменено";
            }
            job.State = state;
            job.Message = message.Length > 1024 ? message[..1024] + "…" : message;
            if (state == DesktopTransferState.Completed) job.Progress = 1;
            job.Cancellation.Dispose();
            _completed.Enqueue(job.Id);
            Guid[] expired = _completed.Count > HistoryLimit ? [_completed.Dequeue()] : [];
            foreach (var id in expired) _jobs.Remove(id);
            if (_disposed) return;
            var snapshot = job.Snapshot();
            Changed?.Invoke(this, new(snapshot, expired));
            Finished?.Invoke(this, snapshot);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            foreach (var job in _jobs.Values.Where(j => j.Active))
                job.Cancellation.Cancel();
        }
        if (_worker is not null) await _worker.ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var job in _jobs.Values.Where(j => j.Active)) job.Cancellation.Dispose();
            _jobs.Clear();
            _pending.Clear();
            _completed.Clear();
        }
        _signal.Dispose();
        _lifetime.Dispose();
    }

    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class Job(PortableAdbDevice device, string path, bool isApk)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public PortableAdbDevice Device { get; } = device;
        public LinkedListNode<Job>? Node { get; set; }
        public string Serial { get; set; } = device.Serial;
        public string Path { get; } = path;
        public bool IsApk { get; } = isApk;
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.Now;
        public DesktopTransferState State { get; set; }
        public bool Active => State is DesktopTransferState.Queued or DesktopTransferState.Running;
        public double? Progress { get; set; }
        public long? TotalBytes { get; set; }
        public long Started { get; set; }
        public long LastReport { get; set; }
        public string Message { get; set; } = "В очереди";
        public CancellationTokenSource Cancellation { get; } = new();
        public DesktopTransferSnapshot Snapshot() => new(Id, Serial,
            System.IO.Path.GetFileName(Path.TrimEnd(System.IO.Path.DirectorySeparatorChar)), Path, IsApk,
            State, Progress, Message, CreatedAt, TotalBytes,
            State == DesktopTransferState.Running && TotalBytes is > 0 && Progress is > 0
                ? TotalBytes.Value * Progress.Value / Math.Max(0.1, Stopwatch.GetElapsedTime(Started).TotalSeconds)
                : 0, Device.Key, Device.Name);
    }
}
