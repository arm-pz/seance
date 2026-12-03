using Seance.Core.Catalog;
using Seance.Core.Domain;
using Seance.Core.Planning;
using Seance.Tests.Fakes;

namespace Seance.Tests.Planning;

public class PlannerTests
{
    private static readonly DynamicGraphPlanner P = new();
    private static AutopsyReport R(params Finding[] f) => TestData.Report(f);
    private static Finding W(string id, string signal) => TestData.Finding(id, Severity.Warning, signal);

    private static readonly string[] Bloom = ["findable", "publish-pipeline", "upstream-check", "get-indexed"];
    private static readonly string[] Espresso = ["web-preflight", "pre-ship-security-red-team", "pre-ship-performance-audit", "release-gate-chair"];

    [Fact]
    public void Discovery_gap_yields_bloom_chain_in_order()
    {
        var g = P.Plan(R(W("lic", "discovery.missing-license")), TestData.Snapshot());
        Assert.Equal(Bloom, g.Nodes.Select(n => n.Slug).ToArray());
        Assert.Equal(Bloom, g.TopologicalOrder.ToArray());
        Assert.Equal(3, g.Edges.Count);
        Assert.All(g.Nodes, n => Assert.Contains("lic", n.Reasons));
        Assert.Equal("https://skillsmith.tech/findable/", g.Nodes[0].SkillsmithUrl);
    }

    [Fact]
    public void Seo_gap_also_triggers_bloom()
    {
        var g = P.Plan(R(W("robots", "seo.no-robots")), TestData.Snapshot());
        Assert.Equal(Bloom, g.TopologicalOrder.ToArray());
    }

    [Fact]
    public void Web_gap_yields_espresso_chain()
    {
        var g = P.Plan(R(W("h", "web.missing-headers")), TestData.Snapshot());
        Assert.Equal(Espresso, g.TopologicalOrder.ToArray());
        Assert.DoesNotContain(g.Nodes, n => Bloom.Contains(n.Slug));
    }

    [Fact]
    public void Stacked_prs_yield_pr_graph_with_typed_edges()
    {
        var g = P.Plan(R(W("s", "pr.stacked")), TestData.Snapshot());
        Assert.Equal(["consistent-code-review", "address-findings", "merge-gate"], g.TopologicalOrder.ToArray());
        Assert.Equal("review-report.json", g.Edges[0].Contract!.Name);
        Assert.Equal("fix-report.json", g.Edges[1].Contract!.Name);
        Assert.False(g.Edges[0].Contract!.Inferred);
        Assert.Contains("pr-reviewer", g.Nodes[0].Title);
        Assert.Equal("review-report.json", g.Nodes[1].Input!.Name);
        Assert.Equal("fix-report.json", g.Nodes[2].Input!.Name);
    }

    [Fact]
    public void All_pass_gives_empty_pruned_graph()
    {
        var g = P.Plan(R(TestData.Finding("ok", Severity.Pass), TestData.Finding("hm", Severity.Inconclusive)), TestData.Snapshot());
        Assert.Empty(g.Nodes); Assert.Empty(g.Edges); Assert.Empty(g.TopologicalOrder);
    }

    [Fact]
    public void Combined_reports_merge_and_are_deterministic()
    {
        var repo = R(W("lic", "discovery.missing-license"), W("s", "pr.stacked"));
        var url = new AutopsyReport("example.com", TargetKind.Url, 80, [W("h", "web.missing-headers")], DateTimeOffset.UnixEpoch, CatalogStatus.Live);
        var a = P.Plan([repo, url], TestData.Snapshot());
        var b = P.Plan([repo, url], TestData.Snapshot());
        Assert.Equal(11, a.Nodes.Count);
        Assert.Equal(a.TopologicalOrder, b.TopologicalOrder);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(a), System.Text.Json.JsonSerializer.Serialize(b));
    }

    [Fact]
    public void Missing_catalogue_slug_is_omitted_with_warning_and_bridged()
    {
        var snap = TestData.Snapshot(TestData.AllSlugs.Where(s => s != "publish-pipeline"));
        var g = P.Plan(R(W("lic", "discovery.missing-license")), snap);
        Assert.Equal(["findable", "upstream-check", "get-indexed"], g.TopologicalOrder.ToArray());
        Assert.Contains(g.Warnings, w => w.Contains("publish-pipeline"));
        var bridged = g.Edges.Single(e => e.From == "findable" && e.To == "upstream-check");
        Assert.True(bridged.Contract!.Inferred);
        Assert.NotNull(GraphValidator.Validate(g));
    }

    [Fact]
    public void Unmapped_findings_are_called_out_not_silently_dropped()
    {
        var g = P.Plan(R(TestData.Finding("sec", Severity.Critical, "secrets.committed-path")), TestData.Snapshot());
        Assert.Empty(g.Nodes);
        Assert.Contains(g.Warnings, w => w.Contains("secrets.committed-path"));
    }

    [Fact]
    public void Empty_catalogue_degrades_without_throwing()
    {
        var g = P.Plan(R(W("lic", "discovery.missing-license")), CatalogSnapshot.Empty(CatalogStatus.Degraded, DateTimeOffset.UnixEpoch, ["down"]));
        Assert.Empty(g.Nodes);
        Assert.Equal(CatalogStatus.Degraded, g.CatalogStatus);
        Assert.NotEmpty(g.Warnings);
    }

    [Fact]
    public void Brew_label_comes_from_live_workflow_with_nickname_and_drift_is_flagged()
    {
        var wf = new WorkflowEntry(2, "get-found", "Get found", "https://skillsmith.tech/workflows/get-found/",
            [["findable"], ["publish-pipeline"], ["get-indexed"]], "Bloom");
        var g = P.Plan(R(W("lic", "discovery.missing-license")), TestData.Snapshot(workflows: [wf]));
        Assert.Equal("Workflow 2 · Bloom (get-found)", g.Nodes[0].Brew);
        Assert.Contains(g.Warnings, w => w.Contains("Live Workflow 2"));
    }

    [Fact]
    public void Stale_status_is_carried_through()
    {
        var g = P.Plan(R(W("lic", "discovery.missing-license")), TestData.Snapshot(status: CatalogStatus.Stale));
        Assert.Equal(CatalogStatus.Stale, g.CatalogStatus);
    }

    [Fact]
    public void Validator_detects_cycles_self_loops_unknown_nodes_and_orders_deterministically()
    {
        Assert.Throws<GraphCycleException>(() => GraphValidator.TopologicalOrder(["a", "b", "c"], [("a", "b"), ("b", "c"), ("c", "a")]));
        Assert.Throws<GraphCycleException>(() => GraphValidator.TopologicalOrder(["a"], [("a", "a")]));
        Assert.Throws<ArgumentException>(() => GraphValidator.TopologicalOrder(["a"], [("a", "z")]));
        Assert.Throws<ArgumentException>(() => GraphValidator.TopologicalOrder(["a", "a"], []));
        // diamond: a -> b, a -> c, b -> d, c -> d; ties follow input order
        Assert.Equal(["a", "b", "c", "d"], GraphValidator.TopologicalOrder(["a", "b", "c", "d"], [("a", "b"), ("a", "c"), ("b", "d"), ("c", "d")]).ToArray());
        Assert.Equal(["x", "a"], GraphValidator.TopologicalOrder(["a", "x"], [("x", "a")]).ToArray());
    }
}
