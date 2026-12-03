using System.Text.RegularExpressions;
using Seance.Core.Domain;

namespace Seance.Core.Github;

/// <summary>Everything a check may need. File reads are cached per path.</summary>
public sealed class RepoContext(RepoRef repo, RepoInfo info, TreeListing tree, IReadOnlyList<PullInfo> pulls, IGitHubClient gh)
{
    private readonly Dictionary<string, Task<string?>> _files = new(StringComparer.Ordinal);
    public RepoRef Repo { get; } = repo;
    public RepoInfo Info { get; } = info;
    public IReadOnlyList<string> Paths { get; } = tree.Paths;
    public bool TreeTruncated { get; } = tree.Truncated;
    public IReadOnlyList<PullInfo> Pulls { get; } = pulls;
    public HashSet<string> PathSet { get; } = new(tree.Paths, StringComparer.Ordinal);

    public bool Has(string path) => PathSet.Contains(path);
    public string? FindRoot(params string[] names) =>
        Paths.FirstOrDefault(p => !p.Contains('/') && names.Contains(p, StringComparer.OrdinalIgnoreCase));

    public Task<string?> ReadAsync(string path, CancellationToken ct)
    {
        lock (_files)
        {
            if (!_files.TryGetValue(path, out var t)) _files[path] = t = gh.GetFileTextAsync(Repo, Info.DefaultBranch, path, ct);
            return t;
        }
    }
}

public interface IAutopsyCheck
{
    string Name { get; }
    Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct);
}

internal static class F
{
    public static Finding Pass(string id, string cat, string title, string detail) =>
        new(id, cat, Severity.Pass, title, detail, null, []);
    public static Finding Warn(string id, string cat, string title, string detail, string signal, string? ev = null) =>
        new(id, cat, Severity.Warning, title, detail, ev, [signal]);
    public static Finding Crit(string id, string cat, string title, string detail, string signal, string? ev = null) =>
        new(id, cat, Severity.Critical, title, detail, ev, [signal]);
    public static Finding Inconclusive(string id, string cat, string title, string detail) =>
        new(id, cat, Severity.Inconclusive, title, detail, null, []);
}

public sealed class ReadmeCheck : IAutopsyCheck
{
    public string Name => "readme";
    private static readonly string[] Names = ["README.md", "README", "README.rst", "README.txt", "readme.md", "Readme.md"];

    public async Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct)
    {
        const string cat = "Discovery & docs";
        var path = ctx.FindRoot(Names);
        if (path is null)
            return [F.Crit("discovery.readme", cat, "No README", "A repo without a README cannot be understood or found.", "discovery.missing-readme")];
        var text = await ctx.ReadAsync(path, ct).ConfigureAwait(false);
        if (text is null) return [F.Inconclusive("discovery.readme", cat, "README unreadable", $"{path} exists but could not be fetched.")];
        var headings = Regex.Matches(text, @"^#{1,6}\s+\S", RegexOptions.Multiline).Count;
        if (text.Trim().Length < 400 || headings == 0)
            return [F.Warn("discovery.readme", cat, "README is thin",
                "A README under 400 characters, or with no headings, rarely says what the project does, how to install it, or how to use it.",
                "discovery.thin-readme", $"{text.Trim().Length} chars, {headings} headings")];
        return [F.Pass("discovery.readme", cat, "README present", $"{path} has {headings} headings.")];
    }
}

public sealed class LicenseCheck : IAutopsyCheck
{
    public string Name => "license";
    public Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct)
    {
        const string cat = "Discovery & docs";
        var p = ctx.FindRoot("LICENSE", "LICENSE.md", "LICENSE.txt", "COPYING", "COPYING.md", "LICENCE", "UNLICENSE");
        IReadOnlyList<Finding> r = p is null
            ? [F.Warn("discovery.license", cat, "No LICENSE file", "Without a license, others have no legal right to use the code.", "discovery.missing-license")]
            : [F.Pass("discovery.license", cat, "License present", p)];
        return Task.FromResult(r);
    }
}

