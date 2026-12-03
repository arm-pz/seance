using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Seance.Core.Security;

public sealed record FetchResult(
    HttpStatusCode StatusCode,
    HttpResponseHeaders Headers,
    HttpContentHeaders? ContentHeaders,
    byte[] Body,
    bool Truncated,
    Uri FinalUri,
    IReadOnlyList<Uri> RedirectChain)
{
    public string BodyText => System.Text.Encoding.UTF8.GetString(Body);
}

public sealed record SafeFetchOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxBodyBytes { get; init; } = 256 * 1024;
    public int MaxRedirects { get; init; } = 3;
    /// <summary>When true a redirect to a different host is refused (used by ownership checks).</summary>
    public bool SameHostRedirectsOnly { get; init; }
    /// <summary>When false, a 3xx response is returned as-is instead of followed.</summary>
    public bool FollowRedirects { get; init; } = true;
}

public interface ISafeHttpFetcher
{
    Task<FetchResult> GetAsync(Uri uri, SafeFetchOptions? options, CancellationToken ct);
}

/// <summary>
/// Fetches a URL with SSRF protection: DNS is validated on every hop, the socket is pinned to the
/// validated address, redirects are followed manually, and time and size are capped.
/// </summary>
public sealed class SafeHttpFetcher : ISafeHttpFetcher
{
    private readonly ISsrfGuard _guard;
    private readonly Func<IPAddress, HttpMessageHandler> _handlerFactory;

    public SafeHttpFetcher(ISsrfGuard guard) : this(guard, PinnedHandler) { }

    /// <param name="handlerFactory">Creates a handler that connects only to the given address. Tests supply a fake.</param>
    public SafeHttpFetcher(ISsrfGuard guard, Func<IPAddress, HttpMessageHandler> handlerFactory)
    {
        _guard = guard;
        _handlerFactory = handlerFactory;
    }

    public async Task<FetchResult> GetAsync(Uri uri, SafeFetchOptions? options, CancellationToken ct)
    {
        options ??= new SafeFetchOptions();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(options.Timeout);
        var token = cts.Token;

        var chain = new List<Uri> { uri };
        var current = uri;
        for (var hop = 0; ; hop++)
        {
            var target = await _guard.ValidateAsync(current, token).ConfigureAwait(false);

            using var handler = _handlerFactory(target.Address);
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("SeanceBot/1.0 (+https://github.com/seance)");

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            try
            {
                var code = (int)response.StatusCode;
                var isRedirect = code is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is not null;
                if (isRedirect && options.FollowRedirects)
                {
                    if (hop >= options.MaxRedirects) throw new SsrfBlockedException("Too many redirects.");
                    var next = new Uri(current, response.Headers.Location!);
                    if (options.SameHostRedirectsOnly &&
                        !string.Equals(next.IdnHost, current.IdnHost, StringComparison.OrdinalIgnoreCase))
                        throw new SsrfBlockedException("Redirect to a different host is not allowed.");
                    chain.Add(next);
                    current = next;
                    continue;
                }

                var (body, truncated) = await ReadCappedAsync(response, options.MaxBodyBytes, token).ConfigureAwait(false);
                // Headers collections stay readable after the response is disposed.
                return new FetchResult(response.StatusCode, response.Headers, response.Content.Headers, body, truncated, current, chain);
            }
            finally
            {
                response.Dispose();
            }
        }
    }

    private static async Task<(byte[] Body, bool Truncated)> ReadCappedAsync(HttpResponseMessage response, int cap, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) return (ms.ToArray(), false);
            var room = cap - (int)ms.Length;
            if (read > room)
            {
                ms.Write(buffer, 0, room);
                return (ms.ToArray(), true);
            }
            ms.Write(buffer, 0, read);
        }
    }

    private static HttpMessageHandler PinnedHandler(IPAddress address) => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        ConnectCallback = async (context, ct) =>
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };
}
