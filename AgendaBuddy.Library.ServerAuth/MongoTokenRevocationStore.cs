using AgendaBuddy.Library.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AgendaBuddy.Library.Security;

/// <summary>
/// Cross-service revocation denylist backed by a shared MongoDB collection rather than the
/// per-process <c>IDistributedCache</c> — the latter cannot see a revocation written by another
/// of the seven services. Documents are keyed by <c>jti</c> and self-expire via a TTL index, so
/// a revoked entry never outlives the token it revokes.
/// </summary>
public class MongoTokenRevocationStore : ITokenRevocationStore
{
    public const string GlobalCutoffDocumentId = "__all_tokens_before__";

    /// <summary>Prefix of a per-subject cutoff document id. A <c>jti</c> can never take this shape.</summary>
    public const string SubjectCutoffPrefix = "sub:";

    /// <summary>
    /// The longest an access token lives. A subject cutoff is only needed until every token it revokes
    /// has expired on its own, so its document self-expires after this.
    /// </summary>
    public static readonly TimeSpan MaxAccessTokenLifetime = TimeSpan.FromMinutes(61);

    private const string CollectionName = "revoked_tokens";
    private readonly IMongoCollection<BsonDocument> _collection;

    public MongoTokenRevocationStore(IMongoDatabase database)
    {
        _collection = database.GetCollection<BsonDocument>(CollectionName);
    }

    /// <summary>
    /// Idempotent — safe to call at every service startup. <c>expireAfterSeconds: 0</c> makes
    /// MongoDB's background reaper delete a document at the exact instant its own
    /// <c>expires_at</c> passes, so the denylist never grows past the tokens that are still
    /// actually valid.
    /// </summary>
    public async Task EnsureIndexAsync()
    {
        var indexKeys = Builders<BsonDocument>.IndexKeys.Ascending("expires_at");
        var indexOptions = new CreateIndexOptions { ExpireAfter = TimeSpan.Zero };
        await _collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(indexKeys, indexOptions));
    }

    public async Task RevokeAsync(string jti, DateTimeOffset expiresAtUtc)
    {
        // A jti that collides with a cutoff document id would overwrite that cutoff — the global one is the
        // incident-response kill switch. Only the Identity-minted GUID shape is accepted.
        if (!IsWellFormedJti(jti))
            throw new ArgumentException("A jti must be a GUID.", nameof(jti));

        // The entry is only needed while the token could still be presented; anything later is a caller
        // trying to keep a row alive indefinitely.
        var ceiling = DateTimeOffset.UtcNow + MaxAccessTokenLifetime;
        if (expiresAtUtc > ceiling)
            expiresAtUtc = ceiling;

        var document = new BsonDocument
        {
            { "_id", jti },
            { "expires_at", expiresAtUtc.UtcDateTime },
        };

        // A token can only be revoked once anyway (its own jti is unique per mint), but replace
        // rather than insert so a duplicate call — e.g. a retried logout — never 11000-conflicts.
        await _collection.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", jti),
            document,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task RevokeAllForSubjectAsync(string subject, DateTimeOffset issuedBeforeUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        var id = SubjectCutoffDocumentId(subject);
        var document = new BsonDocument
        {
            { "_id", id },
            { "revoked_before", issuedBeforeUtc.UtcDateTime },
            { "expires_at", (issuedBeforeUtc + MaxAccessTokenLifetime).UtcDateTime },
        };

        await _collection.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            document,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task<bool> IsRevokedAsync(string jti, DateTimeOffset? issuedAtUtc = null, string? subject = null)
    {
        var f = Builders<BsonDocument>.Filter;
        var clauses = new List<FilterDefinition<BsonDocument>> { f.Eq("_id", jti) };

        // A token with no iat cannot prove it was issued after a cutoff, so any cutoff revokes it.
        clauses.Add(CutoffClause(GlobalCutoffDocumentId, issuedAtUtc));
        if (!string.IsNullOrWhiteSpace(subject))
            clauses.Add(CutoffClause(SubjectCutoffDocumentId(subject), issuedAtUtc));

        var filter = f.Or(clauses);
        var match = await _collection.Find(filter).FirstOrDefaultAsync();
        return match is not null;
    }

    public static string SubjectCutoffDocumentId(string subject) =>
        SubjectCutoffPrefix + subject.Trim().ToLowerInvariant();

    public static bool IsWellFormedJti(string? jti) => Guid.TryParse(jti, out _);

    private static FilterDefinition<BsonDocument> CutoffClause(string id, DateTimeOffset? issuedAtUtc)
    {
        var f = Builders<BsonDocument>.Filter;
        return issuedAtUtc is null
            ? f.Eq("_id", id)
            : f.And(f.Eq("_id", id), f.Gte("revoked_before", issuedAtUtc.Value.UtcDateTime));
    }
}
