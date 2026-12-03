using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Seance.Core.Catalog;
using Seance.Core.Domain;
using Seance.Tests.Fakes;

namespace Seance.Tests.Catalog;

public class CatalogTests
{
    private static string Fx(string n) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", n));

    private sealed class Rig
    {
        public StubHttpFactory Http = new();
        public FakeTimeProvider Time = new(DateTimeOffset.Parse("2026-12-02T12:00:00Z"));
        public Func<HttpResponseMessage> Llms = () => StubHttpFactory.Text(Fx("llms.sample.txt"));
        public Func<HttpResponseMessage> Tree = () => StubHttpFactory.Status(HttpStatusCode.InternalServerError);
        public int LlmsCalls;

        public Rig()
        {
            Http.On(Clients.Site, "https://skillsmith.tech/", r =>
            {
                var p = r.RequestUri!.AbsolutePath;
                if (p.EndsWith("llms.txt")) { LlmsCalls++; return Llms(); }
                if (p.EndsWith("/mods/")) return StubHttpFactory.Text(Fx("mods.sample.html"));
                return StubHttpFactory.Status(HttpStatusCode.NotFound);
            });
            Http.On(Clients.GitHubApi, "https://api.github.com/", r =>
            {
                var p = r.RequestUri!.AbsolutePath;
                if (p.Contains("/git/trees/")) return Tree();
                if (p.EndsWith("/pr-graph")) return StubHttpFactory.Json("""{"description":"Synthetic pr-graph description"}""");
                return StubHttpFactory.Status(HttpStatusCode.NotFound);
            });
            Http.On(Clients.GitHubRaw, "https://raw.githubusercontent.com/", r =>
                r.RequestUri!.AbsolutePath.EndsWith("plugins/caffeinity/skills/findable/SKILL.md")
                    ? StubHttpFactory.Text("---\nname: findable\n---\nSynthetic body")
                    : StubHttpFactory.Status(HttpStatusCode.NotFound));
        }

        public SkillSmithCatalog Build()
        {
            var o = Options.Create(new CatalogOptions());
            ICatalogSource[] sources = [new SkillSmithSiteSource(Http, o, Time), new GitHubTreeSource(Http, o, Time)];
            return new SkillSmithCatalog(sources, new MemoryCache(new MemoryCacheOptions()), Http, o, Time, NullLogger<SkillSmithCatalog>.Instance);
        }
    }

    [Fact]
    public void Parser_extracts_skills_workflows_and_skips_bad_entries()
    {
        var p = LlmsTxtParser.Parse(Fx("llms.sample.txt"), "skillsmith.tech");
        Assert.Equal(8, p.Skills.Count);
        Assert.DoesNotContain(p.Skills, s => s.Slug.Contains("evil") || s.Slug.Contains(' '));
        Assert.Equal(2, p.Workflows.Count);
        var w3 = p.Workflows.Single(w => w.Number == 3);
        Assert.Equal("launch-safely", w3.Slug);
        Assert.Equal(["release-gate-chair", "release-gate-validator"], w3.Chain[^1]);
        Assert.Equal(["findable"], p.Workflows[0].Chain[0]);
    }

    [Fact]
    public void Mods_page_parser_reads_install_lines_only()
    {
        var mods = ModsPageParser.ParseMods(Fx("mods.sample.html"));
        Assert.Equal(2, mods.Count);
        Assert.Equal("arm-pz/caffeinity-skills", mods["tune-skill-mod"]);
        Assert.Equal("arm-pz/other-repo", mods["other-mod"]);
        Assert.DoesNotContain("skill-to-mod", mods.Keys);
    }

