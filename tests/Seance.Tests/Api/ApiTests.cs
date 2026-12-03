using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Seance.Api;
using Seance.Core.Catalog;
using Seance.Core.Github;
using Seance.Core.Security;
using Seance.Core.Verification;
using Seance.Tests.Fakes;

namespace Seance.Tests.Api;

/// <summary>End-to-end tests through the real ASP.NET pipeline with every network dependency faked.</summary>
public class ApiTests
{
    private sealed class Txt : ITxtResolver
    {
        public string? Value;
        public Task<IReadOnlyList<string>> GetTxtAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Value is null ? [] : [Value]);
    }

    private sealed class Rig : IDisposable
    {
        public FakeGitHub GitHub = new() { Paths = ["src/a.cs"] };
        public Txt Txt = new();
        public readonly WebApplicationFactory<ApiExceptionHandler> Factory;
        public readonly HttpClient Client;

        public Rig()
        {
            var dns = new FakeDns().Add("example.com", "93.184.216.34");
            Factory = new WebApplicationFactory<ApiExceptionHandler>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            {
                s.RemoveAll<ISkillSmithCatalog>(); s.AddSingleton<ISkillSmithCatalog>(new FakeCatalog(TestData.Snapshot()));
                s.RemoveAll<IGitHubClient>(); s.AddSingleton<IGitHubClient>(GitHub);
                s.RemoveAll<ITxtResolver>(); s.AddSingleton<ITxtResolver>(Txt);
                s.RemoveAll<IDnsResolver>(); s.AddSingleton<IDnsResolver>(dns);
                s.RemoveAll<ISafeHttpFetcher>();
                s.AddSingleton<ISafeHttpFetcher>(new SafeHttpFetcher(new SsrfGuard(dns), ip => new FakeHandler((r, _) =>
                    r.RequestUri!.AbsolutePath == "/" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html></html>") }
                                                      : new HttpResponseMessage(HttpStatusCode.NotFound), ip)));
            }));
            Client = Factory.CreateClient();
        }

        public void Dispose() { Client.Dispose(); Factory.Dispose(); }
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task Health_static_ui_and_security_headers()
    {
        using var rig = new Rig();
        var h = await rig.Client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, h.StatusCode);
        Assert.Equal("nosniff", h.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("frame-ancestors 'none'", h.Headers.GetValues("Content-Security-Policy").Single());
        var page = await rig.Client.GetStringAsync("/");
        Assert.Contains("SEANCE", page);
    }

    [Fact]
    public async Task Catalog_reports_counts_derived_from_live_data()
    {
        using var rig = new Rig();
        var j = await Json(await rig.Client.GetAsync("/api/catalog"));
        Assert.Equal("Live", j.GetProperty("status").GetString());
        Assert.Equal(TestData.AllSlugs.Length, j.GetProperty("counts").GetProperty("skills").GetInt32());
    }

    [Fact]
    public async Task Repo_autopsy_validates_input_and_returns_report()
    {
        using var rig = new Rig();
        var bad = await rig.Client.PostAsJsonAsync("/api/autopsy/repo", new { repo = "https://evil.com/a/b" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("application/problem+json", bad.Content.Headers.ContentType!.MediaType);

        var ok = await rig.Client.PostAsJsonAsync("/api/autopsy/repo", new { repo = "owner/repo" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var j = await Json(ok);
        Assert.Equal("Repo", j.GetProperty("kind").GetString());
        Assert.InRange(j.GetProperty("vitalityScore").GetInt32(), 0, 99);

        rig.GitHub.Throw = new RepoNotFoundException("missing");
        Assert.Equal(HttpStatusCode.NotFound, (await rig.Client.PostAsJsonAsync("/api/autopsy/repo", new { repo = "owner/repo" })).StatusCode);
        rig.GitHub.Throw = new UpstreamRateLimitedException("limited", DateTimeOffset.UtcNow.AddMinutes(1));
        var rl = await rig.Client.PostAsJsonAsync("/api/autopsy/repo", new { repo = "owner/repo" });
        Assert.Equal(HttpStatusCode.TooManyRequests, rl.StatusCode);
        Assert.True(rl.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task Report_to_plan_to_bundle_zip()
    {
        using var rig = new Rig();
        var report = await Json(await rig.Client.PostAsJsonAsync("/api/autopsy/repo", new { repo = "owner/repo" }));
        var plan = await rig.Client.PostAsync("/api/plan", new StringContent($"{{\"report\":{report.GetRawText()}}}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, plan.StatusCode);
        var g = await Json(plan);
        var order = g.GetProperty("topologicalOrder").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["findable", "publish-pipeline", "upstream-check", "get-indexed"], order);

        var edges = g.GetProperty("edges").EnumerateArray().Select(e => new { from = e.GetProperty("from").GetString(), to = e.GetProperty("to").GetString() });
        var zip = await rig.Client.PostAsJsonAsync("/api/kiro-bundle", new { nodes = order, edges, target = "owner/repo" });
        Assert.Equal(HttpStatusCode.OK, zip.StatusCode);
        Assert.Equal("application/zip", zip.Content.Headers.ContentType!.MediaType);
        using var archive = new ZipArchive(await zip.Content.ReadAsStreamAsync());
        Assert.Equal(4, archive.Entries.Count);
    }

    [Fact]
    public async Task Plan_and_bundle_reject_bad_payloads()
    {
        using var rig = new Rig();
        Assert.Equal(HttpStatusCode.BadRequest, (await rig.Client.PostAsJsonAsync("/api/plan", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await rig.Client.PostAsync("/api/plan", new StringContent("{not json", System.Text.Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await rig.Client.PostAsJsonAsync("/api/kiro-bundle", new { nodes = new[] { "../../x" } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await rig.Client.PostAsJsonAsync("/api/kiro-bundle",
            new { nodes = new[] { "findable", "get-indexed" }, edges = new[] { new { from = "findable", to = "get-indexed" }, new { from = "get-indexed", to = "findable" } } })).StatusCode);
    }

    [Fact]
    public async Task Oversized_body_is_rejected()
    {
        using var rig = new Rig();
        var big = new StringContent("{\"repo\":\"" + new string('a', 70_000) + "\"}", System.Text.Encoding.UTF8, "application/json");
        var r = await rig.Client.PostAsync("/api/autopsy/repo", big);
        Assert.True(r.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest, r.StatusCode.ToString());
    }

    [Fact]
    public async Task Url_scan_is_refused_until_ownership_is_verified()
    {
        using var rig = new Rig();
        var refused = await rig.Client.PostAsJsonAsync("/api/autopsy/url", new { url = "example.com" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var init = await Json(await rig.Client.PostAsJsonAsync("/api/verify/init", new { domain = "example.com" }));
        Assert.Equal("_seance-verify.example.com", init.GetProperty("dns").GetProperty("name").GetString());
        Assert.Equal("https://example.com/.well-known/seance-verify.txt", init.GetProperty("file").GetProperty("url").GetString());

        var notYet = await Json(await rig.Client.PostAsJsonAsync("/api/verify/check", new { domain = "example.com" }));
        Assert.False(notYet.GetProperty("verified").GetBoolean());

        rig.Txt.Value = init.GetProperty("dns").GetProperty("value").GetString();
        var check = await Json(await rig.Client.PostAsJsonAsync("/api/verify/check", new { domain = "example.com" }));
        Assert.True(check.GetProperty("verified").GetBoolean());

        var scan = await rig.Client.PostAsJsonAsync("/api/autopsy/url", new { url = "example.com" });
        Assert.Equal(HttpStatusCode.OK, scan.StatusCode);
        var j = await Json(scan);
        Assert.Equal("Url", j.GetProperty("kind").GetString());
        Assert.Contains(j.GetProperty("findings").EnumerateArray(), f => f.GetProperty("signals").EnumerateArray().Any(s => s.GetString() == "web.missing-headers"));
    }

    [Fact]
    public async Task Verify_rejects_private_and_ip_targets()
    {
        using var rig = new Rig();
        foreach (var d in new[] { "localhost", "127.0.0.1", "169.254.169.254", "intranet", "svc.internal" })
            Assert.Equal(HttpStatusCode.BadRequest, (await rig.Client.PostAsJsonAsync("/api/verify/init", new { domain = d })).StatusCode);
    }

    [Fact]
    public async Task Scan_endpoints_are_rate_limited_per_client()
    {
        using var rig = new Rig();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++)
            codes.Add((await rig.Client.PostAsJsonAsync("/api/autopsy/repo", new { repo = "owner/repo" })).StatusCode);
        Assert.Equal(10, codes.Count(c => c == HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[^1]);
    }

    [Fact]
    public async Task Unknown_api_route_is_problem_404()
    {
        using var rig = new Rig();
        var r = await rig.Client.GetAsync("/api/nope");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }
}
