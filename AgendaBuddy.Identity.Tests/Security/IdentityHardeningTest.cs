using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using AgendaBuddy.Identity.Services;
using AgendaBuddy.Identity.Tests.Helpers;
using AgendaBuddy.Library.Security;
using AgendaBuddy.Library.Services;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AgendaBuddy.Identity.Tests.Security;

/// <summary>
/// The anonymous and low-entropy edges of the credential lifecycle: what an unauthenticated caller can write
/// to the shared denylist, how many guesses a six-digit code tolerates, and which sessions survive a password
/// reset or an account deletion.
/// </summary>
[Collection("Sequential")]
public class IdentityHardeningTest : IDisposable
{
    private const string Email = "hardening@example.com";
    private const string OtherEmail = "someone-else@example.com";
    private const string Password = "password123";

    private readonly InMemoryCredentialRepository _repo = new();
    private readonly FakeDateTimeProvider _clock = new(new DateTime(2026, 8, 27, 12, 0, 0, DateTimeKind.Utc));
    private readonly FakeTokenRevocationStore _revocations = new();
    private readonly CapturingEmailSender _mail = new();
    private readonly IdentityService _svc;

    public IdentityHardeningTest()
    {
        var (_, privateKeyPem) = RsaKeyHelper.GenerateTestKeyPair();
        Environment.SetEnvironmentVariable("JWT_PRIVATE_KEY", privateKeyPem);
        _svc = new IdentityService(
            _repo,
            _clock,
            tokenRevocationStore: _revocations,
            emailSender: _mail,
            emailOptions: Options.Create(new EmailOptions { AppLinkBaseUrl = "https://app.example.com" }));
    }

    public void Dispose() => Environment.SetEnvironmentVariable("JWT_PRIVATE_KEY", null);

    [Fact]
    public async Task Logout_WithAnUnsignedTokenNamingTheGlobalCutoff_WritesNothing()
    {
        var tokens = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");
        var forged = UnsignedToken(MongoTokenRevocationStore.GlobalCutoffDocumentId, Email);

        await _svc.LogoutAsync(tokens.RefreshToken, forged);

        Assert.Empty(_revocations.Revoked);
    }

    [Fact]
    public async Task Logout_WithATokenSignedByAnotherKey_WritesNothing()
    {
        var tokens = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");
        var foreign = TokenSignedByAFreshKey(Guid.NewGuid().ToString(), Email);

        await _svc.LogoutAsync(tokens.RefreshToken, foreign);

        Assert.Empty(_revocations.Revoked);
    }

    [Fact]
    public async Task Logout_CannotRevokeAnotherAccountsAccessToken()
    {
        var mine = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");
        var theirs = await IdentityTestSession.RegisterConfirmedAsync(_svc, OtherEmail, Password, "Provider");

        await _svc.LogoutAsync(mine.RefreshToken, theirs.AccessToken);

        Assert.Empty(_revocations.Revoked);
    }

    [Fact]
    public async Task Logout_WithAnUnknownRefreshToken_RevokesNothingEvenForAValidAccessToken()
    {
        var tokens = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");

        await _svc.LogoutAsync("not-a-session", tokens.AccessToken);

        Assert.Empty(_revocations.Revoked);
    }

    [Fact]
    public async Task Logout_StillRevokesTheSessionsOwnAccessToken()
    {
        var tokens = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");

        await _svc.LogoutAsync(tokens.RefreshToken, tokens.AccessToken);

        Assert.Single(_revocations.Revoked);
    }

    [Fact]
    public async Task PasswordReset_RevokesEveryAccessTokenTheAccountHolds()
    {
        var tokens = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");
        var resetToken = await _svc.RequestPasswordResetAsync(Email);

        await _svc.ConfirmPasswordResetAsync(Email, resetToken!, "a-new-password");

        Assert.True(await _revocations.IsRevokedAsync(JtiOf(tokens.AccessToken), IssuedAtOf(tokens.AccessToken), Email));
    }

    [Fact]
    public async Task AccountDeletion_RevokesEveryAccessTokenTheAccountHolds()
    {
        var other = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");

        await _svc.DeleteAccountAsync(Email);

        Assert.True(await _revocations.IsRevokedAsync(JtiOf(other.AccessToken), IssuedAtOf(other.AccessToken), Email));
    }

