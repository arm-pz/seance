using System.Net;

namespace Seance.Core.Catalog;

/// <summary>Named HttpClient identifiers for fixed upstream hosts.</summary>
public static class Clients
{
    public const string Site = "seance-skillsmith";
    public const string GitHubApi = "seance-github-api";
    public const string GitHubRaw = "seance-github-raw";
}

/// <summary>Refuses any request whose host is not on the allow-list (defence against redirects or bad config).</summary>
public sealed class HostAllowListHandler(params string[] hosts) : DelegatingHandler
{
    private readonly HashSet<string> _hosts = new(hosts, StringComparer.OrdinalIgnoreCase);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is null || request.RequestUri.Scheme != Uri.UriSchemeHttps || !_hosts.Contains(request.RequestUri.Host))
            throw new HttpRequestException($"Host not allowed: {request.RequestUri?.Host}");
        return base.SendAsync(request, ct);
    }
}

public static class RateLimitHelper
{
    /// <summary>Returns the time we may retry if the response is a rate-limit signal; otherwise null.</summary>
    public static DateTimeOffset? RetryAfter(HttpResponseMessage r, DateTimeOffset now)
    {
        var code = (int)r.StatusCode;
        var limited = code == 429 || (code == 403 && r.Headers.TryGetValues("X-RateLimit-Remaining", out var rem) && rem.FirstOrDefault() == "0");
        if (!limited) return null;
        if (r.Headers.RetryAfter is { } ra)
        {
            if (ra.Delta is { } d) return now + d;
            if (ra.Date is { } dt) return dt;
        }
        if (r.Headers.TryGetValues("X-RateLimit-Reset", out var reset) &&
            long.TryParse(reset.FirstOrDefault(), out var epoch))
            return DateTimeOffset.FromUnixTimeSeconds(epoch);
        return now + TimeSpan.FromMinutes(1);
    }
}
