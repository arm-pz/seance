using System.Text.RegularExpressions;
using Seance.Core.Domain;

namespace Seance.Core.Catalog;

public static partial class Slugs
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex SlugRegex();

    public static bool IsValid(string? slug) => slug is not null && SlugRegex().IsMatch(slug);
}

/// <summary>One installable thing in the SkillSmith ecosystem (skill, mod, or a pr-graph part).</summary>
public sealed record CatalogEntry(
    string Slug,
    NodeType Type,
    string Title,
    string Description,
    string Category,
    string Url,
    string InstallCommand,
    ArtifactContract? Input,
    ArtifactContract? Output);

public sealed record WorkflowEntry(
    int Number,
    string Slug,
    string Title,
    string Url,
    /// <summary>Ordered steps; each step lists alternatives ("a or b").</summary>
    IReadOnlyList<IReadOnlyList<string>> Chain,
    /// <summary>Presentation-only nickname ("Bloom"). Comes from configuration, not from SkillSmith.</summary>
    string? Nickname)
{
    public string Display => Nickname is null ? $"Workflow {Number} · {Slug}" : $"Workflow {Number} · {Nickname} ({Slug})";
}

public sealed record SearchHit(string Slug, NodeType Type, string Title, string Description, string Url, string InstallCommand, double Score);

public sealed record CatalogSnapshot(
    CatalogStatus Status,
    DateTimeOffset FetchedAt,
    IReadOnlyList<CatalogEntry> Skills,
    IReadOnlyList<CatalogEntry> Mods,
    IReadOnlyList<WorkflowEntry> Workflows,
    CatalogEntry? PrGraph,
    IReadOnlyList<string> Warnings,
    DateTimeOffset? RetryAfter)
{
    public static CatalogSnapshot Empty(CatalogStatus status, DateTimeOffset now, IEnumerable<string> warnings, DateTimeOffset? retryAfter = null) =>
        new(status, now, [], [], [], null, warnings.ToList(), retryAfter);

    public bool IsEmpty => Skills.Count == 0 && Mods.Count == 0 && Workflows.Count == 0;

    public IEnumerable<CatalogEntry> AllEntries =>
        Skills.Concat(Mods).Concat(PrGraph is null ? [] : [PrGraph]);

    public CatalogEntry? Find(string slug) =>
        AllEntries.FirstOrDefault(e => string.Equals(e.Slug, slug, StringComparison.Ordinal));

    public WorkflowEntry? FindWorkflow(string slug) =>
        Workflows.FirstOrDefault(w => string.Equals(w.Slug, slug, StringComparison.Ordinal));
}

public sealed class CatalogOptions
{
    public string SiteBaseUrl { get; set; } = "https://skillsmith.tech/";
    public string SkillsRepo { get; set; } = "arm-pz/caffeinity-skills";
    public string PrGraphRepo { get; set; } = "arm-pz/pr-graph";
    public string Marketplace { get; set; } = "arm-pz/caffeinity-skills";
    public TimeSpan FreshTtl { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan StaleTtl { get; set; } = TimeSpan.FromHours(1);
    public TimeSpan SkillMarkdownTtl { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>Display-only nicknames keyed by workflow slug. Not read from SkillSmith.</summary>
    public Dictionary<string, string> BrewNicknames { get; set; } = new()
    {
        ["get-found"] = "Bloom",
        ["launch-safely"] = "Espresso",
    };
}

public sealed class CatalogUnavailableException(string message) : Exception(message);

/// <summary>Raised when an upstream returns 403/429; carries when we may retry.</summary>
public sealed class UpstreamRateLimitedException(string message, DateTimeOffset retryAfter) : Exception(message)
{
    public DateTimeOffset RetryAfter { get; } = retryAfter;
}

/// <summary>The only artifact contracts known up front: those documented by the pr-graph repository.</summary>
public static class PrGraphContracts
{
    public static readonly ArtifactContract ReviewReport = new("review-report.json", "application/json");
    public static readonly ArtifactContract FixReport = new("fix-report.json", "application/json");
    public const string ReviewerSlug = "consistent-code-review";
    public const string FixerSlug = "address-findings";
    public const string GateSlug = "merge-gate";
}
