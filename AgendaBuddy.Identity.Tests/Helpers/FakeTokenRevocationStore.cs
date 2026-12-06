using AgendaBuddy.Library.Extensions;

namespace AgendaBuddy.Identity.Tests.Helpers;

public class FakeTokenRevocationStore : ITokenRevocationStore
{
    private readonly Dictionary<string, DateTimeOffset> _revoked = new();
    private readonly Dictionary<string, DateTimeOffset> _subjectCutoffs = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, DateTimeOffset> Revoked => _revoked;

    public IReadOnlyDictionary<string, DateTimeOffset> SubjectCutoffs => _subjectCutoffs;

    public Task RevokeAsync(string jti, DateTimeOffset expiresAtUtc)
    {
        _revoked[jti] = expiresAtUtc;
        return Task.CompletedTask;
    }

    public Task RevokeAllForSubjectAsync(string subject, DateTimeOffset issuedBeforeUtc)
    {
        _subjectCutoffs[subject] = issuedBeforeUtc;
        return Task.CompletedTask;
    }

    public Task<bool> IsRevokedAsync(string jti, DateTimeOffset? issuedAtUtc = null, string? subject = null)
    {
        if (_revoked.ContainsKey(jti))
            return Task.FromResult(true);

        if (subject is not null && _subjectCutoffs.TryGetValue(subject, out var cutoff))
            return Task.FromResult(issuedAtUtc is null || issuedAtUtc <= cutoff);

        return Task.FromResult(false);
    }
}
