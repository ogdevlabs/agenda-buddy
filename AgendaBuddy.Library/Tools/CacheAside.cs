using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;

namespace AgendaBuddy.Library.Tools;

public static class CacheAside
{
    private static readonly DistributedCacheEntryOptions Default = new()
    {
        AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5)
    };

    private const int StripeCount = 64;

    private static readonly TimeSpan LockTimeout = TimeSpan.FromMilliseconds(500);

    // Striped rather than one lock for every key, so a slow factory for one key cannot starve every other read,
    // and bounded rather than one per key, so the lock table cannot grow with the key space.
    private static readonly SemaphoreSlim[] Stripes =
        Enumerable.Range(0, StripeCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim StripeFor(string key) =>
        Stripes[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % StripeCount)];

    /// <remarks>
    /// The lock only de-duplicates concurrent misses for the same key; it never decides the answer. A caller that
    /// cannot take it in time reads through to <paramref name="factory"/> rather than receiving <c>default</c>,
    /// which routes render as 404/204 — so contention on the lock must never make existing data look absent.
    /// </remarks>
    public static async Task<T> GetOrCreateAsync<T>(this IDistributedCache cache, string key,
        Func<CancellationToken, Task<T>> factory, DistributedCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (TryRead<T>(await cache.GetStringAsync(key, cancellationToken), out var cached))
        {
            return cached;
        }

        var stripe = StripeFor(key);
        if (!await stripe.WaitAsync(LockTimeout, cancellationToken))
        {
            return await factory(cancellationToken);
        }

        try
        {
            if (TryRead<T>(await cache.GetStringAsync(key, cancellationToken), out cached))
            {
                return cached;
            }

            var value = await factory(cancellationToken);
            if (value is null)
            {
                return default!;
            }

            await cache.SetStringAsync(key, JsonSerializer.Serialize(value), options ?? Default, cancellationToken);
            return value;
        }
        finally
        {
            stripe.Release();
        }
    }

    private static bool TryRead<T>(string? cachedValue, out T value)
    {
        value = default!;
        if (string.IsNullOrWhiteSpace(cachedValue)) return false;

        var deserialized = JsonSerializer.Deserialize<T>(cachedValue);
        if (deserialized is null) return false;

        value = deserialized;
        return true;
    }
}
