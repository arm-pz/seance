using System.Net;
using Seance.Core.Security;
using Seance.Tests.Fakes;

namespace Seance.Tests.Security;

public class SafeHttpFetcherTests
{
    private static HttpResponseMessage Ok(string body = "hi") => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage Redirect(string to) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(to, UriKind.RelativeOrAbsolute) } };

    private static SafeHttpFetcher Fetcher(FakeDns dns, Func<HttpRequestMessage, IPAddress, HttpResponseMessage> respond) =>
        new(new SsrfGuard(dns), ip => new FakeHandler(respond, ip));

    [Fact]
    public async Task Fetches_public_url_and_connects_to_validated_ip()
    {
        var dns = new FakeDns().Add("good.example.com", "93.184.216.34");
        IPAddress? used = null;
        var f = Fetcher(dns, (_, ip) => { used = ip; return Ok("hello"); });
        var r = await f.GetAsync(new Uri("https://good.example.com/"), null, default);
        Assert.Equal("hello", r.BodyText);
        Assert.Equal(IPAddress.Parse("93.184.216.34"), used);
    }

    [Fact]
    public async Task Redirect_to_private_target_is_blocked()
    {
        var dns = new FakeDns().Add("good.example.com", "93.184.216.34");
        var f = Fetcher(dns, (_, _) => Redirect("http://169.254.169.254/latest/meta-data/"));
        await Assert.ThrowsAsync<SsrfBlockedException>(() => f.GetAsync(new Uri("https://good.example.com/"), null, default));
    }

    [Fact]
    public async Task Redirect_to_host_resolving_private_is_blocked()
    {
        var dns = new FakeDns().Add("good.example.com", "93.184.216.34").Add("sneaky.example.com", "10.0.0.8");
        var f = Fetcher(dns, (_, _) => Redirect("https://sneaky.example.com/"));
        await Assert.ThrowsAsync<SsrfBlockedException>(() => f.GetAsync(new Uri("https://good.example.com/"), null, default));
    }

    [Fact]
    public async Task Redirect_to_file_scheme_is_blocked()
    {
        var dns = new FakeDns().Add("good.example.com", "93.184.216.34");
        var f = Fetcher(dns, (_, _) => Redirect("file:///etc/passwd"));
        await Assert.ThrowsAsync<SsrfBlockedException>(() => f.GetAsync(new Uri("https://good.example.com/"), null, default));
    }

    [Fact]
    public async Task Public_redirect_is_followed_and_revalidated()
    {
        var dns = new FakeDns().Add("a.example.com", "93.184.216.34").Add("b.example.com", "93.184.216.35");
        var f = Fetcher(dns, (req, _) => req.RequestUri!.Host == "a.example.com" ? Redirect("https://b.example.com/x") : Ok("done"));
        var r = await f.GetAsync(new Uri("https://a.example.com/"), null, default);
        Assert.Equal("done", r.BodyText);
        Assert.Equal(2, dns.Lookups.Count);
        Assert.Equal(2, r.RedirectChain.Count);
    }

    [Fact]
    public async Task Redirect_loop_is_capped()
    {
        var dns = new FakeDns().Add("a.example.com", "93.184.216.34");
        var f = Fetcher(dns, (_, _) => Redirect("https://a.example.com/again"));
        await Assert.ThrowsAsync<SsrfBlockedException>(() => f.GetAsync(new Uri("https://a.example.com/"), null, default));
    }

    [Fact]
    public async Task Same_host_only_refuses_cross_host_redirect()
    {
        var dns = new FakeDns().Add("a.example.com", "93.184.216.34").Add("b.example.com", "93.184.216.35");
        var f = Fetcher(dns, (_, _) => Redirect("https://b.example.com/"));
        await Assert.ThrowsAsync<SsrfBlockedException>(() =>
            f.GetAsync(new Uri("https://a.example.com/"), new SafeFetchOptions { SameHostRedirectsOnly = true }, default));
    }

    [Fact]
    public async Task DnsRebinding_second_lookup_private_is_blocked_on_redirect_hop()
    {
        // First answer public, later answer private: the second hop must fail.
        var dns = new FakeDns().Add("rebind.example.com", "93.184.216.34").Add("rebind.example.com", "127.0.0.1");
        var f = Fetcher(dns, (_, _) => Redirect("https://rebind.example.com/next"));
        await Assert.ThrowsAsync<SsrfBlockedException>(() => f.GetAsync(new Uri("https://rebind.example.com/"), null, default));
    }

    [Fact]
    public async Task Body_is_capped_and_marked_truncated()
    {
        var dns = new FakeDns().Add("big.example.com", "93.184.216.34");
        var f = Fetcher(dns, (_, _) => Ok(new string('a', 300_000)));
        var r = await f.GetAsync(new Uri("https://big.example.com/"), null, default);
        Assert.Equal(256 * 1024, r.Body.Length);
        Assert.True(r.Truncated);
    }

    [Fact]
    public async Task Small_body_is_not_truncated()
    {
        var dns = new FakeDns().Add("ok.example.com", "93.184.216.34");
        var f = Fetcher(dns, (_, _) => Ok("tiny"));
        var r = await f.GetAsync(new Uri("https://ok.example.com/"), null, default);
        Assert.False(r.Truncated);
    }

    [Fact]
    public async Task Slow_response_times_out()
    {
        var dns = new FakeDns().Add("slow.example.com", "93.184.216.34");
        var f = Fetcher(dns, (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new SlowContent(TimeSpan.FromSeconds(10)) });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.GetAsync(new Uri("https://slow.example.com/"), new SafeFetchOptions { Timeout = TimeSpan.FromMilliseconds(200) }, default));
    }
}
