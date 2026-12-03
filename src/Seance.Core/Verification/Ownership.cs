using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Seance.Core.Security;

namespace Seance.Core.Verification;

public static partial class DomainRules
{
    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex Label();

    private static readonly string[] BlockedSuffixes = [".local", ".localhost", ".internal", ".localdomain", ".home.arpa", ".lan", ".corp"];

    /// <summary>Normalises a user-entered domain (or URL) to a lowercase ASCII host name, or returns false.</summary>
    public static bool TryNormalize(string? input, out string domain)
    {
        domain = "";
        if (string.IsNullOrWhiteSpace(input) || input.Length > 300) return false;
        var s = input.Trim();
        if (s.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return false;
            if (!string.IsNullOrEmpty(u.UserInfo)) return false;
            s = u.IdnHost;
        }
        else if (s.Contains('/') || s.Contains(':') || s.Contains('@') || s.Contains(' ') || s.Contains('?') || s.Contains('#')) return false;

        s = s.TrimEnd('.').ToLowerInvariant();
        try { s = new IdnMapping().GetAscii(s); } catch (ArgumentException) { return false; }
        s = s.ToLowerInvariant();
        if (s.Length is 0 or > 253 || !s.Contains('.')) return false;
        if (System.Net.IPAddress.TryParse(s, out _)) return false;
        if (BlockedSuffixes.Any(s.EndsWith)) return false;
        var labels = s.Split('.');
        if (labels.Any(l => !Label().IsMatch(l))) return false;
        if (labels[^1].All(char.IsDigit)) return false;
        domain = s;
        return true;
    }
}

public sealed record Challenge(string Domain, string Token, DateTimeOffset ExpiresAt)
{
    public string DnsName => $"_seance-verify.{Domain}";
    public string DnsValue => $"seance={Token}";
    public string FileUrl => $"https://{Domain}/.well-known/seance-verify.txt";
    public string FileContent => $"seance={Token}";
}

public sealed record VerificationResult(bool Verified, string? Method, string Message, DateTimeOffset? ExpiresAt);

/// <summary>Proof that a client has verified a domain. Only the verifier can create one.</summary>
public sealed class VerifiedDomain
{
    internal VerifiedDomain(string domain) => Domain = domain;
    public string Domain { get; }
}

public sealed class DomainNotVerifiedException(string domain) : Exception($"Domain '{domain}' is not verified for this client. Verify ownership first.")
{
    public string Domain { get; } = domain;
}

public interface ITokenStore
{
    Task<(string Token, DateTimeOffset ExpiresAt)?> GetChallengeAsync(string key, CancellationToken ct);
    Task SetChallengeAsync(string key, string token, DateTimeOffset expiresAt, CancellationToken ct);
    Task DeleteChallengeAsync(string key, CancellationToken ct);
    Task SetVerifiedAsync(string key, DateTimeOffset expiresAt, CancellationToken ct);
    Task<DateTimeOffset?> GetVerifiedUntilAsync(string key, CancellationToken ct);
}

public sealed class InMemoryTokenStore(TimeProvider time) : ITokenStore
{
    private const int MaxEntries = 10_000;
    private readonly Dictionary<string, (string Token, DateTimeOffset Exp)> _challenges = new();
    private readonly Dictionary<string, DateTimeOffset> _verified = new();
    private readonly object _lock = new();

    public Task<(string, DateTimeOffset)?> GetChallengeAsync(string key, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_challenges.TryGetValue(key, out var c) && c.Exp > time.GetUtcNow()) return Task.FromResult<(string, DateTimeOffset)?>((c.Token, c.Exp));
            _challenges.Remove(key);
            return Task.FromResult<(string, DateTimeOffset)?>(null);
        }
    }

    public Task SetChallengeAsync(string key, string token, DateTimeOffset expiresAt, CancellationToken ct)
    {
        lock (_lock) { Prune(); _challenges[key] = (token, expiresAt); }
        return Task.CompletedTask;
    }

    public Task DeleteChallengeAsync(string key, CancellationToken ct) { lock (_lock) _challenges.Remove(key); return Task.CompletedTask; }

    public Task SetVerifiedAsync(string key, DateTimeOffset expiresAt, CancellationToken ct)
    {
        lock (_lock) { Prune(); _verified[key] = expiresAt; }
        return Task.CompletedTask;
    }

    public Task<DateTimeOffset?> GetVerifiedUntilAsync(string key, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_verified.TryGetValue(key, out var e) && e > time.GetUtcNow()) return Task.FromResult<DateTimeOffset?>(e);
            _verified.Remove(key);
            return Task.FromResult<DateTimeOffset?>(null);
        }
    }

    private void Prune()
    {
        var now = time.GetUtcNow();
        if (_challenges.Count + _verified.Count < MaxEntries) return;
        foreach (var k in _challenges.Where(x => x.Value.Exp <= now).Select(x => x.Key).ToList()) _challenges.Remove(k);
        foreach (var k in _verified.Where(x => x.Value <= now).Select(x => x.Key).ToList()) _verified.Remove(k);
        if (_challenges.Count + _verified.Count >= MaxEntries) { _challenges.Clear(); _verified.Clear(); } // hard cap
    }
}