    [Fact]
    public async Task RefreshReplay_AfterTheGraceWindow_EndsTheSessionForEveryone()
    {
        var first = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");
        var second = (await _svc.RefreshAsync(first.RefreshToken))!;

        _clock.Advance(IdentityService.RefreshReuseGrace + TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.RefreshAsync(first.RefreshToken));

        // The current holder is signed out too: nobody can tell which side of the replay is the thief.
        await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.RefreshAsync(second.RefreshToken));
        Assert.True(await _revocations.IsRevokedAsync(
            JtiOf(second.AccessToken), IssuedAtOf(second.AccessToken), Email));
    }

    [Fact]
    public async Task RefreshReplay_InsideTheGraceWindow_IsRefusedWithoutEndingTheSession()
    {
        var first = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");
        var second = (await _svc.RefreshAsync(first.RefreshToken))!;

        await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.RefreshAsync(first.RefreshToken));

        var third = await _svc.RefreshAsync(second.RefreshToken);
        Assert.NotNull(third);
        Assert.Empty(_revocations.SubjectCutoffs);
    }

    [Fact]
    public async Task RefreshReplay_OfAnUnknownToken_TouchesNoAccount()
    {
        var session = await IdentityTestSession.RegisterConfirmedAsync(_svc, Email, Password, "Customer");
        _clock.Advance(TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.RefreshAsync("never-issued"));

        Assert.NotNull(await _svc.RefreshAsync(session.RefreshToken));
        Assert.Empty(_revocations.SubjectCutoffs);
    }

    [Fact]
    public async Task Register_ForAnExistingAddress_EmailsTheOwnerInsteadOfAConfirmation()
    {
        await IdentityTestSession.ConfirmRegistrationAsync(_svc, Email, Password, "Customer");

        await _svc.RegisterAsync(Email, "another-password", "Provider");

        Assert.Contains("already have", _mail.LastBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("confirm-email?token=", _mail.LastBody);
        var stored = await _repo.FindOneAsync(new MongoDB.Bson.BsonDocument("email", Email));
        Assert.Equal("Customer", stored!.Role);
    }

    [Fact]
    public async Task Register_ForAnUnconfirmedAddress_LeavesTheSquattersPendingTokenUntouchedForTheOwnerToReset()
    {
        var squatter = await _svc.RegisterAsync(Email, "squatters-password", "Provider");

        await _svc.RegisterAsync(Email, "owners-password", "Customer");

        // The owner recovers the address through their inbox: the reset proves control of it and confirms it.
        var resetToken = await _svc.RequestPasswordResetAsync(Email);
        await _svc.ConfirmPasswordResetAsync(Email, resetToken!, "owners-new-password");

        Assert.NotNull(await _svc.LoginAsync(Email, "owners-new-password"));
        await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.LoginAsync(Email, "squatters-password"));
        await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.ConfirmEmailAsync(squatter.EmailVerificationToken));
    }

    [Fact]
    public async Task EmailCode_StopsWorkingAfterTheAttemptCap()
    {
        var registration = await _svc.RegisterAsync(Email, Password, "Customer");
        var wrong = registration.EmailVerificationCode == "000000" ? "111111" : "000000";

        for (var i = 0; i < IdentityService.MaxEmailCodeAttempts; i++)
        {
            await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.ConfirmEmailCodeAsync(Email, wrong));
        }

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => _svc.ConfirmEmailCodeAsync(Email, registration.EmailVerificationCode));
        Assert.False((await _repo.FindOneAsync(new MongoDB.Bson.BsonDocument("email", Email)))!.EmailVerified);
    }

    [Fact]
    public async Task EmailCode_StillWorksBelowTheAttemptCap()
    {
        var registration = await _svc.RegisterAsync(Email, Password, "Customer");
        var wrong = registration.EmailVerificationCode == "000000" ? "111111" : "000000";

        for (var i = 0; i < IdentityService.MaxEmailCodeAttempts - 1; i++)
        {
            await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.ConfirmEmailCodeAsync(Email, wrong));
        }

        await _svc.ConfirmEmailCodeAsync(Email, registration.EmailVerificationCode);
        Assert.True((await _repo.FindOneAsync(new MongoDB.Bson.BsonDocument("email", Email)))!.EmailVerified);
    }

    [Fact]
    public async Task EmailCode_TheLinkStillConfirmsAfterTheCodeIsExhausted()
    {
        var registration = await _svc.RegisterAsync(Email, Password, "Customer");
        var wrong = registration.EmailVerificationCode == "000000" ? "111111" : "000000";
        for (var i = 0; i < IdentityService.MaxEmailCodeAttempts; i++)
        {
            await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.ConfirmEmailCodeAsync(Email, wrong));
        }

        await _svc.ConfirmEmailAsync(registration.EmailVerificationToken);

        Assert.True((await _repo.FindOneAsync(new MongoDB.Bson.BsonDocument("email", Email)))!.EmailVerified);
    }

    [Fact]
    public async Task Register_RefusesAPasswordBcryptWouldTruncate()
    {
        var tooLong = new string('a', IdentityService.MaxPasswordBytes + 1);

        await Assert.ThrowsAsync<AuthValidationException>(() => _svc.RegisterAsync(Email, tooLong, "Customer"));
    }

    [Fact]
    public async Task Register_CountsMultiByteCharactersAgainstTheBcryptLimit()
    {
        // 25 three-byte characters: 25 chars, 75 bytes.
        var multiByte = new string('€', 25);

        await Assert.ThrowsAsync<AuthValidationException>(() => _svc.RegisterAsync(Email, multiByte, "Customer"));
    }

    [Fact]
    public async Task Register_AcceptsAPasswordExactlyAtTheLimit()
    {
        var atLimit = new string('a', IdentityService.MaxPasswordBytes);

        var result = await _svc.RegisterAsync(Email, atLimit, "Customer");

        Assert.NotNull(result);
    }

    [Fact]
    public async Task Register_RefusesAnOverlongEmail()
    {
        var email = new string('a', IdentityService.MaxEmailLength) + "@example.com";

        await Assert.ThrowsAsync<AuthValidationException>(() => _svc.RegisterAsync(email, Password, "Customer"));
    }

    [Fact]
    public async Task PasswordResetConfirm_RefusesAPasswordBcryptWouldTruncate()
    {
        await IdentityTestSession.ConfirmRegistrationAsync(_svc, Email, Password, "Customer");
        var resetToken = await _svc.RequestPasswordResetAsync(Email);

        await Assert.ThrowsAsync<AuthValidationException>(
            () => _svc.ConfirmPasswordResetAsync(Email, resetToken!, new string('b', 100)));
    }

    [Fact]
    public async Task Login_WithAnOversizedPassword_IsAPlainRefusal()
    {
        await IdentityTestSession.ConfirmRegistrationAsync(_svc, Email, Password, "Customer");

        await Assert.ThrowsAsync<UnauthorizedException>(() => _svc.LoginAsync(Email, new string('x', 100_000)));
    }

    [Fact]
    public async Task ResetLink_EscapesTheTokenSoItRoundTripsThroughAQueryString()
    {
        await IdentityTestSession.ConfirmRegistrationAsync(_svc, Email, Password, "Customer");

        var token = await _svc.RequestPasswordResetAsync(Email);

        var body = _mail.LastBody;
        var marker = "reset-password?token=";
        var start = body.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = body.IndexOfAny(['\r', '\n'], start);
        var encoded = end < 0 ? body[start..] : body[start..end];

        Assert.DoesNotContain('+', encoded);
        Assert.DoesNotContain('/', encoded);
        Assert.Equal(token, Uri.UnescapeDataString(encoded));
    }

    private static string JtiOf(string accessToken) =>
        new JwtSecurityTokenHandler().ReadJwtToken(accessToken)
            .Claims.First(c => c.Type == JwtRegisteredClaimNames.Jti).Value;

    private static DateTimeOffset IssuedAtOf(string accessToken) =>
        DateTimeOffset.FromUnixTimeSeconds(long.Parse(
            new JwtSecurityTokenHandler().ReadJwtToken(accessToken)
                .Claims.First(c => c.Type == JwtRegisteredClaimNames.Iat).Value));

    private static string UnsignedToken(string jti, string sub)
    {
        static string B64(string json) => Base64UrlEncoder.Encode(json);
        var header = B64("""{"alg":"none","typ":"JWT"}""");
        var payload = B64($$"""{"sub":"{{sub}}","jti":"{{jti}}","iss":"agenda-buddy-identity","exp":253402300799}""");
        return $"{header}.{payload}.";
    }

    private static string TokenSignedByAFreshKey(string jti, string sub)
    {
        using var rsa = RSA.Create(2048);
        var token = new JwtSecurityToken(
            issuer: "agenda-buddy-identity",
            claims: [new Claim(JwtRegisteredClaimNames.Sub, sub), new Claim(JwtRegisteredClaimNames.Jti, jti)],
            expires: DateTime.UtcNow.AddYears(5),
            signingCredentials: new SigningCredentials(
                new RsaSecurityKey(rsa.ExportParameters(true)), SecurityAlgorithms.RsaSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        public string LastBody { get; private set; } = string.Empty;

        public Task<bool> SendAsync(
            string toAddress, string subject, string body, CancellationToken cancellationToken = default)
        {
            LastBody = body;
            return Task.FromResult(true);
        }

        public Task<bool> SendAsync(
            string toAddress, string subject, string body, string htmlBody, CancellationToken cancellationToken = default)
        {
            LastBody = body;
            return Task.FromResult(true);
        }
    }
}
