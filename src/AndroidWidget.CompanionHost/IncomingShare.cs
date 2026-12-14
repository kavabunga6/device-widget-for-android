using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AndroidWidget.Protocol;

namespace AndroidWidget.CompanionHost;

internal sealed class IncomingShare
{
    private readonly CompanionSession _session;
    private readonly CompanionShareRequest _request;
    private readonly CancellationTokenSource _stop;
    private readonly Channel<FileChunk> _chunks = Channel.CreateBounded<FileChunk>(ProtocolConstants.ShareWindow);
    private readonly List<string> _saved = [];
    private volatile bool _receiving;
    private long _total;
    private int _processed;

    public IncomingShare(string id, JsonElement message, CompanionSession session, string? clientTag,
        CancellationToken lifetime)
    {
        Id = id;
        _session = session;
        var offer = message.Deserialize<Offer>(ProtocolJson.Options) ?? throw new JsonException();
        var files = offer.Files ?? [];
        if (files.Length > ProtocolConstants.MaximumShareFiles || files.Length == 0 &&
            (string.IsNullOrWhiteSpace(offer.Text) || offer.Text.Length > ProtocolConstants.MaximumShareTextLength) ||
            files.Length > 0 && offer.Text is not null)
            throw new JsonException("Invalid share offer.");
        long declared = 0;
        for (var index = 0; index < files.Length; index++)
        {
            var file = files[index];
            if (file is null || file.Name is not { Length: > 0 and <= 256 } ||
                file.Size is < 0 or > ProtocolConstants.MaximumShareBytes)
                throw new JsonException("Invalid file metadata.");
            declared += file.Size ?? 0;
            files[index] = file with { Name = SafeFileName(file.Name) };
        }
        if (declared > ProtocolConstants.MaximumShareBytes) throw new JsonException("Share too large.");
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _stop.CancelAfter(TimeSpan.FromMinutes(2));
        _request = new CompanionShareRequest(session.Identity, clientTag, offer.Text, Array.AsReadOnly(files), _stop.Token);
    }

    public string Id { get; }
    public Task Work { get; set; } = Task.CompletedTask;

    public bool IsCancelled => _stop.IsCancellationRequested;

    public void Cancel() => _ = _stop.CancelAsync();

    public void Enqueue(JsonElement message)
    {
        if (!_receiving || _stop.IsCancellationRequested) return;
        var chunk = message.Deserialize<FileChunk>(ProtocolJson.Options) ?? throw new JsonException();
        if (chunk.Data is null || chunk.Data.Length > ProtocolConstants.ShareChunkBytes ||
            (!_chunks.Writer.TryWrite(chunk) && _receiving && !_stop.IsCancellationRequested))
            throw new JsonException("Share window exceeded.");
    }

    public async Task<CompanionShareResult> ReceiveAsync(CompanionHostService host,
        EventHandler<CompanionShareRequest>? requested)
    {
        try
        {
            var token = _stop.Token;
            token.ThrowIfCancellationRequested();
            if (requested is null) return CompanionShareResult.Failed("Откройте виджет на компьютере.");
            requested.Invoke(host, _request);
            var destination = await _request.Decision.WaitAsync(token);
            if (destination is null) return CompanionShareResult.Failed("Получатель отклонил запрос.");
            token.ThrowIfCancellationRequested();
            using var cancel = destination.Cancellation.Register(Cancel);
            destination.Cancellation.ThrowIfCancellationRequested();
            if (_request.Text is not null) return CompanionShareResult.Delivered;

            if (string.IsNullOrWhiteSpace(destination.Directory) || !Path.IsPathFullyQualified(destination.Directory))
                return CompanionShareResult.Failed("Выберите папку на компьютере.");
            var folder = Path.GetFullPath(destination.Directory);
            if (!Directory.Exists(folder)) return CompanionShareResult.Failed("Папка на компьютере больше недоступна.");
            _stop.CancelAfter(TimeSpan.FromSeconds(45));
            _receiving = true;
            await _session.SendAsync(new { type = "shareAccept", id = Id }, token);
            for (var index = 0; index < _request.Files.Count; index++)
                await ReceiveFileAsync(index, folder, destination.Progress, token);
            return new(true, null, _saved.AsReadOnly());
        }
        catch (OperationCanceledException)
        {
            return new(false, "Передача отменена или истекло время ожидания.", _saved.AsReadOnly());
        }
        catch (InvalidDataException)
        {
            return new(false, "Телефон прислал неполный файл или неверные данные.", _saved.AsReadOnly());
        }
        catch (Exception)
        {
            // Do not leak local paths into remote errors, including those from UI handlers.
            return new(false, "Не удалось принять данные. Проверьте соединение и место на компьютере.", _saved.AsReadOnly());
        }
        finally
        {
            _receiving = false;
            _chunks.Writer.TryComplete();
        }
    }