public interface ITxtResolver
{
    Task<IReadOnlyList<string>> GetTxtAsync(string name, CancellationToken ct);
}

public sealed class DnsClientTxtResolver : ITxtResolver
{
    private readonly DnsClient.LookupClient _client = new(new DnsClient.LookupClientOptions { Timeout = TimeSpan.FromSeconds(4), Retries = 1, UseCache = false });

    public async Task<IReadOnlyList<string>> GetTxtAsync(string name, CancellationToken ct)
    {
        try
        {
            var r = await _client.QueryAsync(name, DnsClient.QueryType.TXT, cancellationToken: ct).ConfigureAwait(false);
            return r.Answers.OfType<DnsClient.Protocol.TxtRecord>().Select(t => string.Concat(t.Text)).ToList();
        }
        catch (DnsClient.DnsResponseException) { return []; }
    }
}

public interface IOwnershipVerifier
{
    Task<Challenge> InitAsync(string clientKey, string domain, CancellationToken ct);
    Task<VerificationResult> CheckAsync(string clientKey, string domain, CancellationToken ct);
    /// <summary>Returns proof of verification or throws <see cref="DomainNotVerifiedException"/>.</summary>
    Task<VerifiedDomain> RequireVerifiedAsync(string clientKey, string domain, CancellationToken ct);
}

public sealed class OwnershipOptions
{
    public TimeSpan ChallengeTtl { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan VerifiedTtl { get; set; } = TimeSpan.FromMinutes(60);
}

public sealed class OwnershipVerifier(ITokenStore store, ITxtResolver dns, ISafeHttpFetcher fetcher, TimeProvider time,
    Microsoft.Extensions.Options.IOptions<OwnershipOptions> options) : IOwnershipVerifier
{
    private static string Key(string client, string domain) => $"{client}|{domain}";

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async Task<Challenge> InitAsync(string clientKey, string domain, CancellationToken ct)
    {
        if (!DomainRules.TryNormalize(domain, out var d)) throw new ArgumentException("Enter a public domain name such as example.com.");
        var key = Key(clientKey, d);
        if (await store.GetChallengeAsync(key, ct).ConfigureAwait(false) is { } existing)
            return new Challenge(d, existing.Token, existing.ExpiresAt);
        var token = NewToken();
        var exp = time.GetUtcNow() + options.Value.ChallengeTtl;
        await store.SetChallengeAsync(key, token, exp, ct).ConfigureAwait(false);
        return new Challenge(d, token, exp);
    }

    public async Task<VerificationResult> CheckAsync(string clientKey, string domain, CancellationToken ct)
    {
        if (!DomainRules.TryNormalize(domain, out var d)) throw new ArgumentException("Enter a public domain name such as example.com.");
        var key = Key(clientKey, d);
        if (await store.GetVerifiedUntilAsync(key, ct).ConfigureAwait(false) is { } already)
            return new VerificationResult(true, "existing", "Already verified.", already);

        var ch = await store.GetChallengeAsync(key, ct).ConfigureAwait(false);
        if (ch is null) return new VerificationResult(false, null, "No active token. Request a new one.", null);
        var expected = $"seance={ch.Value.Token}";

        string? method = null;
        try
        {
            var txt = await dns.GetTxtAsync($"_seance-verify.{d}", ct).ConfigureAwait(false);
            if (txt.Any(t => Matches(t, expected))) method = "dns";
        }
        catch (Exception e) when (e is not OperationCanceledException) { /* try the file method */ }

        if (method is null)
        {
            try
            {
                var r = await fetcher.GetAsync(new Uri($"https://{d}/.well-known/seance-verify.txt"),
                    new SafeFetchOptions { SameHostRedirectsOnly = true, MaxBodyBytes = 4096 }, ct).ConfigureAwait(false);
                if ((int)r.StatusCode == 200 && r.BodyText.Split('\n').Any(l => Matches(l, expected))) method = "file";
            }
            catch (Exception e) when (e is SsrfBlockedException or HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested) { }
        }

        if (method is null)
            return new VerificationResult(false, null, "Token not found yet. DNS changes can take several minutes; the file method is usually instant.", null);

        var until = time.GetUtcNow() + options.Value.VerifiedTtl;
        await store.SetVerifiedAsync(key, until, ct).ConfigureAwait(false);
        await store.DeleteChallengeAsync(key, ct).ConfigureAwait(false);
        return new VerificationResult(true, method, "Ownership verified.", until);
    }

    public async Task<VerifiedDomain> RequireVerifiedAsync(string clientKey, string domain, CancellationToken ct)
    {
        if (!DomainRules.TryNormalize(domain, out var d)) throw new ArgumentException("Enter a public domain name such as example.com.");
        if (await store.GetVerifiedUntilAsync(Key(clientKey, d), ct).ConfigureAwait(false) is null) throw new DomainNotVerifiedException(d);
        return new VerifiedDomain(d);
    }

    private static bool Matches(string candidate, string expected)
    {
        var c = Encoding.UTF8.GetBytes(candidate.Trim().Trim('"'));
        var e = Encoding.UTF8.GetBytes(expected);
        return c.Length == e.Length && CryptographicOperations.FixedTimeEquals(c, e);
    }
}
