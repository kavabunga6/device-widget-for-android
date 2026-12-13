using Avalonia.Platform.Storage;

namespace AndroidWidget.Desktop;

internal static class DesktopFolderPicker
{
    public static async Task<string?> PickAsync(IStorageProvider provider, string title)
    {
        if (!provider.CanPickFolder) throw new InvalidOperationException("Выбор папки недоступен.");
        var selected = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        using var folder = selected.FirstOrDefault();
        if (folder is null) return null;
        return folder.TryGetLocalPath() ?? throw new InvalidOperationException("Выберите локальную папку.");
    }
}
