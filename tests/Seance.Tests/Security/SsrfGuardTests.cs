using System.Net;
using Seance.Core.Security;
using Seance.Tests.Fakes;

namespace Seance.Tests.Security;

public class SsrfGuardTests
{
    private static SsrfGuard Guard(FakeDns dns) => new(dns);

    [Theory]
    [InlineData("ftp://example.com/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://example.com/")]
    [InlineData("http://example.com:8080/")]
    [InlineData("https://example.com:22/")]
    [InlineData("http://user:pw@example.com/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://localhost/")]
    [InlineData("http://foo.localhost/")]
    [InlineData("http://printer.local/")]
    [InlineData("http://intranet/")]
    [InlineData("http://svc.internal/")]
    public async Task Rejects_bad_urls_before_dns(string url)
    {
        var dns = new FakeDns();
        await Assert.ThrowsAsync<SsrfBlockedException>(() => Guard(dns).ValidateAsync(new Uri(url), default));
        Assert.Empty(dns.Lookups);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:192.168.0.1")]
    public async Task Rejects_hosts_resolving_to_blocked_ip(string ip)
    {
        var dns = new FakeDns().Add("evil.example.com", ip);
        await Assert.ThrowsAsync<SsrfBlockedException>(() => Guard(dns).ValidateAsync(new Uri("https://evil.example.com/"), default));
    }

    [Fact]
    public async Task Rejects_when_any_answer_is_private()
    {
        var dns = new FakeDns().Add("mixed.example.com", "8.8.8.8", "10.0.0.1");
        await Assert.ThrowsAsync<SsrfBlockedException>(() => Guard(dns).ValidateAsync(new Uri("https://mixed.example.com/"), default));
    }

    [Fact]
    public async Task Rejects_unresolvable_host()
    {
        await Assert.ThrowsAsync<SsrfBlockedException>(() => Guard(new FakeDns()).ValidateAsync(new Uri("https://nope.example.com/"), default));
    }

    [Fact]
    public async Task Allows_public_host_and_returns_pinned_address()
    {
        var dns = new FakeDns().Add("good.example.com", "93.184.216.34");
        var t = await Guard(dns).ValidateAsync(new Uri("https://good.example.com/x"), default);
        Assert.Equal(IPAddress.Parse("93.184.216.34"), t.Address);
    }

    [Fact]
    public async Task Resolves_on_every_validation()
    {
        var dns = new FakeDns().Add("good.example.com", "93.184.216.34");
        var g = Guard(dns);
        await g.ValidateAsync(new Uri("https://good.example.com/"), default);
        await g.ValidateAsync(new Uri("https://good.example.com/"), default);
        Assert.Equal(2, dns.Lookups.Count);
    }
}
