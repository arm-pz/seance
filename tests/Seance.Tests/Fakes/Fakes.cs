using System.Net;
using Seance.Core.Security;

namespace Seance.Tests.Fakes;

/// <summary>Returns queued answers per host; the last answer repeats. Lets tests simulate DNS rebinding.</summary>
public sealed class FakeDns : IDnsResolver
{
    private readonly Dictionary<string, Queue<IPAddress[]>> _answers = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Lookups { get; } = [];

    public FakeDns Add(string host, params string[] ips)
    {
        if (!_answers.TryGetValue(host, out var q)) _answers[host] = q = new();
        q.Enqueue(ips.Select(IPAddress.Parse).ToArray());
        return this;
    }

    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        Lookups.Add(host);
        if (!_answers.TryGetValue(host, out var q)) throw new System.Net.Sockets.SocketException(11001);
        var a = q.Count > 1 ? q.Dequeue() : q.Peek();
        return Task.FromResult<IReadOnlyList<IPAddress>>(a);
    }
}

public sealed class FakeHandler(Func<HttpRequestMessage, IPAddress, HttpResponseMessage> respond, IPAddress pinned) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(respond(request, pinned));
}

public sealed class SlowContent(TimeSpan delay) : HttpContent
{
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        await Task.Delay(delay);
    protected override bool TryComputeLength(out long length) { length = -1; return false; }
}
