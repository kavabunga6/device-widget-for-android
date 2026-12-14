using Avalonia.Platform.Storage;

namespace AndroidWidget.Desktop;

internal static class DesktopFolderPicker
{
    public static async Task<string?> DownloadsAsync(IStorageProvider provider)
    {
        try
        {
            // Respect relocated and localized Downloads folders, including XDG user directories.
            using var folder = await provider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
            if (folder?.TryGetLocalPath() is { } path && Path.IsPathFullyQualified(path)) return path;
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Downloads: {ex.GetType().Name}"); }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.IsPathFullyQualified(home) ? Path.Combine(home, "Downloads") : null;
    }

    public static async Task<string?> PickAsync(IStorageProvider provider, string title, string? current = null)
    {
        if (!provider.CanPickFolder) throw new InvalidOperationException("Выбор папки недоступен.");
        using var start = current is null ? null : await TryGetStartAsync(provider, current);
        var selected = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            SuggestedStartLocation = start,
            AllowMultiple = false
        });
        using var folder = selected.FirstOrDefault();
        if (folder is null) return null;
        return folder.TryGetLocalPath() ?? throw new InvalidOperationException("Выберите локальную папку.");
    }

    private static async Task<IStorageFolder?> TryGetStartAsync(IStorageProvider provider, string current)
    {
        try { return await provider.TryGetFolderFromPathAsync(current); }
        catch (Exception) { return null; } // A removable drive or a remembered folder may no longer exist.
    }
}
