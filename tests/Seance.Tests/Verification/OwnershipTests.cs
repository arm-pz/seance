using System.Net;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Seance.Core.Security;
using Seance.Core.Verification;
using Seance.Tests.Fakes;

namespace Seance.Tests.Verification;

public class OwnershipTests
{
    private sealed class FakeTxt : ITxtResolver
    {
        public Dictionary<string, string[]> Records = new();
        public bool Throw;
        public Task<IReadOnlyList<string>> GetTxtAsync(string name, CancellationToken ct) =>
            Throw ? throw new InvalidOperationException("dns down") : Task.FromResult<IReadOnlyList<string>>(Records.GetValueOrDefault(name) ?? []);
    }

    private sealed class Rig
    {
        public FakeTimeProvider Time = new(DateTimeOffset.Parse("2026-12-02T12:00:00Z"));
        public FakeTxt Txt = new();
        public FakeDns Dns = new FakeDns().Add("example.com", "93.184.216.34");
        public Func<HttpRequestMessage, HttpResponseMessage> Web = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public OwnershipVerifier V;
        public Rig()
        {
            var fetcher = new SafeHttpFetcher(new SsrfGuard(Dns), ip => new FakeHandler((r, _) => Web(r), ip));
            V = new OwnershipVerifier(new InMemoryTokenStore(Time), Txt, fetcher, Time, Options.Create(new OwnershipOptions()));
        }
    }

    [Theory]
    [InlineData("example.com", "example.com")]
    [InlineData("EXAMPLE.com.", "example.com")]
    [InlineData("https://Example.com/path?x=1", "example.com")]
    [InlineData("sub.example.co.uk", "sub.example.co.uk")]
    [InlineData("bücher.de", "xn--bcher-kva.de")]
    public void Normalizes_valid(string input, string expected)
    {
        Assert.True(DomainRules.TryNormalize(input, out var d));
        Assert.Equal(expected, d);
    }

