namespace AgendaBuddy.Gateway;

/// <summary>
/// Request-body ceilings. Every JSON route is well under a kilobyte or two, so the default is small and the one
/// route that takes a file upload is raised to exactly what its destination accepts.
/// </summary>
public static class GatewayLimits
{
    /// <summary>The ceiling for every route not listed in <see cref="RouteMaxRequestBodyBytes"/>.</summary>
    public const long DefaultMaxRequestBodyBytes = 1024 * 1024;

    /// <summary>
    /// Provider's media upload ceiling: a 5 MiB image plus multipart framing. Must equal
    /// <c>MediaModule.MaxUploadBytes</c>, which a test asserts.
    /// </summary>
    public const long MediaUploadMaxRequestBodyBytes = 5 * 1024 * 1024 + 1024;

    /// <summary>Per-route overrides, keyed by route id.</summary>
    public static readonly IReadOnlyDictionary<string, long> RouteMaxRequestBodyBytes =
        new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["provider-media"] = MediaUploadMaxRequestBodyBytes,
        };
}

/// <summary>
/// Response headers the Gateway adds to everything it answers, its own problem bodies included.
/// </summary>
/// <remarks>
/// Applied from <see cref="HttpResponse.OnStarting(Func{Task})"/> rather than set up front, because the
/// destination-failure transform clears every header before writing its own body, and a header set before that
/// would be lost.
/// </remarks>
public static class GatewaySecurityHeaders
{
    /// <summary>The headers and values, in the order they are written.</summary>
    public static readonly IReadOnlyList<KeyValuePair<string, string>> Values =
    [
        new("X-Content-Type-Options", "nosniff"),
        new("Referrer-Policy", "no-referrer"),
        new("X-Frame-Options", "DENY"),
        new("Content-Security-Policy", "default-src 'none'; frame-ancestors 'none'"),
    ];

    /// <summary>Registers the headers on every response.</summary>
    public static IApplicationBuilder UseGatewaySecurityHeaders(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                foreach (var (name, value) in Values)
                {
                    headers[name] = value;
                }

                // A response that states its own caching (the media GET's private immutable images) keeps it;
                // anything else carries account data and must not be stored.
                if (!headers.ContainsKey("Cache-Control"))
                {
                    headers.CacheControl = "no-store";
                }

                return Task.CompletedTask;
            });

            return next(context);
        });
}
