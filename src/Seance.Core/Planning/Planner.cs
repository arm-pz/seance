using Seance.Core.Catalog;
using Seance.Core.Domain;

namespace Seance.Core.Planning;

public sealed class GraphCycleException(string message) : Exception(message);

public static class GraphValidator
{
    /// <summary>Kahn's algorithm. Ties are broken by node order so the result is deterministic.</summary>
    public static IReadOnlyList<string> TopologicalOrder(IReadOnlyList<string> nodes, IReadOnlyList<(string From, string To)> edges)
    {
        var index = nodes.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i, StringComparer.Ordinal);
        if (index.Count != nodes.Count) throw new ArgumentException("Duplicate node slugs.");
        var indeg = nodes.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
        var adj = nodes.ToDictionary(n => n, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var (f, t) in edges.Distinct())
        {
            if (!index.ContainsKey(f) || !index.ContainsKey(t)) throw new ArgumentException($"Edge references unknown node: {f} -> {t}");
            if (f == t) throw new GraphCycleException($"Self-loop on '{f}'.");
            adj[f].Add(t); indeg[t]++;
        }
        var ready = new SortedSet<(int, string)>(nodes.Where(n => indeg[n] == 0).Select(n => (index[n], n)));
        var order = new List<string>();
        while (ready.Count > 0)
        {
            var (_, n) = ready.Min; ready.Remove(ready.Min);
            order.Add(n);
            foreach (var m in adj[n]) if (--indeg[m] == 0) ready.Add((index[m], m));
        }
        if (order.Count != nodes.Count)
            throw new GraphCycleException("The graph has a cycle involving: " + string.Join(", ", nodes.Except(order)));
        return order;
    }

    public static IReadOnlyList<string> Validate(ExecutionGraph g) =>
        TopologicalOrder(g.Nodes.Select(n => n.Slug).ToList(), g.Edges.Select(e => (e.From, e.To)).ToList());
}

public interface IDynamicGraphPlanner
{
    ExecutionGraph Plan(AutopsyReport report, CatalogSnapshot catalog);
    ExecutionGraph Plan(IReadOnlyList<AutopsyReport> reports, CatalogSnapshot catalog);
}

public sealed class DynamicGraphPlanner : IDynamicGraphPlanner
{
    private sealed record Template(string Id, string WorkflowSlug, string[] TriggerPrefixes, (string Slug, string? Role)[] Chain, bool PrGraph = false);

    // Explicit trigger table: extending coverage means adding a row (and a test).
    private static readonly Template[] Templates =
    [
        new("bloom", "get-found", ["discovery.", "seo."],
            [("findable", null), ("publish-pipeline", null), ("upstream-check", null), ("get-indexed", null)]),
        new("espresso", "launch-safely", ["web."],
            [("web-preflight", null), ("pre-ship-security-red-team", null), ("pre-ship-performance-audit", null), ("release-gate-chair", null)]),
        new("pr-graph", "pr-graph", ["pr.stacked", "pr.many-open"],
            [(PrGraphContracts.ReviewerSlug, "pr-reviewer"), (PrGraphContracts.FixerSlug, "pr-fixer"), (PrGraphContracts.GateSlug, "merge-gate")], PrGraph: true),
    ];

    /// <summary>Edges implied by the known chains when only a set of node slugs is given (adjacent chain members that are both selected).</summary>
    public static IReadOnlyList<(string From, string To)> InferEdges(IEnumerable<string> slugs)
    {
        var set = slugs.ToHashSet(StringComparer.Ordinal);
        var edges = new List<(string, string)>();
        foreach (var t in Templates)
        {
            string? prev = null;
            foreach (var (slug, _) in t.Chain)
            {
                if (!set.Contains(slug)) continue;
                if (prev is not null && !edges.Contains((prev, slug))) edges.Add((prev, slug));
                prev = slug;
            }
        }
        return edges;
    }

    public ExecutionGraph Plan(AutopsyReport report, CatalogSnapshot catalog) => Plan([report], catalog);

