namespace OverTone.Api;

/// <summary>Settings for the HTTP API, bound from the <c>OverTone</c> configuration section
/// (environment variables use a double underscore: <c>OverTone__ApiKey</c>).</summary>
public sealed class ApiOptions
{
    /// <summary>When set, every request except <c>/health</c> must send it in the <c>X-Api-Key</c> header.
    /// Leave empty only when the service is reachable from trusted machines alone.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Hosts that <c>?url=</c> may fetch from (exact names, or <c>*.example.com</c> for subdomains).
    /// Empty = any public host.</summary>
    public string[] AllowedImageHosts { get; set; } = [];

    /// <summary>Lets <c>?url=</c> reach loopback / private / link-local addresses. Off by default: an image
    /// fetcher that can reach the LAN is a server-side request forgery hole.</summary>
    public bool AllowPrivateNetworks { get; set; }

    /// <summary>Largest image accepted, downloaded or uploaded. Default 10 MB.</summary>
    public long MaxImageBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Time allowed for downloading an image. Default 10 seconds.</summary>
    public int DownloadTimeoutSeconds { get; set; } = 10;

    /// <summary>Extractions allowed to run at once (they are CPU-bound); further requests queue.
    /// 0 = one per processor.</summary>
    public int MaxConcurrentExtractions { get; set; }

    /// <summary>How many results to keep in memory, keyed by URL or image content. 0 disables caching.</summary>
    public int CacheEntries { get; set; } = 512;
}
