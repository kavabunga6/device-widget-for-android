namespace AndroidWidget.Protocol;

public static class ProtocolConstants
{
    public const int Version = 1;
    // Optional capability negotiated at login. Peers without it continue speaking v1.
    public const int MaximumShareTextLength = 8192;
    public const int MaximumShareFiles = 20;
    public const long MaximumShareBytes = 2L * 1024 * 1024 * 1024;
    public const int ShareChunkBytes = 36 * 1024;
    public const int ShareWindow = 8;
    public const int DefaultPort = 39817;
    public const string SocketPath = "/companion";
    public const string PairingScheme = "awidget";
}