public sealed class KiroDirCheck : IAutopsyCheck
{
    public string Name => "kiro";
    public Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct)
    {
        const string cat = "Discovery & docs";
        IReadOnlyList<Finding> r = ctx.Paths.Any(p => p.StartsWith(".kiro/", StringComparison.Ordinal))
            ? [F.Pass("discovery.kiro", cat, ".kiro directory present", "Steering, specs or hooks are committed.")]
            : [F.Warn("discovery.kiro", cat, "No .kiro directory", "No committed Kiro steering, specs or hooks.", "discovery.missing-kiro")];
        return Task.FromResult(r);
    }
}

public sealed class SkillFrontmatterCheck : IAutopsyCheck
{
    public string Name => "skill-frontmatter";
    public async Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct)
    {
        const string cat = "Discovery & docs";
        var files = ctx.Paths.Where(p => p.EndsWith("SKILL.md", StringComparison.Ordinal) && (p.Length == 8 || p[^9] == '/'))
            .Where(p => !p.Contains("node_modules/")).OrderBy(p => p.Length).ThenBy(p => p, StringComparer.Ordinal).Take(5).ToList();
        if (files.Count == 0) return [];

        var findings = new List<Finding>();
        foreach (var f in files)
        {
            var text = await ctx.ReadAsync(f, ct).ConfigureAwait(false);
            if (text is null) { findings.Add(F.Inconclusive($"discovery.skill:{f}", cat, $"{f} unreadable", "Could not fetch the file.")); continue; }
            var problem = Validate(text);
            findings.Add(problem is null
                ? F.Pass($"discovery.skill:{f}", cat, $"{f} frontmatter valid", "name and description are present.")
                : F.Warn($"discovery.skill:{f}", cat, $"{f} frontmatter invalid", problem, "discovery.bad-skill-frontmatter"));
        }
        return findings;
    }

    public static string? Validate(string text)
    {
        var t = text.TrimStart('\uFEFF').Replace("\r\n", "\n");
        if (!t.StartsWith("---\n", StringComparison.Ordinal)) return "SKILL.md must start with a '---' YAML frontmatter block.";
        var end = t.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end < 0) return "Frontmatter block is not closed with '---'.";
        var fm = t[4..end];
        var name = Regex.Match(fm, @"^name:\s*(.+)$", RegexOptions.Multiline);
        var desc = Regex.Match(fm, @"^description:\s*(.*)$", RegexOptions.Multiline);
        if (!name.Success || name.Groups[1].Value.Trim().Trim('"', '\'').Length == 0) return "Frontmatter is missing 'name'.";
        if (!Catalog.Slugs.IsValid(name.Groups[1].Value.Trim().Trim('"', '\''))) return "'name' should be lowercase letters, digits and hyphens.";
        if (!desc.Success) return "Frontmatter is missing 'description'.";
        // description may be a block scalar (>, |) whose text is on following lines
        var d = desc.Groups[1].Value.Trim();
        if (d.Length == 0 || d is ">" or "|" or ">-" or "|-")
        {
            var after = fm[(desc.Index + desc.Length)..].Trim();
            if (after.Length == 0) return "'description' is empty.";
        }
        return null;
    }
}

public sealed class WebSeoCheck : IAutopsyCheck
{
    public string Name => "web-seo";
    private static readonly string[] WebRoots = ["", "public/", "static/", "wwwroot/", "docs/", "site/", "web/", "src/main/resources/static/"];
    private static readonly string[] Frameworks = ["\"react\"", "\"next\"", "\"vue\"", "\"nuxt\"", "\"svelte\"", "\"astro\"", "\"vite\"", "\"@angular/core\"", "\"gatsby\""];

