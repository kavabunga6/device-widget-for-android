namespace AndroidWidget.Desktop;

internal sealed partial class PortableAdbService
{
    // One ADB invocation for every enabled source. Absolute NUL-delimited paths cannot
    // collide with the completion markers, even when a file name contains a newline.
    public async Task<MediaSnapshot[]> ScanMediaAsync(string serial, IReadOnlyList<string> folders,
        CancellationToken token)
    {
        if (folders.Count == 0) return [];
        foreach (var folder in folders)
            if (folder is not (DesktopPhotoMonitor.Camera or DesktopPhotoMonitor.PicturesScreenshots
                or DesktopPhotoMonitor.DcimScreenshots))
                throw new ArgumentOutOfRangeException(nameof(folders));

        // A missing folder is only a trustworthy empty baseline when shared storage
        // is mounted. Some devices hide /sdcard/Android but allow reading actual media.
        var query = "for dir in " + string.Join(" ", folders) + "; do " +
            "if [ -d \"$dir\" ] && [ ! -L \"$dir\" ] && " +
            "find \"$dir\" -maxdepth 1 -type f -print0 2>/dev/null; then printf 'ok\\000'; " +
            "elif [ ! -e \"$dir\" ] && [ -d /sdcard/Android ] && [ -r /sdcard ]; then printf 'missing\\000'; " +
            "else printf 'error\\000'; fi; done";
        var result = await RunDeviceAsync(serial, ["shell", query], token, TimeSpan.FromSeconds(15))
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!result.IsSuccess)
            return folders.Select(folder => new MediaSnapshot(folder, null)).ToArray();
        return ParseMediaSnapshots(folders, result.Output, token);
    }

    internal static MediaSnapshot[] ParseMediaSnapshots(IReadOnlyList<string> folders, string output,
        CancellationToken token)
    {
        var snapshots = new List<MediaSnapshot>(folders.Count);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        // A trailing fragment (even a complete-looking "ok") isn't a terminated marker.
        var records = output.AsSpan(0, output.LastIndexOf('\0') + 1);
        foreach (var entry in records.Split('\0'))
        {
            token.ThrowIfCancellationRequested();
            var value = records[entry];
            if (value.IsEmpty) continue;
            if (snapshots.Count >= folders.Count) break;
            var folder = folders[snapshots.Count];
            if (value is "ok" or "missing" or "error")
            {
                snapshots.Add(new(folder, value is "error" ? null : paths, value is "missing"));
                paths = new(StringComparer.Ordinal);
            }
            else
            {
                var path = value.ToString();
                if (DesktopPhotoMonitor.CanImport(folder, path)) paths.Add(path);
            }
        }
        // Never treat a partial ADB response as a deletion of all previously seen files.
        while (snapshots.Count < folders.Count) snapshots.Add(new(folders[snapshots.Count], null));
        return snapshots.ToArray();
    }

    public Task<PortableCommandResult> DownloadScreenshotAsync(string serial, string remote, string folder,
        CancellationToken token)
    {
        if (!DesktopPhotoMonitor.CanImport(DesktopPhotoMonitor.PicturesScreenshots, remote) &&
            !DesktopPhotoMonitor.CanImport(DesktopPhotoMonitor.DcimScreenshots, remote))
            throw new ArgumentException("Недопустимый путь к скриншоту.", nameof(remote));

        // Keep the staging file and final rename on the same volume. Validate PNGs before
        // committing: some phones create the file before writing the last block.
        return Task.Run(() =>
        {
            var name = LocalMedia.SafeName(Path.GetFileName(remote));
            var target = Path.Combine(folder, name);
            return LocalMedia.SaveAsync(target, (path, ct) => PullAsync(serial, remote, path, ct),
                token, requirePng: name.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        }, token);
    }
}
