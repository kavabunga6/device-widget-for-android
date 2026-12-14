namespace AndroidWidget.Desktop;

internal sealed record DesktopPhotoEvent(PortableAdbDevice Device, string Message, string? LocalPath,
    bool IsError = false, bool Notify = true, bool IsScreenshot = false);

internal sealed record MediaSnapshot(string Folder, HashSet<string>? Paths, bool Missing = false);

internal interface IPhotoClient
{
    Task<IReadOnlyList<PortableRemoteEntry>> ListDirectoryAsync(string serial, string path,
        CancellationToken token, bool newestFirst = false);
    Task<PortableCommandResult> DownloadFileAsync(string serial, string remotePath, string folder,
        CancellationToken token, bool allowEmpty = false);

    // Non-ADB clients can supply individual directory listings. ADB combines them in one command.
    async Task<MediaSnapshot[]> ScanMediaAsync(string serial, IReadOnlyList<string> folders, CancellationToken token)
    {
        var snapshots = new List<MediaSnapshot>(folders.Count);
        foreach (var folder in folders)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var files = await ListDirectoryAsync(serial, folder, token, newestFirst: true);
                snapshots.Add(new(folder, files.Where(file => !file.IsDirectory &&
                    DesktopPhotoMonitor.CanImport(folder, file.Path)).Select(file => file.Path)
                    .ToHashSet(StringComparer.Ordinal)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                snapshots.Add(new(folder, null));
            }
        }
        return snapshots.ToArray();
    }

    Task<PortableCommandResult> DownloadScreenshotAsync(string serial, string remote, string folder,
        CancellationToken token) => DownloadFileAsync(serial, remote, folder, token);
}

