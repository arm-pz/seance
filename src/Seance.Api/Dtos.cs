using System.Text.Json.Serialization;
using Seance.Core.Bundle;
using Seance.Core.Catalog;
using Seance.Core.Domain;
using Seance.Core.Verification;

namespace Seance.Api;

public sealed record RepoRequest(string? Repo);
public sealed record UrlRequest(string? Url);
public sealed record DomainRequest(string? Domain);
public sealed record PlanRequest(AutopsyReport? Report, IReadOnlyList<AutopsyReport>? Reports);

public sealed record CatalogCounts(int Skills, int Mods, int Workflows);

public sealed record CatalogResponse(
    CatalogStatus Status,
    DateTimeOffset FetchedAt,
    CatalogCounts Counts,
    IReadOnlyList<string> Warnings,
    DateTimeOffset? RetryAfter,
    IReadOnlyList<CatalogEntry> Skills,
    IReadOnlyList<CatalogEntry> Mods,
    IReadOnlyList<WorkflowEntry> Workflows,
    CatalogEntry? PrGraph);

public sealed record DnsInstruction(string Type, string Name, string Value);
public sealed record FileInstruction(string Url, string Content);

public sealed record ChallengeResponse(string Domain, string Token, DateTimeOffset ExpiresAt, DnsInstruction Dns, FileInstruction File)
{
    public static ChallengeResponse From(Challenge c) =>
        new(c.Domain, c.Token, c.ExpiresAt, new("TXT", c.DnsName, c.DnsValue), new(c.FileUrl, c.FileContent));
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(RepoRequest))]
[JsonSerializable(typeof(UrlRequest))]
[JsonSerializable(typeof(DomainRequest))]
[JsonSerializable(typeof(PlanRequest))]
[JsonSerializable(typeof(BundleRequest))]
[JsonSerializable(typeof(CatalogResponse))]
[JsonSerializable(typeof(ChallengeResponse))]
[JsonSerializable(typeof(VerificationResult))]
[JsonSerializable(typeof(AutopsyReport))]
[JsonSerializable(typeof(ExecutionGraph))]
[JsonSerializable(typeof(IReadOnlyList<SearchHit>))]
public sealed partial class ApiJsonContext : JsonSerializerContext;
