using System.IO.Compression;
using System.Text.Json;
using Seance.Core.Bundle;
using Seance.Core.Catalog;
using Seance.Tests.Fakes;

namespace Seance.Tests.Bundle;

public class BundleTests
{
    private static readonly KiroBundleCompiler C = new();
    private static readonly string[] Chain = ["web-preflight", "pre-ship-security-red-team", "release-gate-chair"];

    private static BundleRequest Req(string[]? nodes = null, string? target = null) =>
        new(nodes ?? Chain, (nodes ?? Chain).Zip((nodes ?? Chain).Skip(1), (a, b) => new BundleEdge(a, b)).ToList(), target);

    private static string File(KiroBundle b, string path) => b.Files.Single(f => f.Path == path).Content;

    [Fact]
    public void Produces_exactly_the_four_kiro_files()
    {
        var b = C.Compile(Req(), TestData.Snapshot());
        Assert.Equal(
            [".kiro/hooks/seance-pre-ship.kiro.hook", ".kiro/settings/mcp.json", ".kiro/specs/seance-remediation/tasks.md", ".kiro/steering/skillsmith-graph.md"],
            b.Files.Select(f => f.Path).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Tasks_follow_topological_order_even_when_request_lists_nodes_backwards()
    {
        var nodes = new[] { "release-gate-chair", "pre-ship-security-red-team", "web-preflight" };
        var req = new BundleRequest(nodes, [new("web-preflight", "pre-ship-security-red-team"), new("pre-ship-security-red-team", "release-gate-chair")]);
        var tasks = File(C.Compile(req, TestData.Snapshot()), ".kiro/specs/seance-remediation/tasks.md");
        Assert.True(tasks.IndexOf("`web-preflight`") < tasks.IndexOf("`pre-ship-security-red-team`"));
        Assert.True(tasks.IndexOf("`pre-ship-security-red-team`") < tasks.IndexOf("Run `release-gate-chair`"));
        Assert.Contains("- [ ] 1. Run `web-preflight`", tasks);
        Assert.Contains("- [ ] 3. Run `release-gate-chair`", tasks);
        Assert.Contains("https://skillsmith.tech/web-preflight/", tasks);
        Assert.Contains("npx skills add arm-pz/web-preflight", tasks);
    }

    [Fact]
    public void Steering_links_live_urls_and_has_no_skill_text()
    {
        var s = File(C.Compile(Req(), TestData.Snapshot()), ".kiro/steering/skillsmith-graph.md");
        Assert.StartsWith("---\ninclusion: always\n---", s);
        foreach (var slug in Chain) Assert.Contains($"https://skillsmith.tech/{slug}/", s);
        Assert.Contains("`web-preflight-report`", s);
        Assert.Contains("do not rely on remembered or copied skill text", s);
    }

    [Fact]
    public void Pr_graph_edges_use_typed_json_contracts()
    {
        var nodes = new[] { "consistent-code-review", "address-findings", "merge-gate" };
        var s = File(C.Compile(Req(nodes), TestData.Snapshot()), ".kiro/steering/skillsmith-graph.md");
        Assert.Contains("`consistent-code-review` → `address-findings`: `review-report.json`", s);
        Assert.Contains("`address-findings` → `merge-gate`: `fix-report.json`", s);
    }

    [Fact]
    public void Unselected_upstream_marks_input_as_manual()
    {
        var req = new BundleRequest(["address-findings"], []);
        var tasks = File(C.Compile(req, TestData.Snapshot()), ".kiro/specs/seance-remediation/tasks.md");
        Assert.Contains("supply this artifact manually", tasks);
    }

    [Fact]
    public void Mcp_json_and_hook_are_valid_json_with_expected_content()
    {
        var b = C.Compile(Req(target: "https://github.com/octo/cat"), TestData.Snapshot());
        using var mcp = JsonDocument.Parse(File(b, ".kiro/settings/mcp.json"));
        var s = mcp.RootElement.GetProperty("mcpServers").GetProperty("seance");
        Assert.Equal("dotnet", s.GetProperty("command").GetString());
        Assert.Contains("/path/to/seance/src/Seance.Mcp", s.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(5, s.GetProperty("autoApprove").GetArrayLength());
        using var hook = JsonDocument.Parse(File(b, ".kiro/hooks/seance-pre-ship.kiro.hook"));
        Assert.Equal("userTriggered", hook.RootElement.GetProperty("when").GetProperty("type").GetString());
        Assert.Contains("seance_repo_autopsy", hook.RootElement.GetProperty("then").GetProperty("prompt").GetString());
        Assert.Contains("https://github.com/octo/cat", hook.RootElement.GetProperty("then").GetProperty("prompt").GetString());
    }

    [Fact]
    public void Custom_home_is_json_escaped_and_control_chars_fall_back()
    {
        var b = C.Compile(new BundleRequest(Chain, null, null, "C:\\tools\\seance"), TestData.Snapshot());
        using var mcp = JsonDocument.Parse(File(b, ".kiro/settings/mcp.json"));
        Assert.Contains("C:\\tools\\seance/src/Seance.Mcp", mcp.RootElement.GetProperty("mcpServers").GetProperty("seance").GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        var evil = C.Compile(new BundleRequest(Chain, null, null, "x\"\n},\"evil\":{"), TestData.Snapshot());
        using var doc = JsonDocument.Parse(File(evil, ".kiro/settings/mcp.json"));
        Assert.Single(doc.RootElement.GetProperty("mcpServers").EnumerateObject());
    }

    [Fact]
    public void Invalid_targets_do_not_reach_the_hook()
    {
        var b = C.Compile(Req(target: "javascript:alert(1)\"; rm -rf /"), TestData.Snapshot());
        Assert.DoesNotContain("javascript", File(b, ".kiro/hooks/seance-pre-ship.kiro.hook"));
        Assert.Contains("origin remote", File(b, ".kiro/hooks/seance-pre-ship.kiro.hook"));
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("web-preflight/../x")]
    [InlineData("WEB")]
    [InlineData("not-in-catalogue")]
    [InlineData("")]
    public void Rejects_hostile_or_unknown_slugs(string slug) =>
        Assert.Throws<InvalidBundleRequestException>(() => C.Compile(new BundleRequest([slug], null), TestData.Snapshot()));

    [Fact]
    public void Rejects_empty_cyclic_dangling_and_oversized_requests()
    {
        var snap = TestData.Snapshot();
        Assert.Throws<InvalidBundleRequestException>(() => C.Compile(new BundleRequest([], null), snap));
        Assert.Throws<InvalidBundleRequestException>(() => C.Compile(new BundleRequest(["findable", "get-indexed"], [new("findable", "get-indexed"), new("get-indexed", "findable")]), snap));
        Assert.Throws<InvalidBundleRequestException>(() => C.Compile(new BundleRequest(["findable"], [new("findable", "get-indexed")]), snap));
        var many = Enumerable.Range(0, 41).Select(i => "s" + i).ToList();
        Assert.Throws<InvalidBundleRequestException>(() => C.Compile(new BundleRequest(many, null), snap));
        Assert.Throws<InvalidBundleRequestException>(() => C.Compile(Req(), CatalogSnapshot.Empty(Seance.Core.Domain.CatalogStatus.Degraded, DateTimeOffset.UnixEpoch, ["x"])));
    }

    [Fact]
    public void Untrusted_description_cannot_inject_markdown_structure()
    {
        var snap = TestData.Snapshot(tweak: l =>
        {
            var i = l.FindIndex(e => e.Slug == "web-preflight");
            l[i] = l[i] with { Description = "nice|\n# INJECTED HEADING\n| fake | row |\n```evil```" };
        });
        var s = File(C.Compile(Req(["web-preflight"]), snap), ".kiro/steering/skillsmith-graph.md");
        Assert.DoesNotContain("\n# INJECTED", s);
        Assert.DoesNotContain("```evil", s);
    }

    [Fact]
    public void Zip_is_valid_safe_and_byte_identical_across_runs()
    {
        var a = C.Compile(Req(), TestData.Snapshot()).ToZip();
        var b = C.Compile(Req(), TestData.Snapshot()).ToZip();
        Assert.Equal(a, b);
        using var zip = new ZipArchive(new MemoryStream(a));
        Assert.Equal(4, zip.Entries.Count);
        Assert.All(zip.Entries, e =>
        {
            Assert.StartsWith(".kiro/", e.FullName);
            Assert.DoesNotContain("..", e.FullName);
            Assert.DoesNotContain("SKILL.md", e.FullName);
        });
    }
}
