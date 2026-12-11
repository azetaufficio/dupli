using System.Security.Claims;
using System.Security.Cryptography;
using Dupli.Server.Api;
using Dupli.Server.Configuration;
using Dupli.Server.Domain.Monitoring;
using Dupli.Server.Domain.Operators;
using Dupli.Server.Infrastructure.Database;
using Dupli.Server.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dupli.Server.Auth;

/// <summary>Claim carrying the user's <see cref="OperatorUser.SecurityStamp"/> in a Local session (or pending 2FA) cookie.</summary>
public static class LocalClaims
{
    public const string Stamp = "dupli:stamp";
}

public enum LocalSignInStatus
{
    Success,
    TotpRequired,

    /// <summary>Unknown user, wrong password, locked account or not activated: deliberately indistinguishable.</summary>
    Failed,
}

public sealed record LocalSignInResult(LocalSignInStatus Status, OperatorUser? User = null)
{
    public static readonly LocalSignInResult Failure = new(LocalSignInStatus.Failed);
}

public sealed record TotpEnrollment(string Secret, string OtpAuthUri);

public sealed record TotpStatus(bool Enabled, int RecoveryCodesLeft);

public sealed record IssuedToken(string Token, string Purpose, DateTimeOffset ExpiresAt);

public sealed record TokenInfo(string Email, string Purpose);

