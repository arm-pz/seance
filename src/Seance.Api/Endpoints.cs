using Seance.Core.Bundle;
using Seance.Core.Catalog;
using Seance.Core.Domain;
using Seance.Core.Github;
using Seance.Core.Planning;
using Seance.Core.Preflight;
using Seance.Core.Verification;

namespace Seance.Api;

public static class Endpoints
{
    public const string ScanPolicy = "scan";
    public const int MaxReports = 4;
    public const int MaxFindings = 200;

    private static string ClientKey(HttpContext c) => c.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    public static void MapSeance(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).ExcludeFromDescription();

        var api = app.MapGroup("/api");

        api.MapGet("/catalog", async (ISkillSmithCatalog catalog, CancellationToken ct) =>
        {
            var s = await catalog.GetAsync(ct);
            if (s.IsEmpty) throw new CatalogUnavailableException(string.Join(" ", s.Warnings));
            return Results.Ok(new CatalogResponse(s.Status, s.FetchedAt, new(s.Skills.Count, s.Mods.Count, s.Workflows.Count),
                s.Warnings, s.RetryAfter, s.Skills, s.Mods, s.Workflows, s.PrGraph));
        });

        api.MapGet("/catalog/search", async (string? q, ISkillSmithCatalog catalog, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q) || q.Length > 100) throw new ArgumentException("Provide a search query of 1 to 100 characters.");
            return Results.Ok(await catalog.SearchAsync(q, ct));
        });

        api.MapPost("/autopsy/repo", async (RepoRequest req, IRepoAuditor auditor, CancellationToken ct) =>
            Results.Ok(await auditor.AuditAsync(req.Repo ?? "", ct))).RequireRateLimiting(ScanPolicy);

        api.MapPost("/plan", async (PlanRequest req, ISkillSmithCatalog catalog, IDynamicGraphPlanner planner, CancellationToken ct) =>
        {
            var reports = req.Reports ?? (req.Report is null ? [] : [req.Report]);
            if (reports.Count is 0 or > MaxReports) throw new ArgumentException($"Send between 1 and {MaxReports} reports.");
            foreach (var r in reports)
            {
                if (r.Findings is null || r.Findings.Count > MaxFindings) throw new ArgumentException($"A report may contain at most {MaxFindings} findings.");
                if (r.Findings.Any(f => f.Signals is null || f.Signals.Count > 10 || f.Signals.Any(s => s is null || s.Length > 64)))
                    throw new ArgumentException("Findings contain invalid signals.");
            }
            var snap = await catalog.GetAsync(ct);
            if (snap.IsEmpty) throw new CatalogUnavailableException("The SkillSmith catalogue is unavailable, so a graph cannot be planned right now.");
            return Results.Ok(planner.Plan(reports, snap));
        });

        api.MapPost("/verify/init", async (DomainRequest req, HttpContext c, IOwnershipVerifier v, CancellationToken ct) =>
            Results.Ok(ChallengeResponse.From(await v.InitAsync(ClientKey(c), req.Domain ?? "", ct)))).RequireRateLimiting(ScanPolicy);

        api.MapPost("/verify/check", async (DomainRequest req, HttpContext c, IOwnershipVerifier v, CancellationToken ct) =>
            Results.Ok(await v.CheckAsync(ClientKey(c), req.Domain ?? "", ct))).RequireRateLimiting(ScanPolicy);

        api.MapPost("/autopsy/url", async (UrlRequest req, HttpContext c, IOwnershipVerifier v, IUrlPreflightScanner scanner, CancellationToken ct) =>
        {
            // Unverified domains never reach the scanner: it only accepts a VerifiedDomain.
            var verified = await v.RequireVerifiedAsync(ClientKey(c), req.Url ?? "", ct);
            return Results.Ok(await scanner.ScanAsync(verified, ct));
        }).RequireRateLimiting(ScanPolicy);

        api.MapPost("/kiro-bundle", async (BundleRequest req, ISkillSmithCatalog catalog, IKiroBundleCompiler compiler, CancellationToken ct) =>
        {
            var snap = await catalog.GetAsync(ct);
            var zip = compiler.Compile(req, snap).ToZip();
            return Results.File(zip, "application/zip", "seance-kiro-bundle.zip");
        });

        api.MapFallback(() => Results.Problem(statusCode: 404, title: "Not found"));
    }
}