    public async Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct)
    {
        const string cat = "Web & SEO";
        static bool InWebDir(string p, string name) =>
            p.EndsWith("/wwwroot/" + name, StringComparison.Ordinal) || p.EndsWith("/public/" + name, StringComparison.Ordinal) || p.EndsWith("/static/" + name, StringComparison.Ordinal);
        var index = WebRoots.Select(r => r + "index.html").FirstOrDefault(ctx.Has)
                    ?? ctx.Paths.Where(p => InWebDir(p, "index.html")).OrderBy(p => p.Length).FirstOrDefault();
        var isWeb = index is not null;
        if (!isWeb && ctx.Has("package.json"))
        {
            var pkg = await ctx.ReadAsync("package.json", ct).ConfigureAwait(false);
            isWeb = pkg is not null && Frameworks.Any(f => pkg.Contains(f, StringComparison.Ordinal));
        }
        if (!isWeb && ctx.Paths.Any(p => p.StartsWith("wwwroot/", StringComparison.Ordinal) || p.Contains("/wwwroot/", StringComparison.Ordinal))) isWeb = true;
        if (!isWeb) return [F.Pass("seo.applicable", cat, "No web app detected", "Web and SEO checks were skipped.")];

        var list = new List<Finding>();
        bool Exists(string name) => WebRoots.Any(r => ctx.Has(r + name)) || ctx.Paths.Any(p => InWebDir(p, name));
        list.Add(Exists("robots.txt")
            ? F.Pass("seo.robots", cat, "robots.txt present", "")
            : F.Warn("seo.robots", cat, "No robots.txt", "Crawlers get no guidance and no sitemap pointer.", "seo.no-robots"));
        list.Add(Exists("sitemap.xml")
            ? F.Pass("seo.sitemap", cat, "sitemap.xml present", "")
            : F.Warn("seo.sitemap", cat, "No sitemap.xml", "New pages may take longer to be discovered. A generated sitemap at build time also counts; this check sees only committed files.", "seo.no-sitemap"));

        if (index is null)
            list.Add(F.Inconclusive("seo.og", cat, "Open Graph tags not verified", "No static index.html to inspect; tags may be generated by the framework."));
        else
        {
            var html = await ctx.ReadAsync(index, ct).ConfigureAwait(false);
            if (html is null) list.Add(F.Inconclusive("seo.og", cat, "Open Graph tags not verified", $"{index} could not be fetched."));
            else if (html.Contains("og:title", StringComparison.OrdinalIgnoreCase)) list.Add(F.Pass("seo.og", cat, "Open Graph metadata present", index));
            else list.Add(F.Warn("seo.og", cat, "No Open Graph metadata", $"{index} has no og:title, so link previews will be poor.", "seo.no-og"));
        }
        return list;
    }
}

public sealed class CiCheck : IAutopsyCheck
{
    public string Name => "ci";
    public Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct)
    {
        const string cat = "CI & PR health";
        var n = ctx.Paths.Count(p => p.StartsWith(".github/workflows/", StringComparison.Ordinal) && (p.EndsWith(".yml") || p.EndsWith(".yaml")));
        IReadOnlyList<Finding> r = n > 0
            ? [F.Pass("ci.workflows", cat, "CI workflows present", $"{n} workflow file(s).")]
            : [F.Warn("ci.workflows", cat, "No GitHub Actions workflows", "Nothing runs tests or checks on pushes and pull requests.", "ci.no-workflows")];
        return Task.FromResult(r);
    }
}

/// <summary>Finds PRs whose base branch is another open PR's head branch (a stack).</summary>
public static class PrChainDetector
{
    public sealed record Link(int Child, int Parent, string Branch);

    public static IReadOnlyList<Link> FindStacks(IReadOnlyList<PullInfo> pulls, string defaultBranch)
    {
        var byHead = pulls.Where(p => !p.FromFork).GroupBy(p => p.HeadRef).ToDictionary(g => g.Key, g => g.First());
        var links = new List<Link>();
        foreach (var pr in pulls)
            if (!string.Equals(pr.BaseRef, defaultBranch, StringComparison.Ordinal) &&
                byHead.TryGetValue(pr.BaseRef, out var parent) && parent.Number != pr.Number)
                links.Add(new Link(pr.Number, parent.Number, pr.BaseRef));
        return links.OrderBy(l => l.Child).ToList();
    }
}

