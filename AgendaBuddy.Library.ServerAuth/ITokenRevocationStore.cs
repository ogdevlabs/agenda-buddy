namespace AgendaBuddy.Library.Extensions;

/// <summary>
/// Cross-service access-token denylist, keyed by the token's <c>jti</c> claim, plus a per-subject cutoff
/// that revokes every token a subject was issued before a given instant.
/// </summary>
public interface ITokenRevocationStore
{
    Task RevokeAsync(string jti, DateTimeOffset expiresAtUtc);

    /// <summary>
    /// Revokes every access token issued to <paramref name="subject"/> at or before
    /// <paramref name="issuedBeforeUtc"/> — used when a password is reset or an account is deleted, so
    /// tokens held by other devices stop working immediately instead of living out their lifetime.
    /// </summary>
    Task RevokeAllForSubjectAsync(string subject, DateTimeOffset issuedBeforeUtc);

    Task<bool> IsRevokedAsync(string jti, DateTimeOffset? issuedAtUtc = null, string? subject = null);
}
