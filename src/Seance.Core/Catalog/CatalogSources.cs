using System.Text.Json;
using Microsoft.Extensions.Options;
using Seance.Core.Domain;

namespace Seance.Core.Catalog;

public sealed record CatalogParts(
    IReadOnlyList<CatalogEntry> Skills,
    IReadOnlyList<CatalogEntry> Mods,
    IReadOnlyList<WorkflowEntry> Workflows,
    CatalogEntry? PrGraph,
    IReadOnlyList<string> Warnings);

public interface ICatalogSource
{
    string Name { get; }
    Task<CatalogParts> FetchAsync(CancellationToken ct);
}

internal static class EntryFactory
{
    public static string SkillInstall(string slug) => $"npx skills add arm-pz/{slug}";

    /// <summary>The exact form the skillsmith.tech mods page shows.</summary>
    public static string ModInstall(string slug, string marketplace) =>
        $"/plugin install {slug} --marketplace {marketplace}";

    public static CatalogEntry Skill(CatalogOptions o, string slug, string desc, string category)
    {
        var url = $"{o.SiteBaseUrl.TrimEnd('/')}/{slug}/";
        var type = NodeType.Skill;
        ArtifactContract? input = null;
        ArtifactContract? output = new($"{slug}-report", "text/markdown", Inferred: true);

        if (slug == PrGraphContracts.ReviewerSlug) { type = NodeType.PrGraph; output = PrGraphContracts.ReviewReport; }
        else if (slug == PrGraphContracts.FixerSlug) { type = NodeType.PrGraph; input = PrGraphContracts.ReviewReport; output = PrGraphContracts.FixReport; }

        return new CatalogEntry(slug, type, Humanize(slug), desc, category, url, SkillInstall(slug), input, output);
    }

    public static CatalogEntry Mod(CatalogOptions o, string slug, string desc, string category, string marketplace) =>
        new(slug, NodeType.Mod, Humanize(slug), desc, category, $"{o.SiteBaseUrl.TrimEnd('/')}/{slug}/",
            ModInstall(slug, marketplace), null, null);

    public static CatalogEntry Gate(CatalogOptions o, string description) =>
        new(PrGraphContracts.GateSlug, NodeType.PrGraph, "PR Graph merge gate", description, "PR Graph",
            $"{o.SiteBaseUrl.TrimEnd('/')}/pr-graph/",
            $"git clone https://github.com/{o.PrGraphRepo}.git\npython pr-graph/tools/pr-graph/install.py /path/to/target",
            PrGraphContracts.FixReport, new("merge-decision", "application/json", Inferred: true));

    public static string Humanize(string slug) =>
        string.Join(' ', slug.Split('-').Select((w, i) => i == 0 && w.Length > 0 ? char.ToUpperInvariant(w[0]) + w[1..] : w));
}

/// <summary>Primary source: skillsmith.tech llms.txt (skills, workflows), the /mods/ page, and pr-graph repo metadata.</summary>
public sealed class SkillSmithSiteSource(IHttpClientFactory http, IOptions<CatalogOptions> options, TimeProvider time) : ICatalogSource
{
    public string Name => "skillsmith.tech";

    public async Task<CatalogParts> FetchAsync(CancellationToken ct)
    {
        var o = options.Value;
        var warnings = new List<string>();
        var site = http.CreateClient(Clients.Site);
        var llms = await GetTextAsync(site, "llms.txt", ct).ConfigureAwait(false);
        var host = new Uri(o.SiteBaseUrl).Host;
        var parsed = LlmsTxtParser.Parse(llms, host);
        if (parsed.Skills.Count == 0) throw new CatalogUnavailableException("llms.txt contained no recognisable skills.");

        var mods_ = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var modsHtml = await GetTextAsync(site, "mods/", ct).ConfigureAwait(false);
            foreach (var kv in ModsPageParser.ParseMods(modsHtml)) mods_[kv.Key] = kv.Value;
        }
        catch (UpstreamRateLimitedException) { throw; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            warnings.Add("Could not read the mods page; mods are not listed.");
        }

        var skills = new List<CatalogEntry>();
        var mods = new List<CatalogEntry>();
        foreach (var (slug, desc, cat) in parsed.Skills)
        {
            if (mods_.TryGetValue(slug, out var marketplace)) mods.Add(EntryFactory.Mod(o, slug, desc, cat, marketplace));
            else skills.Add(EntryFactory.Skill(o, slug, desc, cat));
        }

