namespace AndroidWidget.Desktop;

internal sealed record DrawerAction(string Id, string Title)
{
    internal static readonly DrawerAction[] Defaults =
    [
        new("screen", "Трансляция экрана"),
        new("record", "Запись экрана"),
        new("files", "Файлы телефона"),
        new("photos", "Последние фото"),
        new("queue", "Передачи"),
        new("events", "События виджета"),
        new("snapshot", "Снимок в файл"),
        new("capture", "Снимок в буфер"),
        new("apk", "Установка APK"),
        new("shell", "ADB Shell"),
        new("share", "Текст и ссылки"),
        new("power", "Питание"),
        new("wifi", "Wi-Fi ADB"),
        new("companion", "Компаньон"),
        new("refresh", "Обновить устройства")
    ];

    // Keep stable IDs in preferences. Ignore stale/duplicate IDs and append new commands on upgrade.
    internal static DrawerAction[] Ordered(DesktopSettings settings)
    {
        var ids = (settings.ActionOrder ?? []).Concat(Defaults.Select(x => x.Id)).Distinct(StringComparer.Ordinal);
        return ids.Select(id => Defaults.FirstOrDefault(x => x.Id == id)).OfType<DrawerAction>().ToArray();
    }

    internal static string[] Visible(DesktopSettings settings, bool recording = false)
    {
        var visible = Ordered(settings)
            .Where(item => (recording && item.Id == "record") || settings.HiddenActions?.Contains(item.Id) != true)
            .Select(item => item.Id).ToArray();
        return visible.Length > 0 ? visible : [Defaults[0].Id];
    }
}
