using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AndroidWidget.Protocol;

namespace AndroidWidget.CompanionHost;

// WebSocket allows one read and one write in flight. All established-session writes, including
// close and acknowledgements, pass through this gate. A replaced session can never target a new one.
internal sealed class CompanionSession(WebSocket socket, DeviceIdentity identity, string? clientTag,
    bool supportsSharing, CancellationToken lifetime)
{
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _sync = new();
    private IncomingShare? _incoming;
    private OutgoingText? _outgoing;

    public WebSocket Socket { get; } = socket;
    public DeviceIdentity Identity { get; } = identity;
    public bool SupportsSharing { get; } = supportsSharing;

    public async Task<CompanionShareResult> SendTextAsync(string text, CancellationToken token)
    {
        if (!SupportsSharing) return CompanionShareResult.Failed("Обновите компаньон на телефоне.");
        if (string.IsNullOrWhiteSpace(text) || text.Length > ProtocolConstants.MaximumShareTextLength)
            return CompanionShareResult.Failed("Отправьте от 1 до 8192 символов.");
        var pending = new OutgoingText(Guid.NewGuid().ToString("N"));
        lock (_sync)
        {
            if (_outgoing is not null) return CompanionShareResult.Failed("Дождитесь отправки предыдущего текста.");
            _outgoing = pending;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await SendAsync(new { type = "shareText", id = pending.Id, text }, timeout.Token).ConfigureAwait(false);
            return await pending.Delivered.Task.WaitAsync(timeout.Token).ConfigureAwait(false)
                ? CompanionShareResult.Delivered
                : CompanionShareResult.Failed("Компаньон не принял текст. Откройте входящие на телефоне.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return CompanionShareResult.Failed("Отправка отменена.");
        }
        catch (Exception ex) when (IsTransportError(ex))
        {
            return CompanionShareResult.Failed("Телефон не подтвердил получение. Проверьте соединение.");
        }
        finally
        {
            lock (_sync) _outgoing = null;
        }
    }

    // Runs on the single receive loop. Do not wait for UI, storage or outbound writes on this thread.
    public void ProcessShare(JsonElement message, CompanionHostService host,
        EventHandler<CompanionShareRequest>? requested)
    {
        if (!message.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String ||
            idElement.GetString() is not { } id || !Guid.TryParseExact(id, "N", out _))
            throw new JsonException("Invalid share identifier.");

        lock (_sync)
        {
            switch (message.GetProperty("type").GetString())
            {
                case "shareTextResult" when _outgoing?.Id == id:
                    _outgoing.Delivered.TrySetResult(message.TryGetProperty("success", out var success) &&
                        success.ValueKind == JsonValueKind.True);
                    break;
                case "shareOffer":
                    if (_incoming is not null && !_incoming.IsCancelled)
                        throw new JsonException("Unexpected simultaneous offers.");
                    var transfer = new IncomingShare(id, message, this, clientTag, lifetime);
                    _incoming = transfer;
                    transfer.Work = Task.Run(() => HandleIncomingAsync(transfer, host, requested));
                    break;
                case "shareChunk" when _incoming?.Id == id:
                    _incoming.Enqueue(message);
                    break;
                case "shareCancel" when _incoming?.Id == id:
                    _incoming.Cancel();
                    break;
            }
        }
    }

    private async Task HandleIncomingAsync(IncomingShare transfer, CompanionHostService host,
        EventHandler<CompanionShareRequest>? requested)
    {
        var result = await transfer.ReceiveAsync(host, requested).ConfigureAwait(false);
        lock (_sync)
        {
            if (_incoming == transfer) _incoming = null;
        }
        try
        {
            if (!lifetime.IsCancellationRequested)
                await SendAsync(new
                {
                    type = "shareResult",
                    id = transfer.Id,
                    success = result.Success,
                    error = result.Error
                }, lifetime).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportError(ex)) { }
        finally
        {
            transfer.Complete(result);
        }
    }

    public Task DrainAsync()
    {
        lock (_sync) return _incoming?.Work ?? Task.CompletedTask;
    }

    public Task SendAsync<T>(T message, CancellationToken token) =>
        WriteAsync(cancellation =>
        {
            var bytes = Encoding.UTF8.GetBytes(ProtocolJson.Serialize(message));
            return Socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellation);
        }, token);

    public Task CloseOutputAsync() =>
        WriteAsync(token => Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Connection closed.", token),
            lifetime);

    private async Task WriteAsync(Func<CancellationToken, Task> send, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await _sendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try { await send(timeout.Token).ConfigureAwait(false); }
        finally { _sendGate.Release(); }
    }

    private static bool IsTransportError(Exception ex) =>
        ex is OperationCanceledException or WebSocketException or IOException or InvalidOperationException;

    private sealed record OutgoingText(string Id)
    {
        public TaskCompletionSource<bool> Delivered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
