using System.Net.Mail;
using System.Security.Claims;
using Dupli.Server.Auth;
using Dupli.Server.Configuration;
using Dupli.Server.Domain.Operators;
using Dupli.Server.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dupli.Server.Api;

/// <summary>
/// Operator users under <c>/api/admin/users</c>: Owners from the web UI, or a break-glass session / the admin key.
/// The last activated (see <see cref="OperatorStatus"/>) active Owner cannot be demoted, disabled or deleted, except by break-glass or the admin key.
/// </summary>
public static class UsersApi
{
    public static void MapUsersApi(this IEndpointRouteBuilder app)
    {
        // Not under the /api/admin group: its Viewer policy would also be required, and a break-glass session has no role.
        var users = app.MapGroup("/api/admin/users").RequireAuthorization(AuthConstants.UsersPolicy).RequireAntiforgeryForCookies();
        users.MapGet("", ListAsync);
        users.MapPost("", InviteAsync);
        users.MapPut("/{id:guid}", UpdateAsync);
        users.MapPost("/{id:guid}/disable", (Guid id, ClaimsPrincipal actor, DupliDbContext db, OperatorDirectory directory, TimeProvider time, IOptions<DupliServerOptions> options, CancellationToken ct) =>
            SetDisabledAsync(id, disabled: true, actor, db, directory, time, options.Value.Auth.Mode, ct));
        users.MapPost("/{id:guid}/enable", (Guid id, ClaimsPrincipal actor, DupliDbContext db, OperatorDirectory directory, TimeProvider time, IOptions<DupliServerOptions> options, CancellationToken ct) =>
            SetDisabledAsync(id, disabled: false, actor, db, directory, time, options.Value.Auth.Mode, ct));
        users.MapDelete("/{id:guid}", DeleteAsync);
        users.MapPost("/{id:guid}/activation-link", ActivationLinkAsync);
        users.MapDelete("/{id:guid}/totp", ResetTotpAsync);

        users.MapGet("/{id:guid}/notification-preferences", GetPreferencesAsync);
        users.MapPut("/{id:guid}/notification-preferences", SetPreferencesAsync);
    }

    private static async Task<IEnumerable<NotificationPreferenceDto>> GetPreferencesAsync(Guid id, DupliDbContext db, CancellationToken ct) =>
        await NotificationsApi.GetPreferencesAsync(await LoadUserAsync(id, db, ct), db, ct);

    private static async Task<IEnumerable<NotificationPreferenceDto>> SetPreferencesAsync(
        Guid id, List<NotificationPreferenceDto> request, DupliDbContext db, CancellationToken ct)
    {
        var user = await LoadUserAsync(id, db, ct);
        await NotificationsApi.SetPreferencesAsync(id, request, db, ct);
        return await NotificationsApi.GetPreferencesAsync(user, db, ct);
    }

