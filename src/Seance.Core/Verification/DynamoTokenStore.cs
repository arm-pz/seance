using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace Seance.Core.Verification;

/// <summary>
/// DynamoDB-backed token store. Table: partition key "pk" (S), TTL attribute "ttl" (N, epoch seconds).
/// Expiry is also checked on read because DynamoDB TTL deletion can lag by minutes.
/// </summary>
public sealed class DynamoTokenStore(IAmazonDynamoDB db, string tableName, TimeProvider time) : ITokenStore
{
    private static string C(string key) => "c#" + key;
    private static string V(string key) => "v#" + key;

    public async Task<(string Token, DateTimeOffset ExpiresAt)?> GetChallengeAsync(string key, CancellationToken ct)
    {
        var item = await GetAsync(C(key), ct).ConfigureAwait(false);
        if (item is null || !item.TryGetValue("token", out var t)) return null;
        var exp = ExpOf(item);
        return exp > time.GetUtcNow() ? (t.S, exp) : null;
    }

    public Task SetChallengeAsync(string key, string token, DateTimeOffset expiresAt, CancellationToken ct) =>
        PutAsync(C(key), expiresAt, new() { ["token"] = new AttributeValue { S = token } }, ct);

    public Task DeleteChallengeAsync(string key, CancellationToken ct) =>
        db.DeleteItemAsync(tableName, new() { ["pk"] = new AttributeValue { S = C(key) } }, ct);

    public Task SetVerifiedAsync(string key, DateTimeOffset expiresAt, CancellationToken ct) =>
        PutAsync(V(key), expiresAt, [], ct);

    public async Task<DateTimeOffset?> GetVerifiedUntilAsync(string key, CancellationToken ct)
    {
        var item = await GetAsync(V(key), ct).ConfigureAwait(false);
        if (item is null) return null;
        var exp = ExpOf(item);
        return exp > time.GetUtcNow() ? exp : null;
    }

    private async Task<Dictionary<string, AttributeValue>?> GetAsync(string pk, CancellationToken ct)
    {
        var r = await db.GetItemAsync(new GetItemRequest
        {
            TableName = tableName,
            Key = new() { ["pk"] = new AttributeValue { S = pk } },
            ConsistentRead = true,
        }, ct).ConfigureAwait(false);
        return r.IsItemSet ? r.Item : null;
    }

    private Task PutAsync(string pk, DateTimeOffset exp, Dictionary<string, AttributeValue> extra, CancellationToken ct)
    {
        extra["pk"] = new AttributeValue { S = pk };
        extra["ttl"] = new AttributeValue { N = exp.ToUnixTimeSeconds().ToString() };
        return db.PutItemAsync(new PutItemRequest { TableName = tableName, Item = extra }, ct);
    }

    private static DateTimeOffset ExpOf(Dictionary<string, AttributeValue> item) =>
        item.TryGetValue("ttl", out var t) && long.TryParse(t.N, out var s) ? DateTimeOffset.FromUnixTimeSeconds(s) : DateTimeOffset.MinValue;
}
