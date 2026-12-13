using System.Text.RegularExpressions;

namespace AndroidWidget.Desktop;

internal static class PreviewCache
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "DeviceWidget", "Previews");
    private static readonly object CleanupLock = new();
    private const long MaximumBytes = 256L * 1024 * 1024;

    private static void RejectLink(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Недоступная папка временных файлов.");
    }

    public static string CreatePath(string serial, string name)
    {
        var directory = Path.Combine(Root, LocalMedia.Hash(serial)[..12]);
        var parent = Path.GetDirectoryName(Root)!;
        Directory.CreateDirectory(parent);
        RejectLink(parent);
        Directory.CreateDirectory(Root);
        RejectLink(Root);
        Directory.CreateDirectory(directory);
        RejectLink(directory);
        return Path.Combine(directory, $"preview-{Guid.NewGuid():N}{Path.GetExtension(name)}");
    }

    // Only remove our own named temporary copies. Never recurse into linked folders or user downloads.
    public static long Clean(bool expiredOnly, string? keep = null)
    {
        lock (CleanupLock) return Visit(expiredOnly, measureOnly: false, keep);
    }

    public static long Measure()
    {
        lock (CleanupLock) return Visit(expiredOnly: false, measureOnly: true, keep: null);
    }

    private static long Visit(bool expiredOnly, bool measureOnly, string? keep)
    {
        long retained = 0;
        try
        {
            if (!Directory.Exists(Root)) return 0;
            RejectLink(Path.GetDirectoryName(Root)!);
            RejectLink(Root);
            var files = new List<FileInfo>();
            foreach (var directory in new DirectoryInfo(Root).EnumerateDirectories())
            {
                if (!Regex.IsMatch(directory.Name, "^[a-f0-9]{12}$") ||
                    directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                files.AddRange(directory.EnumerateFiles().Where(file =>
                    !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    Regex.IsMatch(file.Name, @"^preview-(?:[a-f0-9]{16}|[a-f0-9]{32})(?:\.[^./\\]{1,16})?$")));
            }
            foreach (var file in files.OrderByDescending(file => file.FullName == keep).ThenByDescending(file => file.LastWriteTimeUtc))
            {
                var size = file.Length;
                if (measureOnly || file.FullName == keep) { retained += size; continue; }
                if (expiredOnly && retained + size <= MaximumBytes &&
                    file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1))
                {
                    retained += size;
                    continue;
                }
                try { file.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { retained += size; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
        return retained;
    }
}
