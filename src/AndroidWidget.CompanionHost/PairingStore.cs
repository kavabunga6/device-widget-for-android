using System.Security.Cryptography;
using System.Text.Json;

namespace AndroidWidget.CompanionHost;

internal sealed class PairingStore
{
    private readonly string _path;
    private readonly string _linksPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Never mutate dictionaries visible to concurrent WebSocket and UI readers.
    private sealed record Pairings(Dictionary<string, string> Tokens, Dictionary<string, string> Links);
    private volatile Pairings _current = new(new(StringComparer.Ordinal), new(StringComparer.Ordinal));

    public PairingStore(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "paired-devices.json");
        _linksPath = Path.Combine(dataDirectory, "paired-device-links.json");
    }

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var tokens = await LoadDictionaryAsync(_path, cancellationToken);
            var links = await LoadDictionaryAsync(_linksPath, cancellationToken);
            _current = new(tokens, links);
        }
        catch (JsonException)
        {
            _current = new(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool Validate(string installationId, string token) =>
        _current.Tokens.TryGetValue(installationId, out var expected) && !string.IsNullOrEmpty(expected) && FixedTimeEquals(expected, token);

    public string? GetClientTag(string installationId) =>
        _current.Links.TryGetValue(installationId, out var clientTag) ? clientTag : null;

    public bool HasClientTag(string clientTag) =>
        HasClientTag(_current, clientTag);

    private static bool HasClientTag(Pairings state, string clientTag) =>
        state.Links.Any(pair => pair.Value == clientTag && state.Tokens.ContainsKey(pair.Key));

    public async Task<string> PairAsync(string installationId, string? clientTag,
        CancellationToken cancellationToken)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var tokens = new Dictionary<string, string>(_current.Tokens, StringComparer.Ordinal) { [installationId] = token };
            var links = new Dictionary<string, string>(_current.Links, StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(clientTag))
                links[installationId] = clientTag;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await SaveDictionaryAsync(_path, tokens, cancellationToken);
            await SaveDictionaryAsync(_linksPath, links, cancellationToken);
            _current = new(tokens, links);
        }
        finally
        {
            _gate.Release();
        }
        return token;
    }

    private static async Task<Dictionary<string, string>> LoadDictionaryAsync(string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return new Dictionary<string, string>(StringComparer.Ordinal);
        await using var stream = File.OpenRead(path);
        var loaded = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(stream,
            cancellationToken: cancellationToken);
        return loaded is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(loaded, StringComparer.Ordinal);
    }

    private static async Task SaveDictionaryAsync(string path, Dictionary<string, string> values,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.tmp";
        await using (var stream = CreatePrivateFile(temporaryPath))
            await JsonSerializer.SerializeAsync(stream, values, cancellationToken: cancellationToken);
        File.Move(temporaryPath, path, overwrite: true);
        TryRestrictFilePermissions(path);
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(left),
                Convert.FromBase64String(right));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void TryRestrictFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // The application data directory is still user-scoped on unsupported file systems.
        }
    }

    private static FileStream CreatePrivateFile(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }
}