    [Fact]
    public async Task Live_snapshot_has_typed_nodes_and_urls()
    {
        var snap = await new Rig().Build().GetAsync(default);
        Assert.Equal(CatalogStatus.Live, snap.Status);
        Assert.Single(snap.Mods);
        Assert.Equal("tune-skill-mod", snap.Mods[0].Slug);
        Assert.Equal("/plugin install tune-skill-mod --marketplace arm-pz/caffeinity-skills", snap.Mods[0].InstallCommand);
        var f = snap.Find("findable")!;
        Assert.Equal("https://skillsmith.tech/findable/", f.Url);
        Assert.Equal("npx skills add arm-pz/findable", f.InstallCommand);
        Assert.Equal(NodeType.PrGraph, snap.Find("consistent-code-review")!.Type);
        Assert.Equal("review-report.json", snap.Find("address-findings")!.Input!.Name);
        Assert.Equal("fix-report.json", snap.Find("address-findings")!.Output!.Name);
        Assert.Equal("merge-gate", snap.PrGraph!.Slug);
        Assert.Equal("Synthetic pr-graph description", snap.PrGraph.Description);
        Assert.Equal("Bloom", snap.FindWorkflow("get-found")!.Nickname);
    }

    [Fact]
    public async Task Second_call_within_ttl_uses_cache()
    {
        var rig = new Rig(); var c = rig.Build();
        await c.GetAsync(default); await c.GetAsync(default);
        Assert.Equal(1, rig.LlmsCalls);
        rig.Time.Advance(TimeSpan.FromMinutes(6));
        await c.GetAsync(default);
        Assert.Equal(2, rig.LlmsCalls);
    }

    [Fact]
    public async Task Rate_limit_serves_stale_and_backs_off()
    {
        var rig = new Rig(); var c = rig.Build();
        await c.GetAsync(default);
        rig.Llms = () => StubHttpFactory.RateLimited(120);
        rig.Time.Advance(TimeSpan.FromMinutes(6));
        var s = await c.GetAsync(default);
        Assert.Equal(CatalogStatus.Stale, s.Status);
        Assert.NotNull(s.Find("findable"));
        Assert.NotNull(s.RetryAfter);
        var calls = rig.LlmsCalls;
        await c.GetAsync(default); // still blocked: must not hit upstream again
        Assert.Equal(calls, rig.LlmsCalls);
    }

    [Fact]
    public async Task Cold_failure_is_degraded_not_empty_success()
    {
        var rig = new Rig { Llms = () => StubHttpFactory.Status(HttpStatusCode.BadGateway) };
        var s = await rig.Build().GetAsync(default);
        Assert.Equal(CatalogStatus.Degraded, s.Status);
        Assert.True(s.IsEmpty);
        Assert.NotEmpty(s.Warnings);
    }

    [Fact]
    public async Task Unparseable_site_falls_back_to_github_tree()
    {
        var rig = new Rig
        {
            Llms = () => StubHttpFactory.Text("<html>no list here</html>"),
            Tree = () => StubHttpFactory.Json("""{"tree":[{"path":"plugins/caffeinity/skills/findable/SKILL.md"},{"path":"plugins/caffeinity/skills/../../x/SKILL.md"},{"path":"README.md"}]}"""),
        };
        var s = await rig.Build().GetAsync(default);
        Assert.Equal(CatalogStatus.Live, s.Status);
        Assert.Single(s.Skills);
        Assert.Contains(s.Warnings, w => w.Contains("fallback", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Search_ranks_slug_matches_first()
    {
        var hits = await new Rig().Build().SearchAsync("preflight", default);
        Assert.Equal("web-preflight", hits[0].Slug);
        var wf = await new Rig().Build().SearchAsync("get-found", default);
        Assert.Contains(wf, h => h.Type == NodeType.Workflow);
        Assert.Empty(await new Rig().Build().SearchAsync("  ", default));
    }

    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData("A/B")]
    [InlineData("")]
    [InlineData("-x")]
    public async Task Skill_markdown_rejects_bad_slugs(string slug) =>
        await Assert.ThrowsAsync<ArgumentException>(() => new Rig().Build().GetSkillMarkdownAsync(slug, default));

    [Fact]
    public async Task Skill_markdown_fetches_live_and_reports_missing()
    {
        var c = new Rig().Build();
        Assert.Contains("Synthetic body", await c.GetSkillMarkdownAsync("findable", default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => c.GetSkillMarkdownAsync("nope", default));
    }

    [Theory]
    [InlineData("findable", true)]
    [InlineData("a", true)]
    [InlineData("Findable", false)]
    [InlineData("a b", false)]
    [InlineData("-a", false)]
    public void Slug_rules(string s, bool ok) => Assert.Equal(ok, Slugs.IsValid(s));
}
