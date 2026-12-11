using System.Security.Claims;
using Dupli.Server.Auth;
using Dupli.Server.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Dupli.Server.Api;

/// <summary>
/// The signed-in operator's own credentials under <c>/api/me</c> (Local mode only, 404 <c>local_mode_only</c>
/// otherwise): password change and two-factor (TOTP) management. Like the rest of <c>/api/me</c> it is not
/// reachable with the admin key or a break-glass session.
/// </summary>
public static class AccountApi
{
    public static void MapAccountApi(this IEndpointRouteBuilder app)
    {
        var me = app.MapGroup("/api/me").RequireAuthorization(AuthConstants.MePolicy);
        me.AddEndpointFilter(async (ctx, next) =>
        {
            LocalAccounts.RequireLocalMode(ctx.HttpContext.RequestServices.GetRequiredService<IOptions<DupliServerOptions>>().Value.Auth.Mode);
            return await next(ctx);
        });
        me.RequireAntiforgeryForCookies();

        me.MapPost("/password", ChangePasswordAsync);
        me.MapGet("/totp", TotpStatusAsync);
        me.MapPost("/totp/enroll", EnrollAsync);
        me.MapPost("/totp/confirm", ConfirmAsync);
        me.MapPost("/totp/disable", DisableAsync);
        me.MapPost("/totp/recovery-codes", RecoveryCodesAsync);
    }

    /// <summary>Rotates the stamp (every other session ends) and re-issues this browser's cookie so it stays signed in.</summary>
    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest request, HttpContext http, ClaimsPrincipal caller, LocalAccounts accounts, CancellationToken ct)
    {
        var user = await accounts.ChangePasswordAsync(NotificationsApi.CallerId(caller), request.CurrentPassword, request.NewPassword, ct);
        await http.SignInAsync(OperatorAuth.CookieScheme, LocalAccounts.BuildPrincipal(user));
        return Results.NoContent();
    }

    private static async Task<TotpStatusDto> TotpStatusAsync(ClaimsPrincipal caller, LocalAccounts accounts, CancellationToken ct)
    {
        var status = await accounts.GetTotpStatusAsync(NotificationsApi.CallerId(caller), ct);
        return new TotpStatusDto(status.Enabled, status.RecoveryCodesLeft);
    }

    private static async Task<TotpEnrollmentDto> EnrollAsync(ClaimsPrincipal caller, LocalAccounts accounts, CancellationToken ct)
    {
        var enrollment = await accounts.BeginTotpEnrollmentAsync(NotificationsApi.CallerId(caller), ct);
        return new TotpEnrollmentDto(enrollment.Secret, enrollment.OtpAuthUri);
    }

    /// <summary>A wrong code is a 400, not a 401: the web UI treats 401 as an expired session.</summary>
    private static async Task<RecoveryCodesDto> ConfirmAsync(TotpCodeRequest request, ClaimsPrincipal caller, LocalAccounts accounts, CancellationToken ct) =>
        new(await accounts.ConfirmTotpEnrollmentAsync(NotificationsApi.CallerId(caller), request.Code, ct));

    private static async Task<IResult> DisableAsync(PasswordRequest request, ClaimsPrincipal caller, LocalAccounts accounts, CancellationToken ct)
    {
        await accounts.DisableTotpAsync(NotificationsApi.CallerId(caller), request.Password, ct);
        return Results.NoContent();
    }

    private static async Task<RecoveryCodesDto> RecoveryCodesAsync(PasswordRequest request, ClaimsPrincipal caller, LocalAccounts accounts, CancellationToken ct) =>
        new(await accounts.RegenerateRecoveryCodesAsync(NotificationsApi.CallerId(caller), request.Password, ct));
}

public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);

public sealed record PasswordRequest(string? Password);

public sealed record TotpCodeRequest(string? Code);

public sealed record TotpStatusDto(bool Enabled, int RecoveryCodesLeft);

/// <param name="Secret">Base32, for manual entry.</param>
/// <param name="OtpAuthUri">The <c>otpauth://</c> URI the web UI renders as a QR code.</param>
public sealed record TotpEnrollmentDto(string Secret, string OtpauthUri);

public sealed record RecoveryCodesDto(IReadOnlyList<string> RecoveryCodes);
