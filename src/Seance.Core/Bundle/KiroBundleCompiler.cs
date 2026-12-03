using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Seance.Core.Catalog;
using Seance.Core.Domain;
using Seance.Core.Github;
using Seance.Core.Planning;

namespace Seance.Core.Bundle;

public sealed record BundleEdge(string From, string To);
public sealed record BundleRequest(IReadOnlyList<string> Nodes, IReadOnlyList<BundleEdge>? Edges, string? Target = null, string? SeanceHome = null);
public sealed record BundleFile(string Path, string Content);
public sealed record KiroBundle(IReadOnlyList<BundleFile> Files, IReadOnlyList<string> Warnings)
{
    public byte[] ToZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var f in Files.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                var e = zip.CreateEntry(f.Path, CompressionLevel.Optimal);
                e.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero); // fixed: byte-identical output
                using var s = e.Open();
                s.Write(Encoding.UTF8.GetBytes(f.Content));
            }
        return ms.ToArray();
    }
}

public sealed class InvalidBundleRequestException(string message) : Exception(message);

public interface IKiroBundleCompiler
{
    KiroBundle Compile(BundleRequest request, CatalogSnapshot catalog);
}

/// <summary>
/// Compiles a selected graph into a drop-in .kiro/ directory. Client input is limited to slugs and edges;
/// URLs, commands and titles are always re-derived from the live catalogue.
/// </summary>
public sealed class KiroBundleCompiler : IKiroBundleCompiler
{
    public const int MaxNodes = 40;
    public const string PlaceholderHome = "/path/to/seance";
    public static readonly string[] AutoApprove =
        ["skillsmith_search", "skillsmith_get_skill", "seance_repo_autopsy", "seance_plan_graph", "seance_generate_kiro_bundle"];

    public KiroBundle Compile(BundleRequest req, CatalogSnapshot catalog)
    {
        ArgumentNullException.ThrowIfNull(req);
        var warnings = new List<string>();
        if (req.Nodes is null || req.Nodes.Count == 0) throw new InvalidBundleRequestException("Select at least one node.");
        if (req.Nodes.Count > MaxNodes) throw new InvalidBundleRequestException($"At most {MaxNodes} nodes are allowed.");
        if (catalog.IsEmpty) throw new InvalidBundleRequestException("The SkillSmith catalogue is unavailable; try again shortly.");

        var slugs = new List<string>();
        foreach (var s in req.Nodes)
        {
            if (!Slugs.IsValid(s)) throw new InvalidBundleRequestException("Invalid node slug.");
            if (catalog.Find(s) is null) throw new InvalidBundleRequestException($"Unknown node '{s}'.");
            if (!slugs.Contains(s)) slugs.Add(s);
        }
        var edges = (req.Edges ?? []).Select(e => (e.From, e.To)).Distinct().ToList();
        if (edges.Count > MaxNodes * MaxNodes) throw new InvalidBundleRequestException("Too many edges.");
        foreach (var (f, t) in edges)
            if (!slugs.Contains(f) || !slugs.Contains(t)) throw new InvalidBundleRequestException("An edge references a node that is not selected.");

        IReadOnlyList<string> order;
        try { order = GraphValidator.TopologicalOrder(slugs, edges); }
        catch (GraphCycleException e) { throw new InvalidBundleRequestException(e.Message); }

        var entries = order.ToDictionary(s => s, s => catalog.Find(s)!, StringComparer.Ordinal);
        var incoming = edges.GroupBy(e => e.To).ToDictionary(g => g.Key, g => g.Select(e => e.From).OrderBy(x => order.ToList().IndexOf(x)).ToList());

        var files = new List<BundleFile>
        {
            new(".kiro/settings/mcp.json", McpJson(req.SeanceHome)),
            new(".kiro/specs/seance-remediation/tasks.md", Tasks(order, entries, incoming, req.Target)),
            new(".kiro/steering/skillsmith-graph.md", Steering(order, entries, incoming)),
            new(".kiro/hooks/seance-pre-ship.kiro.hook", Hook(req.Target)),
        };
        foreach (var f in files) EnsureSafePath(f.Path);
        return new KiroBundle(files, warnings);
    }

