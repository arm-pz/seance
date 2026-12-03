using System.Net;
using System.Net.Sockets;

namespace Seance.Core.Security;

/// <summary>A URL that passed validation, with the address the connection must use.</summary>
public sealed record ValidatedTarget(Uri Uri, IPAddress Address);

public interface ISsrfGuard
{
    /// <summary>Validates the URL and resolves DNS. Throws <see cref="SsrfBlockedException"/> on any violation.</summary>
    Task<ValidatedTarget> ValidateAsync(Uri uri, CancellationToken ct);
}

public sealed class SsrfGuard(IDnsResolver resolver) : ISsrfGuard
{
    private static readonly string[] BlockedSuffixes = [".localhost", ".local", ".internal", ".localdomain", ".home.arpa"];

    public async Task<ValidatedTarget> ValidateAsync(Uri uri, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri) throw new SsrfBlockedException("URL must be absolute.");
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new SsrfBlockedException($"Scheme '{uri.Scheme}' is not allowed.");
        if (!string.IsNullOrEmpty(uri.UserInfo)) throw new SsrfBlockedException("Credentials in URL are not allowed.");
        if (uri.Port is not (80 or 443)) throw new SsrfBlockedException($"Port {uri.Port} is not allowed.");

        var host = uri.IdnHost;
        if (string.IsNullOrEmpty(host)) throw new SsrfBlockedException("Missing host.");
        if (IPAddress.TryParse(host.Trim('[', ']'), out _)) throw new SsrfBlockedException("IP-literal hosts are not allowed.");
        if (uri.HostNameType != UriHostNameType.Dns) throw new SsrfBlockedException("Host must be a DNS name.");

        var lower = host.TrimEnd('.').ToLowerInvariant();
        if (!lower.Contains('.') || lower == "localhost" || BlockedSuffixes.Any(lower.EndsWith))
            throw new SsrfBlockedException("Host name is not publicly routable.");

        IReadOnlyList<IPAddress> addresses;
        try { addresses = await resolver.ResolveAsync(lower, ct).ConfigureAwait(false); }
        catch (SocketException) { throw new SsrfBlockedException("Host did not resolve."); }

        if (addresses.Count == 0) throw new SsrfBlockedException("Host did not resolve.");
        // Every answer must be public; one private record is enough to refuse.
        foreach (var a in addresses)
            if (IpRanges.IsBlocked(a)) throw new SsrfBlockedException("Host resolves to a blocked address.");

        return new ValidatedTarget(uri, addresses[0]);
    }
}
