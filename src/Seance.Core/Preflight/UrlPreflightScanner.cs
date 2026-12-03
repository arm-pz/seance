using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Seance.Core.Catalog;
using Seance.Core.Domain;
using Seance.Core.Github;
using Seance.Core.Security;
using Seance.Core.Verification;

namespace Seance.Core.Preflight;

public interface IUrlPreflightScanner
{
    Task<AutopsyReport> ScanAsync(VerifiedDomain domain, CancellationToken ct);
}

/// <summary>Fetch helper scoped to one verified domain. Every request goes through SafeHttpFetcher and stays on the same host.</summary>
public sealed class PreflightContext(VerifiedDomain domain, ISafeHttpFetcher fetcher)
{
    private readonly Dictionary<string, Task<FetchResult?>> _cache = new();
    public string Domain => domain.Domain;

    public Task<FetchResult?> GetAsync(string scheme, string path, bool follow, CancellationToken ct)
    {
        var key = $"{scheme}|{path}|{follow}";
        lock (_cache)
        {
            if (!_cache.TryGetValue(key, out var t)) _cache[key] = t = Fetch(scheme, path, follow, ct);
            return t;
        }
    }

    private async Task<FetchResult?> Fetch(string scheme, string path, bool follow, CancellationToken ct)
    {
        try
        {
            return await fetcher.GetAsync(new Uri($"{scheme}://{Domain}{path}"),
                new SafeFetchOptions { SameHostRedirectsOnly = true, FollowRedirects = follow }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SsrfBlockedException or HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}

public interface IPreflightCheck
{
    string Name { get; }
    Task<IReadOnlyList<Finding>> RunAsync(PreflightContext ctx, CancellationToken ct);
}

public sealed class HttpsRedirectCheck : IPreflightCheck
{
    public string Name => "https-redirect";
    public async Task<IReadOnlyList<Finding>> RunAsync(PreflightContext ctx, CancellationToken ct)
    {
        const string cat = "Transport";
        var r = await ctx.GetAsync("http", "/", follow: false, ct).ConfigureAwait(false);
        if (r is null) return [F.Inconclusive("web.https-redirect", cat, "HTTP to HTTPS redirect not verified", "Port 80 did not answer, so the redirect could not be tested.")];
        var code = (int)r.StatusCode;
        var loc = r.Headers.Location;
        if (code is 301 or 302 or 303 or 307 or 308 && loc is not null)
        {
            var abs = new Uri(new Uri($"http://{ctx.Domain}/"), loc);
            if (abs.Scheme == Uri.UriSchemeHttps && abs.Host.Equals(ctx.Domain, StringComparison.OrdinalIgnoreCase))
                return [F.Pass("web.https-redirect", cat, "HTTP redirects to HTTPS", $"HTTP {code}")];
        }
        return [F.Warn("web.https-redirect", cat, "HTTP does not redirect to HTTPS", $"http:// answered with status {code} and no HTTPS redirect.", "web.no-https-redirect", $"HTTP {code}")];
    }
}

public sealed class SecurityHeadersCheck : IPreflightCheck
{
    public string Name => "security-headers";
    public async Task<IReadOnlyList<Finding>> RunAsync(PreflightContext ctx, CancellationToken ct)
    {
        const string cat = "Security headers";
        var r = await ctx.GetAsync("https", "/", follow: true, ct).ConfigureAwait(false);
        if (r is null) return [F.Inconclusive("web.headers", cat, "Site not reachable over HTTPS", "https:// did not answer within the time limit; headers were not checked.")];

        bool Has(string h) => r.Headers.Contains(h) || (r.ContentHeaders?.Contains(h) ?? false);
        string? Val(string h) => r.Headers.TryGetValues(h, out var v) ? string.Join(",", v) : null;
        var missing = new List<string>();
        if (!Has("Strict-Transport-Security")) missing.Add("Strict-Transport-Security");
        var csp = Val("Content-Security-Policy");
        if (csp is null) missing.Add("Content-Security-Policy");
        if (!string.Equals(Val("X-Content-Type-Options")?.Trim(), "nosniff", StringComparison.OrdinalIgnoreCase)) missing.Add("X-Content-Type-Options: nosniff");
        if (!Has("X-Frame-Options") && !(csp?.Contains("frame-ancestors", StringComparison.OrdinalIgnoreCase) ?? false)) missing.Add("X-Frame-Options or CSP frame-ancestors");
        if (!Has("Referrer-Policy")) missing.Add("Referrer-Policy");

        return missing.Count == 0
            ? [F.Pass("web.headers", cat, "Security headers present", "HSTS, CSP, nosniff, framing and referrer policy are set.")]
            : [F.Warn("web.headers", cat, "Security headers missing", "Missing: " + string.Join(", ", missing) + ".", "web.missing-headers", string.Join("; ", missing))];
    }
}

/// <summary>Probes /.env and /.git/HEAD. A 200 only counts when the body looks like the real file and differs from the site's own pages.</summary>
public sealed partial class SensitivePathsCheck : IPreflightCheck
{
    public string Name => "sensitive-paths";
    private const string Control = "/.seance-nonexistent-probe";

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\s*=", RegexOptions.Multiline)]
    private static partial Regex EnvLine();
    [GeneratedRegex(@"^(ref:\s*refs/|[0-9a-f]{40}\s*$)")]
    private static partial Regex GitHead();

    public async Task<IReadOnlyList<Finding>> RunAsync(PreflightContext ctx, CancellationToken ct)
    {
        const string cat = "Exposed files";
        var home = await ctx.GetAsync("https", "/", follow: true, ct).ConfigureAwait(false);
        var control = await ctx.GetAsync("https", Control, follow: true, ct).ConfigureAwait(false);
        var list = new List<Finding>();
        list.Add(await Probe(ctx, "/.env", "web.exposed-env", "/.env file", Looks_Env, home, control, cat, ct).ConfigureAwait(false));
        list.Add(await Probe(ctx, "/.git/HEAD", "web.exposed-git", "/.git directory", Looks_Git, home, control, cat, ct).ConfigureAwait(false));
        return list;
    }

    private static bool Looks_Env(string body) => !body.TrimStart().StartsWith('<') && EnvLine().IsMatch(body);
    private static bool Looks_Git(string body) => !body.TrimStart().StartsWith('<') && GitHead().IsMatch(body.TrimStart());

    private static async Task<Finding> Probe(PreflightContext ctx, string path, string signal, string label, Func<string, bool> signature,
        FetchResult? home, FetchResult? control, string cat, CancellationToken ct)
    {
        var r = await ctx.GetAsync("https", path, follow: true, ct).ConfigureAwait(false);
        var id = "web.probe" + path;
        if (r is null) return F.Inconclusive(id, cat, $"{label} not verified", "The request failed or timed out, so this check did not run.");
        var code = (int)r.StatusCode;

        if (code == 200)
        {
            var body = r.BodyText;
            var sameAsShell = (home is not null && home.Body.AsSpan().SequenceEqual(r.Body)) || body.TrimStart().StartsWith('<');
            if (!sameAsShell && signature(body))
                return F.Crit(id, cat, $"{label} is publicly readable",
                    "The response matches the file's format. Rotate any secret it holds and block the path at the server.", signal, $"HTTP 200 at {path} (content not shown)");
            return F.Pass(id, cat, $"{label} not exposed", "HTTP 200, but the body is not that file (catch-all routing).");
        }
        if (code is 401 or 403 && control is not null && (int)control.StatusCode == code)
            return F.Inconclusive(id, cat, $"{label} not verified", $"Every unknown path returns {code}, so this answer says nothing about {path}.");
        if (code is 404 or 410 or 401 or 403 or 301 or 302 or 307 or 308) return F.Pass(id, cat, $"{label} not exposed", $"HTTP {code}");
        return F.Inconclusive(id, cat, $"{label} not verified", $"Unexpected status {code}.");
    }
}

public sealed class RobotsSitemapCheck : IPreflightCheck
{
    public string Name => "robots-sitemap";
    public async Task<IReadOnlyList<Finding>> RunAsync(PreflightContext ctx, CancellationToken ct)
    {
        const string cat = "Discovery";
        var list = new List<Finding>();

        var robots = await ctx.GetAsync("https", "/robots.txt", follow: true, ct).ConfigureAwait(false);
        if (robots is null) list.Add(F.Inconclusive("web.robots", cat, "robots.txt not verified", "The request failed."));
        else
        {
            var t = robots.BodyText;
            var ok = (int)robots.StatusCode == 200 && Regex.IsMatch(t, @"^\s*(user-agent|disallow|allow|sitemap)\s*:", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            list.Add(ok ? F.Pass("web.robots", cat, "robots.txt present", "")
                : F.Warn("web.robots", cat, "No valid robots.txt", $"/robots.txt returned HTTP {(int)robots.StatusCode} without robots directives.", "web.no-robots"));
        }

        var sm = await ctx.GetAsync("https", "/sitemap.xml", follow: true, ct).ConfigureAwait(false);
        if (sm is null) list.Add(F.Inconclusive("web.sitemap", cat, "sitemap.xml not verified", "The request failed."));
        else
        {
            var t = sm.BodyText;
            var ok = (int)sm.StatusCode == 200 && (t.Contains("<urlset", StringComparison.OrdinalIgnoreCase) || t.Contains("<sitemapindex", StringComparison.OrdinalIgnoreCase));
            list.Add(ok ? F.Pass("web.sitemap", cat, "sitemap.xml present", "")
                : F.Warn("web.sitemap", cat, "No valid sitemap.xml", $"/sitemap.xml returned HTTP {(int)sm.StatusCode} without a sitemap.", "web.no-sitemap"));
        }
        return list;
    }
}

public sealed class UrlPreflightScanner(ISafeHttpFetcher fetcher, IEnumerable<IPreflightCheck> checks, ISkillSmithCatalog catalog,
    TimeProvider time, ILogger<UrlPreflightScanner> log) : IUrlPreflightScanner
{
    public async Task<AutopsyReport> ScanAsync(VerifiedDomain domain, CancellationToken ct)
    {
        var ctx = new PreflightContext(domain, fetcher);
        var results = await Task.WhenAll(checks.Select(async c =>
        {
            try { return await c.RunAsync(ctx, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Preflight check {Check} failed", c.Name);
                return (IReadOnlyList<Finding>)[F.Inconclusive($"check-failed.{c.Name}", "Internal", $"Check '{c.Name}' could not run", "Not counted as a pass.")];
            }
        })).ConfigureAwait(false);

        var findings = results.SelectMany(r => r).OrderBy(f => f.Severity).ThenBy(f => f.Category, StringComparer.Ordinal).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
        var status = CatalogStatus.Degraded;
        try { status = (await catalog.GetAsync(ct).ConfigureAwait(false)).Status; } catch (Exception e) when (e is not OperationCanceledException) { }
        return new AutopsyReport(domain.Domain, TargetKind.Url, ScoreWeights.Default.Score(findings), findings, time.GetUtcNow(), status);
    }
}
