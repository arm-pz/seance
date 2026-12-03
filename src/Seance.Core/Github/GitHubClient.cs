using System.Text.Json;
using System.Text.RegularExpressions;
using Seance.Core.Catalog;

namespace Seance.Core.Github;

public sealed record RepoRef(string Owner, string Name)
{
    public string FullName => $"{Owner}/{Name}";
    public string Url => $"https://github.com/{Owner}/{Name}";

    private static readonly Regex Owner_ = new("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.Compiled);
    private static readonly Regex Name_ = new(@"^[A-Za-z0-9._-]{1,100}$", RegexOptions.Compiled);

    /// <summary>Accepts "owner/repo" or a github.com URL. Returns false for anything else.</summary>
    public static bool TryParse(string? input, out RepoRef repo)
    {
        repo = default!;
        if (string.IsNullOrWhiteSpace(input) || input.Length > 300) return false;
        var s = input.Trim();
        string path;
        if (s.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var u)) return false;
            if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) return false;
            if (!u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && !u.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(u.UserInfo)) return false;
            path = u.AbsolutePath.Trim('/');
        }
        else path = s.Trim('/');

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        if (!s.Contains("://", StringComparison.Ordinal) && parts.Length != 2) return false;
        var name = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
        if (!Owner_.IsMatch(parts[0]) || !Name_.IsMatch(name) || name is "." or ".." || name.Contains("..")) return false;
        repo = new RepoRef(parts[0], name);
        return true;
    }
}

public sealed record RepoInfo(string FullName, string DefaultBranch, bool IsPrivate, bool Archived, string? Description);
public sealed record TreeListing(IReadOnlyList<string> Paths, bool Truncated);
public sealed record PullInfo(int Number, string Title, string HeadRef, string BaseRef, bool Draft, bool FromFork);

public sealed class RepoNotFoundException(string message) : Exception(message);
public sealed class GitHubException(string message) : Exception(message);

public interface IGitHubClient
{
    Task<RepoInfo> GetRepoAsync(RepoRef repo, CancellationToken ct);
    Task<TreeListing> GetTreeAsync(RepoRef repo, string branch, CancellationToken ct);
    Task<IReadOnlyList<PullInfo>> GetOpenPullsAsync(RepoRef repo, CancellationToken ct);
    /// <summary>Returns the text of a file (capped), or null if it does not exist.</summary>
    Task<string?> GetFileTextAsync(RepoRef repo, string branch, string path, CancellationToken ct);
}

public sealed class GitHubClient(IHttpClientFactory http, TimeProvider time) : IGitHubClient
{
    private const int MaxFileBytes = 64 * 1024;

    public async Task<RepoInfo> GetRepoAsync(RepoRef repo, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(Clients.GitHubApi, $"repos/{repo.Owner}/{repo.Name}", repo, ct).ConfigureAwait(false);
        var r = doc.RootElement;
        return new RepoInfo(
            r.GetProperty("full_name").GetString()!,
            r.TryGetProperty("default_branch", out var b) ? b.GetString() ?? "HEAD" : "HEAD",
            r.TryGetProperty("private", out var p) && p.GetBoolean(),
            r.TryGetProperty("archived", out var a) && a.GetBoolean(),
            r.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null);
    }

    public async Task<TreeListing> GetTreeAsync(RepoRef repo, string branch, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(Clients.GitHubApi,
            $"repos/{repo.Owner}/{repo.Name}/git/trees/{Uri.EscapeDataString(branch)}?recursive=1", repo, ct).ConfigureAwait(false);
        var paths = new List<string>();
        if (doc.RootElement.TryGetProperty("tree", out var tree))
            foreach (var item in tree.EnumerateArray())
                if (item.TryGetProperty("path", out var p) && p.GetString() is { } s) paths.Add(s);
        var truncated = doc.RootElement.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True;
        return new TreeListing(paths, truncated);
    }

    public async Task<IReadOnlyList<PullInfo>> GetOpenPullsAsync(RepoRef repo, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(Clients.GitHubApi,
            $"repos/{repo.Owner}/{repo.Name}/pulls?state=open&per_page=100", repo, ct).ConfigureAwait(false);
        var list = new List<PullInfo>();
        foreach (var pr in doc.RootElement.EnumerateArray())
        {
            var head = pr.GetProperty("head"); var @base = pr.GetProperty("base");
            var headRepo = head.TryGetProperty("repo", out var hr) && hr.ValueKind == JsonValueKind.Object ? hr.GetProperty("full_name").GetString() : null;
            var fork = !string.Equals(headRepo, repo.FullName, StringComparison.OrdinalIgnoreCase);
            list.Add(new PullInfo(pr.GetProperty("number").GetInt32(), pr.GetProperty("title").GetString() ?? "",
                head.GetProperty("ref").GetString() ?? "", @base.GetProperty("ref").GetString() ?? "",
                pr.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True, fork));
        }
        return list;
    }

    public async Task<string?> GetFileTextAsync(RepoRef repo, string branch, string path, CancellationToken ct)
    {
        var raw = http.CreateClient(Clients.GitHubRaw);
        var url = $"{repo.Owner}/{repo.Name}/{Uri.EscapeDataString(branch)}/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}";
        using var resp = await raw.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        ThrowIfLimited(resp);
        if (!resp.IsSuccessStatusCode) return null;
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[8192]; int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > MaxFileBytes) { ms.Write(buf, 0, (int)(MaxFileBytes - ms.Length)); break; }
            ms.Write(buf, 0, n);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private async Task<JsonDocument> GetJsonAsync(string client, string url, RepoRef repo, CancellationToken ct)
    {
        var c = http.CreateClient(client);
        using var resp = await c.GetAsync(url, ct).ConfigureAwait(false);
        ThrowIfLimited(resp);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new RepoNotFoundException($"'{repo.FullName}' was not found. It may not exist or may be private; Seance only reads public repositories.");
        if (!resp.IsSuccessStatusCode) throw new GitHubException($"GitHub returned HTTP {(int)resp.StatusCode}.");
        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
    }

    private void ThrowIfLimited(HttpResponseMessage r)
    {
        if (RateLimitHelper.RetryAfter(r, time.GetUtcNow()) is { } at)
            throw new UpstreamRateLimitedException(
                "GitHub rate limit reached. Set GITHUB_TOKEN on the server for a higher limit, or retry later.", at);
    }
}
