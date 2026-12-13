using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AndroidWidget.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace AndroidWidget.CompanionHost;

public sealed class CompanionHostService : IAsyncDisposable
{
    private const int MaximumMessageBytes = 64 * 1024;
    private readonly CompanionHostOptions _options;
    private readonly PairingStore _pairings;
    private readonly ConcurrentDictionary<string, CompanionDeviceState> _devices = new(StringComparer.Ordinal);
    private readonly object _pairingSync = new();
    private readonly Lazy<X509Certificate2> _certificate;
    private WebApplication? _application;
    private readonly Dictionary<string, ActivePairing> _activePairings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WebSocket> _sessions = new(StringComparer.Ordinal);
    private readonly object _sessionSync = new();
    private readonly CancellationTokenSource _shutdown = new();
    private int _disposed;

    public CompanionHostService(CompanionHostOptions options)
    {
        _options = options;
        _pairings = new PairingStore(options.DataDirectory);
        _certificate = new Lazy<X509Certificate2>(new CompanionCertificateStore(options.DataDirectory).LoadOrCreate);
    }

    public event EventHandler<CompanionDeviceState>? DeviceChanged;
    public event EventHandler<CompanionNotification>? NotificationReceived;

    public IReadOnlyCollection<CompanionDeviceState> Devices
    {
        get
        {
            lock (_sessionSync)
            {
                PruneDisconnected();
                return _devices.Values.ToArray();
            }
        }
    }

