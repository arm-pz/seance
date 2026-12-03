namespace Seance.Core.Domain;

public enum Severity { Critical, Warning, Pass, Inconclusive }

public enum TargetKind { Repo, Url }

public enum CatalogStatus { Live, Stale, Degraded }

public enum NodeType { Skill, Workflow, Mod, PrGraph }

public sealed record Finding(
    string Id,
    string Category,
    Severity Severity,
    string Title,
    string Detail,
    string? Evidence,
    IReadOnlyList<string> Signals);

public sealed record AutopsyReport(
    string Target,
    TargetKind Kind,
    int VitalityScore,
    IReadOnlyList<Finding> Findings,
    DateTimeOffset At,
    CatalogStatus CatalogStatus);

public sealed record ArtifactContract(string Name, string MediaType, bool Inferred = false);

public sealed record GraphNode(
    string Slug,
    NodeType Type,
    string Title,
    string SkillsmithUrl,
    string InstallCommand,
    ArtifactContract? Input,
    ArtifactContract? Output,
    string Brew,
    IReadOnlyList<string> Reasons);

public sealed record GraphEdge(string From, string To, ArtifactContract? Contract);

public sealed record ExecutionGraph(
    IReadOnlyList<GraphNode> Nodes,
    IReadOnlyList<GraphEdge> Edges,
    IReadOnlyList<string> TopologicalOrder,
    IReadOnlyList<string> Warnings,
    CatalogStatus CatalogStatus);
