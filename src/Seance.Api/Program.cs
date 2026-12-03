using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Seance.Api;
using Seance.Core;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSeanceCore();
// No-op locally and in containers; on AWS Lambda (behind an HTTP API) it swaps Kestrel for the Lambda runtime.
builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi, o =>
    o.RegisterResponseContentEncodingForContentType("application/zip", Amazon.Lambda.AspNetCoreServer.ResponseContentEncoding.Base64));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, ApiJsonContext.Default);
    o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

builder.WebHost.ConfigureKestrel(o =>
{
    o.AddServerHeader = false;
    o.Limits.MaxRequestBodySize = 64 * 1024;
});

// Per-client-IP rate limits. Scan endpoints are much tighter than the global API limit.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    static string Ip(HttpContext c) => c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    o.AddPolicy(Endpoints.ScanPolicy, c => RateLimitPartition.GetFixedWindowLimiter(Ip(c),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(c =>
        c.Request.Path.StartsWithSegments("/api")
            ? RateLimitPartition.GetFixedWindowLimiter(Ip(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
            : RateLimitPartition.GetNoLimiter("static"));
    o.OnRejected = async (ctx, ct) =>
    {
        if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var ra)) ctx.HttpContext.Response.Headers.RetryAfter = ((int)ra.TotalSeconds).ToString();
        else ctx.HttpContext.Response.Headers.RetryAfter = "60";
        ctx.HttpContext.Response.ContentType = "application/problem+json";
        await ctx.HttpContext.Response.WriteAsync("{\"status\":429,\"title\":\"Too many requests\",\"detail\":\"Slow down and retry shortly.\"}", ct);
    };
});

// Behind App Runner (or any single proxy) the client IP arrives in X-Forwarded-For. ForwardLimit = 1
// takes the entry appended by the trusted proxy, so a client-supplied header cannot spoof its IP.
if (string.Equals(Environment.GetEnvironmentVariable("SEANCE_BEHIND_PROXY"), "true", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = 1;
        o.KnownNetworks.Clear();
        o.KnownProxies.Clear();
    });
}

var app = builder.Build();

if (string.Equals(Environment.GetEnvironmentVariable("SEANCE_BEHIND_PROXY"), "true", StringComparison.OrdinalIgnoreCase))
    app.UseForwardedHeaders();

app.UseExceptionHandler();

// Kestrel enforces the 64 KB body limit locally; on Lambda there is no Kestrel, so check Content-Length too.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.ContentLength > 64 * 1024)
    {
        ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        ctx.Response.ContentType = "application/problem+json";
        await ctx.Response.WriteAsync("{\"status\":413,\"title\":\"Request too large\",\"detail\":\"The request body exceeds the 64 KB limit.\"}");
        return;
    }
    await next();
});

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    h["Content-Security-Policy"] = "default-src 'self'; script-src 'self' https://cdn.tailwindcss.com; style-src 'self' 'unsafe-inline'; " +
                                   "img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    if (ctx.Request.IsHttps) h["Strict-Transport-Security"] = "max-age=31536000";
    await next();
});

app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapSeance();

app.Run();

public partial class Program;
