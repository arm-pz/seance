using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Seance.Core.Bundle;
using Seance.Core.Catalog;
using Seance.Core.Github;
using Seance.Core.Planning;
using Seance.Core.Security;
using Seance.Core.Verification;

namespace Seance.Api;

/// <summary>Maps domain exceptions to RFC 7807 problem responses. Unknown errors become a generic 500 with no details.</summary>
public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext ctx, Exception ex, CancellationToken ct)
    {
        var (status, title, detail) = Map(ex, ctx);
        if (status >= 500) log.LogError(ex, "Unhandled error on {Path}", ctx.Request.Path);

        ctx.Response.StatusCode = status;
        var problem = new ProblemDetails { Status = status, Title = title, Detail = detail, Instance = ctx.Request.Path };
        if (ex is DomainNotVerifiedException dn) problem.Extensions["domain"] = dn.Domain;
        if (ex is UpstreamRateLimitedException rl)
        {
            var secs = Math.Max(1, (int)Math.Ceiling((rl.RetryAfter - DateTimeOffset.UtcNow).TotalSeconds));
            ctx.Response.Headers.RetryAfter = secs.ToString();
            problem.Extensions["retryAfter"] = rl.RetryAfter;
        }
        await ctx.Response.WriteAsJsonAsync(problem, ctx.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions,
            "application/problem+json", ct);
        return true;
    }

    private static (int, string, string) Map(Exception ex, HttpContext ctx) => ex switch
    {
        InvalidRepoInputException e => (400, "Invalid repository", e.Message),
        RepoNotFoundException e => (404, "Repository not found", e.Message),
        UpstreamRateLimitedException e => (429, "Upstream rate limit", e.Message),
        DomainNotVerifiedException e => (403, "Domain not verified", e.Message),
        InvalidBundleRequestException e => (400, "Invalid bundle request", e.Message),
        GraphCycleException e => (422, "Graph has a cycle", e.Message),
        SsrfBlockedException e => (400, "Target not allowed", e.Reason),
        ArgumentException e => (400, "Invalid request", e.Message),
        BadHttpRequestException e when e.StatusCode == 413 => (413, "Request too large", "The request body exceeds the 64 KB limit."),
        BadHttpRequestException e => (400, "Bad request", "The request could not be read."),
        JsonException => (400, "Invalid JSON", "The request body is not valid JSON for this endpoint."),
        CatalogUnavailableException e => (503, "SkillSmith catalogue unavailable", e.Message),
        GitHubException e => (502, "GitHub error", e.Message),
        KeyNotFoundException e => (404, "Not found", e.Message),
        OperationCanceledException when ctx.RequestAborted.IsCancellationRequested => (499, "Client closed request", ""),
        _ => (500, "Unexpected error", "Something went wrong. Please try again."),
    };
}
