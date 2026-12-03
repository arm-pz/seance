using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol;
using Seance.Core.Bundle;
using Seance.Core.Catalog;
using Seance.Core.Github;
using Seance.Core.Planning;
using Seance.Mcp;
using Seance.Tests.Fakes;

namespace Seance.Tests.Mcp;

public class McpToolTests
{
    private static SeanceTools Tools(FakeGitHub? gh = null)
    {
        var catalog = new FakeCatalog(TestData.Snapshot());
        var auditor = new RepoAuditor(gh ?? new FakeGitHub { Paths = ["README.md"], Files = { ["README.md"] = "# x" } },
            [new ReadmeCheck(), new LicenseCheck(), new PrHealthCheck()], catalog, new FakeTimeProvider(), NullLogger<RepoAuditor>.Instance);
        return new SeanceTools(catalog, auditor, new DynamicGraphPlanner(), new KiroBundleCompiler());
    }

    [Fact]
    public async Task Autopsy_then_plan_then_bundle_round_trips_as_json()
    {
        var t = Tools();
        var report = await t.RepoAutopsy("owner/repo", default);
        var graph = JsonDocument.Parse(await t.PlanGraph(report, default)).RootElement;
        var order = graph.GetProperty("topologicalOrder").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["findable", "publish-pipeline", "upstream-check", "get-indexed"], order);

        var bundle = JsonDocument.Parse(await t.GenerateKiroBundle(order)).RootElement;
        var files = bundle.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(4, files.Count);
        var tasks = files.Single(f => f.GetProperty("path").GetString() == ".kiro/specs/seance-remediation/tasks.md").GetProperty("content").GetString()!;
        Assert.True(tasks.IndexOf("`findable`") < tasks.IndexOf("Run `get-indexed`"));
        Assert.Contains("from task(s) `findable`", tasks); // edges were inferred from the chain
    }

    [Fact]
    public async Task Explicit_edges_are_parsed_and_validated()
    {
        var t = Tools();
        var ok = await t.GenerateKiroBundle(["consistent-code-review", "address-findings"], ["consistent-code-review>address-findings"]);
        Assert.Contains("review-report.json", ok);
        await Assert.ThrowsAsync<McpException>(() => t.GenerateKiroBundle(["findable"], ["findable-get-indexed"]));
        await Assert.ThrowsAsync<McpException>(() => t.GenerateKiroBundle(["findable", "get-indexed"], ["findable>get-indexed", "get-indexed>findable"]));
    }

    [Fact]
    public async Task Tools_turn_domain_errors_into_mcp_errors()
    {
        var t = Tools();
        await Assert.ThrowsAsync<McpException>(() => t.RepoAutopsy("not a repo", default));
        await Assert.ThrowsAsync<McpException>(() => t.PlanGraph("{oops", default));
        await Assert.ThrowsAsync<McpException>(() => t.PlanGraph("{\"findings\":null}", default));
        await Assert.ThrowsAsync<McpException>(() => t.GetSkill("../etc", default));
        await Assert.ThrowsAsync<McpException>(() => t.Search("", default));
        await Assert.ThrowsAsync<McpException>(() => t.GenerateKiroBundle([]));
        await Assert.ThrowsAsync<McpException>(() => t.GenerateKiroBundle(["not-real"]));
        var gh = new FakeGitHub { Throw = new UpstreamRateLimitedException("limited", DateTimeOffset.UnixEpoch) };
        var e = await Assert.ThrowsAsync<McpException>(() => Tools(gh).RepoAutopsy("owner/repo", default));
        Assert.Contains("Retry after", e.Message);
    }

    [Fact]
    public void Inferred_edges_follow_known_chains_and_skip_gaps()
    {
        var e = DynamicGraphPlanner.InferEdges(["get-indexed", "findable", "consistent-code-review", "merge-gate"]);
        Assert.Equal([("findable", "get-indexed"), ("consistent-code-review", "merge-gate")], e.ToArray());
    }
}
