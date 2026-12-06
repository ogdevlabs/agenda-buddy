using System.Net;
using System.Text.Json;
using AgendaBuddy.Provider.Api.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;

namespace AgendaBuddy.IntegrationTests.Harness;

/// <summary>
/// The Gateway's own hardening, against an in-process echo destination (no container): X-Forwarded-* is
/// overwritten so a client cannot forge its address to a service, security headers are on every response it
/// answers, and request bodies are bounded per route.
/// </summary>
public sealed class GatewayHardeningTest : IAsyncLifetime
{
    private const string ForgedAddress = "198.51.100.66";
    private const string ClientAddress = "203.0.113.9";

    private WebApplication _echo = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _echo = builder.Build();

        _echo.MapGet("/api/v1/booking/echo", (HttpContext context) => Results.Json(new
        {
            forwardedFor = context.Request.Headers["X-Forwarded-For"].ToString(),
            forwardedProto = context.Request.Headers["X-Forwarded-Proto"].ToString(),
            originalFor = context.Request.Headers["X-Original-For"].ToString(),
        }));

        _echo.MapGet("/api/v1/booking/cached", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "private, max-age=60";
            return "cached";
        });

        await _echo.StartAsync();
    }

    public async Task DisposeAsync() => await _echo.DisposeAsync();

    private WebApplicationFactory<GatewayAnchor> GatewayOverEcho(params (string Key, string Value)[] settings)
    {
        var factory = GatewayToRealServiceHarness.CreateFactory("booking", _echo.GetTestServer());
        return settings.Length == 0
            ? factory
            : factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))));
    }

    private static async Task<JsonElement> EchoAsync(
        WebApplicationFactory<GatewayAnchor> gateway, string? peer, string forwardedFor)
    {
        var context = await gateway.Server.SendAsync(request =>
        {
            request.Request.Method = "GET";
            request.Request.Scheme = "http";
            request.Request.Host = new HostString("gateway.example");
            request.Request.Path = "/api/v1/booking/echo";
            request.Request.Headers["X-Forwarded-For"] = forwardedFor;
            request.Request.Headers["X-Forwarded-Proto"] = "https";
            if (peer is not null) request.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        });

        return await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body);
    }

    [Fact]
    public async Task AClientForgedForwardedForNeverReachesTheDestination()
    {
        using var gateway = GatewayOverEcho();

        var echoed = await EchoAsync(gateway, peer: ClientAddress, forwardedFor: ForgedAddress);

        Assert.DoesNotContain(ForgedAddress, echoed.GetProperty("forwardedFor").GetString());
        Assert.Equal(ClientAddress, echoed.GetProperty("forwardedFor").GetString());
        Assert.Equal("http", echoed.GetProperty("forwardedProto").GetString());
    }

    [Fact]
    public async Task BehindATrustedIngress_TheDestinationIsToldTheRealClientAndScheme_AndNothingElse()
    {
        using var gateway = GatewayOverEcho(("Security:ForwardedHeaders:Enabled", "true"));

        // The ingress appended the real address after whatever the client claimed.
        var echoed = await EchoAsync(gateway, peer: "100.100.0.10", forwardedFor: $"{ForgedAddress}, {ClientAddress}");

        Assert.Equal(ClientAddress, echoed.GetProperty("forwardedFor").GetString());
        Assert.Equal("https", echoed.GetProperty("forwardedProto").GetString());
        Assert.Equal(string.Empty, echoed.GetProperty("originalFor").GetString());
    }

    public static TheoryData<string> AnsweredPaths => new()
    {
        "/api/v1/booking/echo", // proxied
        "/not-a-route", // the Gateway's own no-route 404
    };

    [Theory]
    [MemberData(nameof(AnsweredPaths))]
    public async Task EveryResponseCarriesTheSecurityHeaders(string path)
    {
        using var gateway = GatewayOverEcho();
        using var client = gateway.CreateClient();

        var response = await client.GetAsync(path);

        AssertSecurityHeaders(response);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task ATranslatedDestinationFailureCarriesTheSecurityHeaders()
    {
        // Nothing listens here, so the failure transform clears the headers and writes its own body.
        using var gateway = new WebApplicationFactory<GatewayAnchor>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["services:booking:http:0"] = "http://127.0.0.1:59401" })));
        using var client = gateway.CreateClient();

        var response = await client.GetAsync("/api/v1/booking/appointments");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        AssertSecurityHeaders(response);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task ADestinationsOwnCacheControlIsKept()
    {
        using var gateway = GatewayOverEcho();
        using var client = gateway.CreateClient();

        var response = await client.GetAsync("/api/v1/booking/cached");

        AssertSecurityHeaders(response);
        var cacheControl = response.Headers.CacheControl!;
        Assert.True(cacheControl.Private);
        Assert.Equal(TimeSpan.FromSeconds(60), cacheControl.MaxAge);
        Assert.False(cacheControl.NoStore);
    }

    [Fact]
    public void TheDefaultBodyCeilingIsOneMegabyte()
    {
        using var gateway = GatewayOverEcho();

        var kestrel = gateway.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;

        Assert.Equal(1024 * 1024, kestrel.Limits.MaxRequestBodySize);
    }

    [Fact]
    public void OnlyTheMediaUploadRouteIsRaised_ToExactlyWhatProviderAccepts()
    {
        using var gateway = new WebApplicationFactory<GatewayAnchor>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["services:booking:http:0"] = "http://127.0.0.1:59402",
                    ["services:provider:http:0"] = "http://127.0.0.1:59403",
                })));

        var routes = gateway.Services.GetRequiredService<IProxyConfigProvider>().GetConfig().Routes;

        Assert.Equal(MediaModule.MaxUploadBytes, Assert.Single(routes, r => r.RouteId == "provider-media").MaxRequestBodySize);
        Assert.All(routes.Where(r => r.RouteId != "provider-media"), route => Assert.Null(route.MaxRequestBodySize));
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        Assert.Equal("nosniff", Single(response, "X-Content-Type-Options"));
        Assert.Equal("no-referrer", Single(response, "Referrer-Policy"));
        Assert.Equal("DENY", Single(response, "X-Frame-Options"));
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", Single(response, "Content-Security-Policy"));
    }

    private static string Single(HttpResponseMessage response, string header) =>
        response.Headers.TryGetValues(header, out var values)
            ? values.Single()
            : response.Content.Headers.TryGetValues(header, out var contentValues)
                ? contentValues.Single()
                : throw new Xunit.Sdk.XunitException($"Response {(int)response.StatusCode} has no {header} header.");
}
