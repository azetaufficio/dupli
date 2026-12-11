namespace Dupli.Server.Domain.Operators;

/// <summary>Ordered: a higher role includes every permission of the lower ones.</summary>
public enum OperatorRole
{
    /// <summary>Read-only: dashboard, agents, policies, jobs, logs, alerts. No snapshot contents.</summary>
    Viewer = 0,

    /// <summary>Runs the backups: policies, connections, agents, jobs, snapshot browsing and restores.</summary>
    Operator = 1,

    /// <summary>Everything, plus operator users, storage target writes and releases.</summary>
    Owner = 2,
}

/// <summary>
/// A person allowed to use the web UI. Invited by email; the first Entra ID sign-in binds the row to the
/// immutable (<see cref="TenantId"/>, <see cref="ObjectId"/>) pair, which every later sign-in matches on.
/// </summary>
public sealed class OperatorUser
{
    public Guid Id { get; set; }
    public required string Email { get; set; }
    public OperatorRole Role { get; set; }

    /// <summary>Entra ID <c>tid</c>/<c>oid</c>; null until the invitation has been used.</summary>
    public string? TenantId { get; set; }
    public string? ObjectId { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>UI language ("en", "it"); null means unset, the browser's language is used instead.</summary>
    public string? Language { get; set; }

    public DateTimeOffset? LastLoginAt { get; set; }
    public DateTimeOffset? DisabledAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public required string CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public required string UpdatedBy { get; set; }

    /// <summary>Local mode: PBKDF2 hash from <c>PasswordHasher</c>; null until the invitation is activated.</summary>
    public string? PasswordHash { get; set; }
    public DateTimeOffset? PasswordChangedAt { get; set; }

    /// <summary>
    /// Local mode: carried by the session cookie and compared on every request. Rotated on password change/reset,
    /// disabling and TOTP reset, which ends every open session of the user.
    /// </summary>
    public string SecurityStamp { get; set; } = NewSecurityStamp();

    /// <summary>Local mode: TOTP secret protected with Data Protection. With <see cref="TotpEnabledAt"/> null it is a pending enrollment.</summary>
    public string? TotpSecretProtected { get; set; }
    public DateTimeOffset? TotpEnabledAt { get; set; }

    /// <summary>Last accepted TOTP time step, so a code cannot be replayed.</summary>
    public long? TotpLastStep { get; set; }

    /// <summary>Consecutive failed password/TOTP attempts; reset by a successful sign-in.</summary>
    public int FailedLoginCount { get; set; }
    public DateTimeOffset? LockoutUntil { get; set; }

    public static string NewSecurityStamp() => Guid.NewGuid().ToString("N");

    /// <summary>Entra ID only: whether the invitation was used. Use <c>OperatorStatus.IsActivated</c> for the current mode.</summary>
    public bool IsBound => ObjectId is not null;
    public bool IsActive => DisabledAt is null;
}

public static class OperatorTokenPurpose
{
    public const string Activation = "activation";
    public const string PasswordReset = "password_reset";
}

/// <summary>Single-use activation / password-reset link token (Local mode). Only the SHA-256 of the token is stored.</summary>
public sealed class OperatorUserToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string Purpose { get; set; }
    public required string TokenHash { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public required string CreatedBy { get; set; }
}

/// <summary>Single-use TOTP recovery code (Local mode); only its hash is stored.</summary>
public sealed class OperatorRecoveryCode
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string CodeHash { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}