    public bool HasPairingForClient(string clientTag) => _pairings.HasClientTag(clientTag);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_application is not null)
            return;
        await _pairings.LoadAsync(cancellationToken);
        await Task.Run(() => _certificate.Value, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(server =>
            server.ListenAnyIP(_options.Port, listen => ConfigureHttps(listen)));
        var application = builder.Build();
        application.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(25) });
        application.Map(ProtocolConstants.SocketPath, HandleSocketRequestAsync);
        try
        {
            await application.StartAsync(cancellationToken);
            _application = application;
        }
        catch
        {
            await application.DisposeAsync();
            throw;
        }
    }

    public PairingSession CreatePairingSession(string? clientTag = null, string? hostOverride = null,
        TimeSpan? lifetime = null)
    {
        string code;
        var expiresAt = DateTimeOffset.UtcNow.Add(lifetime ?? TimeSpan.FromMinutes(5));
        lock (_pairingSync)
        {
            PrunePairings();
            var key = clientTag ?? string.Empty;
            if (!_activePairings.ContainsKey(key) && _activePairings.Count >= 32)
                throw new InvalidOperationException("Слишком много активных кодов. Дождитесь окончания срока действия.");
            do
            {
                code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6",
                    System.Globalization.CultureInfo.InvariantCulture);
            }
            while (_activePairings.Values.Any(pairing => pairing.Code == code));
            _activePairings[key] = new ActivePairing(code, expiresAt, clientTag);
        }

        var host = string.IsNullOrWhiteSpace(hostOverride) ? GetPreferredLocalAddress().ToString() : hostOverride;
        var fingerprint = CompanionCertificateStore.GetSha256Fingerprint(_certificate.Value);
        var uri = $"{ProtocolConstants.PairingScheme}://pair?host={Uri.EscapeDataString(host)}" +
                  $"&port={_options.Port}&fingerprint={fingerprint}&code={code}";
        return new PairingSession(uri, code, expiresAt);
    }

    public bool IsPairingActive(string clientTag, string code)
    {
        lock (_pairingSync)
        {
            PrunePairings();
            return _activePairings.TryGetValue(clientTag, out var current) && FixedTimeEquals(current.Code, code);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        try
        {
            if (_application is not null)
            {
                try { await _application.StopAsync(); }
                finally { await _application.DisposeAsync(); }
                _application = null;
            }
        }
        finally
        {
            _shutdown.Dispose();
            if (_certificate.IsValueCreated) _certificate.Value.Dispose();
        }
    }

    private void ConfigureHttps(ListenOptions listen) => listen.UseHttps(_certificate.Value);

    private async Task HandleSocketRequestAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _shutdown.Token);
        connection.CancelAfter(TimeSpan.FromSeconds(15));
        var token = connection.Token;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        DeviceIdentity? registered = null;
        try
        {
            var helloJson = await ReceiveTextAsync(socket, token);
            var hello = helloJson is null ? null : ProtocolJson.Deserialize<ClientHello>(helloJson);
            if (hello is null || hello.ProtocolVersion != ProtocolConstants.Version ||
                !IsValidIdentity(hello.Device) || string.IsNullOrEmpty(hello.Credential))
            {
                await SendAsync(socket, new ServerHello(ProtocolConstants.Version, false,
                    Error: "Unsupported protocol or invalid identity."), token);
                return;
            }

            var identity = hello.Device;
            string? issuedToken = null;
            ActivePairing? consumedPairing = null;
            var accepted = hello.Mode switch
            {
                "pair" when (consumedPairing = ConsumePairingCode(hello.Credential)) is not null => true,
                "auth" when _pairings.Validate(identity.InstallationId, hello.Credential) => true,
                _ => false
            };
            if (!accepted)
            {
                await SendAsync(socket, new ServerHello(ProtocolConstants.Version, false,
                    Error: "Pairing code or device token is invalid."), token);
                return;
            }

            if (hello.Mode == "pair")
                issuedToken = await _pairings.PairAsync(identity.InstallationId, consumedPairing?.ClientTag, token);
            await SendAsync(socket, new ServerHello(ProtocolConstants.Version, true, issuedToken), token);
            var id = identity.InstallationId;
            var clientTag = consumedPairing?.ClientTag ?? _pairings.GetClientTag(id);
            WebSocket? previous;
            lock (_sessionSync)
            {
                if (token.IsCancellationRequested || !_pairings.Validate(id, issuedToken ?? hello.Credential)) return;
                _sessions.TryGetValue(id, out previous);
                _sessions[id] = socket;
                registered = identity;
                _devices.TryRemove(id, out _);
                UpdateDevice(identity, true, clientTag: clientTag);
            }
            try { previous?.Abort(); }
            catch (ObjectDisposedException) { }

            while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                connection.CancelAfter(TimeSpan.FromSeconds(90));
                var message = await ReceiveTextAsync(socket, token);
                if (message is null) break;
                lock (_sessionSync)
                {
                    if (_sessions.GetValueOrDefault(id) != socket) break;
                    ProcessMessage(identity, clientTag, message);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (WebSocketException) { }
        catch (JsonException) { }
        finally
        {
            lock (_sessionSync)
            {
                if (registered is not null && _sessions.GetValueOrDefault(registered.InstallationId) == socket)
                {
                    _sessions.Remove(registered.InstallationId);
                    UpdateDevice(registered, false);
                    PruneDisconnected();
                }
            }
        }
    }

    private void PruneDisconnected()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-30);
        var retained = 0;
        foreach (var device in _devices.Values.Where(d => !d.IsConnected).OrderByDescending(d => d.LastSeen))
            if (++retained > 32 || device.LastSeen < cutoff)
                _devices.TryRemove(device.Identity.InstallationId, out _);
    }

    private void ProcessMessage(DeviceIdentity identity, string? clientTag, string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("type", out var typeElement) ||
            typeElement.ValueKind != JsonValueKind.String)
            return;
        switch (typeElement.GetString())
        {
            case "status":
                var status = ProtocolJson.Deserialize<DeviceStatusMessage>(json);
                if (status is not null)
                    UpdateDevice(identity, true, status: status, clientTag: clientTag);
                break;
            case "notification":
                var notification = ProtocolJson.Deserialize<NotificationMessage>(json);
                if (notification is not null)
                {
                    UpdateDevice(identity, true, notification: notification, clientTag: clientTag);
                    NotificationReceived?.Invoke(this,
                        new CompanionNotification(clientTag, identity, notification));
                }
                break;
            case "ping":
                UpdateDevice(identity, true, clientTag: clientTag);
                break;
        }
    }

    private void UpdateDevice(DeviceIdentity identity, bool connected, DeviceStatusMessage? status = null,
        NotificationMessage? notification = null, string? clientTag = null)
    {
        var now = DateTimeOffset.UtcNow;
        var state = _devices.AddOrUpdate(identity.InstallationId,
            _ => new CompanionDeviceState(identity, connected, now, status, notification,
                clientTag, status is null ? null : now),
            (_, current) => current with
            {
                Identity = identity,
                IsConnected = connected,
                LastSeen = now,
                StatusUpdatedAt = !connected ? null : status is null ? current.StatusUpdatedAt : now,
                Status = connected ? status ?? current.Status : null,
                LatestNotification = connected ? notification ?? current.LatestNotification : null,
                ClientTag = clientTag ?? current.ClientTag
            });
        DeviceChanged?.Invoke(this, state);
    }

    private ActivePairing? ConsumePairingCode(string candidate)
    {
        lock (_pairingSync)
        {
            PrunePairings();
            if (candidate.Length != 6) return null;
            var pairing = _activePairings.Values.FirstOrDefault(entry => FixedTimeEquals(entry.Code, candidate));
            if (pairing is not null) _activePairings.Remove(pairing.ClientTag ?? string.Empty);
            return pairing;
        }
    }

    private void PrunePairings()
    {
        foreach (var entry in _activePairings.Where(pair => pair.Value.ExpiresAt <= DateTimeOffset.UtcNow).ToArray())
            _activePairings.Remove(entry.Key);
    }

    private static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private static bool IsValidIdentity(DeviceIdentity identity) =>
        identity?.InstallationId?.Length is >= 16 and <= 128 &&
        identity.InstallationId.All(character => char.IsLetterOrDigit(character) || character is '-' or '_') &&
        identity.DisplayName?.Length is > 0 and <= 128;

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Connection closed.",
                        cancellationToken);
                return null;
            }
            if (result.MessageType != WebSocketMessageType.Text)
                throw new WebSocketException("Only text protocol frames are supported.");
            stream.Write(buffer, 0, result.Count);
            if (stream.Length > MaximumMessageBytes)
                throw new WebSocketException("Protocol message is too large.");
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
        }
    }

    private static Task SendAsync<T>(WebSocket socket, T message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(ProtocolJson.Serialize(message));
        return socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
    }

    private static IPAddress GetPreferredLocalAddress()
    {
        var candidates = NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up &&
                              network.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
            .ToList();
        return candidates.FirstOrDefault(IsPrivateAddress) ?? candidates.FirstOrDefault() ?? IPAddress.Loopback;
    }

    private static bool IsPrivateAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
               bytes[0] == 192 && bytes[1] == 168;
    }

    private sealed record ActivePairing(string Code, DateTimeOffset ExpiresAt, string? ClientTag);
}