    public ExecutionGraph Plan(IReadOnlyList<AutopsyReport> reports, CatalogSnapshot catalog)
    {
        var warnings = new List<string>(catalog.Warnings.Where(w => catalog.Status != CatalogStatus.Live));
        if (catalog.IsEmpty)
        {
            warnings.Add("The SkillSmith catalogue is unavailable, so no graph could be planned.");
            return new ExecutionGraph([], [], [], warnings, catalog.Status);
        }

        var active = reports.SelectMany(r => r.Findings).Where(f => f.Severity is Severity.Critical or Severity.Warning).ToList();
        var signalToFindings = active.SelectMany(f => f.Signals.Select(s => (Signal: s, f.Id)))
            .GroupBy(x => x.Signal).ToDictionary(g => g.Key, g => g.Select(x => x.Id).Distinct().ToList(), StringComparer.Ordinal);

        var nodes = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
        var order = new List<string>();
        var edges = new List<GraphEdge>();
        var covered = new HashSet<string>(StringComparer.Ordinal);

        foreach (var t in Templates)
        {
            var triggers = signalToFindings.Keys.Where(s => t.TriggerPrefixes.Any(p => s.StartsWith(p, StringComparison.Ordinal))).OrderBy(s => s, StringComparer.Ordinal).ToList();
            if (triggers.Count == 0) continue; // pruned: nothing in the report calls for this subgraph
            foreach (var s in triggers) covered.Add(s);

            var reasons = triggers.SelectMany(s => signalToFindings[s]).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
            var wf = catalog.FindWorkflow(t.WorkflowSlug);
            var brew = wf?.Display ?? (t.PrGraph ? "PR Graph" : t.WorkflowSlug);
            if (wf is not null) WarnOnDrift(t, wf, warnings);

            string? prev = null;
            var skipped = false;
            foreach (var (slug, role) in t.Chain)
            {
                var entry = catalog.Find(slug);
                if (entry is null)
                {
                    warnings.Add($"'{slug}' is not in the live SkillSmith catalogue; it was left out of the {brew} subgraph.");
                    skipped = true;
                    continue; // prev stays, so the next present node is bridged to it
                }
                if (!nodes.TryGetValue(slug, out var node))
                {
                    node = new GraphNode(slug, entry.Type, role is null ? entry.Title : $"{role} ({entry.Title})", entry.Url, entry.InstallCommand,
                        entry.Input, entry.Output, brew, reasons);
                    nodes[slug] = node; order.Add(slug);
                }
                else nodes[slug] = node with { Reasons = node.Reasons.Concat(reasons).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList() };

                if (prev is not null && prev != slug && !edges.Any(e => e.From == prev && e.To == slug))
                {
                    var contract = nodes[prev].Output;
                    if (skipped && contract is not null) contract = contract with { Inferred = true };
                    edges.Add(new GraphEdge(prev, slug, contract));
                    nodes[slug] = nodes[slug] with { Input = nodes[slug].Input ?? contract };
                }
                prev = slug;
                skipped = false;
            }
        }

        var unmapped = signalToFindings.Keys.Where(s => !covered.Contains(s)).OrderBy(s => s, StringComparer.Ordinal).ToList();
        if (unmapped.Count > 0)
            warnings.Add("No SkillSmith node covers these findings (fix them directly): " + string.Join(", ", unmapped) + ".");

        var ordered = order.Select(s => nodes[s]).ToList();
        var topo = GraphValidator.TopologicalOrder(order, edges.Select(e => (e.From, e.To)).ToList());
        return new ExecutionGraph(ordered, edges, topo, warnings.Distinct().ToList(), catalog.Status);
    }

    private static void WarnOnDrift(Template t, WorkflowEntry wf, List<string> warnings)
    {
        if (t.PrGraph || wf.Chain.Count == 0) return;
        var live = wf.Chain.Select(s => s[0]).ToList();
        var planned = t.Chain.Select(c => c.Slug).ToList();
        if (!live.SequenceEqual(planned))
            warnings.Add($"Live {wf.Display} now lists {string.Join(" → ", live)}; Seance planned {string.Join(" → ", planned)}. Check the workflow page.");
    }
}
