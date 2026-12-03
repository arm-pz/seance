using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Seance.Core.Domain;
using Seance.Core.Github;
using Seance.Tests.Fakes;

namespace Seance.Tests.Github;

public class RepoAuditTests
{
    private static readonly string Readme = "# Title\n\n" + new string('x', 500);

    private static FakeGitHub Healthy() => new()
    {
        Paths = ["README.md", "LICENSE", ".kiro/steering/a.md", ".github/workflows/ci.yml", "src/a.cs"],
        Files = { ["README.md"] = Readme },
    };

    private static RepoAuditor Auditor(FakeGitHub gh) => new(gh,
        [new ReadmeCheck(), new LicenseCheck(), new KiroDirCheck(), new SkillFrontmatterCheck(), new WebSeoCheck(), new CiCheck(), new PrHealthCheck(), new SecretsCheck()],
        new FakeCatalog(TestData.Snapshot()), new FakeTimeProvider(), NullLogger<RepoAuditor>.Instance);

    [Theory]
    [InlineData("owner/repo", "owner", "repo")]
    [InlineData("https://github.com/owner/repo", "owner", "repo")]
    [InlineData("https://github.com/owner/repo/", "owner", "repo")]
    [InlineData("https://github.com/owner/repo.git", "owner", "repo")]
    [InlineData("https://github.com/owner/repo/tree/main/src", "owner", "repo")]
    [InlineData("http://www.github.com/Owner-1/my.repo_x", "Owner-1", "my.repo_x")]
    public void Parses_valid(string input, string owner, string name)
    {
        Assert.True(RepoRef.TryParse(input, out var r));
        Assert.Equal((owner, name), (r.Owner, r.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("owner")]
    [InlineData("owner/repo/extra")]
    [InlineData("https://gitlab.com/owner/repo")]
    [InlineData("https://github.com.evil.com/owner/repo")]
    [InlineData("https://user:pw@github.com/owner/repo")]
    [InlineData("ftp://github.com/owner/repo")]
    [InlineData("owner/../repo")]
    [InlineData("owner/..")]
    [InlineData("-owner/repo")]
    [InlineData("owner/re po")]
    [InlineData("owner/repo;rm -rf")]
    [InlineData("../../etc/passwd")]
    public void Rejects_invalid(string input) => Assert.False(RepoRef.TryParse(input, out _));

    [Fact]
    public async Task Healthy_repo_scores_100_with_only_passes()
    {
        var r = await Auditor(Healthy()).AuditAsync("owner/repo", default);
        Assert.Equal(100, r.VitalityScore);
        Assert.All(r.Findings, f => Assert.Equal(Severity.Pass, f.Severity));
    }

    [Fact]
    public async Task Bare_repo_reports_expected_signals_and_score()
    {
        var gh = new FakeGitHub { Paths = ["src/a.cs"] };
        var r = await Auditor(gh).AuditAsync("owner/repo", default);
        var signals = r.Findings.SelectMany(f => f.Signals).ToHashSet();
        Assert.Contains("discovery.missing-readme", signals);
        Assert.Contains("discovery.missing-license", signals);
        Assert.Contains("discovery.missing-kiro", signals);
        Assert.Contains("ci.no-workflows", signals);
        Assert.Equal(100 - 20 - 7 - 7 - 7, r.VitalityScore);
        Assert.Equal(Severity.Critical, r.Findings[0].Severity); // sorted worst first
    }

    [Fact]
    public async Task Thin_readme_is_a_warning()
    {
        var gh = Healthy(); gh.Files["README.md"] = "# Hi";
        var r = await Auditor(gh).AuditAsync("owner/repo", default);
        Assert.Contains(r.Findings, f => f.Signals.Contains("discovery.thin-readme"));
    }

    [Fact]
    public async Task Secret_files_are_critical_with_path_only_evidence()
    {
        var gh = Healthy();
        gh.Paths.AddRange([".env", "config/prod.pem", "deploy/id_rsa", ".env.example", "tests/fixtures/dummy.pem"]);
        gh.Files[".env"] = "TOP_SECRET=hunter2";
        var r = await Auditor(gh).AuditAsync("owner/repo", default);
        var crit = r.Findings.Single(f => f.Signals.Contains("secrets.committed-path"));
        Assert.Equal(Severity.Critical, crit.Severity);
        Assert.Contains(".env", crit.Evidence);
        Assert.DoesNotContain("hunter2", crit.Evidence);
        Assert.DoesNotContain(".env.example", crit.Evidence);
        Assert.DoesNotContain("dummy.pem", crit.Evidence);
        Assert.Contains(r.Findings, f => f.Signals.Contains("secrets.committed-path-test") && f.Severity == Severity.Warning);
    }

    [Theory]
    [InlineData(".env", true)]
    [InlineData("app/.env.production", true)]
    [InlineData(".env.example", false)]
    [InlineData("keys/server.pem", true)]
    [InlineData("id_ed25519", true)]
    [InlineData("home/.aws/credentials", true)]
    [InlineData("src/environment.cs", false)]
    [InlineData("docs/pem.md", false)]
    public void Secret_path_rules(string path, bool expected) => Assert.Equal(expected, SecretsCheck.IsSecretPath(path));

    [Fact]
    public async Task Truncated_tree_is_inconclusive_not_pass()
    {
        var gh = Healthy(); gh.Truncated = true;
        var r = await Auditor(gh).AuditAsync("owner/repo", default);
        Assert.Contains(r.Findings, f => f.Severity == Severity.Inconclusive && f.Id == "secrets.truncated");
        Assert.Equal(98, r.VitalityScore);
    }

    [Fact]
    public async Task Web_app_checks_run_only_when_detected()
    {
        var plain = await Auditor(Healthy()).AuditAsync("owner/repo", default);
        Assert.DoesNotContain(plain.Findings, f => f.Id.StartsWith("seo.") && f.Id != "seo.applicable");

        var web = Healthy(); web.Paths.Add("public/index.html"); web.Files["public/index.html"] = "<html><head></head></html>";
        var r = await Auditor(web).AuditAsync("owner/repo", default);
        var sig = r.Findings.SelectMany(f => f.Signals).ToHashSet();
        Assert.Contains("seo.no-robots", sig); Assert.Contains("seo.no-sitemap", sig); Assert.Contains("seo.no-og", sig);

        web.Paths.AddRange(["public/robots.txt", "public/sitemap.xml"]); web.Files["public/index.html"] = "<meta property=\"og:title\" content=\"x\">";
        r = await Auditor(web).AuditAsync("owner/repo", default);
        Assert.DoesNotContain(r.Findings, f => f.Signals.Any(s => s.StartsWith("seo.")));
    }

    [Fact]
    public async Task Wwwroot_in_subfolder_counts_as_web_app()
    {
        var gh = Healthy(); gh.Paths.Add("src/App/wwwroot/index.html"); gh.Files["src/App/wwwroot/index.html"] = "<meta property='og:title'>";
        var r = await Auditor(gh).AuditAsync("owner/repo", default);
        Assert.Contains(r.Findings, f => f.Signals.Contains("seo.no-robots"));
        Assert.DoesNotContain(r.Findings, f => f.Signals.Contains("seo.no-og"));
    }

    [Theory]
    [InlineData("---\nname: my-skill\ndescription: Does a thing\n---\nBody", null)]
    [InlineData("---\nname: my-skill\ndescription: >\n  Folded text\n---\n", null)]
    [InlineData("no frontmatter", "must start")]
    [InlineData("---\nname: my-skill\n---\n", "description")]
    [InlineData("---\ndescription: x\n---\n", "name")]
    [InlineData("---\nname: Bad Name\ndescription: x\n---\n", "lowercase")]
    [InlineData("---\nname: a\ndescription: x\n", "not closed")]
    public void Skill_frontmatter_validation(string text, string? problem)
    {
        var r = SkillFrontmatterCheck.Validate(text);
        if (problem is null) Assert.Null(r); else Assert.Contains(problem, r, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Bad_skill_frontmatter_is_reported()
    {
        var gh = Healthy(); gh.Paths.Add("SKILL.md"); gh.Files["SKILL.md"] = "nothing";
        var r = await Auditor(gh).AuditAsync("owner/repo", default);
        Assert.Contains(r.Findings, f => f.Signals.Contains("discovery.bad-skill-frontmatter"));
    }

    [Fact]
    public void Pr_chain_detector_finds_stacks_and_ignores_forks_and_default_base()
    {
        PullInfo P(int n, string head, string @base, bool fork = false) => new(n, "t", head, @base, false, fork);
        var pulls = new[] { P(1, "feat-a", "main"), P(2, "feat-b", "feat-a"), P(3, "feat-c", "feat-b"), P(4, "x", "main"), P(5, "feat-a", "main", fork: true), P(6, "y", "feat-a", fork: true) };
        var links = PrChainDetector.FindStacks(pulls, "main");
        Assert.Equal([(2, 1), (3, 2), (6, 1)], links.Select(l => (l.Child, l.Parent)).ToArray());
        Assert.Empty(PrChainDetector.FindStacks([P(1, "a", "main"), P(2, "b", "main")], "main"));
    }

    [Fact]
    public async Task Stacked_and_many_prs_raise_pr_signals()
    {
        var gh = Healthy();
        gh.Pulls = [new(1, "a", "feat-a", "main", false, false), new(2, "b", "feat-b", "feat-a", false, false), new(3, "c", "c", "main", false, false)];
        var r = await Auditor(gh).AuditAsync("owner/repo", default);
        var stacked = r.Findings.Single(f => f.Signals.Contains("pr.stacked"));
        Assert.Contains("#2 → #1", stacked.Evidence);
        Assert.Contains(r.Findings, f => f.Signals.Contains("pr.many-open"));
    }

    [Fact]
    public async Task Invalid_input_private_and_missing_repos_are_rejected()
    {
        await Assert.ThrowsAsync<InvalidRepoInputException>(() => Auditor(Healthy()).AuditAsync("not a repo", default));
        var priv = Healthy(); priv.Info = priv.Info with { IsPrivate = true };
        await Assert.ThrowsAsync<RepoNotFoundException>(() => Auditor(priv).AuditAsync("owner/repo", default));
        var missing = Healthy(); missing.Throw = new RepoNotFoundException("nope");
        await Assert.ThrowsAsync<RepoNotFoundException>(() => Auditor(missing).AuditAsync("owner/repo", default));
    }

    [Fact]
    public async Task A_crashing_check_becomes_inconclusive()
    {
        var a = new RepoAuditor(Healthy(), [new Boom(), new LicenseCheck()], new FakeCatalog(TestData.Snapshot()), new FakeTimeProvider(), NullLogger<RepoAuditor>.Instance);
        var r = await a.AuditAsync("owner/repo", default);
        Assert.Contains(r.Findings, f => f.Id == "check-failed.boom" && f.Severity == Severity.Inconclusive);
    }

    private sealed class Boom : IAutopsyCheck
    {
        public string Name => "boom";
        public Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct) => throw new InvalidOperationException("x");
    }

    [Fact]
    public void Score_is_clamped_and_weighted()
    {
        var f = Enumerable.Range(0, 10).Select(i => TestData.Finding("c" + i, Severity.Critical)).ToList();
        Assert.Equal(0, ScoreWeights.Default.Score(f));
        Assert.Equal(100, ScoreWeights.Default.Score([TestData.Finding("p", Severity.Pass)]));
        Assert.Equal(100 - 20 - 7 - 2, ScoreWeights.Default.Score([TestData.Finding("a", Severity.Critical), TestData.Finding("b", Severity.Warning), TestData.Finding("c", Severity.Inconclusive)]));
    }
}
