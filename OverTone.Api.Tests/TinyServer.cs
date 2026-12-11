using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OverTone.Api.Tests;

/// <summary>
/// A throwaway HTTP/1.1 server on 127.0.0.1 for the downloader tests: real sockets (the API's
/// HttpClient doesn't go through the in-memory test server), no HttpListener URL reservations.
/// Each route returns a status, optional Location header, and body.
/// </summary>
internal sealed class TinyServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<string, (int Status, string? Location, byte[] Body)> _route;
    private readonly CancellationTokenSource _stop = new();

    public TinyServer(Func<string, (int Status, string? Location, byte[] Body)> route)
    {
        _route = route;
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync() ?? "";
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }   // skip headers

            var path = requestLine.Split(' ') is [_, var p, ..] ? p : "/";
            var (status, location, body) = _route(path);
            var head = new StringBuilder()
                .Append($"HTTP/1.1 {status} X\r\n")
                .Append(location is null ? "" : $"Location: {location}\r\n")
                .Append($"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
            await stream.WriteAsync(body);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