/// <summary>
/// Local mode accounts: setup wizard, password and TOTP sign-in, activation/reset tokens, password change and TOTP
/// management. Passwords use <see cref="PasswordHasher{TUser}"/>; the NIST 800-63B policy is length only (10 to 128),
/// with an account lockout after consecutive failures (password or TOTP) instead of composition rules.
/// </summary>
public sealed class LocalAccounts(
    DupliDbContext db,
    OperatorDirectory directory,
    IDataProtectionProvider dataProtection,
    TimeProvider time,
    IOptions<DupliServerOptions> options,
    ILogger<LocalAccounts> logger,
    INotificationChannel? channel = null)
{
    public const int RecoveryCodeCount = 10;
    private const string Issuer = "Dupli";

    private static readonly PasswordHasher<OperatorUser> Hasher = new();
    private static readonly OperatorUser DummyUser = new() { Email = "dummy", CreatedBy = "dummy", UpdatedBy = "dummy" };
    // Verified when the account does not exist (or cannot sign in), so the response time does not tell.
    private static readonly string DummyHash = Hasher.HashPassword(DummyUser, "dummy-password-for-timing");

    private readonly IDataProtector _totpProtector = dataProtection.CreateProtector("Dupli.Totp.v1");

    private LocalAuthOptions Local => options.Value.Auth.Local;

    /// <summary>Whether mail can be sent (a notification channel is configured): enables "forgot password" and emailed links.</summary>
    public bool MailAvailable => channel?.IsConfigured == true;

    /// <summary>The Local endpoints answer 404 <c>local_mode_only</c> in any other mode.</summary>
    public static void RequireLocalMode(AuthMode mode)
    {
        if (mode != AuthMode.Local)
            throw new ApiException(StatusCodes.Status404NotFound, "Local authentication is not enabled (Dupli:Auth:Mode)", "local_mode_only");
    }

    // Setup ------------------------------------------------------------------------------------------------

    public async Task<bool> IsSetupRequiredAsync(CancellationToken ct) => !await db.OperatorUsers.AnyAsync(ct);

    /// <summary>Creates the first Owner. Only while the operator table is empty; serialized with the operator lock.</summary>
    public async Task<OperatorUser> SetupOwnerAsync(string? email, string? displayName, string? password, CancellationToken ct)
    {
        var validEmail = UsersApi.ValidEmail(email);
        ValidatePassword(password);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OperatorDirectory.LockAsync(db, ct);
        if (await db.OperatorUsers.AnyAsync(ct))
            throw ApiException.Conflict("The setup has already been completed", "setup_closed");

        var now = time.GetUtcNow();
        var user = new OperatorUser
        {
            Id = Guid.NewGuid(),
            Email = validEmail,
            Role = OperatorRole.Owner,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(),
            CreatedAt = now,
            CreatedBy = "setup",
            UpdatedAt = now,
            UpdatedBy = "setup",
            LastLoginAt = now,
        };
        SetPassword(user, password!, now);
        db.OperatorUsers.Add(user);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        logger.LogWarning("Setup wizard completed: owner {Email} created", user.Email);
        return user;
    }

    // Password policy --------------------------------------------------------------------------------------

    public static void ValidatePassword(string? password)
    {
        if (password is null || password.Length < LocalAuthOptions.MinPasswordLength)
            throw ApiException.BadRequest($"The password must be at least {LocalAuthOptions.MinPasswordLength} characters", "password_too_short");
        if (password.Length > LocalAuthOptions.MaxPasswordLength)
            throw ApiException.BadRequest($"The password must be at most {LocalAuthOptions.MaxPasswordLength} characters", "password_too_long");
    }

    private static void SetPassword(OperatorUser user, string password, DateTimeOffset now)
    {
        user.PasswordHash = Hasher.HashPassword(user, password);
        user.PasswordChangedAt = now;
        user.SecurityStamp = OperatorUser.NewSecurityStamp();
        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
    }

    // Sign-in ----------------------------------------------------------------------------------------------

    /// <summary>Password step. Success carries the user to issue the session for; TotpRequired means a second factor is due.</summary>
    public async Task<LocalSignInResult> PasswordSignInAsync(string? email, string? password, CancellationToken ct)
    {
        var normalized = string.IsNullOrWhiteSpace(email) ? "" : OperatorDirectory.Normalize(email);
        var user = normalized.Length == 0 ? null : await db.OperatorUsers.SingleOrDefaultAsync(u => u.Email.ToLower() == normalized, ct);
        password ??= "";

        if (user is null)
        {
            Hasher.VerifyHashedPassword(DummyUser, DummyHash, password);
            return LocalSignInResult.Failure;
        }

        var now = time.GetUtcNow();
        if (user.LockoutUntil is { } lockedUntil && lockedUntil > now)
        {
            logger.LogWarning("Sign-in refused for {Email}: the account is locked until {LockoutUntil}", user.Email, lockedUntil);
            return LocalSignInResult.Failure;
        }
        if (user.PasswordHash is null || !user.IsActive)
        {
            Hasher.VerifyHashedPassword(DummyUser, DummyHash, password);
            logger.LogWarning("Sign-in refused for {Email}: {Reason}", user.Email, user.IsActive ? "not activated" : "disabled");
            return LocalSignInResult.Failure;
        }

        var result = Hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (result == PasswordVerificationResult.Failed)
        {
            await RegisterFailureAsync(user, ct);
            return LocalSignInResult.Failure;
        }

        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = Hasher.HashPassword(user, password);
            await db.SaveChangesAsync(ct);
        }

        if (user.TotpEnabledAt is not null)
            return new LocalSignInResult(LocalSignInStatus.TotpRequired, user);

        await CompleteSignInAsync(user, ct);
        return new LocalSignInResult(LocalSignInStatus.Success, user);
    }

    private async Task CompleteSignInAsync(OperatorUser user, CancellationToken ct)
    {
        // Atomic: never overwrites a failure counted meanwhile by a concurrent attempt with a stale value.
        var now = time.GetUtcNow();
        await db.OperatorUsers.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.FailedLoginCount, 0)
            .SetProperty(u => u.LockoutUntil, (DateTimeOffset?)null)
            .SetProperty(u => u.LastLoginAt, now), ct);
    }

    /// <summary>Counts a failed password/TOTP attempt; the limit locks the account for the configured duration.</summary>
    private async Task RegisterFailureAsync(OperatorUser user, CancellationToken ct)
    {
        var max = Local.MaxFailedAttempts;
        var until = time.GetUtcNow() + Local.LockoutDuration;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE operator_user SET
                lockout_until = CASE WHEN failed_login_count + 1 >= {max} THEN {until} ELSE lockout_until END,
                failed_login_count = CASE WHEN failed_login_count + 1 >= {max} THEN 0 ELSE failed_login_count + 1 END
            WHERE id = {user.Id}
            """, ct);
        if (user.FailedLoginCount + 1 >= max)
            logger.LogWarning("Account {Email} locked until {LockoutUntil} after {Attempts} failed attempts", user.Email, until, max);
    }

    /// <summary>
    /// Second step of the sign-in. <paramref name="stamp"/> is the one held by the pending 2FA cookie: a password
    /// change or TOTP reset in between invalidates it. Returns null when the code is wrong (or the account is locked).
    /// </summary>
    /// <exception cref="ApiException">401 <c>mfa_expired</c> when the pending sign-in is no longer valid.</exception>
    public async Task<OperatorUser?> VerifyTotpAsync(Guid userId, string? stamp, string? code, string? recoveryCode, CancellationToken ct)
    {
        var user = await db.OperatorUsers.SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || !user.IsActive || user.PasswordHash is null || user.TotpEnabledAt is null || user.SecurityStamp != stamp)
            throw ApiException.Unauthorized("The two-factor step has expired: sign in again", "mfa_expired");

        var now = time.GetUtcNow();
        if (user.LockoutUntil is { } lockedUntil && lockedUntil > now)
        {
            logger.LogWarning("Two-factor step refused for {Email}: the account is locked until {LockoutUntil}", user.Email, lockedUntil);
            return null;
        }

        var accepted = !string.IsNullOrWhiteSpace(recoveryCode)
            ? await TryUseRecoveryCodeAsync(user, recoveryCode, now, ct)
            : await TryUseTotpAsync(user, code, now, ct);
        if (!accepted)
        {
            await RegisterFailureAsync(user, ct);
            return null;
        }

        await CompleteSignInAsync(user, ct);
        return user;
    }

    private async Task<bool> TryUseTotpAsync(OperatorUser user, string? code, DateTimeOffset now, CancellationToken ct)
    {
        var step = Totp.Verify(ReadSecret(user), code, now, user.TotpLastStep);
        if (step is null)
            return false;
        // Atomic claim of the step: two concurrent requests with the same code cannot both pass.
        var claimed = await db.OperatorUsers
            .Where(u => u.Id == user.Id && (u.TotpLastStep == null || u.TotpLastStep < step))
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.TotpLastStep, step), ct);
        return claimed == 1;
    }

    private async Task<bool> TryUseRecoveryCodeAsync(OperatorUser user, string recoveryCode, DateTimeOffset now, CancellationToken ct)
    {
        var hash = HashRecoveryCode(user.Id, recoveryCode);
        var claimed = await db.OperatorRecoveryCodes
            .Where(c => c.UserId == user.Id && c.CodeHash == hash && c.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), ct);
        return claimed == 1;
    }

    private byte[] ReadSecret(OperatorUser user) => Totp.FromBase32(_totpProtector.Unprotect(user.TotpSecretProtected!));

    // Tokens (activation / password reset) --------------------------------------------------------------------

    /// <summary>The purpose a link for this user has: activation until a password is set, then password reset.</summary>
    public static string PurposeFor(OperatorUser user) => user.PasswordHash is null ? OperatorTokenPurpose.Activation : OperatorTokenPurpose.PasswordReset;

    /// <summary>Issues a link token, invalidating the unused ones of the same purpose. Only its hash is stored.</summary>
    public async Task<IssuedToken> CreateTokenAsync(OperatorUser user, string purpose, string createdBy, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var lifetime = purpose == OperatorTokenPurpose.Activation ? Local.ActivationTokenLifetime : Local.ResetTokenLifetime;
        var token = SecretHashing.NewSecret();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.OperatorUserTokens
            .Where(t => t.UserId == user.Id && t.Purpose == purpose && t.UsedAt == null)
            .ExecuteDeleteAsync(ct);
        db.OperatorUserTokens.Add(new OperatorUserToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Purpose = purpose,
            TokenHash = SecretHashing.Hash(token),
            ExpiresAt = now + lifetime,
            CreatedAt = now,
            CreatedBy = createdBy,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new IssuedToken(token, purpose, now + lifetime);
    }

    /// <summary>Validates a token without consuming it (the activation page). Null when unknown, expired, used or no longer applicable.</summary>
    public async Task<TokenInfo?> PeekTokenAsync(string? token, CancellationToken ct)
    {
        var found = await FindUsableTokenAsync(token, ct);
        return found is null ? null : new TokenInfo(found.Value.User.Email, found.Value.Token.Purpose);
    }

    private async Task<(OperatorUserToken Token, OperatorUser User)?> FindUsableTokenAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;
        var hash = SecretHashing.Hash(token);
        var row = await db.OperatorUserTokens.SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (row is null || row.UsedAt is not null || row.ExpiresAt <= time.GetUtcNow())
            return null;
        var user = await db.OperatorUsers.SingleOrDefaultAsync(u => u.Id == row.UserId, ct);
        if (user is null || !user.IsActive)
            return null;
        // The token must still fit the account: an activation token only while no password is set, a reset only after.
        var applies = row.Purpose == OperatorTokenPurpose.Activation ? user.PasswordHash is null : user.PasswordHash is not null;
        return applies ? (row, user) : null;
    }

    /// <summary>
    /// Consumes the token and sets the password: rotates the security stamp (every session ends), clears the lockout
    /// and leaves the TOTP as it is.
    /// </summary>
    /// <exception cref="ApiException">400 <c>invalid_token</c>; 400 <c>password_too_short</c>/<c>password_too_long</c>.</exception>
    public async Task<OperatorUser> RedeemTokenAsync(string? token, string? newPassword, CancellationToken ct)
    {
        ValidatePassword(newPassword);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var found = await FindUsableTokenAsync(token, ct) ?? throw InvalidToken();
        var now = time.GetUtcNow();

        // Atomic claim: of two concurrent redemptions only one wins.
        var claimed = await db.OperatorUserTokens
            .Where(t => t.Id == found.Token.Id && t.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now), ct);
        if (claimed != 1)
            throw InvalidToken();

        var user = found.User;
        SetPassword(user, newPassword!, now);
        user.UpdatedAt = now;
        user.UpdatedBy = user.Email;
        await db.SaveChangesAsync(ct);
        // Any other link of this person is obsolete now.
        await db.OperatorUserTokens.Where(t => t.UserId == user.Id && t.UsedAt == null).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        directory.Invalidate(user.Id);
        logger.LogInformation("Password set for {Email} with a {Purpose} link", user.Email, found.Token.Purpose);
        return user;
    }

    private static ApiException InvalidToken() => ApiException.BadRequest("This link is invalid or has expired", "invalid_token");

    // Account (signed in) -----------------------------------------------------------------------------------

    /// <summary>Verifies the caller's current password; a wrong one counts as a failed attempt.</summary>
    private async Task<OperatorUser> RequirePasswordAsync(Guid userId, string? password, CancellationToken ct)
    {
        var user = await db.OperatorUsers.SingleOrDefaultAsync(u => u.Id == userId, ct) ?? throw ApiException.NotFound("User");
        if (user.PasswordHash is null
            || Hasher.VerifyHashedPassword(user, user.PasswordHash, password ?? "") == PasswordVerificationResult.Failed)
        {
            await RegisterFailureAsync(user, ct);
            throw ApiException.BadRequest("The current password is wrong", "wrong_password");
        }
        return user;
    }

    /// <summary>Changes the password and rotates the stamp: the caller re-issues its own session, the others end.</summary>
    public async Task<OperatorUser> ChangePasswordAsync(Guid userId, string? currentPassword, string? newPassword, CancellationToken ct)
    {
        var user = await RequirePasswordAsync(userId, currentPassword, ct);
        ValidatePassword(newPassword);
        var now = time.GetUtcNow();
        SetPassword(user, newPassword!, now);
        user.UpdatedAt = now;
        user.UpdatedBy = user.Email;
        await db.SaveChangesAsync(ct);
        directory.Invalidate(user.Id);
        return user;
    }

    public async Task<TotpStatus> GetTotpStatusAsync(Guid userId, CancellationToken ct)
    {
        var user = await db.OperatorUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct) ?? throw ApiException.NotFound("User");
        var left = user.TotpEnabledAt is null ? 0 : await db.OperatorRecoveryCodes.CountAsync(c => c.UserId == userId && c.UsedAt == null, ct);
        return new TotpStatus(user.TotpEnabledAt is not null, left);
    }

    /// <summary>Generates a secret and stores it, not yet enabled, until a code proves the authenticator app has it.</summary>
    public async Task<TotpEnrollment> BeginTotpEnrollmentAsync(Guid userId, CancellationToken ct)
    {
        var user = await db.OperatorUsers.SingleOrDefaultAsync(u => u.Id == userId, ct) ?? throw ApiException.NotFound("User");
        if (user.TotpEnabledAt is not null)
            throw ApiException.Conflict("Two-factor authentication is already enabled: disable it first");

        var secret = Totp.ToBase32(Totp.NewSecret());
        user.TotpSecretProtected = _totpProtector.Protect(secret);
        await db.SaveChangesAsync(ct);
        return new TotpEnrollment(secret, Totp.OtpAuthUri(Issuer, user.Email, secret));
    }

    /// <summary>Enables TOTP when <paramref name="code"/> is valid for the pending secret. Returns the recovery codes, shown once.</summary>
    public async Task<IReadOnlyList<string>> ConfirmTotpEnrollmentAsync(Guid userId, string? code, CancellationToken ct)
    {
        var user = await db.OperatorUsers.SingleOrDefaultAsync(u => u.Id == userId, ct) ?? throw ApiException.NotFound("User");
        if (user.TotpEnabledAt is not null || user.TotpSecretProtected is null)
            throw ApiException.Conflict("There is no pending two-factor enrollment");

        var now = time.GetUtcNow();
        var step = Totp.Verify(ReadSecret(user), code, now, null);
        if (step is null)
            throw ApiException.BadRequest("The code is wrong", "invalid_code");

        user.TotpEnabledAt = now;
        user.TotpLastStep = step;
        user.UpdatedAt = now;
        user.UpdatedBy = user.Email;
        var codes = ReplaceRecoveryCodes(user.Id);
        await db.SaveChangesAsync(ct);
        return codes;
    }

    public async Task DisableTotpAsync(Guid userId, string? password, CancellationToken ct)
    {
        var user = await RequirePasswordAsync(userId, password, ct);
        ClearTotp(user);
        user.UpdatedAt = time.GetUtcNow();
        user.UpdatedBy = user.Email;
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<string>> RegenerateRecoveryCodesAsync(Guid userId, string? password, CancellationToken ct)
    {
        var user = await RequirePasswordAsync(userId, password, ct);
        if (user.TotpEnabledAt is null)
            throw ApiException.Conflict("Two-factor authentication is not enabled");
        var codes = ReplaceRecoveryCodes(user.Id);
        await db.SaveChangesAsync(ct);
        return codes;
    }

    /// <summary>Owner or break-glass intervention (lost authenticator and codes): TOTP off, sessions ended, lockout cleared.</summary>
    public async Task ResetTotpAsync(Guid userId, string by, CancellationToken ct)
    {
        var user = await db.OperatorUsers.SingleOrDefaultAsync(u => u.Id == userId, ct) ?? throw ApiException.NotFound("User");
        ClearTotp(user);
        user.SecurityStamp = OperatorUser.NewSecurityStamp();
        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
        user.UpdatedAt = time.GetUtcNow();
        user.UpdatedBy = by;
        await db.SaveChangesAsync(ct);
        directory.Invalidate(user.Id);
    }

    private void ClearTotp(OperatorUser user)
    {
        user.TotpSecretProtected = null;
        user.TotpEnabledAt = null;
        user.TotpLastStep = null;
        db.OperatorRecoveryCodes.RemoveRange(db.OperatorRecoveryCodes.Where(c => c.UserId == user.Id));
    }

    /// <summary>Drops the old codes and adds <see cref="RecoveryCodeCount"/> new ones (not saved).</summary>
    private List<string> ReplaceRecoveryCodes(Guid userId)
    {
        db.OperatorRecoveryCodes.RemoveRange(db.OperatorRecoveryCodes.Where(c => c.UserId == userId));
        var codes = new List<string>();
        for (var i = 0; i < RecoveryCodeCount; i++)
        {
            var code = NewRecoveryCode();
            codes.Add(code);
            db.OperatorRecoveryCodes.Add(new OperatorRecoveryCode { Id = Guid.NewGuid(), UserId = userId, CodeHash = HashRecoveryCode(userId, code) });
        }
        return codes;
    }

    private const string RecoveryAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    /// <summary>12 characters (about 59 bits) in three groups, e.g. <c>k3x9-mq4t-z7bd</c>.</summary>
    private static string NewRecoveryCode()
    {
        var chars = new char[14];
        var random = RandomNumberGenerator.GetItems<char>(RecoveryAlphabet, 12);
        for (int i = 0, j = 0; i < chars.Length; i++)
            chars[i] = i is 4 or 9 ? '-' : random[j++];
        return new string(chars);
    }

    // Salted with the user id: the stored hashes of two users never coincide.
    private static string HashRecoveryCode(Guid userId, string code) =>
        SecretHashing.Hash($"{userId:N}:{new string(code.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant()}");

    // Session ---------------------------------------------------------------------------------------------

    /// <summary>The Local session cookie principal. Role and language are added per request from the database.</summary>
    public static ClaimsPrincipal BuildPrincipal(OperatorUser user) => new(new ClaimsIdentity(
        [
            new Claim(OperatorClaims.UserId, user.Id.ToString()),
            new Claim(OperatorClaims.Name, user.DisplayName ?? user.Email),
            new Claim(OperatorClaims.Email, user.Email),
            new Claim(LocalClaims.Stamp, user.SecurityStamp),
        ],
        OperatorAuth.SessionAuthenticationType, OperatorClaims.Name, OperatorClaims.Role));

    // Mail ------------------------------------------------------------------------------------------------

    /// <summary>Sends the link by mail when a channel is configured. A delivery failure is logged, never raised.</summary>
    public async Task<bool> SendLinkAsync(OperatorUser user, IssuedToken token, string url, CancellationToken ct)
    {
        if (channel is not { IsConfigured: true })
            return false;
        try
        {
            await channel.SendAsync(LocalAuthMessages.Link(user.Language, token.Purpose, url, token.ExpiresAt), [user.Email], ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The {Purpose} email to {Email} could not be sent", token.Purpose, user.Email);
            return false;
        }
    }

    /// <summary>
    /// "Forgot password": emails a reset link when the account exists, is active, has a password and mail is
    /// available. The caller answers the same 204 in every case.
    /// </summary>
    public async Task RequestPasswordResetAsync(string? email, string baseUrl, CancellationToken ct)
    {
        if (!MailAvailable || string.IsNullOrWhiteSpace(email))
            return;
        var normalized = OperatorDirectory.Normalize(email);
        var user = await db.OperatorUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Email.ToLower() == normalized, ct);
        if (user is null || !user.IsActive || user.PasswordHash is null)
            return;

        var token = await CreateTokenAsync(user, OperatorTokenPurpose.PasswordReset, "forgot-password", ct);
        await SendLinkAsync(user, token, LinkUrl(baseUrl, token.Token), ct);
    }

    public static string LinkUrl(string baseUrl, string token) => $"{baseUrl.TrimEnd('/')}/activate?token={Uri.EscapeDataString(token)}";

    /// <summary>Base of the links: <c>Dupli:Auth:Local:PublicBaseUrl</c>, else the scheme and host of the request.</summary>
    public string BaseUrl(HttpRequest request) =>
        !string.IsNullOrWhiteSpace(Local.PublicBaseUrl) ? Local.PublicBaseUrl.TrimEnd('/') : $"{request.Scheme}://{request.Host}";

    /// <summary>Warns at startup when Local mode has nobody who can sign in: the setup wizard is open to whoever reaches the server.</summary>
    public static async Task WarnIfSetupOpenAsync(IServiceProvider services, DupliServerOptions options, ILogger logger)
    {
        if (options.Auth.Mode != AuthMode.Local)
            return;
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DupliDbContext>();
        if (!await db.OperatorUsers.AnyAsync())
            logger.LogWarning("No operator user exists: the setup wizard is open, the first person to reach the server creates the owner");
    }
}
