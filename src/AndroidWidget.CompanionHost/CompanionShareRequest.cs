using AndroidWidget.Protocol;

namespace AndroidWidget.CompanionHost;

public sealed record CompanionShareFile(string Name, long? Size);

public sealed record CompanionShareResult(bool Success, string? Error, IReadOnlyList<string> SavedFiles)
{
    internal static CompanionShareResult Failed(string message) => new(false, message, []);
    internal static CompanionShareResult Delivered { get; } = new(true, null, []);
}

// The application explicitly accepts each offer. Merely receiving an offer must not touch the
// filesystem, the clipboard or an external application. Session ownership never moves on reconnect.
public sealed class CompanionShareRequest
{
    internal sealed record Destination(string? Directory, IProgress<long>? Progress, CancellationToken Cancellation);

    private readonly TaskCompletionSource<Destination?> _decision =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<CompanionShareResult> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal CompanionShareRequest(DeviceIdentity identity, string? clientTag, string? text,
        IReadOnlyList<CompanionShareFile> files, CancellationToken lifetime)
    {
        Identity = identity;
        ClientTag = clientTag;
        Text = text;
        Files = files;
        Lifetime = lifetime;
    }

    public DeviceIdentity Identity { get; }
    public string? ClientTag { get; }
    public string? Text { get; }
    public IReadOnlyList<CompanionShareFile> Files { get; }
    public CancellationToken Lifetime { get; }

    internal Task<Destination?> Decision => _decision.Task;
    internal void Complete(CompanionShareResult result) => _completion.TrySetResult(result);

    public Task<CompanionShareResult> AcceptAsync(string? directory, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (Lifetime.IsCancellationRequested || !_decision.TrySetResult(new(directory, progress, cancellationToken)))
            return Task.FromResult(CompanionShareResult.Failed("Запрос уже закрыт."));
        return _completion.Task;
    }

    public Task RejectAsync()
    {
        if (!_decision.TrySetResult(null)) return Task.CompletedTask;
        return _completion.Task;
    }
}
