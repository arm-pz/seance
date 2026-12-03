using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Seance.Core.Domain;
using Seance.Core.Preflight;
using Seance.Core.Security;
using Seance.Core.Verification;
using Seance.Tests.Fakes;

namespace Seance.Tests.Preflight;

public class PreflightTests
{
    private const string Page = "<html><body>app shell</body></html>";

    private static HttpResponseMessage Resp(HttpStatusCode c, string body = "", params (string, string)[] headers)
    {
        var r = new HttpResponseMessage(c) { Content = new StringContent(body) };
        foreach (var (k, v) in headers) r.Headers.TryAddWithoutValidation(k, v);
        return r;
    }

    private static readonly (string, string)[] GoodHeaders =
    [
        ("Strict-Transport-Security", "max-age=63072000"), ("Content-Security-Policy", "default-src 'self'; frame-ancestors 'none'"),
        ("X-Content-Type-Options", "nosniff"), ("Referrer-Policy", "no-referrer"),
    ];

    /// <summary>Healthy site: redirect on http, good headers, 404 for secrets, robots + sitemap present.</summary>
    private static HttpResponseMessage Healthy(HttpRequestMessage r)
    {
        var u = r.RequestUri!;
        if (u.Scheme == "http") return new(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("https://example.com/") } };
        return u.AbsolutePath switch
        {
            "/" => Resp(HttpStatusCode.OK, Page, GoodHeaders),
            "/robots.txt" => Resp(HttpStatusCode.OK, "User-agent: *\nDisallow:\nSitemap: https://example.com/sitemap.xml"),
            "/sitemap.xml" => Resp(HttpStatusCode.OK, "<?xml version=\"1.0\"?><urlset></urlset>"),
            _ => Resp(HttpStatusCode.NotFound),
        };
    }

    private static async Task<AutopsyReport> Scan(Func<HttpRequestMessage, HttpResponseMessage> site, FakeDns? dns = null)
    {
        var time = new FakeTimeProvider();
        dns ??= new FakeDns().Add("example.com", "93.184.216.34");
        var fetcher = new SafeHttpFetcher(new SsrfGuard(dns), ip => new FakeHandler((r, _) => site(r), ip));
        // Obtain a VerifiedDomain the only legitimate way: through the verifier.
        var txt = new StubTxt();
        var v = new OwnershipVerifier(new InMemoryTokenStore(time), txt, fetcher, time, Options.Create(new OwnershipOptions()));
        var ch = await v.InitAsync("c", "example.com", default);
        txt.Value = ch.DnsValue;
        await v.CheckAsync("c", "example.com", default);
        var vd = await v.RequireVerifiedAsync("c", "example.com", default);

        var scanner = new UrlPreflightScanner(fetcher,
            [new HttpsRedirectCheck(), new SecurityHeadersCheck(), new SensitivePathsCheck(), new RobotsSitemapCheck()],
            new FakeCatalog(TestData.Snapshot()), time, NullLogger<UrlPreflightScanner>.Instance);
        return await scanner.ScanAsync(vd, default);
    }

    private sealed class StubTxt : ITxtResolver
    {
        public string? Value;
        public Task<IReadOnlyList<string>> GetTxtAsync(string name, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Value is null ? [] : [Value]);
    }

    [Fact]
    public async Task Healthy_site_scores_100()
    {
        var r = await Scan(Healthy);
        Assert.Equal(TargetKind.Url, r.Kind);
        Assert.Equal("example.com", r.Target);
        Assert.All(r.Findings, f => Assert.Equal(Severity.Pass, f.Severity));
        Assert.Equal(100, r.VitalityScore);
    }

    [Fact]
    public async Task Exposed_env_is_critical_and_never_echoes_values()
    {
        var r = await Scan(req => req.RequestUri!.AbsolutePath == "/.env" ? Resp(HttpStatusCode.OK, "DB_PASSWORD=hunter2\nAPI_KEY=abc") : Healthy(req));
        var f = r.Findings.Single(x => x.Signals.Contains("web.exposed-env"));
        Assert.Equal(Severity.Critical, f.Severity);
        Assert.DoesNotContain("hunter2", f.Evidence + f.Detail);
        Assert.True(r.VitalityScore <= 80);
    }

    [Theory]
    [InlineData("ref: refs/heads/main\n")]
    [InlineData("0123456789abcdef0123456789abcdef01234567\n")]
    public async Task Exposed_git_head_is_critical(string body)
    {
        var r = await Scan(req => req.RequestUri!.AbsolutePath == "/.git/HEAD" ? Resp(HttpStatusCode.OK, body) : Healthy(req));
        Assert.Contains(r.Findings, f => f.Signals.Contains("web.exposed-git") && f.Severity == Severity.Critical);
    }

    [Fact]
    public async Task Catch_all_200_is_not_a_finding_but_missing_robots_and_sitemap_are()
    {
        var r = await Scan(req => req.RequestUri!.Scheme == "http" ? Healthy(req) : Resp(HttpStatusCode.OK, Page, GoodHeaders));
        Assert.DoesNotContain(r.Findings, f => f.Signals.Contains("web.exposed-env") || f.Signals.Contains("web.exposed-git"));
        Assert.Contains(r.Findings, f => f.Id == "web.probe/.env" && f.Severity == Severity.Pass && f.Detail.Contains("catch-all"));
        Assert.Contains(r.Findings, f => f.Signals.Contains("web.no-robots"));
        Assert.Contains(r.Findings, f => f.Signals.Contains("web.no-sitemap"));
    }

    [Fact]
    public async Task Blanket_403_is_inconclusive_not_pass()
    {
        var r = await Scan(req => req.RequestUri!.Scheme == "http" ? Healthy(req)
            : req.RequestUri.AbsolutePath == "/" ? Resp(HttpStatusCode.OK, Page, GoodHeaders)
            : req.RequestUri.AbsolutePath is "/robots.txt" or "/sitemap.xml" ? Healthy(req)
            : Resp(HttpStatusCode.Forbidden));
        Assert.Contains(r.Findings, f => f.Id == "web.probe/.env" && f.Severity == Severity.Inconclusive);
        Assert.Contains(r.Findings, f => f.Id == "web.probe/.git/HEAD" && f.Severity == Severity.Inconclusive);
    }

    [Fact]
    public async Task Missing_headers_and_no_https_redirect_are_warnings()
    {
        var r = await Scan(req => req.RequestUri!.Scheme == "http" ? Resp(HttpStatusCode.OK, Page)
            : req.RequestUri.AbsolutePath == "/" ? Resp(HttpStatusCode.OK, Page) : Healthy(req));
        var h = r.Findings.Single(f => f.Signals.Contains("web.missing-headers"));
        Assert.Contains("Strict-Transport-Security", h.Detail);
        Assert.Contains(r.Findings, f => f.Signals.Contains("web.no-https-redirect"));
    }

    [Fact]
    public async Task Redirect_to_a_different_host_does_not_count_as_https_redirect()
    {
        var r = await Scan(req => req.RequestUri!.Scheme == "http"
            ? new(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("https://other.example.org/") } }
            : Healthy(req));
        Assert.Contains(r.Findings, f => f.Signals.Contains("web.no-https-redirect"));
    }

    [Fact]
    public async Task Unreachable_site_is_inconclusive_everywhere_without_crashing()
    {
        var r = await Scan(_ => throw new HttpRequestException("refused"));
        Assert.DoesNotContain(r.Findings, f => f.Severity is Severity.Critical or Severity.Warning);
        Assert.Contains(r.Findings, f => f.Severity == Severity.Inconclusive);
        Assert.True(r.VitalityScore < 100);
    }

    [Fact]
    public async Task Every_request_stays_on_the_verified_host()
    {
        var hosts = new HashSet<string>();
        await Scan(req => { hosts.Add(req.RequestUri!.Host); return Healthy(req); });
        Assert.Equal(["example.com"], hosts);
    }

    [Fact]
    public async Task Private_dns_answer_blocks_all_requests()
    {
        var calls = 0;
        // Verified via DNS TXT, but the host resolves to a private address: the scan must make no HTTP request.
        var r = await Scan(req => { calls++; return Healthy(req); }, new FakeDns().Add("example.com", "10.1.2.3"));
        Assert.Equal(0, calls);
        Assert.All(r.Findings, f => Assert.Equal(Severity.Inconclusive, f.Severity));
    }
}
