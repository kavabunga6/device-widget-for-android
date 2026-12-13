namespace AndroidWidget.Desktop;

internal sealed record DesktopPhotoEvent(PortableAdbDevice Device, string Message, string? LocalPath,
    bool IsError = false, bool Notify = true);

internal interface IPhotoClient
{
    Task<IReadOnlyList<PortableRemoteEntry>> ListDirectoryAsync(string serial, string path,
        CancellationToken token, bool newestFirst = false);
    Task<PortableCommandResult> DownloadFileAsync(string serial, string remotePath, string folder,
        CancellationToken token, bool allowEmpty = false);
}

// The runtime serializes scans per physical device on the UI dispatcher.
internal sealed class DesktopPhotoMonitor(IPhotoClient adb, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    internal const string Camera = "/sdcard/DCIM/Camera";
    private readonly Dictionary<string, CameraState> _cameras = new(StringComparer.Ordinal);

    public event EventHandler<DesktopPhotoEvent>? PhotoDetected;
    public event EventHandler<string>? StateChanged;

    public void RetainDevices(IEnumerable<string> active)
    {
        var current = active.ToHashSet(StringComparer.Ordinal);
        foreach (var (key, camera) in _cameras.ToArray())
        {
            if (current.Contains(key)) camera.LastSeen = _clock.GetUtcNow();
            else if (_clock.GetUtcNow() - camera.LastSeen > TimeSpan.FromMinutes(30))
                _cameras.Remove(key);
        }
    }

    public string? GetStatus(string key, string path)
    {
        if (!_cameras.TryGetValue(key, out var camera)) return null;
        if (camera.Downloading.Contains(path)) return "Скачивается…";
        if (camera.Retries.ContainsKey(path)) return "Повтор импорта";
        if (camera.Saved.Contains(path)) return "Сохранено";
        return camera.Pending.Contains(path) ? "В очереди" : null;
    }

    public bool TryReserve(string key, string remote)
    {
        if (!_cameras.TryGetValue(key, out var camera)) _cameras[key] = camera = new CameraState(null, _clock.GetUtcNow());
        if (!camera.Downloading.Add(remote)) return false;
        StateChanged?.Invoke(this, key);
        return true;
    }

    public void Release(string key, string remote)
    {
        if (_cameras.TryGetValue(key, out var camera) && camera.Downloading.Remove(remote))
            StateChanged?.Invoke(this, key);
    }

    public void NoteSaved(string key, string remote)
    {
        if (!_cameras.TryGetValue(key, out var camera)) _cameras[key] = camera = new CameraState(null, _clock.GetUtcNow());
        camera.Pending.Remove(remote);
        camera.Retries.Remove(remote);
        camera.Saved.Add(remote);
        StateChanged?.Invoke(this, key);
    }

    public async Task CheckAsync(PortableAdbDevice device, DesktopSettings settings, CancellationToken token)
    {
        if (!device.Authorized || (!settings.NotifyNewPhotos && !settings.AutoImportPhotos)) return;
        try
        {
            var files = await adb.ListDirectoryAsync(device.Serial, Camera, token, newestFirst: true);
            token.ThrowIfCancellationRequested();
            var current = files.Where(entry => !entry.IsDirectory && IsPhoto(entry.Name))
                .Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
            if (!_cameras.TryGetValue(device.Key, out var camera))
            {
                _cameras[device.Key] = new CameraState(current, _clock.GetUtcNow());
                return;
            }

            camera.ScanErrorReported = false;
            camera.Pending.IntersectWith(current);
            camera.Saved.IntersectWith(current);
            foreach (var path in camera.Retries.Keys.Where(path => !current.Contains(path)).ToArray())
                camera.Retries.Remove(path);
            if (camera.Seen is not null)
                camera.Pending.UnionWith(current.Except(camera.Seen).Except(camera.Saved));
            camera.Seen = current;
            StateChanged?.Invoke(this, device.Key);
            var due = camera.Pending.Where(path => !camera.Retries.TryGetValue(path, out var retry)
                || retry.Due <= _clock.GetUtcNow()).OrderBy(path => camera.Retries.ContainsKey(path)).Take(10);
            foreach (var remote in due.ToArray())
            {
                token.ThrowIfCancellationRequested();
                if (!camera.Pending.Contains(remote)) continue;
                var name = Path.GetFileName(remote);
                if (!settings.AutoImportPhotos)
                {
                    camera.Pending.Remove(remote);
                    camera.Retries.Remove(remote);
                    PhotoDetected?.Invoke(this, new(device, $"Новое фото · {name}", null));
                    continue;
                }
                if (!TryReserve(device.Key, remote)) continue;
                try
                {
                    var folder = Path.Combine(settings.PhotoImportFolder,
                        $"{LocalMedia.SafeName(device.Name)}-{LocalMedia.Hash(device.Key)[..8]}");
                    var result = await adb.DownloadFileAsync(device.Serial, remote, folder, token);
                    if (!result.IsSuccess) throw new IOException(result.Message);
                    NoteSaved(device.Key, remote);
                    PhotoDetected?.Invoke(this, new(device, $"Импортировано · {name}", result.Output,
                        Notify: settings.NotifyNewPhotos));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var attempts = camera.Retries.GetValueOrDefault(remote).Attempts + 1;
                    camera.Retries[remote] = (attempts, _clock.GetUtcNow().AddSeconds(
                        Math.Min(600, 15 * (1 << Math.Min(attempts, 5)))));
                    if (attempts == 1)
                        PhotoDetected?.Invoke(this, new(device, $"Повторю импорт {name}. {ex.Message}", null, true));
                }
                finally { Release(device.Key, remote); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_cameras.TryGetValue(device.Key, out var state)) _cameras[device.Key] = state = new CameraState(null, _clock.GetUtcNow());
            if (settings.AutoImportPhotos && !state.ScanErrorReported)
            {
                state.ScanErrorReported = true;
                PhotoDetected?.Invoke(this, new(device, "Не удалось проверить папку камеры. Повторю позже.", null, true));
            }
            System.Diagnostics.Trace.WriteLine($"DCIM scan: {ex.GetType().Name}");
        }
        finally { StateChanged?.Invoke(this, device.Key); }
    }

    internal static bool IsPhoto(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".jpg" or ".jpeg" or ".png" or ".heic" or ".heif" or ".webp" or ".dng" or ".avif";

    private sealed class CameraState(HashSet<string>? current, DateTimeOffset created)
    {
        public DateTimeOffset LastSeen = created;
        public HashSet<string>? Seen = current;
        public bool ScanErrorReported;
        public HashSet<string> Downloading { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Pending { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (int Attempts, DateTimeOffset Due)> Retries { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Saved { get; } = new(StringComparer.Ordinal);
    }
}
