using AgendaBuddy.IntegrationTests.Harness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AgendaBuddy.IntegrationTests.Audit;

/// <summary>
/// Pins every route that a caller can reach without a token, per service, read from the live endpoint table.
/// </summary>
/// <remarks>
/// No service sets a fallback authorization policy, so a route is anonymous by default: one that forgets
/// <c>RequireAuthorization()</c> ships public with nothing failing. This test turns that omission into a red
/// build. A new anonymous route must be added to the service's list deliberately — and its own anti-oracle,
/// rate-limit and PII story reviewed — rather than arriving by accident.
/// </remarks>
public abstract class AnonymousRouteSurfaceTest<TAnchor>(ServiceHostFixture<TAnchor> host)
    where TAnchor : class
{
    /// <summary>Every route reachable without authentication, as <c>VERB /pattern</c>.</summary>
    protected abstract IReadOnlyCollection<string> ExpectedAnonymousRoutes { get; }

    /// <summary>ServiceDefaults' health and liveness probes, mapped by every service.</summary>
    protected static readonly string[] Probes = ["* /alive", "* /health"];

    [Fact]
    public void OnlyTheDeclaredRoutesAreReachableWithoutAToken()
    {
        using var service = host.StartService("Production");

        var anonymous = AnonymousRoutes(service.Services);

        var expected = ExpectedAnonymousRoutes.Order(StringComparer.Ordinal).ToList();
        if (!expected.SequenceEqual(anonymous))
        {
            // The whole surface, not a truncated collection diff: the fix is usually to read it.
            Assert.Fail(
                "Anonymous routes differ from the declared list.\n" +
                $"Unexpected: {string.Join(", ", anonymous.Except(expected))}\n" +
                $"Missing: {string.Join(", ", expected.Except(anonymous))}");
        }
    }

    internal static IReadOnlyList<string> AnonymousRoutes(IServiceProvider services) =>
        services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
                               || endpoint.Metadata.GetMetadata<IAuthorizeData>() is null)
            .SelectMany(endpoint =>
                (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"])
                .Select(verb => $"{verb} /{endpoint.RoutePattern.RawText?.Trim('/')}"))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
}

[Collection(HarnessCollection.Name)]
public class BookingAnonymousRouteSurfaceTest(ServiceHostFixture<BookingAnchor> host)
    : AnonymousRouteSurfaceTest<BookingAnchor>(host), IClassFixture<ServiceHostFixture<BookingAnchor>>
{
    protected override IReadOnlyCollection<string> ExpectedAnonymousRoutes =>
    [
        .. Probes,
        // Stripe-hosted pages redirect back here; each answers only with a fixed app deep link.
        "GET /api/v1/payments/customer/cancel",
        "GET /api/v1/payments/customer/return",
        "GET /api/v1/payments/provider/refresh",
        "GET /api/v1/payments/provider/return",
        // Authenticated by Stripe's signature header, not a bearer token.
        "POST /api/v1/payments/stripe/webhook",
    ];
}

[Collection(HarnessCollection.Name)]
public class CalendarAnonymousRouteSurfaceTest(ServiceHostFixture<CalendarAnchor> host)
    : AnonymousRouteSurfaceTest<CalendarAnchor>(host), IClassFixture<ServiceHostFixture<CalendarAnchor>>
{
    protected override IReadOnlyCollection<string> ExpectedAnonymousRoutes =>
    [
        .. Probes,
        // The 256-bit feed token in the path is the credential (ADR-073).
        "GET /api/v1/calendar/feed/{file}",
    ];
}

[Collection(HarnessCollection.Name)]
public class CustomerAnonymousRouteSurfaceTest(ServiceHostFixture<CustomerAnchor> host)
    : AnonymousRouteSurfaceTest<CustomerAnchor>(host), IClassFixture<ServiceHostFixture<CustomerAnchor>>
{
    protected override IReadOnlyCollection<string> ExpectedAnonymousRoutes => [.. Probes];
}

[Collection(HarnessCollection.Name)]
public class ProviderAnonymousRouteSurfaceTest(ServiceHostFixture<ProviderAnchor> host)
    : AnonymousRouteSurfaceTest<ProviderAnchor>(host), IClassFixture<ServiceHostFixture<ProviderAnchor>>
{
    protected override IReadOnlyCollection<string> ExpectedAnonymousRoutes =>
    [
        .. Probes,
        // QR landing; identical answer for every code, redirects only to configured https store URLs (ADR-070).
        "GET /api/v1/go/{code}",
    ];
}

[Collection(HarnessCollection.Name)]
public class ServicesAnonymousRouteSurfaceTest(ServiceHostFixture<ServicesAnchor> host)
    : AnonymousRouteSurfaceTest<ServicesAnchor>(host), IClassFixture<ServiceHostFixture<ServicesAnchor>>
{
    protected override IReadOnlyCollection<string> ExpectedAnonymousRoutes => [.. Probes];
}

[Collection(HarnessCollection.Name)]
public class ProfessionAnonymousRouteSurfaceTest(ServiceHostFixture<ProfessionAnchor> host)
    : AnonymousRouteSurfaceTest<ProfessionAnchor>(host), IClassFixture<ServiceHostFixture<ProfessionAnchor>>
{
    protected override IReadOnlyCollection<string> ExpectedAnonymousRoutes =>
    [
        .. Probes,
        // The public profession catalogue, shown before sign-up.
        "GET /api/v1/professions",
        "GET /api/v1/professions/{name}",
    ];
}

[Collection(HarnessCollection.Name)]
public class IdentityAnonymousRouteSurfaceTest(ServiceHostFixture<IdentityAnchor> host)
    : AnonymousRouteSurfaceTest<IdentityAnchor>(host), IClassFixture<ServiceHostFixture<IdentityAnchor>>
{
    protected override IReadOnlyCollection<string> ExpectedAnonymousRoutes =>
    [
        .. Probes,
        // The routes that establish or recover a session cannot require one.
        "POST /api/v1/auth/login",
        "POST /api/v1/auth/logout",
        "POST /api/v1/auth/password-reset/confirm",
        "POST /api/v1/auth/password-reset/request",
        "POST /api/v1/auth/refresh",
        "POST /api/v1/auth/register",
        "POST /api/v1/auth/register/confirm",
        "POST /api/v1/auth/register/verification",
    ];
}
