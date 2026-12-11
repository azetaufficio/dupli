using Dupli.Server.Configuration;
using Dupli.Server.Domain.Operators;

namespace Dupli.Server.Auth;

/// <summary>What "activated" (shown as bound / usable) means depends on the auth mode: a user is never migrated between modes.</summary>
public static class OperatorStatus
{
    /// <summary>EntraId: the invitation was used (oid set). Local: a password was set. None: nobody signs in; either counts.</summary>
    public static bool IsActivated(OperatorUser user, AuthMode mode) => mode switch
    {
        AuthMode.EntraId => user.ObjectId is not null,
        AuthMode.Local => user.PasswordHash is not null,
        _ => user.ObjectId is not null || user.PasswordHash is not null,
    };

    /// <summary>Active (not disabled) and activated: someone who can sign in.</summary>
    public static bool IsUsable(OperatorUser user, AuthMode mode) => user.IsActive && IsActivated(user, mode);
}
