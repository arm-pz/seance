using System.Net;

namespace Seance.Tests.Fakes;

/// <summary>IHttpClientFactory that routes each named client to a lambda. No network.</summary>
public sealed class StubHttpFactory : IHttpClientFactory
{
    private readonly Dictionary<string, (Uri Base, Func<HttpRequestMessage, HttpResponseMessage> Handler)> _clients = new();
    public List<string> Requests { get; } = [];

    public StubHttpFactory On(string name, string baseUrl, Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        _clients[name] = (new Uri(baseUrl), handler);
        return this;
    }

    public HttpClient CreateClient(string name)
    {
        var (b, h) = _clients[name];
        return new HttpClient(new Stub(r => { Requests.Add(r.RequestUri!.ToString()); return h(r); })) { BaseAddress = b };
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(f(r));
    }

    public static HttpResponseMessage Text(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body) };

    public static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(HttpStatusCode code) => new(code);

    public static HttpResponseMessage RateLimited(int seconds = 120)
    {
        var r = new HttpResponseMessage((HttpStatusCode)429);
        r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return r;
    }
}
