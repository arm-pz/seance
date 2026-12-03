using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Seance.Core.Domain;

namespace Seance.Core.Catalog;

public interface ISkillSmithCatalog
{
    Task<CatalogSnapshot> GetAsync(CancellationToken ct);
    Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken ct);
    Task<string> GetSkillMarkdownAsync(string slug, CancellationToken ct);
}

public sealed class SkillSmithCatalog : ISkillSmithCatalog
{
    private const string CacheKey = "seance:catalog";
    private readonly IEnumerable<ICatalogSource> _sources;
    private readonly IMemoryCache _cache;
    private readonly IHttpClientFactory _http;
    private readonly CatalogOptions _o;
    private readonly TimeProvider _time;
    private readonly ILogger<SkillSmithCatalog> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _blockedUntil = DateTimeOffset.MinValue;

    public SkillSmithCatalog(IEnumerable<ICatalogSource> sources, IMemoryCache cache, IHttpClientFactory http,
        IOptions<CatalogOptions> options, TimeProvider time, ILogger<SkillSmithCatalog> log)
    {
        _sources = sources; _cache = cache; _http = http; _o = options.Value; _time = time; _log = log;
    }

    public async Task<CatalogSnapshot> GetAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(CacheKey, out CatalogSnapshot? cached) && cached is not null && IsFresh(cached, now))
            return cached;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            _cache.TryGetValue(CacheKey, out cached);
            if (cached is not null && IsFresh(cached, now)) return cached;

            if (now < _blockedUntil) return Stale(cached, now, "Upstream rate limit active.", _blockedUntil);

            var warnings = new List<string>();
            foreach (var source in _sources)
            {
                try
                {
                    var parts = await source.FetchAsync(ct).ConfigureAwait(false);
                    var snap = new CatalogSnapshot(CatalogStatus.Live, _time.GetUtcNow(), parts.Skills, parts.Mods, parts.Workflows,
                        parts.PrGraph, warnings.Concat(parts.Warnings).ToList(), null);
                    _cache.Set(CacheKey, snap, _o.StaleTtl);
                    return snap;
                }
                catch (UpstreamRateLimitedException e)
                {
                    _blockedUntil = e.RetryAfter;
                    warnings.Add($"{source.Name}: rate limited until {e.RetryAfter:u}.");
                    return Stale(cached, now, string.Join(" ", warnings), e.RetryAfter);
                }
                catch (Exception e) when (e is CatalogUnavailableException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !ct.IsCancellationRequested)
                {
                    _log.LogWarning("Catalog source {Source} failed: {Message}", source.Name, e.Message);
                    warnings.Add($"{source.Name}: {e.Message}");
                }
            }
            return Stale(cached, now, string.Join(" ", warnings), null);
        }
        finally { _gate.Release(); }
    }

    private bool IsFresh(CatalogSnapshot s, DateTimeOffset now) =>
        s.Status == CatalogStatus.Live && now - s.FetchedAt < _o.FreshTtl;

    private CatalogSnapshot Stale(CatalogSnapshot? last, DateTimeOffset now, string why, DateTimeOffset? retryAfter)
    {
        if (last is { IsEmpty: false })
            return last with { Status = CatalogStatus.Stale, Warnings = [.. last.Warnings.Where(w => !w.StartsWith("Serving")), $"Serving stale data. {why}"], RetryAfter = retryAfter };
        return CatalogSnapshot.Empty(CatalogStatus.Degraded, now, [why], retryAfter);
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken ct)
    {
        var snap = await GetAsync(ct).ConfigureAwait(false);
        var terms = (query ?? "").ToLowerInvariant().Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return [];

        var hits = new List<SearchHit>();
        foreach (var e in snap.AllEntries)
        {
            var score = Score(terms, e.Slug, e.Title, e.Description);
            if (score > 0) hits.Add(new SearchHit(e.Slug, e.Type, e.Title, e.Description, e.Url, e.InstallCommand, score));
        }
        foreach (var w in snap.Workflows)
        {
            var steps = string.Join(' ', w.Chain.SelectMany(s => s));
            var score = Score(terms, w.Slug, w.Title, steps);
            if (score > 0) hits.Add(new SearchHit(w.Slug, NodeType.Workflow, w.Title, $"{w.Display}: {string.Join(" -> ", w.Chain.Select(s => string.Join(" or ", s)))}",
                w.Url, "/plugin install caffeinity@caffeinity-skills", score));
        }
        return hits.OrderByDescending(h => h.Score).ThenBy(h => h.Slug, StringComparer.Ordinal).Take(20).ToList();
    }

    private static double Score(string[] terms, string slug, string title, string desc)
    {
        double total = 0;
        foreach (var t in terms)
        {
            var s = 0.0;
            if (slug.Equals(t, StringComparison.OrdinalIgnoreCase)) s += 10;
            else if (slug.Contains(t, StringComparison.OrdinalIgnoreCase)) s += 5;
            if (title.Contains(t, StringComparison.OrdinalIgnoreCase)) s += 2;
            if (desc.Contains(t, StringComparison.OrdinalIgnoreCase)) s += 1;
            if (s == 0) return 0; // every term must match somewhere
            total += s;
        }
        return total;
    }

    public async Task<string> GetSkillMarkdownAsync(string slug, CancellationToken ct)
    {
        if (!Slugs.IsValid(slug)) throw new ArgumentException("Invalid skill slug.", nameof(slug));
        var key = $"seance:skillmd:{slug}";
        if (_cache.TryGetValue(key, out string? hit) && hit is not null) return hit;

        var raw = _http.CreateClient(Clients.GitHubRaw);
        string[] paths =
        [
            $"{_o.SkillsRepo}/HEAD/plugins/caffeinity/skills/{slug}/SKILL.md",
            $"{_o.SkillsRepo}/HEAD/plugins/{slug}/skills/{slug}/SKILL.md",
            $"{_o.SkillsRepo}/HEAD/mods/{slug}/skills/{slug}/SKILL.md",
            $"arm-pz/{slug}/HEAD/SKILL.md",
        ];
        foreach (var p in paths)
        {
            using var resp = await raw.GetAsync(p, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound) continue;
            SkillSmithSiteSource.ThrowIfLimited(resp, _time);
            if (!resp.IsSuccessStatusCode) continue;
            var text = await ReadCappedAsync(resp, 512 * 1024, ct).ConfigureAwait(false);
            _cache.Set(key, text, _o.SkillMarkdownTtl);
            return text;
        }
        throw new KeyNotFoundException($"No SKILL.md found for '{slug}'.");
    }

    private static async Task<string> ReadCappedAsync(HttpResponseMessage r, int cap, CancellationToken ct)
    {
        await using var s = await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > cap) { ms.Write(buf, 0, (int)(cap - ms.Length)); break; }
            ms.Write(buf, 0, n);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }
}
