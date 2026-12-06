using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AgendaBuddy.ServiceDefaults;

/// <summary>
/// Forwarded-header processing, bound from <c>Security:ForwardedHeaders</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every deployed request arrives through at least one proxy (the platform ingress, then the Gateway), so
/// without this <c>Connection.RemoteIpAddress</c> is the proxy's address for every caller — a per-IP limiter
/// becomes one global bucket that a single client can exhaust for everyone — and <c>Request.IsHttps</c> is
/// false behind a TLS-terminating ingress, so HSTS is never emitted.
/// </para>
/// <para>
/// Off unless configured, for the same reason as HSTS (ADR-033): the environment name cannot tell a laptop
/// from a deployment. Only peers inside <see cref="KnownNetworks"/> are believed, so a client cannot
/// forge its own address: the walk over <c>X-Forwarded-For</c> stops at the first entry that did not come
/// from a trusted hop, which is the real client address the public ingress appended.
/// </para>
/// </remarks>
public sealed class ForwardedHeadersSettings
{
    /// <summary>The configuration section these bind from.</summary>
    public const string Section = "Security:ForwardedHeaders";

    /// <summary>
    /// The internal ranges a platform hop can originate from, trusted when enabled with none configured.
    /// An internet client cannot present one of these as its source address at the public ingress.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultKnownNetworks =
    [
        "10.0.0.0/8",
        "172.16.0.0/12",
        "192.168.0.0/16",
        "100.64.0.0/10",
        "fd00::/8",
    ];

    /// <summary>Whether forwarded headers are honoured at all.</summary>
    public static bool Enabled(IConfiguration configuration) =>
        configuration.GetValue($"{Section}:Enabled", false);

    /// <summary>The trusted proxy networks, as CIDR strings.</summary>
    public static IReadOnlyList<string> KnownNetworks(IConfiguration configuration)
    {
        var configured = configuration.GetSection($"{Section}:KnownNetworks").Get<string[]>()
            ?.Where(cidr => !string.IsNullOrWhiteSpace(cidr))
            .Select(cidr => cidr.Trim())
            .ToArray();

        return configured is { Length: > 0 } ? configured : DefaultKnownNetworks;
    }

    /// <summary>
    /// The options the middleware runs with. Throws on a malformed CIDR: a typo in the trust list is
    /// cheapest to notice at startup, and silently trusting less than intended would reintroduce the
    /// shared bucket.
    /// </summary>
    public static ForwardedHeadersOptions BuildOptions(IConfiguration configuration)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,

            // Unbounded hop count, bounded by trust: an internal platform proxy sits between the Gateway and
            // each service, and between the ingress and the Gateway, so a limit of one would resolve to the
            // previous proxy rather than the client. The walk still stops at the first untrusted address.
            ForwardLimit = configuration.GetValue<int?>($"{Section}:ForwardLimit"),
        };

        // The framework defaults trust loopback only. Replaced with the configured set, never left empty.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();

        foreach (var cidr in KnownNetworks(configuration))
        {
            if (!System.Net.IPNetwork.TryParse(cidr, out var network))
            {
                throw new InvalidOperationException(
                    $"{Section}:KnownNetworks contains '{cidr}', which is not a CIDR range.");
            }

            options.KnownIPNetworks.Add(network);
        }

        return options;
    }
}

/// <summary>
/// Places forwarded-header processing at the very start of every pipeline, ahead of anything a service's
/// <c>Program.cs</c> registers.
/// </summary>
/// <remarks>
/// A startup filter rather than a call each service places, because the position is the control: Identity
/// registers its rate limiter before transport security, and a limiter that runs before this partitions on
/// the proxy's address.
/// </remarks>
internal sealed class ForwardedHeadersStartupFilter(IConfiguration configuration) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
        app =>
        {
            if (ForwardedHeadersSettings.Enabled(configuration))
            {
                app.UseForwardedHeaders(ForwardedHeadersSettings.BuildOptions(configuration));
            }

            next(app);
        };
}

/// <summary>Registration for <see cref="ForwardedHeadersStartupFilter"/>.</summary>
public static class ForwardedHeadersExtensions
{
    /// <summary>
    /// Registers forwarded-header processing under its flag. Called from <c>AddServiceDefaults</c>.
    /// </summary>
    public static IServiceCollection AddAgendaBuddyForwardedHeaders(
        this IServiceCollection services, IConfiguration configuration)
    {
        if (ForwardedHeadersSettings.Enabled(configuration))
        {
            // Fails startup on a malformed trust list rather than at the first request.
            _ = ForwardedHeadersSettings.BuildOptions(configuration);
        }

        services.TryAddEnumerable(ServiceDescriptor.Transient<IStartupFilter, ForwardedHeadersStartupFilter>());
        return services;
    }
}
