using System.Text.RegularExpressions;

namespace AgendaBuddy.Library.Tools;

/// <summary>
/// The one canonical form an email address takes in persistence, lookups and cache keys.
/// </summary>
/// <remarks>
/// Identity stores credentials and issues the JWT <c>sub</c> lower-cased, and ownership checks compare
/// case-insensitively — so every domain document must hold the same form, or a profile written as
/// <c>Alice@X.com</c> is invisible to the owner's exact-match lookups and can coexist with <c>alice@x.com</c>.
/// </remarks>
public static class Emails
{
    [return: NotNullIfNotNull(nameof(email))]
    public static string? Normalize(string? email) => email?.Trim().ToLowerInvariant();

    public static List<string>? NormalizeAll(IEnumerable<string>? emails) =>
        emails?.Select(email => Normalize(email)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// A case-insensitive whole-value match, for reaching rows written before normalisation.
    /// </summary>
    /// <remarks>The address is <see cref="Regex.Escape"/>d, so it can never be read as a pattern.</remarks>
    public static BsonRegularExpression AnyCase(string email) =>
        new($"^{Regex.Escape(Normalize(email))}$", "i");
}