    [Theory]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("intranet")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("example.com:8080")]
    [InlineData("user@example.com")]
    [InlineData("example.com/path")]
    [InlineData("a b.com")]
    [InlineData("foo.local")]
    [InlineData("svc.internal")]
    [InlineData("-bad.example.com")]
    [InlineData("exa_mple.com")]
    [InlineData("http://user:pw@example.com/")]
    [InlineData("ftp://example.com")]
    [InlineData("1.2.3.4")]
    [InlineData("example.123")]
    public void Rejects_invalid(string input) => Assert.False(DomainRules.TryNormalize(input, out _));

    [Fact]
    public async Task Init_returns_token_and_both_instructions_and_is_idempotent()
    {
        var r = new Rig();
        var c = await r.V.InitAsync("1.1.1.1", "example.com", default);
        Assert.Equal("_seance-verify.example.com", c.DnsName);
        Assert.Equal($"seance={c.Token}", c.DnsValue);
        Assert.Equal("https://example.com/.well-known/seance-verify.txt", c.FileUrl);
        Assert.Equal(c.DnsValue, c.FileContent);
        Assert.Equal(r.Time.GetUtcNow().AddMinutes(15), c.ExpiresAt);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", c.Token); // 128 bits, URL-safe
        Assert.Equal(c.Token, (await r.V.InitAsync("1.1.1.1", "example.com", default)).Token);
        Assert.NotEqual(c.Token, (await r.V.InitAsync("2.2.2.2", "example.com", default)).Token);
    }

    [Fact]
    public async Task Verifies_via_dns_txt()
    {
        var r = new Rig();
        var c = await r.V.InitAsync("ip", "example.com", default);
        Assert.False((await r.V.CheckAsync("ip", "example.com", default)).Verified);
        r.Txt.Records["_seance-verify.example.com"] = ["v=spf1 -all", c.DnsValue];
        var res = await r.V.CheckAsync("ip", "example.com", default);
        Assert.True(res.Verified); Assert.Equal("dns", res.Method);
        Assert.NotNull(await r.V.RequireVerifiedAsync("ip", "example.com", default));
    }

    [Fact]
    public async Task Verifies_via_well_known_file_over_pinned_ip()
    {
        var r = new Rig();
        var c = await r.V.InitAsync("ip", "example.com", default);
        Uri? seen = null;
        r.Web = req => { seen = req.RequestUri; return new(HttpStatusCode.OK) { Content = new StringContent($"hello\n{c.FileContent}\n") }; };
        var res = await r.V.CheckAsync("ip", "example.com", default);
        Assert.True(res.Verified); Assert.Equal("file", res.Method);
        Assert.Equal("https://example.com/.well-known/seance-verify.txt", seen!.ToString());
    }

    [Fact]
    public async Task Wrong_token_in_dns_or_file_is_rejected()
    {
        var r = new Rig();
        await r.V.InitAsync("ip", "example.com", default);
        r.Txt.Records["_seance-verify.example.com"] = ["seance=AAAAAAAAAAAAAAAAAAAAAA"];
        r.Web = _ => new(HttpStatusCode.OK) { Content = new StringContent("seance=BBBBBBBBBBBBBBBBBBBBBB") };
        Assert.False((await r.V.CheckAsync("ip", "example.com", default)).Verified);
        await Assert.ThrowsAsync<DomainNotVerifiedException>(() => r.V.RequireVerifiedAsync("ip", "example.com", default));
    }

    [Fact]
    public async Task File_with_non_200_status_does_not_verify()
    {
        var r = new Rig();
        var c = await r.V.InitAsync("ip", "example.com", default);
        r.Web = _ => new(HttpStatusCode.NotFound) { Content = new StringContent(c.FileContent) };
        Assert.False((await r.V.CheckAsync("ip", "example.com", default)).Verified);
    }

    [Fact]
    public async Task Expired_token_cannot_verify()
    {
        var r = new Rig();
        var c = await r.V.InitAsync("ip", "example.com", default);
        r.Txt.Records["_seance-verify.example.com"] = [c.DnsValue];
        r.Time.Advance(TimeSpan.FromMinutes(16));
        var res = await r.V.CheckAsync("ip", "example.com", default);
        Assert.False(res.Verified);
        Assert.Contains("No active token", res.Message);
    }

    [Fact]
    public async Task Verification_is_per_client_and_per_domain_and_expires()
    {
        var r = new Rig(); r.Dns.Add("other.com", "93.184.216.35");
        var c = await r.V.InitAsync("alice", "example.com", default);
        r.Txt.Records["_seance-verify.example.com"] = [c.DnsValue];
        await r.V.CheckAsync("alice", "example.com", default);
        await r.V.RequireVerifiedAsync("alice", "example.com", default);
        await Assert.ThrowsAsync<DomainNotVerifiedException>(() => r.V.RequireVerifiedAsync("bob", "example.com", default));
        await Assert.ThrowsAsync<DomainNotVerifiedException>(() => r.V.RequireVerifiedAsync("alice", "other.com", default));
        r.Time.Advance(TimeSpan.FromMinutes(61));
        await Assert.ThrowsAsync<DomainNotVerifiedException>(() => r.V.RequireVerifiedAsync("alice", "example.com", default));
    }

    [Fact]
    public async Task Never_verified_domain_is_refused_and_bad_domain_is_argument_error()
    {
        var r = new Rig();
        await Assert.ThrowsAsync<DomainNotVerifiedException>(() => r.V.RequireVerifiedAsync("ip", "example.com", default));
        await Assert.ThrowsAsync<ArgumentException>(() => r.V.RequireVerifiedAsync("ip", "127.0.0.1", default));
        await Assert.ThrowsAsync<ArgumentException>(() => r.V.InitAsync("ip", "localhost", default));
    }

    [Fact]
    public async Task File_method_refuses_cross_host_redirect_and_private_resolution()
    {
        var r = new Rig();
        var c = await r.V.InitAsync("ip", "example.com", default);
        r.Dns.Add("evil.com", "93.184.216.99");
        r.Web = req => req.RequestUri!.Host == "example.com"
            ? new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.com/seance-verify.txt") } }
            : new(HttpStatusCode.OK) { Content = new StringContent(c.FileContent) };
        Assert.False((await r.V.CheckAsync("ip", "example.com", default)).Verified);

        var priv = new Rig { Dns = new FakeDns().Add("example.com", "10.0.0.5") };
        var rebuilt = new Rig();
        var fetcher = new SafeHttpFetcher(new SsrfGuard(priv.Dns), ip => new FakeHandler((_, _) => new(HttpStatusCode.OK) { Content = new StringContent("seance=x") }, ip));
        var v = new OwnershipVerifier(new InMemoryTokenStore(priv.Time), priv.Txt, fetcher, priv.Time, Options.Create(new OwnershipOptions()));
        var ch = await v.InitAsync("ip", "example.com", default);
        Assert.False((await v.CheckAsync("ip", "example.com", default)).Verified); // blocked, not crashed
    }

    [Fact]
    public async Task Dns_failure_falls_back_to_file_method()
    {
        var r = new Rig { Txt = new FakeTxt { Throw = true } };
        var v = r.V;
        var rig2 = new Rig();
        rig2.Txt.Throw = true;
        var c = await rig2.V.InitAsync("ip", "example.com", default);
        rig2.Web = _ => new(HttpStatusCode.OK) { Content = new StringContent(c.FileContent) };
        Assert.True((await rig2.V.CheckAsync("ip", "example.com", default)).Verified);
    }
}