    public void Complete(CompanionShareResult result)
    {
        _request.Complete(result);
        try { _stop.Cancel(); }
        catch (AggregateException) { }
        finally { _stop.Dispose(); }
    }

    private async Task ReceiveFileAsync(int index, string folder, IProgress<long>? progress, CancellationToken token)
    {
        var file = _request.Files[index];
        var temporary = Path.Combine(folder, $".widget-{Guid.NewGuid():N}.part");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 64 * 1024
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(temporary, options);
        try
        {
            await using (stream)
            {
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long offset = 0;
                long lastProgress = 0;
                while (true)
                {
                    var chunk = await _chunks.Reader.ReadAsync(token);
                    _stop.CancelAfter(TimeSpan.FromSeconds(45));
                    token.ThrowIfCancellationRequested();
                    if (chunk.Index != index || chunk.Offset != offset || _total + chunk.Data.Length > ProtocolConstants.MaximumShareBytes ||
                        (file.Size is { } size && offset + chunk.Data.Length > size))
                        throw new InvalidDataException();
                    if (chunk.Sha256 is not null)
                    {
                        if (chunk.Data.Length != 0 || (file.Size is { } expected && expected != offset) ||
                            !string.Equals(Convert.ToHexString(digest.GetHashAndReset()), chunk.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException();
                    }
                    else
                    {
                        if (chunk.Data.Length == 0) throw new InvalidDataException();
                        await stream.WriteAsync(chunk.Data, token);
                        digest.AppendData(chunk.Data);
                        offset += chunk.Data.Length;
                        _total += chunk.Data.Length;
                    }

                    if (++_processed % (ProtocolConstants.ShareWindow / 2) == 0 || chunk.Sha256 is not null)
                        await _session.SendAsync(new { type = "shareAck", id = Id, processed = _processed }, token);
                    if (Environment.TickCount64 - lastProgress >= 125 || chunk.Sha256 is not null)
                    {
                        progress?.Report(_total);
                        lastProgress = Environment.TickCount64;
                    }
                    if (chunk.Sha256 is not null) break;
                }
            }
            token.ThrowIfCancellationRequested();
            _saved.Add(Publish(temporary, Path.Combine(folder, file.Name)));
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string Publish(string temporary, string target)
    {
        var prefix = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target));
        for (var index = 0; ; index++)
        {
            var path = index == 0 ? target : $"{prefix} ({index}){Path.GetExtension(target)}";
            try { File.Move(temporary, path, overwrite: false); return path; }
            catch (IOException) when (index < 9999 && Path.Exists(path)) { }
        }
    }

    // Display exactly the name that will be saved. Remove directory delimiters, bidi controls,
    // device names and alternate streams regardless of which platform receives the offer.
    internal static string SafeFileName(string name)
    {
        var value = new string(name.Select(ch => char.IsControl(ch) || char.GetUnicodeCategory(ch) ==
            System.Globalization.UnicodeCategory.Format || "<>:\"/\\|?*".Contains(ch) ? '_' : ch).ToArray()).Trim(' ', '.');
        if (value.Length == 0) return "Android";
        var stem = value.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "NUL" or "AUX" or "PRN" or "CON" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("LPT", StringComparison.Ordinal) || stem.StartsWith("COM", StringComparison.Ordinal))
            && "0123456789¹²³".Contains(stem[3]))) value = "_" + value;
        var extension = Path.GetExtension(value);
        if (Encoding.UTF8.GetByteCount(extension) > 48) extension = string.Empty;
        if (Encoding.UTF8.GetByteCount(value) > 220)
        {
            var shortened = new StringBuilder();
            var remaining = 220 - Encoding.UTF8.GetByteCount(extension);
            foreach (var rune in value.EnumerateRunes())
            {
                if ((remaining -= rune.Utf8SequenceLength) < 0) break;
                shortened.Append(rune.ToString());
            }
            value = shortened.ToString().TrimEnd(' ', '.') + extension;
        }
        if (value.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(value).ToUpperInvariant() is ".LNK" or ".URL" or ".SCF" or ".LIBRARY-MS" or ".SEARCH-MS")
            value += ".download";
        return value;
    }

    private sealed record Offer(string? Text, CompanionShareFile[]? Files);
    private sealed record FileChunk(int Index, long Offset, byte[] Data, string? Sha256);
}
