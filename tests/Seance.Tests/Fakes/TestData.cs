using Seance.Core.Catalog;
using Seance.Core.Domain;
using Seance.Core.Github;

namespace Seance.Tests.Fakes;

public static class TestData
{
    public static readonly string[] AllSlugs =
    [
        "findable", "publish-pipeline", "upstream-check", "get-indexed",
        "web-preflight", "pre-ship-security-red-team", "pre-ship-performance-audit", "release-gate-chair",
        "consistent-code-review", "address-findings", "unrelated-skill",
    ];

    public static CatalogSnapshot Snapshot(IEnumerable<string>? slugs = null, Action<List<CatalogEntry>>? tweak = null,
        IReadOnlyList<WorkflowEntry>? workflows = null, CatalogStatus status = CatalogStatus.Live)
    {
        var o = new CatalogOptions();
        var skills = new List<CatalogEntry>();
        foreach (var s in slugs ?? AllSlugs)
        {
            var type = s is PrGraphContracts.ReviewerSlug or PrGraphContracts.FixerSlug ? NodeType.PrGraph : NodeType.Skill;
            ArtifactContract? input = s == PrGraphContracts.FixerSlug ? PrGraphContracts.ReviewReport : null;
            ArtifactContract output = s switch
            {
                PrGraphContracts.ReviewerSlug => PrGraphContracts.ReviewReport,
                PrGraphContracts.FixerSlug => PrGraphContracts.FixReport,
                _ => new($"{s}-report", "text/markdown", true),
            };
            skills.Add(new CatalogEntry(s, type, s, $"Synthetic {s}", "Test", $"https://skillsmith.tech/{s}/", $"npx skills add arm-pz/{s}", input, output));
        }
        tweak?.Invoke(skills);
        var gate = new CatalogEntry(PrGraphContracts.GateSlug, NodeType.PrGraph, "PR Graph merge gate", "Synthetic gate", "PR Graph",
            "https://skillsmith.tech/pr-graph/", "git clone https://github.com/arm-pz/pr-graph.git", PrGraphContracts.FixReport, new("merge-decision", "application/json", true));
        return new CatalogSnapshot(status, DateTimeOffset.Parse("2026-12-02T12:00:00Z"), skills, [], workflows ?? [], gate, [], null);
    }

    public static Finding Finding(string id, Severity sev, params string[] signals) =>
        new(id, "Test", sev, id, "", null, signals);

    public static AutopsyReport Report(params Finding[] f) =>
        new("owner/repo", TargetKind.Repo, 50, f, DateTimeOffset.Parse("2026-12-02T12:00:00Z"), CatalogStatus.Live);
}

public sealed class FakeCatalog(CatalogSnapshot snap) : ISkillSmithCatalog
{
    public Task<CatalogSnapshot> GetAsync(CancellationToken ct) => Task.FromResult(snap);
    public Task<IReadOnlyList<SearchHit>> SearchAsync(string q, CancellationToken ct) => Task.FromResult<IReadOnlyList<SearchHit>>([]);
    public Task<string> GetSkillMarkdownAsync(string slug, CancellationToken ct) => Task.FromResult("");
}

public sealed class FakeGitHub : IGitHubClient
{
    public RepoInfo Info = new("owner/repo", "main", false, false, null);
    public List<string> Paths = [];
    public Dictionary<string, string> Files = new();
    public List<PullInfo> Pulls = [];
    public bool Truncated;
    public Exception? Throw;

    public Task<RepoInfo> GetRepoAsync(RepoRef repo, CancellationToken ct) => Throw is null ? Task.FromResult(Info) : Task.FromException<RepoInfo>(Throw);
    public Task<TreeListing> GetTreeAsync(RepoRef repo, string branch, CancellationToken ct) => Task.FromResult(new TreeListing(Paths, Truncated));
    public Task<IReadOnlyList<PullInfo>> GetOpenPullsAsync(RepoRef repo, CancellationToken ct) => Task.FromResult<IReadOnlyList<PullInfo>>(Pulls);
    public Task<string?> GetFileTextAsync(RepoRef repo, string branch, string path, CancellationToken ct) =>
        Task.FromResult(Files.TryGetValue(path, out var t) ? t : null);
}
