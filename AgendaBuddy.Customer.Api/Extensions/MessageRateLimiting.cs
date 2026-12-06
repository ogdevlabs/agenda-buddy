using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace AgendaBuddy.Customer.Extensions;

/// <summary>
/// <c>message-send</c>: per signed-in sender, always on. Every send also dispatches an in-app row and a push to
/// the recipient, so an unthrottled sender is a notification flood as much as a storage one. Keyed on the
/// <c>sub</c> claim rather than the IP, because the abuse is per account and many honest users share an address.
/// </summary>
public static class MessageRateLimiting
{
    public const string SendPolicy = "message-send";
    public const int SendsPerMinute = 30;

    public static IServiceCollection AddMessageRateLimiter(this IServiceCollection services)
    {
        var window = TimeSpan.FromMinutes(1);

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = (context, _) =>
            {
                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var value)
                    ? (int)Math.Ceiling(value.TotalSeconds)
                    : (int)window.TotalSeconds;
                context.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
                return ValueTask.CompletedTask;
            };

            limiter.AddPolicy(SendPolicy, httpContext => RateLimitPartition.GetSlidingWindowLimiter(
                httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
                _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = SendsPerMinute,
                    Window = window,
                    SegmentsPerWindow = 6,
                    QueueLimit = 0
                }));
        });

        return services;
    }
}
