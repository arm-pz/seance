using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Seance.Core.Bundle;
using Seance.Core.Catalog;
using Seance.Core.Domain;
using Seance.Core.Github;
using Seance.Core.Planning;

namespace Seance.Mcp;

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
}

/// <summary>The five Seance MCP tools. Thin wrappers over Seance.Core; every failure becomes a readable MCP error.</summary>
[McpServerToolType]
public sealed class SeanceTools(ISkillSmithCatalog catalog, IRepoAuditor auditor, IDynamicGraphPlanner planner, IKiroBundleCompiler compiler)
{
    private const int MaxReportFindings = 200;

    [McpServerTool(Name = "skillsmith_search", ReadOnly = true, Idempotent = true),
     Description("Live search across SkillSmith skills, workflows and mods (fetched from skillsmith.tech, cached for a few minutes). Returns slug, type, skillsmith.tech URL and install command per hit.")]
    public Task<string> Search([Description("Search words, for example 'seo crawl' or 'release gate'.")] string query, CancellationToken ct) =>
        Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(query) || query.Length > 100) throw new McpException("Provide a query of 1 to 100 characters.");
            var snap = await catalog.GetAsync(ct);
            if (snap.IsEmpty) throw new McpException("The SkillSmith catalogue is unavailable: " + string.Join(" ", snap.Warnings));
            var hits = await catalog.SearchAsync(query, ct);
            return Serialize(new { catalogStatus = snap.Status, warnings = snap.Warnings, hits });
        });

    [McpServerTool(Name = "skillsmith_get_skill", ReadOnly = true, Idempotent = true),
     Description("Fetches the live SKILL.md for a skill from the arm-pz/caffeinity-skills repository. Use this instead of remembered skill text.")]
    public Task<string> GetSkill([Description("Skill slug such as 'web-preflight' (lowercase letters, digits, hyphens).")] string slug, CancellationToken ct) =>
        Run(async () =>
        {
            if (!Slugs.IsValid(slug)) throw new McpException("Invalid slug. Use lowercase letters, digits and hyphens.");
            try { return await catalog.GetSkillMarkdownAsync(slug, ct); }
            catch (KeyNotFoundException e) { throw new McpException(e.Message); }
        });

    [McpServerTool(Name = "seance_repo_autopsy", ReadOnly = true, Idempotent = true),
     Description("Runs the read-only Seance autopsy on a PUBLIC GitHub repository: README, LICENSE, .kiro, SKILL.md frontmatter, web/SEO files, CI, open and stacked PRs (pr-graph eligibility), and committed secret-like file paths. Returns a vitality score (0-100) and Critical/Warning/Inconclusive/Pass findings.")]
    public Task<string> RepoAutopsy([Description("'owner/repo' or a https://github.com/owner/repo URL.")] string repoUrl, CancellationToken ct) =>
        Run(async () => Serialize(await auditor.AuditAsync(repoUrl, ct)));

    [McpServerTool(Name = "seance_plan_graph", ReadOnly = true, Idempotent = true),
     Description("Plans the pruned, topologically ordered SkillSmith DAG for an autopsy report: Bloom (discovery/SEO gaps), Espresso (live-site gaps) and pr-graph (stacked or many open PRs). Returns nodes with skillsmith.tech URLs, install commands and typed edge contracts (for example review-report.json then fix-report.json).")]
    public Task<string> PlanGraph([Description("The JSON report returned by seance_repo_autopsy.")] string autopsyReport, CancellationToken ct) =>
        Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(autopsyReport) || autopsyReport.Length > 256 * 1024) throw new McpException("autopsyReport must be the JSON report (max 256 KB).");
            AutopsyReport? report;
            try { report = JsonSerializer.Deserialize<AutopsyReport>(autopsyReport, Json.Options); }
            catch (JsonException) { throw new McpException("autopsyReport is not valid report JSON."); }
            if (report?.Findings is null || report.Findings.Count > MaxReportFindings) throw new McpException("The report has no findings array or too many findings.");
            if (report.Findings.Any(f => f.Signals is null || f.Signals.Count > 10 || f.Signals.Any(x => x is null || x.Length > 64)))
                throw new McpException("The report contains invalid signals.");
            var snap = await catalog.GetAsync(ct);
            if (snap.IsEmpty) throw new McpException("The SkillSmith catalogue is unavailable, so a graph cannot be planned now.");
            return Serialize(planner.Plan(report, snap));
        });

    [McpServerTool(Name = "seance_generate_kiro_bundle", ReadOnly = true, Idempotent = true),
     Description("Compiles selected graph nodes into a drop-in .kiro/ directory: settings/mcp.json, specs/seance-remediation/tasks.md (topologically ordered), steering/skillsmith-graph.md (live skillsmith.tech links, no SKILL.md copies) and hooks/seance-pre-ship.kiro.hook. Returns the files as JSON; write them into the project root.")]
    public Task<string> GenerateKiroBundle(
        [Description("Node slugs selected from seance_plan_graph, for example ['findable','publish-pipeline'].")] string[] graphNodes,
        [Description("Optional dependency edges as 'from>to' strings. If omitted, edges are inferred from the known chains.")] string[]? edges = null,
        [Description("Optional 'owner/repo' the bundle's hook should audit.")] string? target = null,
        [Description("Optional absolute path of the Seance checkout for mcp.json.")] string? seanceHome = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            if (graphNodes is null || graphNodes.Length == 0) throw new McpException("graphNodes must list at least one slug.");
            List<BundleEdge> be;
            if (edges is { Length: > 0 })
            {
                be = [];
                foreach (var e in edges)
                {
                    var parts = e.Split('>');
                    if (parts.Length != 2) throw new McpException($"Edge '{e}' must look like 'from>to'.");
                    be.Add(new BundleEdge(parts[0].Trim(), parts[1].Trim()));
                }
            }
            else be = DynamicGraphPlanner.InferEdges(graphNodes).Select(e => new BundleEdge(e.From, e.To)).ToList();

            var snap = await catalog.GetAsync(ct);
            try
            {
                var bundle = compiler.Compile(new BundleRequest(graphNodes, be, target, seanceHome), snap);
                return Serialize(new { files = bundle.Files, warnings = bundle.Warnings });
            }
            catch (InvalidBundleRequestException e) { throw new McpException(e.Message); }
        });

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json.Options);

    /// <summary>Converts domain exceptions to McpException so the model sees an actionable message instead of a generic failure.</summary>
    private static async Task<string> Run(Func<Task<string>> body)
    {
        try { return await body(); }
        catch (McpException) { throw; }
        catch (InvalidRepoInputException e) { throw new McpException(e.Message); }
        catch (RepoNotFoundException e) { throw new McpException(e.Message); }
        catch (UpstreamRateLimitedException e) { throw new McpException($"{e.Message} Retry after {e.RetryAfter:u}."); }
        catch (GraphCycleException e) { throw new McpException(e.Message); }
        catch (GitHubException e) { throw new McpException(e.Message); }
        catch (CatalogUnavailableException e) { throw new McpException(e.Message); }
    }
}