// The dispatcher owns state. One scan per physical device, independent baselines per folder.
internal sealed class DesktopPhotoMonitor(IPhotoClient adb, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    internal const string Camera = "/sdcard/DCIM/Camera";
    internal const string PicturesScreenshots = "/sdcard/Pictures/Screenshots";
    internal const string DcimScreenshots = "/sdcard/DCIM/Screenshots";
    private readonly Dictionary<(string Key, string Folder), FolderState> _folders = [];

    public event EventHandler<DesktopPhotoEvent>? PhotoDetected;
    public event EventHandler<string>? StateChanged;

    private static bool WatchCamera(DesktopSettings settings) => settings.NotifyNewPhotos || settings.AutoImportPhotos;
    public static bool Enabled(DesktopSettings settings) => settings.ImportScreenshots || WatchCamera(settings);

    public void SettingsChanged(DesktopSettings previous, DesktopSettings current)
    {
        // Turning a source back on must not import files made while it was disabled.
        foreach (var id in _folders.Keys.ToArray())
        {
            var reset = id.Folder == Camera ? WatchCamera(previous) != WatchCamera(current)
                : previous.ImportScreenshots != current.ImportScreenshots;
            if (reset) _folders.Remove(id);
        }
    }

    public void RetainDevices(IEnumerable<string> active)
    {
        if (_folders.Count == 0) return;
        var current = active.ToHashSet(StringComparer.Ordinal);
        var now = _clock.GetUtcNow();
        foreach (var (id, folder) in _folders)
        {
            if (current.Contains(id.Key)) folder.LastSeen = now;
            else if (now - folder.LastSeen > TimeSpan.FromMinutes(30))
                _folders.Remove(id);
        }
    }

    private FolderState State(string key, string folder)
    {
        if (!_folders.TryGetValue((key, folder), out var state))
            _folders[(key, folder)] = state = new FolderState(_clock.GetUtcNow());
        return state;
    }

    public string? GetStatus(string key, string path)
    {
        if (!_folders.TryGetValue((key, Camera), out var camera)) return null;
        if (camera.Downloading.Contains(path)) return "Скачивается…";
        if (camera.Retries.ContainsKey(path)) return "Повтор импорта";
        if (camera.Saved.Contains(path)) return "Сохранено";
        return camera.Pending.Contains(path) ? "В очереди" : null;
    }

    public bool TryReserve(string key, string remote)
    {
        if (!State(key, Camera).Downloading.Add(remote)) return false;
        StateChanged?.Invoke(this, key);
        return true;
    }

    public void Release(string key, string remote)
    {
        if (_folders.TryGetValue((key, Camera), out var camera) && camera.Downloading.Remove(remote))
            StateChanged?.Invoke(this, key);
    }

    public void NoteSaved(string key, string remote)
    {
        State(key, Camera).MarkSaved(remote);
        StateChanged?.Invoke(this, key);
    }

    public async Task CheckAsync(PortableAdbDevice device, DesktopSettings settings, CancellationToken token)
    {
        if (!device.Authorized || !Enabled(settings)) return;
        var sources = new List<string>(3);
        if (settings.ImportScreenshots) sources.AddRange([PicturesScreenshots, DcimScreenshots]);
        if (WatchCamera(settings)) sources.Add(Camera);
        try
        {
            var snapshots = await adb.ScanMediaAsync(device.Serial, sources, token);
            token.ThrowIfCancellationRequested();
            var camera = new List<(FolderState State, string Remote)>();
            var screenshots = new List<(FolderState State, string Remote)>();
            foreach (var snapshot in snapshots)
            {
                var folder = State(device.Key, snapshot.Folder);
                var isScreenshot = snapshot.Folder != Camera;
                if (snapshot.Paths is null)
                {
                    if ((isScreenshot || settings.AutoImportPhotos) && !folder.ScanErrorReported)
                    {
                        folder.ScanErrorReported = true;
                        var source = isScreenshot ? snapshot.Folder["/sdcard/".Length..] : "камеры";
                        PhotoDetected?.Invoke(this, new(device, $"Не удалось проверить папку {source}. Повторю позже.",
                            null, IsError: true, IsScreenshot: isScreenshot));
                    }
                    continue;
                }

                folder.ScanErrorReported = false;
                // Keep the baseline on a transient unmount. An absent folder at first scan
                // is an empty baseline so the first screenshot in a new directory is picked up.
                if (snapshot.Missing && folder.Seen is not null) continue;
                folder.Update(snapshot.Paths);
                var queue = isScreenshot ? screenshots : camera;
                var now = _clock.GetUtcNow();
                foreach (var remote in folder.Pending)
                    if (!folder.Retries.TryGetValue(remote, out var retry) || retry.Due <= now)
                        queue.Add((folder, remote));
            }

            // Do not wait for a long camera pull before delivering a screenshot, or vice versa.
            await Task.WhenAll(ProcessAsync(screenshots, true), ProcessAsync(camera, false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Media scan: {ex.GetType().Name}");
        }
        finally { if (WatchCamera(settings)) StateChanged?.Invoke(this, device.Key); }

        async Task ProcessAsync(List<(FolderState State, string Remote)> queue, bool screenshot)
        {
            // A continuous stream of new files must not starve older retries.
            foreach (var (folder, remote) in queue.Take(10))
            {
                token.ThrowIfCancellationRequested();
                if (!folder.Pending.Contains(remote)) continue;
                var name = Path.GetFileName(remote);
                if (!screenshot && !settings.AutoImportPhotos)
                {
                    folder.Pending.Remove(remote);
                    folder.Retries.Remove(remote);
                    PhotoDetected?.Invoke(this, new(device, $"Новое фото · {name}", null));
                    continue;
                }

                if (!folder.Downloading.Add(remote)) continue;
                if (!screenshot) StateChanged?.Invoke(this, device.Key);
                try
                {
                    var result = screenshot
                        ? await adb.DownloadScreenshotAsync(device.Serial, remote, settings.ScreenshotFolder, token)
                        : await Task.Run(() => adb.DownloadFileAsync(device.Serial, remote,
                            Path.Combine(settings.PhotoImportFolder,
                                $"{LocalMedia.SafeName(device.Name)}-{LocalMedia.Hash(device.Key)[..8]}"), token), token);
                    if (!result.IsSuccess) throw new IOException(result.Message);
                    folder.MarkSaved(remote);
                    if (token.IsCancellationRequested) return;
                    // The local path is transient. A screenshot's name can reveal the active app.
                    var message = screenshot ? "Скриншот с телефона сохранён" : $"Импортировано · {name}";
                    PhotoDetected?.Invoke(this, new(device, message, result.Output,
                        Notify: screenshot || settings.NotifyNewPhotos, IsScreenshot: screenshot));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (token.IsCancellationRequested) return;
                    var attempts = folder.Retries.GetValueOrDefault(remote).Attempts + 1;
                    folder.Retries[remote] = (attempts, _clock.GetUtcNow().AddSeconds(
                        Math.Min(600, 15 * (1 << Math.Min(attempts, 5)))));
                    if (attempts == 1)
                    {
                        var message = screenshot ? "Не удалось сохранить скриншот с телефона. Повторю позже."
                            : $"Повторю импорт {name}. {ex.Message}";
                        PhotoDetected?.Invoke(this, new(device, message, null, IsError: true, IsScreenshot: screenshot));
                    }
                }
                finally
                {
                    folder.Downloading.Remove(remote);
                    if (!screenshot) StateChanged?.Invoke(this, device.Key);
                }
            }
        }
    }

    internal static bool IsPhoto(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".jpg" or ".jpeg" or ".png" or ".heic" or ".heif" or ".webp" or ".dng" or ".avif";

    internal static bool CanImport(string folder, string path)
    {
        if (!path.StartsWith(folder + "/", StringComparison.Ordinal)) return false;
        var name = path[(folder.Length + 1)..];
        return name.Length > 0 && name[0] != '.' && !name.Any(c => c is '/' or '\\' or '\ufffd' || char.IsControl(c))
            && IsPhoto(name);
    }

    private sealed class FolderState(DateTimeOffset created)
    {
        public DateTimeOffset LastSeen = created;
        public HashSet<string>? Seen;
        public bool ScanErrorReported;
        public HashSet<string> Downloading { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Pending { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (int Attempts, DateTimeOffset Due)> Retries { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Saved { get; } = new(StringComparer.Ordinal);

        public void Update(HashSet<string> current)
        {
            Pending.IntersectWith(current);
            Saved.IntersectWith(current);
            foreach (var path in Retries.Keys.Where(path => !current.Contains(path)).ToArray())
                Retries.Remove(path);
            if (Seen is not null)
                foreach (var path in current)
                    if (!Seen.Contains(path) && !Saved.Contains(path)) Pending.Add(path);
            Seen = current;
        }

        public void MarkSaved(string path)
        {
            Pending.Remove(path);
            Retries.Remove(path);
            Saved.Add(path);
        }
    }
}
