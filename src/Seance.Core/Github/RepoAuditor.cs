using Microsoft.Extensions.Logging;
using Seance.Core.Catalog;
using Seance.Core.Domain;

namespace Seance.Core.Github;

public sealed record ScoreWeights(int Critical = 20, int Warning = 7, int Inconclusive = 2)
{
    public static readonly ScoreWeights Default = new();

    public int Score(IEnumerable<Finding> findings)
    {
        var s = 100;
        foreach (var f in findings)
            s -= f.Severity switch
            {
                Severity.Critical => Critical,
                Severity.Warning => Warning,
                Severity.Inconclusive => Inconclusive,
                _ => 0,
            };
        return Math.Clamp(s, 0, 100);
    }
}

public interface IRepoAuditor
{
    Task<AutopsyReport> AuditAsync(string repoInput, CancellationToken ct);
}

public sealed class InvalidRepoInputException(string message) : Exception(message);

public sealed class RepoAuditor(IGitHubClient gh, IEnumerable<IAutopsyCheck> checks, ISkillSmithCatalog catalog,
    TimeProvider time, ILogger<RepoAuditor> log) : IRepoAuditor
{
    public async Task<AutopsyReport> AuditAsync(string repoInput, CancellationToken ct)
    {
        if (!RepoRef.TryParse(repoInput, out var repo))
            throw new InvalidRepoInputException("Enter a public repository as 'owner/repo' or a https://github.com/owner/repo URL.");

        var info = await gh.GetRepoAsync(repo, ct).ConfigureAwait(false);
        if (info.IsPrivate) throw new RepoNotFoundException("Private repositories are not supported.");

        var treeTask = gh.GetTreeAsync(repo, info.DefaultBranch, ct);
        var pullsTask = gh.GetOpenPullsAsync(repo, ct);
        await Task.WhenAll(treeTask, pullsTask).ConfigureAwait(false);
        var ctx = new RepoContext(repo, info, await treeTask.ConfigureAwait(false), await pullsTask.ConfigureAwait(false), gh);

        var results = await Task.WhenAll(checks.Select(c => RunOne(c, ctx, ct))).ConfigureAwait(false);
        var findings = results.SelectMany(r => r).ToList();
        if (info.Archived)
            findings.Add(new Finding("repo.archived", "Discovery & docs", Severity.Warning, "Repository is archived",
                "Archived repositories are read-only and signal that the project is not maintained.", null, ["discovery.archived"]));

        var status = CatalogStatus.Degraded;
        try { status = (await catalog.GetAsync(ct).ConfigureAwait(false)).Status; } catch (Exception e) when (e is not OperationCanceledException) { }

        var ordered = findings.OrderBy(f => f.Severity).ThenBy(f => f.Category, StringComparer.Ordinal).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
        return new AutopsyReport(repo.FullName, TargetKind.Repo, ScoreWeights.Default.Score(ordered), ordered, time.GetUtcNow(), status);
    }

    private async Task<IReadOnlyList<Finding>> RunOne(IAutopsyCheck c, RepoContext ctx, CancellationToken ct)
    {
        try { return await c.RunAsync(ctx, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not (OperationCanceledException or UpstreamRateLimitedException))
        {
            log.LogWarning(e, "Check {Check} failed", c.Name);
            return [new Finding($"check-failed.{c.Name}", "Internal", Severity.Inconclusive, $"Check '{c.Name}' could not run",
                "An unexpected error stopped this check; it is not counted as a pass.", null, [])];
        }
    }
}
