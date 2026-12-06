using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace AgendaBuddy.ServiceDefaults;

/// <summary>
/// The public origin to build an absolute URL on — one handed to something outside the cluster, such as a calendar
/// app or a payment provider's redirect — without a trailing slash, or <c>null</c> when none can be trusted.
/// </summary>
/// <remarks>
/// The configured base is the Gateway, the only address an outside party can reach. The request's own origin is used
/// only on a local run: its host comes from a header the caller writes, and behind the Gateway it is an internal
/// address anyway. A deployed base must be <c>https</c>, because these URLs carry credentials or session ids and are
/// followed by servers that will happily use plain HTTP.
/// </remarks>
public static class PublicBaseUrl
{
    public static string? Resolve(
        IConfiguration configuration, IHostEnvironment environment, HttpRequest request, string configurationKey)
    {
        var local = SecurityFlags.IsLocalRun(configuration, environment);
        var configured = configuration[configurationKey];

        if (string.IsNullOrWhiteSpace(configured))
            return local ? $"{request.Scheme}://{request.Host}" : null;

        if (!Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(local && uri.Scheme == Uri.UriSchemeHttp)))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
