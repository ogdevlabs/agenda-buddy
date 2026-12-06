using AgendaBuddy.Library.Calendar;
using AgendaBuddy.Library.Tools;

namespace AgendaBuddy.Calendar.Api.Modules;

/// <summary>
/// The caller's subscribable iCalendar feed (ADR-073/074).
/// </summary>
/// <remarks>
/// Enable, status and revoke act on the signed-in caller's own feed, taken from the token, so there is no address in
/// the request to substitute. The <c>.ics</c> fetch is anonymous because a calendar app subscribing to a URL cannot
/// send a bearer token: the URL is the credential. It is deliberately not a handler — calendar apps poll it, and an
/// audit row per poll is a per-subscriber access log this route must not keep.
/// </remarks>
public class CalendarFeedModule : ICarterModule
{
    public const string BaseUrlKey = "CalendarFeed:BaseUrl";

    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var feed = app.MapGroup("api/v1/calendar/feed")
            .WithTags("CalendarAPI")
            .WithOpenApi()
            .AddEndpointFilter<ProblemDetailsServiceEndpointFilter>();

        feed.MapGet("",
                async Task<Ok<DataResponse<CalendarFeedStatus>>> (
                    IMediator mediator, ClaimsPrincipal user, CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(
                        new GetCalendarFeedStatusQuery { OwnerEmail = CallerEmail(user) }, cancellationToken);
                    return TypedResults.Ok(DataResponse<CalendarFeedStatus>.Ok(result.Value));
                })
            .WithName("GetCalendarFeedStatus")
            .RequireAuthorization();

        // POST both enables and resets: every call issues a new token and revokes the previous URL.
        feed.MapPost("",
                async Task<Results<Ok<DataResponse<CalendarFeedLinkResponse>>, ProblemHttpResult>> (
                    IMediator mediator,
                    IConfiguration configuration,
                    IHostEnvironment environment,
                    HttpContext http,
                    ClaimsPrincipal user,
                    CalendarFeedRequest? request,
                    CancellationToken cancellationToken) =>
                {
                    // Resolved before the token is issued: issuing revokes the previous URL, so failing afterwards
                    // would leave the caller with neither link.
                    var baseUrl = FeedBaseUrl(configuration, environment, http.Request);
                    if (baseUrl is null)
                    {
                        return TypedResults.Problem(
                            title: "Calendar sync is not available",
                            detail: "Calendar sync is not configured on this server.",
                            statusCode: StatusCodes.Status503ServiceUnavailable);
                    }

                    var result = await mediator.Send(
                        new EnableCalendarFeedCommand { OwnerEmail = CallerEmail(user), Language = request?.Language },
                        cancellationToken);

                    http.Response.Headers.CacheControl = "no-store";
                    var url = baseUrl + FeedPath(result.Value.Token);
                    return TypedResults.Ok(DataResponse<CalendarFeedLinkResponse>.Ok(
                        new CalendarFeedLinkResponse(url, result.Value.CreatedAt)));
                })
            .WithName("EnableCalendarFeed")
            .RequireAuthorization();

        // 204 whether or not a feed existed: turning off something already off is the outcome asked for.
        feed.MapDelete("",
                async Task<NoContent> (IMediator mediator, ClaimsPrincipal user, CancellationToken cancellationToken) =>
                {
                    await mediator.Send(new DisableCalendarFeedCommand { OwnerEmail = CallerEmail(user) }, cancellationToken);
                    return TypedResults.NoContent();
                })
            .WithName("DisableCalendarFeed")
            .RequireAuthorization();

        // Malformed, unknown and revoked tokens all answer the same empty 404, so the route is not an oracle for
        // which tokens exist.
        feed.MapGet("/{file}",
                async Task<IResult> (ICalendarFeedService calendarFeedService, HttpContext http, string file) =>
                {
                    var headers = http.Response.Headers;
                    headers["Referrer-Policy"] = "no-referrer";
                    headers.XContentTypeOptions = "nosniff";

                    var token = file.EndsWith(".ics", StringComparison.Ordinal) ? file[..^4] : string.Empty;
                    var ics = await calendarFeedService.RenderAsync(token, DateTime.UtcNow);
                    if (ics is null)
                    {
                        headers.CacheControl = "no-store";
                        // A fixed body rather than ProblemDetails, whose per-request traceId would make otherwise
                        // identical answers differ.
                        return Results.Text("Not found", "text/plain; charset=utf-8", statusCode: StatusCodes.Status404NotFound);
                    }

                    headers.CacheControl = "private, max-age=900";
                    return Results.Text(ics, "text/calendar; charset=utf-8");
                })
            .WithName("GetCalendarFeed")
            .AllowAnonymous()
            .Produces(StatusCodes.Status200OK, contentType: "text/calendar")
            .Produces(StatusCodes.Status404NotFound, contentType: "text/plain");
    }

    public static string FeedPath(string token) => $"/api/v1/calendar/feed/{token}.ics";

    /// <summary>
    /// The origin a feed URL is built on, without a trailing slash, or <c>null</c> when none can be trusted.
    /// </summary>
    /// <remarks>
    /// The configured base is the Gateway — the address a calendar app outside the cluster can reach. The request's
    /// own origin is used only on a local run: its host comes from a header the caller writes, so a forged
    /// <c>Host</c> would make the one-time link point at somebody else's server and hand them the credential. For
    /// the same reason a deployed base must be <c>https</c> — the URL is a bearer credential and is fetched by
    /// servers that will follow it over plain HTTP.
    /// </remarks>
    public static string? FeedBaseUrl(IConfiguration configuration, IHostEnvironment environment, HttpRequest request)
    {
        var local = SecurityFlags.IsLocalRun(configuration, environment);
        var configured = configuration[BaseUrlKey];

        if (string.IsNullOrWhiteSpace(configured))
            return local ? $"{request.Scheme}://{request.Host}" : null;

        if (!Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(local && uri.Scheme == Uri.UriSchemeHttp)))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static string CallerEmail(ClaimsPrincipal user) =>
        OwnershipGuard.ResolveCallerEmail(user) ?? throw new ForbiddenException();
}
