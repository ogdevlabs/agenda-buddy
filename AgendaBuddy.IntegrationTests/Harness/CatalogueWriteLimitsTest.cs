using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgendaBuddy.Library.Entities;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AgendaBuddy.IntegrationTests.Harness;

/// <summary>
/// A provider's services and professions are written only by a Provider, and never in an unbounded list.
/// </summary>
[Collection(HarnessCollection.Name)]
public class CatalogueWriteLimitsTest(
    ServiceHostFixture<ServicesAnchor> services,
    ServiceHostFixture<ProfessionAnchor> professions,
    CryptoSessionFixture crypto)
    : IClassFixture<ServiceHostFixture<ServicesAnchor>>, IClassFixture<ServiceHostFixture<ProfessionAnchor>>
{
    private const string Owner = "catalogue-owner@example.com";

    private readonly TokenFactory _tokens = new(crypto);

    private static async Task SeedProviderAsync(ServiceHost host) =>
        await host.Database.GetCollection<ProviderEntity>("providers").InsertOneAsync(new ProviderEntity
        {
            Id = ObjectId.GenerateNewId(),
            FirstName = "Cat",
            LastName = "Alogue",
            Email = Owner,
            Professions = ["Coaching"]
        });

    private HttpRequestMessage Request(HttpMethod method, string path, string role, object body) =>
        new(method, path)
        {
            Content = JsonContent.Create(body),
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", _tokens.CreateToken(Owner, role)) },
        };

    private static object[] Services(int count) => Enumerable.Range(0, count)
        .Select(i => (object)new { Name = $"Service {i}", Description = "d", Fee = 10m, ProfessionName = "Coaching" })
        .ToArray();

    private static async Task<int> StoredServiceCountAsync(ServiceHost host) =>
        (await host.Database.GetCollection<ProviderEntity>("providers")
            .Find(Builders<ProviderEntity>.Filter.Eq(p => p.Email, Owner)).SingleAsync()).ServiceEntities.Count;

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task MoreThanFiftyServicesInOneWriteIsRefused(string method)
    {
        using var host = services.StartService("Production");
        await SeedProviderAsync(host);

        var response = await host.Client.SendAsync(Request(
            new HttpMethod(method), $"api/v1/services/{Owner}", TokenFactory.ProviderRole, Services(51)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await StoredServiceCountAsync(host));
    }

    [Fact]
    public async Task FiftyServicesIsStillAccepted()
    {
        using var host = services.StartService("Production");
        await SeedProviderAsync(host);

        var response = await host.Client.SendAsync(Request(
            HttpMethod.Put, $"api/v1/services/{Owner}", TokenFactory.ProviderRole, Services(50)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(50, await StoredServiceCountAsync(host));
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task ACustomerTokenCannotWriteServices(string method)
    {
        using var host = services.StartService("Production");
        await SeedProviderAsync(host);

        var response = await host.Client.SendAsync(Request(
            new HttpMethod(method), $"api/v1/services/{Owner}", TokenFactory.CustomerRole, Services(1)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, await StoredServiceCountAsync(host));
    }

    [Fact]
    public async Task MoreThanFiftyProfessionsInOneWriteIsRefused()
    {
        using var host = professions.StartService("Production");
        await SeedProviderAsync(host);

        var names = Enumerable.Range(0, 51).Select(i => $"Profession {i}").ToList();
        var response = await host.Client.SendAsync(Request(
            HttpMethod.Put, $"api/v1/professions/providers/{Owner}", TokenFactory.ProviderRole, names));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ACustomerTokenCannotWriteProfessions()
    {
        using var host = professions.StartService("Production");
        await SeedProviderAsync(host);

        var response = await host.Client.SendAsync(Request(
            HttpMethod.Put, $"api/v1/professions/providers/{Owner}", TokenFactory.CustomerRole,
            new List<string> { "Coaching" }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
