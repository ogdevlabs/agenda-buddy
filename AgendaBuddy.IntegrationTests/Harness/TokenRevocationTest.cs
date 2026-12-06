using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using AgendaBuddy.Library.Entities;
using AgendaBuddy.Library.Security;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AgendaBuddy.IntegrationTests.Harness;

/// <summary>
/// Proves the denylist wired into <c>AuthenticationExtensions</c> (F-023) actually rejects a
/// revoked token over real HTTP, against a real MongoDB-backed <c>ITokenRevocationStore</c> — not
/// just that the code compiles.
/// </summary>
[Collection(HarnessCollection.Name)]
public class TokenRevocationTest : IClassFixture<ServiceHostFixture<CalendarAnchor>>
{
    private const string Owner = "revocation-owner@example.com";

    private readonly ServiceHostFixture<CalendarAnchor> _host;
    private readonly TokenFactory _tokens;

    public TokenRevocationTest(ServiceHostFixture<CalendarAnchor> host, CryptoSessionFixture crypto)
    {
        _host = host;
        _tokens = new TokenFactory(crypto);
    }

    private async Task<ServiceHost> StartWithOwnerProviderAsync()
    {
        var service = _host.StartService("Production");
        await service.Database.GetCollection<ProviderEntity>("providers").InsertOneAsync(new ProviderEntity
        {
            Id = ObjectId.GenerateNewId(),
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = Owner,
            AppointmentEntities = [],
        });
        return service;
    }

    private static HttpRequestMessage Read(string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"api/v1/calendar/availability/{Owner}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private static string JtiOf(string accessToken) =>
        new JwtSecurityTokenHandler().ReadJwtToken(accessToken)
            .Claims.First(c => c.Type == JwtRegisteredClaimNames.Jti).Value;

    [Fact]
    public async Task ARevokedTokensJtiIsRejectedOnItsNextRequest()
    {
        using var service = await StartWithOwnerProviderAsync();
        var accessToken = _tokens.CreateToken(Owner, TokenFactory.ProviderRole);

        // Baseline: the token is good before anything is revoked.
        var before = await service.Client.SendAsync(Read(accessToken));
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        // Simulates what IdentityService.LogoutAsync writes on logout — this test targets the
        // AuthenticationExtensions.OnTokenValidated check directly rather than round-tripping
        // through Identity's own host, the same seed-the-collection-directly approach LogoutTest
        // uses for the refresh-token side of the same feature.
        await service.Database.GetCollection<BsonDocument>("revoked_tokens").InsertOneAsync(new BsonDocument
        {
            { "_id", JtiOf(accessToken) },
            { "expires_at", DateTime.UtcNow.AddMinutes(30) },
        });

        var after = await service.Client.SendAsync(Read(accessToken));
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task ADifferentTokensJtiIsUnaffectedByAnUnrelatedRevocation()
    {
        using var service = await StartWithOwnerProviderAsync();
        var accessToken = _tokens.CreateToken(Owner, TokenFactory.ProviderRole);

        await service.Database.GetCollection<BsonDocument>("revoked_tokens").InsertOneAsync(new BsonDocument
        {
            { "_id", Guid.NewGuid().ToString() },
            { "expires_at", DateTime.UtcNow.AddMinutes(30) },
        });

        var response = await service.Client.SendAsync(Read(accessToken));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AGlobalCutoffRejectsATokenIssuedBeforeTheReset()
    {
        using var service = await StartWithOwnerProviderAsync();
        var accessToken = _tokens.CreateToken(Owner, TokenFactory.ProviderRole);

        var before = await service.Client.SendAsync(Read(accessToken));
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        await service.Database.GetCollection<BsonDocument>("revoked_tokens").ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", "__all_tokens_before__"),
            new BsonDocument
            {
                { "_id", "__all_tokens_before__" },
                { "revoked_before", DateTime.UtcNow.AddSeconds(1) },
            },
            new ReplaceOptions { IsUpsert = true });

        var after = await service.Client.SendAsync(Read(accessToken));
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task AGlobalCutoffAllowsATokenIssuedAfterTheReset()
    {
        using var service = await StartWithOwnerProviderAsync();

        await service.Database.GetCollection<BsonDocument>("revoked_tokens").InsertOneAsync(new BsonDocument
        {
            { "_id", "__all_tokens_before__" },
            { "revoked_before", DateTime.UtcNow.AddMinutes(-1) },
        });
        var accessToken = _tokens.CreateToken(Owner, TokenFactory.ProviderRole);

        var response = await service.Client.SendAsync(Read(accessToken));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ASubjectCutoffRejectsThatSubjectsEarlierToken()
    {
        using var service = await StartWithOwnerProviderAsync();
        var accessToken = _tokens.CreateToken(Owner, TokenFactory.ProviderRole);
        Assert.Equal(HttpStatusCode.OK, (await service.Client.SendAsync(Read(accessToken))).StatusCode);

        await new MongoTokenRevocationStore(service.Database)
            .RevokeAllForSubjectAsync(Owner.ToUpperInvariant(), DateTimeOffset.UtcNow.AddSeconds(1));

        var after = await service.Client.SendAsync(Read(accessToken));
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task ASubjectCutoffLeavesOtherSubjectsAlone()
    {
        using var service = await StartWithOwnerProviderAsync();
        var bystander = _tokens.CreateToken("bystander@example.com", TokenFactory.CustomerRole);

        await new MongoTokenRevocationStore(service.Database)
            .RevokeAllForSubjectAsync(Owner, DateTimeOffset.UtcNow.AddSeconds(1));

        var response = await service.Client.SendAsync(Read(bystander));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TheStoreRefusesAJtiThatWouldOverwriteTheGlobalCutoff()
    {
        using var service = await StartWithOwnerProviderAsync();
        var store = new MongoTokenRevocationStore(service.Database);
        var cutoffs = service.Database.GetCollection<BsonDocument>("revoked_tokens");
        await cutoffs.InsertOneAsync(new BsonDocument
        {
            { "_id", MongoTokenRevocationStore.GlobalCutoffDocumentId },
            { "revoked_before", DateTime.UtcNow },
        });

        await Assert.ThrowsAsync<ArgumentException>(() => store.RevokeAsync(
            MongoTokenRevocationStore.GlobalCutoffDocumentId, DateTimeOffset.UtcNow.AddYears(100)));

        var cutoff = await cutoffs.Find(Builders<BsonDocument>.Filter.Eq(
            "_id", MongoTokenRevocationStore.GlobalCutoffDocumentId)).SingleAsync();
        Assert.True(cutoff.Contains("revoked_before"));
    }

    [Fact]
    public async Task TheStoreClampsARevocationsExpiryToTheLongestTokenLifetime()
    {
        using var service = await StartWithOwnerProviderAsync();
        var jti = Guid.NewGuid().ToString();

        await new MongoTokenRevocationStore(service.Database).RevokeAsync(jti, DateTimeOffset.UtcNow.AddYears(100));

        var stored = await service.Database.GetCollection<BsonDocument>("revoked_tokens")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", jti)).SingleAsync();
        Assert.True(stored["expires_at"].ToUniversalTime()
                    <= DateTime.UtcNow + MongoTokenRevocationStore.MaxAccessTokenLifetime);
    }
}
