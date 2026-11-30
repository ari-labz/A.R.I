namespace ARI.API;

public class APIConfig
{
    public bool Enabled { get; init; }
    public int Port { get; init; } = 5000;
    public string LogPath { get; init; } = "";

    // Only behind a reverse proxy you control: the client address and HTTPS are then taken from its forwarded headers.
    public bool TrustForwardedHeaders { get; init; }
}