        var workflows = parsed.Workflows
            .Select(w => new WorkflowEntry(w.Number, w.Slug, w.Title, $"{o.SiteBaseUrl.TrimEnd('/')}/workflows/{w.Slug}/", w.Chain,
                o.BrewNicknames.GetValueOrDefault(w.Slug)))
            .OrderBy(w => w.Number).ToList();

        var prGraph = await FetchPrGraphAsync(o, warnings, ct).ConfigureAwait(false);
        return new CatalogParts(skills, mods, workflows, prGraph, warnings);
    }

    private async Task<CatalogEntry> FetchPrGraphAsync(CatalogOptions o, List<string> warnings, CancellationToken ct)
    {
        var description = "GitHub pull request workflow: review, fix, fresh re-review, then a Python merge gate.";
        try
        {
            var gh = http.CreateClient(Clients.GitHubApi);
            using var resp = await gh.GetAsync($"repos/{o.PrGraphRepo}", ct).ConfigureAwait(false);
            ThrowIfLimited(resp, time);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String)
                    description = d.GetString()!;
            }
            else warnings.Add($"pr-graph metadata unavailable (HTTP {(int)resp.StatusCode}).");
        }
        catch (UpstreamRateLimitedException) { warnings.Add("pr-graph metadata skipped (GitHub rate limit)."); }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            warnings.Add("pr-graph metadata unavailable.");
        }
        return EntryFactory.Gate(o, description);
    }

    internal static void ThrowIfLimited(HttpResponseMessage r, TimeProvider time)
    {
        if (RateLimitHelper.RetryAfter(r, time.GetUtcNow()) is { } at)
            throw new UpstreamRateLimitedException($"Rate limited by {r.RequestMessage?.RequestUri?.Host}", at);
    }

    private async Task<string> GetTextAsync(HttpClient c, string path, CancellationToken ct)
    {
        using var resp = await c.GetAsync(path, ct).ConfigureAwait(false);
        ThrowIfLimited(resp, time);
        if (!resp.IsSuccessStatusCode) throw new CatalogUnavailableException($"{path} returned HTTP {(int)resp.StatusCode}.");
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Fallback source: the GitHub tree of arm-pz/caffeinity-skills plus plugins/caffeinity/agents.json. Names only, no descriptions.</summary>
public sealed class GitHubTreeSource(IHttpClientFactory http, IOptions<CatalogOptions> options, TimeProvider time) : ICatalogSource
{
    public string Name => "github tree";

    public async Task<CatalogParts> FetchAsync(CancellationToken ct)
    {
        var o = options.Value;
        var gh = http.CreateClient(Clients.GitHubApi);
        using var resp = await gh.GetAsync($"repos/{o.SkillsRepo}/git/trees/HEAD?recursive=1", ct).ConfigureAwait(false);
        SkillSmithSiteSource.ThrowIfLimited(resp, time);
        if (!resp.IsSuccessStatusCode) throw new CatalogUnavailableException($"GitHub tree returned HTTP {(int)resp.StatusCode}.");

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        var slugs = new SortedSet<string>(StringComparer.Ordinal);
        const string prefix = "plugins/caffeinity/skills/";
        if (doc.RootElement.TryGetProperty("tree", out var tree))
            foreach (var item in tree.EnumerateArray())
            {
                var path = item.TryGetProperty("path", out var p) ? p.GetString() : null;
                if (path is null || !path.StartsWith(prefix, StringComparison.Ordinal) || !path.EndsWith("/SKILL.md", StringComparison.Ordinal)) continue;
                var slug = path[prefix.Length..^"/SKILL.md".Length];
                if (Slugs.IsValid(slug)) slugs.Add(slug);
            }
        if (slugs.Count == 0) throw new CatalogUnavailableException("GitHub tree contained no skills.");

        var skills = slugs.Where(s => !s.EndsWith("-mod", StringComparison.Ordinal))
            .Select(s => EntryFactory.Skill(o, s, "", "GitHub tree")).ToList();
        var warnings = new List<string> { "Using the GitHub fallback: descriptions, mods and workflow chains are unavailable." };
        return new CatalogParts(skills, [], [], EntryFactory.Gate(o, "PR Graph: review, fix and merge gate for pull requests."), warnings);
    }
}