public sealed class PrHealthCheck : IAutopsyCheck
{
    public string Name => "pr-health";
    public const int ManyOpenThreshold = 3;

    public Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct)
    {
        const string cat = "CI & PR health";
        var list = new List<Finding>();
        var stacks = PrChainDetector.FindStacks(ctx.Pulls, ctx.Info.DefaultBranch);
        if (stacks.Count > 0)
            list.Add(F.Warn("pr.stacked", cat, "Stacked pull requests",
                "These PRs target another PR's branch, so they must be reviewed and merged in order. PR Graph is built for this.",
                "pr.stacked", string.Join(", ", stacks.Select(s => $"#{s.Child} → #{s.Parent}"))));
        else list.Add(F.Pass("pr.stacked", cat, "No stacked pull requests", ""));

        if (ctx.Pulls.Count >= ManyOpenThreshold)
            list.Add(F.Warn("pr.open", cat, $"{ctx.Pulls.Count} open pull requests", "A growing PR queue slows releases.", "pr.many-open", $"{ctx.Pulls.Count} open"));
        else list.Add(F.Pass("pr.open", cat, $"{ctx.Pulls.Count} open pull request(s)", ""));
        return Task.FromResult<IReadOnlyList<Finding>>(list);
    }
}

/// <summary>Flags committed secret-like files by path only. File contents are never read.</summary>
public sealed class SecretsCheck : IAutopsyCheck
{
    public string Name => "secrets";
    private static readonly string[] Safe = [".env.example", ".env.sample", ".env.template", ".env.dist", ".env.defaults", ".env.test.example"];
    private static readonly string[] KeyNames = ["id_rsa", "id_dsa", "id_ecdsa", "id_ed25519"];
    private static readonly string[] KeyExt = [".pem", ".p12", ".pfx", ".keystore", ".jks"];
    private static readonly string[] Benign = ["test", "tests", "fixture", "fixtures", "example", "examples", "sample", "samples", "testdata", "__tests__", "spec"];

    public static bool IsSecretPath(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var lower = name.ToLowerInvariant();
        if (lower == ".env" || (lower.StartsWith(".env.") && !Safe.Contains(lower))) return true;
        if (KeyNames.Contains(lower) || KeyExt.Any(lower.EndsWith)) return true;
        if (path.EndsWith(".aws/credentials", StringComparison.Ordinal)) return true;
        return false;
    }

    public Task<IReadOnlyList<Finding>> RunAsync(RepoContext ctx, CancellationToken ct)
    {
        const string cat = "Secrets";
        var hits = ctx.Paths.Where(p => !p.StartsWith("node_modules/") && !p.Contains("/node_modules/") && IsSecretPath(p)).ToList();
        var real = hits.Where(p => !p.Split('/').SkipLast(1).Any(seg => Benign.Contains(seg.ToLowerInvariant()))).ToList();
        var benign = hits.Except(real).ToList();
        var list = new List<Finding>();
        if (real.Count > 0)
            list.Add(F.Crit("secrets.paths", cat, "Secret-like files are committed",
                "Treat anything in these files as leaked: rotate it, remove the file, and purge it from history. File contents were not read.",
                "secrets.committed-path", string.Join(", ", real.Take(10)) + (real.Count > 10 ? $" (+{real.Count - 10} more)" : "")));
        if (benign.Count > 0)
            list.Add(F.Warn("secrets.paths-test", cat, "Secret-like files under test or example folders",
                "Confirm these contain no real credentials.", "secrets.committed-path-test", string.Join(", ", benign.Take(10))));
        if (ctx.TreeTruncated)
            list.Add(F.Inconclusive("secrets.truncated", cat, "Repository tree too large to scan fully", "GitHub truncated the file listing, so some paths were not checked."));
        if (list.Count == 0) list.Add(F.Pass("secrets.paths", cat, "No secret-like files committed", "Checked by path only."));
        return Task.FromResult<IReadOnlyList<Finding>>(list);
    }
}
