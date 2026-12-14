using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace AndroidWidget.Desktop;

internal static class LocalMedia
{
    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();

    internal static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var result = new string(name.Select(ch => invalid.Contains(ch) || ch is '/' or '\\' || char.IsControl(ch)
            ? '_' : ch).ToArray()).Trim(' ', '.');
        if (result.Length == 0) return "Android";
        if (OperatingSystem.IsWindows() &&
            System.Text.RegularExpressions.Regex.IsMatch(result, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            result = "_" + result;
        return result;
    }

    public static string CapturePath(string folder, string extension)
    {
        Directory.CreateDirectory(folder);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        return Path.Combine(folder, $"Android_{DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}_{suffix}{extension}");
    }

    public static async Task<PortableCommandResult> SaveAsync(string destination,
        Func<string, CancellationToken, Task<PortableCommandResult>> write,
        CancellationToken token, bool requirePng = false, bool allowEmpty = false)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".widget-{Guid.NewGuid():N}.part");
        try
        {
            var result = await write(temporary, token);
            token.ThrowIfCancellationRequested();
            if (!result.IsSuccess) return result;
            var file = new FileInfo(temporary);
            if (!file.Exists || (!allowEmpty && file.Length == 0))
                return new(1, "", "Не получен файл с телефона.");
            if (requirePng && !CompletePng(temporary))
                return new(1, "", "Получен неполный снимок. Попробуйте ещё раз.");
            return new(0, Publish(temporary, destination), "");
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Trace.WriteLine($"Temporary media cleanup: {ex.GetType().Name}"); }
        }
    }

    internal static Bitmap DecodeImage(byte[] data, bool thumbnail)
    {
        using var stream = new MemoryStream(data, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            codec.Info.Width > 16384 || codec.Info.Height > 16384 ||
            (long)codec.Info.Width * codec.Info.Height > 50_000_000)
            throw new InvalidDataException("Снимок не удалось открыть. Скачайте оригинал.");
        using var media = new MemoryStream(data, writable: false);
        if (!thumbnail) return new Bitmap(media);
        return codec.Info.Width >= codec.Info.Height
            ? Bitmap.DecodeToWidth(media, Math.Min(codec.Info.Width, 320))
            : Bitmap.DecodeToHeight(media, Math.Min(codec.Info.Height, 320));
    }

    internal static bool IsCompletePng(ReadOnlySpan<byte> data) =>
        data.Length >= 45 && HasPngMarkers(data[..8], data[^12..]);

    private static bool HasPngMarkers(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> end) =>
        signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
        end.SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 });

    private static bool CompletePng(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length < 45) return false;
        Span<byte> signature = stackalloc byte[8];
        stream.ReadExactly(signature);
        stream.Seek(-12, SeekOrigin.End);
        Span<byte> end = stackalloc byte[12];
        stream.ReadExactly(end);
        return HasPngMarkers(signature, end);
    }

    private static string Publish(string temporary, string target)
    {
        var prefix = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target));
        for (var index = 0; ; index++)
        {
            var candidate = index == 0 ? target : $"{prefix} ({index}){Path.GetExtension(target)}";
            try
            {
                File.Move(temporary, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (index < 9999 && Path.Exists(candidate)) { }
        }
    }

    public static void Reveal(string path)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full)!;
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("Папка больше недоступна.");
        var info = new ProcessStartInfo { UseShellExecute = false };
        if (OperatingSystem.IsWindows())
        {
            info.FileName = "explorer.exe";
            info.Arguments = $"/select,\"{full}\"";
        }
        else
        {
            info.FileName = OperatingSystem.IsMacOS() ? "/usr/bin/open" : "xdg-open";
            if (OperatingSystem.IsMacOS()) info.ArgumentList.Add("-R");
            info.ArgumentList.Add(OperatingSystem.IsMacOS() ? full : folder);
        }
        using var process = Process.Start(info);
    }
}
