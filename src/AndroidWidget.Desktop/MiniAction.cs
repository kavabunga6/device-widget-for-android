namespace AndroidWidget.Desktop;

internal sealed record MiniAction(string Id, string Title, string Glyph)
{
    public override string ToString() => Title;

    internal static readonly MiniAction[] Options =
    [
        new("", "Не показывать", ""),
        new("capture", "Скриншот в буфер", "M3 8 H7 L9 5 H15 L17 8 H21 V20 H3 Z M16 14 A4 4 0 1 1 8 14 A4 4 0 1 1 16 14"),
        new("send", "Отправить файлы", "M12 16 V3 M6 9 L12 3 L18 9 M4 15 V21 H20 V15"),
        new("screen", "Трансляция экрана", "M3 4 H21 V17 H3 Z M8 21 H16 M12 17 V21"),
        new("photos", "Последние фото", "M3 4 H21 V20 H3 Z M3 17 L9 11 L14 16 L17 13 L21 17 M17 9 A1 1 0 1 1 15 9 A1 1 0 1 1 17 9"),
        new("events", "События виджета", "M4 17 H20 L18 14 V9 A6 6 0 0 0 6 9 V14 Z M10 20 Q12 23 14 20"),
        new("files", "Файлы телефона", "M3 5 H10 L13 8 H21 V20 H3 Z M3 11 H21"),
        new("share", "Текст и ссылки", "M4 5 H20 V17 H11 L6 21 V17 H4 Z M8 9 H16 M8 13 H13"),
        new("queue", "Очередь передач", "M3 7 H21 M16 2 L21 7 L16 12 M21 17 H3 M8 12 L3 17 L8 22")
    ];

    internal static MiniAction[] Resolve(string[]? ids)
    {
        ids ??= ["capture", "send", "screen"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return Enumerable.Range(0, 3).Select(i =>
        {
            var id = ids.ElementAtOrDefault(i);
            return !string.IsNullOrEmpty(id) && seen.Add(id)
                ? Options.FirstOrDefault(entry => entry.Id == id) ?? Options[0] : Options[0];
        }).ToArray();
    }
}