    private static async Task<OperatorUser> LoadUserAsync(Guid id, DupliDbContext db, CancellationToken ct) =>
        await db.OperatorUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, ct) ?? throw ApiException.NotFound("User");

    private static async Task<IEnumerable<OperatorUserDto>> ListAsync(DupliDbContext db, IOptions<DupliServerOptions> options, CancellationToken ct)
    {
        var mode = options.Value.Auth.Mode;
        return (await db.OperatorUsers.AsNoTracking().OrderBy(u => u.Email).ToListAsync(ct)).Select(u => ToDto(u, mode)).ToList();
    }

    private static async Task<IResult> InviteAsync(
        InviteOperatorRequest request, HttpContext http, ClaimsPrincipal actor, DupliDbContext db, LocalAccounts accounts,
        IOptions<DupliServerOptions> options, TimeProvider time, CancellationToken ct)
    {
        var email = ValidEmail(request.Email);
        ValidRole(request.Role);
        if (await db.OperatorUsers.AnyAsync(u => u.Email.ToLower() == OperatorDirectory.Normalize(email), ct))
            throw ApiException.Conflict("A user with this email already exists");

        var now = time.GetUtcNow();
        var by = OperatorAuth.Actor(actor);
        var user = new OperatorUser
        {
            Id = Guid.NewGuid(),
            Email = email,
            Role = request.Role,
            CreatedAt = now,
            CreatedBy = by,
            UpdatedAt = now,
            UpdatedBy = by,
        };
        db.OperatorUsers.Add(user);
        await AdminApi.SaveOrConflictAsync(db, "A user with this email already exists", ct);

        var mode = options.Value.Auth.Mode;
        // Local: the person chooses the password through a link, handed over here and emailed when possible.
        var link = mode == AuthMode.Local ? await IssueLinkAsync(user, http, accounts, by, ct) : null;
        return Results.Created($"/api/admin/users/{user.Id}", ToDto(user, mode) with { ActivationLink = link });
    }

    /// <summary>Link for a Local user: activation while no password is set, else a password reset. Clears the lockout.</summary>
    private static async Task<ActivationLinkDto> IssueLinkAsync(OperatorUser user, HttpContext http, LocalAccounts accounts, string by, CancellationToken ct)
    {
        var token = await accounts.CreateTokenAsync(user, LocalAccounts.PurposeFor(user), by, ct);
        var url = LocalAccounts.LinkUrl(accounts.BaseUrl(http.Request), token.Token);
        var sent = await accounts.SendLinkAsync(user, token, url, ct);
        return new ActivationLinkDto(url, token.Purpose, token.ExpiresAt, sent);
    }

    /// <summary>Local mode: a fresh activation (or reset) link, e.g. when the first one expired or a password was forgotten.</summary>
    private static async Task<ActivationLinkDto> ActivationLinkAsync(
        Guid id, HttpContext http, ClaimsPrincipal actor, DupliDbContext db, LocalAccounts accounts, OperatorDirectory directory,
        IOptions<DupliServerOptions> options, TimeProvider time, CancellationToken ct)
    {
        LocalAccounts.RequireLocalMode(options.Value.Auth.Mode);
        var user = await db.OperatorUsers.SingleOrDefaultAsync(u => u.Id == id, ct) ?? throw ApiException.NotFound("User");
        if (!user.IsActive)
            throw ApiException.Conflict("The user is disabled: enable it first");

        var by = OperatorAuth.Actor(actor);
        // An Owner intervention also lifts a lockout.
        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
        user.UpdatedAt = time.GetUtcNow();
        user.UpdatedBy = by;
        await db.SaveChangesAsync(ct);
        directory.Invalidate(user.Id);
        return await IssueLinkAsync(user, http, accounts, by, ct);
    }

    /// <summary>Local mode: the user lost the authenticator and the recovery codes. TOTP off, sessions ended.</summary>
    private static async Task<IResult> ResetTotpAsync(
        Guid id, ClaimsPrincipal actor, LocalAccounts accounts, IOptions<DupliServerOptions> options, CancellationToken ct)
    {
        LocalAccounts.RequireLocalMode(options.Value.Auth.Mode);
        await accounts.ResetTotpAsync(id, OperatorAuth.Actor(actor), ct);
        return Results.NoContent();
    }

    private static Task<OperatorUserDto> UpdateAsync(
        Guid id, UpdateOperatorRequest request, ClaimsPrincipal actor, DupliDbContext db, OperatorDirectory directory, TimeProvider time,
        IOptions<DupliServerOptions> options, CancellationToken ct)
    {
        ValidRole(request.Role);
        return ChangeAsync(id, actor, db, directory, time, options.Value.Auth.Mode, user => user.Role = request.Role, ct);
    }

    /// <summary>Disabling also rotates the security stamp, so it ends the Local sessions at once (EntraId sessions are checked against <c>disabled_at</c>).</summary>
    private static Task<OperatorUserDto> SetDisabledAsync(
        Guid id, bool disabled, ClaimsPrincipal actor, DupliDbContext db, OperatorDirectory directory, TimeProvider time, AuthMode mode, CancellationToken ct) =>
        ChangeAsync(id, actor, db, directory, time, mode, user =>
        {
            user.DisabledAt = disabled ? user.DisabledAt ?? time.GetUtcNow() : null;
            if (disabled)
                user.SecurityStamp = OperatorUser.NewSecurityStamp();
        }, ct);

    /// <summary>Applies <paramref name="change"/> under the operator lock, refusing to leave no usable Owner.</summary>
    private static async Task<OperatorUserDto> ChangeAsync(
        Guid id, ClaimsPrincipal actor, DupliDbContext db, OperatorDirectory directory, TimeProvider time, AuthMode mode, Action<OperatorUser> change, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OperatorDirectory.LockAsync(db, ct);
        var user = await db.OperatorUsers.SingleOrDefaultAsync(u => u.Id == id, ct) ?? throw ApiException.NotFound("User");

        var wasUsableOwner = IsUsableOwner(user, mode);
        change(user);
        if (wasUsableOwner && !IsUsableOwner(user, mode))
            await EnsureAnotherOwnerAsync(user, actor, db, mode, ct);

        user.UpdatedAt = time.GetUtcNow();
        user.UpdatedBy = OperatorAuth.Actor(actor);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        directory.Invalidate(user.Id);
        return ToDto(user, mode);
    }

    /// <summary>Only a never-used invitation can be deleted from the UI; a real user is disabled instead.</summary>
    private static async Task<IResult> DeleteAsync(
        Guid id, ClaimsPrincipal actor, DupliDbContext db, OperatorDirectory directory, IOptions<DupliServerOptions> options, CancellationToken ct)
    {
        var mode = options.Value.Auth.Mode;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OperatorDirectory.LockAsync(db, ct);
        var user = await db.OperatorUsers.SingleOrDefaultAsync(u => u.Id == id, ct) ?? throw ApiException.NotFound("User");

        if (OperatorStatus.IsActivated(user, mode) && !IsPrivileged(actor))
            throw ApiException.Conflict("This user has already signed in: disable it instead");
        if (IsUsableOwner(user, mode))
            await EnsureAnotherOwnerAsync(user, actor, db, mode, ct);

        db.OperatorUsers.Remove(user);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        directory.Invalidate(user.Id);
        return Results.NoContent();
    }

    private static bool IsUsableOwner(OperatorUser user, AuthMode mode) => user.Role == OperatorRole.Owner && OperatorStatus.IsUsable(user, mode);

    private static async Task EnsureAnotherOwnerAsync(OperatorUser user, ClaimsPrincipal actor, DupliDbContext db, AuthMode mode, CancellationToken ct)
    {
        if (IsPrivileged(actor))
            return;
        // Same meaning as OperatorStatus.IsActivated, as a query.
        var others = await db.OperatorUsers.AnyAsync(u =>
            u.Id != user.Id && u.Role == OperatorRole.Owner && u.DisabledAt == null
            && (mode == AuthMode.Local ? u.PasswordHash != null
                : mode == AuthMode.EntraId ? u.ObjectId != null
                : u.ObjectId != null || u.PasswordHash != null), ct);
        if (!others)
            throw ApiException.Conflict("This is the last owner who can sign in: promote another owner first");
    }

    /// <summary>Recovery access: may bypass the last-owner rule and delete users who already signed in.</summary>
    private static bool IsPrivileged(ClaimsPrincipal actor) => OperatorAuth.IsApiKey(actor) || OperatorAuth.IsBreakGlass(actor);

    internal static string ValidEmail(string? email)
    {
        var trimmed = email?.Trim() ?? "";
        if (trimmed.Length is 0 or > 320 || !MailAddress.TryCreate(trimmed, out var parsed) || parsed.Address != trimmed)
            throw ApiException.BadRequest("A valid email address is required");
        return trimmed;
    }

    private static void ValidRole(OperatorRole role)
    {
        if (!Enum.IsDefined(role))
            throw ApiException.BadRequest("role must be Owner, Operator or Viewer");
    }

    private static OperatorUserDto ToDto(OperatorUser u, AuthMode mode) =>
        new(u.Id, u.Email, u.Role, u.DisplayName, u.Language, OperatorStatus.IsActivated(u, mode), u.LastLoginAt, u.DisabledAt, u.CreatedAt, u.CreatedBy,
            u.UpdatedAt, u.UpdatedBy, u.TotpEnabledAt is not null);
}