    private static void EnsureSafePath(string p)
    {
        if (p.Contains("..") || p.StartsWith('/') || p.Contains('\\') || !p.StartsWith(".kiro/", StringComparison.Ordinal))
            throw new InvalidOperationException("Unsafe bundle path.");
    }

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string McpJson(string? home)
    {
        var h = string.IsNullOrWhiteSpace(home) || home.Length > 200 || home.Any(char.IsControl) ? PlaceholderHome : home.TrimEnd('/', '\\');
        var cfg = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["seance"] = new
                {
                    command = "dotnet",
                    args = new[] { "run", "--project", $"{h}/src/Seance.Mcp", "-c", "Release" },
                    disabled = false,
                    autoApprove = AutoApprove,
                },
            },
        };
        return JsonSerializer.Serialize(cfg, Pretty) + "\n";
    }

    private static string Clean(string s, int max)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
            sb.Append(ch is '\r' or '\n' or '\t' ? ' ' : ch is '|' or '`' or '<' or '>' or '[' or ']' or '*' or '_' or '#' ? ' ' : char.IsControl(ch) ? ' ' : ch);
        var t = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        return t.Length <= max ? t : t[..(max - 1)] + "…";
    }

    private static string Contract(ArtifactContract? c) => c is null ? "none" : $"`{c.Name}`" + (c.Inferred ? " (inferred)" : "");

    private static string Tasks(IReadOnlyList<string> order, Dictionary<string, CatalogEntry> e, Dictionary<string, List<string>> incoming, string? target)
    {
        var sb = new StringBuilder();
        sb.Append("# Implementation Plan: Seance remediation\n\n");
        sb.Append("Generated by Seance from a SkillSmith graph. Tasks are in dependency order. Each task runs one SkillSmith skill; read the live skill page first. Seance does not vendor skill text.\n\n");
        if (RepoRef.TryParse(target, out var repo)) sb.Append($"Target: {repo.FullName}\n\n");
        var n = 1;
        foreach (var slug in order)
        {
            var x = e[slug];
            sb.Append($"- [ ] {n}. Run `{x.Slug}`\n");
            sb.Append($"  - Skill page: {x.Url}\n");
            sb.Append("  - Install: " + (x.InstallCommand.Contains('\n') ? "see steering file skillsmith-graph.md" : $"`{x.InstallCommand}`") + "\n");
            if (incoming.TryGetValue(slug, out var from) && from.Count > 0)
                sb.Append($"  - Input: {Contract(x.Input ?? e[from[0]].Output)} from task(s) {string.Join(", ", from.Select(f => $"`{f}`"))}\n");
            else if (x.Input is not null)
                sb.Append($"  - Input: {Contract(x.Input)}. No upstream node is selected, so supply this artifact manually.\n");
            else sb.Append("  - Input: none\n");
            sb.Append($"  - Output: {Contract(x.Output)}\n");
            n++;
        }
        sb.Append("\n- [ ] " + n + ". Re-run the Seance autopsy (`seance_repo_autopsy`) and confirm the findings are resolved\n");
        return sb.ToString();
    }

    private static string Steering(IReadOnlyList<string> order, Dictionary<string, CatalogEntry> e, Dictionary<string, List<string>> incoming)
    {
        var sb = new StringBuilder();
        sb.Append("---\ninclusion: always\n---\n\n");
        sb.Append("# SkillSmith graph\n\n");
        sb.Append("This graph was planned by Seance. Always open the live skill page (or call the `skillsmith_get_skill` MCP tool) before running a skill; do not rely on remembered or copied skill text.\n\n");
        sb.Append("| Order | Skill | Live page | Takes | Hands off |\n|---|---|---|---|---|\n");
        var i = 1;
        foreach (var slug in order)
        {
            var x = e[slug];
            var takes = incoming.TryGetValue(slug, out var f) && f.Count > 0 ? Contract(x.Input ?? e[f[0]].Output) : Contract(x.Input);
            sb.Append($"| {i++} | `{x.Slug}`: {Clean(x.Description, 100)} | {x.Url} | {takes} | {Contract(x.Output)} |\n");
        }
        sb.Append("\n## Install commands\n\n");
        foreach (var slug in order)
            sb.Append($"### {e[slug].Slug}\n\n```\n{e[slug].InstallCommand}\n```\n\n");
        sb.Append("## Handoffs\n\n");
        var any = false;
        foreach (var slug in order)
            if (incoming.TryGetValue(slug, out var f))
                foreach (var from in f) { sb.Append($"- `{from}` → `{slug}`: {Contract(e[from].Output)}\n"); any = true; }
        if (!any) sb.Append("- No handoffs: the selected nodes are independent.\n");
        return sb.ToString();
    }

    private static string Hook(string? target)
    {
        var where = RepoRef.TryParse(target, out var r) ? r.Url : "this repository's GitHub origin remote";
        var hook = new
        {
            enabled = true,
            name = "Seance pre-ship autopsy",
            description = "Re-runs the Seance autopsy before shipping.",
            version = "1",
            when = new { type = "userTriggered" },
            then = new
            {
                type = "askAgent",
                prompt = $"Before shipping, call the Seance MCP tool `seance_repo_autopsy` for {where}. Report the vitality score and every Critical or Warning finding. If anything Critical remains, say the release should be held and list the SkillSmith nodes from .kiro/steering/skillsmith-graph.md that address it. Do not fix anything without asking.",
            },
        };
        return JsonSerializer.Serialize(hook, Pretty) + "\n";
    }
}
