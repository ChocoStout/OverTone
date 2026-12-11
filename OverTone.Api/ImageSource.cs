using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace OverTone.Api;

/// <summary>A request the client got wrong (bad URL, blocked host, image too large); mapped to a 4xx.</summary>
public sealed class ImageRequestException(int status, string message) : Exception(message)
{
    /// <summary>The HTTP status to answer with.</summary>
    public int Status { get; } = status;
}

/// <summary>
/// Loads the image for a request — downloaded from <c>?url=</c> or read from the request body — with a
/// size cap, a timeout, and a guard against fetching from private networks.
/// </summary>
public sealed class ImageSource(IHttpClientFactory httpFactory, IOptions<ApiOptions> options)
{
    /// <summary>Name of the guarded <see cref="HttpClient"/> registered in Program.cs.</summary>
    public const string ClientName = "images";

    private readonly ApiOptions _options = options.Value;

    /// <summary>Redirects followed per download; each target is validated like the original URL.</summary>
    public const int MaxRedirects = 3;

    /// <summary>Checks a URL against the scheme and host rules, before any network traffic.</summary>
    public Uri ValidateUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ImageRequestException(StatusCodes.Status400BadRequest, "url must be an absolute http(s) URL.");
        if (_options.AllowedImageHosts.Length > 0 && !_options.AllowedImageHosts.Any(h => HostMatches(uri.Host, h)))
            throw new ImageRequestException(StatusCodes.Status400BadRequest, $"Host '{uri.Host}' is not in OverTone:AllowedImageHosts.");
        if (!_options.AllowPrivateNetworks && IPAddress.TryParse(uri.Host.Trim('[', ']'), out var literal) && !NetworkGuard.IsPublic(literal))
            throw new ImageRequestException(StatusCodes.Status400BadRequest, "url points at a private or local address.");
        return uri;
    }

    /// <summary>Downloads the image at <paramref name="url"/>.</summary>
    public async Task<byte[]> DownloadAsync(string url, CancellationToken ct)
    {
        var uri = ValidateUrl(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.DownloadTimeoutSeconds));
        try
        {
            var http = httpFactory.CreateClient(ClientName);
            for (var hop = 0; ; hop++)
            {
                using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    // The handler doesn't follow redirects (an allowed host could otherwise bounce us to
                    // one that isn't); each hop gets the same checks as the URL we were given.
                    if (hop == MaxRedirects)
                        throw new ImageRequestException(StatusCodes.Status502BadGateway, "The image host redirected too many times.");
                    uri = ValidateUrl(new Uri(uri, location).AbsoluteUri);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new ImageRequestException(StatusCodes.Status502BadGateway, $"The image host answered {(int)response.StatusCode}.");
                if (response.Content.Headers.ContentLength > _options.MaxImageBytes)
                    throw TooLarge();
                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                return await ReadCappedAsync(body, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ImageRequestException(StatusCodes.Status504GatewayTimeout, "Downloading the image timed out.");
        }
        catch (HttpRequestException e) when (e.InnerException is BlockedAddressException)
        {
            throw new ImageRequestException(StatusCodes.Status400BadRequest, "url resolves to a private or local address.");
        }
        catch (HttpRequestException e)
        {
            throw new ImageRequestException(StatusCodes.Status502BadGateway, $"Couldn't download the image: {e.Message}");
        }
    }

    /// <summary>Reads an uploaded image from the request body.</summary>
    public async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > _options.MaxImageBytes)
            throw TooLarge();
        var bytes = await ReadCappedAsync(request.Body, ct);
        if (bytes.Length == 0)
            throw new ImageRequestException(StatusCodes.Status400BadRequest, "Send the image as the request body, or pass ?url=.");
        return bytes;
    }

    private async Task<byte[]> ReadCappedAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > _options.MaxImageBytes)
                throw TooLarge();
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private ImageRequestException TooLarge() =>
        new(StatusCodes.Status413PayloadTooLarge, $"The image is larger than {_options.MaxImageBytes:N0} bytes.");

    internal static bool HostMatches(string host, string pattern) =>
        pattern.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)
            : host.Equals(pattern, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Thrown from the connect callback when every address of a host is private.</summary>
public sealed class BlockedAddressException(string host) : Exception($"'{host}' resolves only to private or local addresses.");

/// <summary>
/// Decides which addresses the downloader may connect to. The check runs in the socket connect callback —
/// on the address actually dialled — so DNS rebinding and redirects to internal hosts are caught too.
/// </summary>
public static class NetworkGuard
{
    /// <summary>A <see cref="SocketsHttpHandler.ConnectCallback"/> that only dials public addresses.</summary>
    public static async ValueTask<Stream> ConnectPublicOnlyAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        var allowed = addresses.Where(IsPublic).ToArray();
        if (allowed.Length == 0)
            throw new BlockedAddressException(host);

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>True for globally routable unicast addresses; false for loopback, private, link-local,
    /// carrier-grade NAT, multicast, unspecified and the like.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0                                  // "this network"
                || b[0] == 10                                    // private
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)    // carrier-grade NAT
                || (b[0] == 169 && b[1] == 254)                  // link-local (cloud metadata lives here)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)     // private
                || (b[0] == 192 && b[1] == 168)                  // private
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)       // IETF protocol assignments
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))   // benchmarking
                || b[0] >= 224);                                 // multicast + reserved + broadcast
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return !(address.Equals(IPAddress.IPv6None)
                || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                || (b[0] & 0xFE) == 0xFC);                       // unique local fc00::/7
        }

        return false;
    }
}
