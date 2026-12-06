using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AgendaBuddy.ServiceDefaults.Tests;

/// <summary>
/// Forwarded-header processing: off by default, trusts only the configured (or private default) networks,
/// cannot be steered by a client-forged <c>X-Forwarded-For</c>, and runs ahead of every middleware a
/// service registers itself.
/// </summary>
[Collection(InProcessServerCollection.Name)]
public class ForwardedHeadersTest
{
    private const string Client = "203.0.113.9";
    private const string TrustedHop = "10.1.2.3";

    private static async Task<WebApplication> StartAsync(params (string Key, string Value)[] settings)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
            settings.ToDictionary(setting => setting.Key, setting => (string?)setting.Value));

        builder.AddServiceDefaults();

        var app = builder.Build();

        // Registered first on purpose: it stands in for Identity's limiter, which precedes transport security.
        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Seen-Remote"] = context.Connection.RemoteIpAddress?.ToString() ?? "";
            context.Response.Headers["X-Seen-Https"] = context.Request.IsHttps ? "true" : "false";
            await next();
        });

        app.UseAgendaBuddyTransportSecurity();
        app.MapGet("/probe", () => "ok");
        await app.StartAsync();
        return app;
    }

    private static Task<HttpContext> SendAsync(
        WebApplication app, string peer, string? forwardedFor = null, string? forwardedProto = null) =>
        app.GetTestServer().SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("agenda-buddy.example");
            context.Request.Path = "/probe";
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            if (forwardedFor is not null) context.Request.Headers["X-Forwarded-For"] = forwardedFor;
            if (forwardedProto is not null) context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
        });

    private static readonly (string, string) On = ($"{ForwardedHeadersSettings.Section}:Enabled", "true");

    [Fact]
    public async Task OffByDefault_ForwardedHeadersAreIgnored()
    {
        await using var app = await StartAsync();

        var context = await SendAsync(app, TrustedHop, Client, "https");

        Assert.Equal(TrustedHop, context.Response.Headers["X-Seen-Remote"].ToString());
        Assert.Equal("false", context.Response.Headers["X-Seen-Https"].ToString());
    }

    [Fact]
    public async Task Enabled_ATrustedHopResolvesTheClientAddressAndScheme_BeforeTheServicesOwnMiddleware()
    {
        await using var app = await StartAsync(On);

        var context = await SendAsync(app, TrustedHop, Client, "https");

        Assert.Equal(Client, context.Response.Headers["X-Seen-Remote"].ToString());
        Assert.Equal("true", context.Response.Headers["X-Seen-Https"].ToString());
    }

    [Fact]
    public async Task Enabled_WithHsts_AnHttpsForwardedRequestCarriesStrictTransportSecurity()
    {
        await using var app = await StartAsync(On, ($"{TransportSecurityOptions.Section}:Enabled", "true"));

        var context = await SendAsync(app, TrustedHop, Client, "https");

        Assert.True(context.Response.Headers.ContainsKey("Strict-Transport-Security"));
    }

    [Fact]
    public async Task Enabled_AClientForgedEntryLeftOfTheRealAddressIsNotBelieved()
    {
        await using var app = await StartAsync(On);

        var context = await SendAsync(app, TrustedHop, $"198.51.100.1, 10.9.9.9, {Client}");

        Assert.Equal(Client, context.Response.Headers["X-Seen-Remote"].ToString());
    }

    [Fact]
    public async Task Enabled_SeveralInternalHopsStillResolveToTheClient()
    {
        // Ingress -> Gateway -> internal ingress -> service: the address nearest the service is the Gateway's.
        await using var app = await StartAsync(On);

        var context = await SendAsync(app, "100.100.0.4", $"{Client}, 10.0.0.7");

        Assert.Equal(Client, context.Response.Headers["X-Seen-Remote"].ToString());
    }

    [Fact]
    public async Task Enabled_AnUntrustedPeerIsTakenAtItsWord_ItsHeadersIgnored()
    {
        await using var app = await StartAsync(On);

        var context = await SendAsync(app, "198.51.100.77", "10.0.0.1", "https");

        Assert.Equal("198.51.100.77", context.Response.Headers["X-Seen-Remote"].ToString());
        Assert.Equal("false", context.Response.Headers["X-Seen-Https"].ToString());
    }

    [Fact]
    public async Task Enabled_LoopbackIsNotTrustedOnceTheTrustListIsReplaced()
    {
        await using var app = await StartAsync(On);

        var context = await SendAsync(app, "127.0.0.1", Client);

        Assert.Equal("127.0.0.1", context.Response.Headers["X-Seen-Remote"].ToString());
    }

    [Fact]
    public async Task ConfiguredKnownNetworksReplaceTheDefaults()
    {
        await using var app = await StartAsync(
            On, ($"{ForwardedHeadersSettings.Section}:KnownNetworks:0", "198.51.100.0/24"));

        var fromConfigured = await SendAsync(app, "198.51.100.4", Client);
        var fromDefault = await SendAsync(app, TrustedHop, Client);

        Assert.Equal(Client, fromConfigured.Response.Headers["X-Seen-Remote"].ToString());
        Assert.Equal(TrustedHop, fromDefault.Response.Headers["X-Seen-Remote"].ToString());
    }

    [Fact]
    public void TheDefaultTrustListIsThePrivateRanges_AndNeverEmpty()
    {
        var options = ForwardedHeadersSettings.BuildOptions(
            new ConfigurationBuilder().AddInMemoryCollection([new(On.Item1, On.Item2)]).Build());

        Assert.Equal(5, options.KnownIPNetworks.Count);
        Assert.Empty(options.KnownProxies);
        Assert.Equal(
            ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "fd00::/8"],
            options.KnownIPNetworks.Select(network => network.ToString()));
    }

    [Fact]
    public void AMalformedRangeFailsStartup()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [On.Item1] = On.Item2,
            [$"{ForwardedHeadersSettings.Section}:KnownNetworks:0"] = "not-a-network",
        });

        Assert.Throws<InvalidOperationException>(() => builder.AddServiceDefaults());
    }
}
