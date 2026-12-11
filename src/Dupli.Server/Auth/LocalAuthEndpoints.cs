using System.Security.Claims;
using Dupli.Server.Api;
using Dupli.Server.Configuration;
using Dupli.Server.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Dupli.Server.Auth;

/// <summary>
/// Anonymous endpoints of Local mode under <c>/bff</c>: setup wizard, email/password sign-in with the optional TOTP
/// step, activation/reset links and "forgot password". Every one answers 404 <c>local_mode_only</c> in other modes,
/// takes a JSON body with the antiforgery token (issued by <c>GET /bff/user</c>) and is rate limited per IP.
/// </summary>
public static class LocalAuthEndpoints
{
    public static void MapLocalAuth(this RouteGroupBuilder bff)
    {
        var local = bff.MapGroup("");
        local.AddEndpointFilter(async (ctx, next) =>
        {
            LocalAccounts.RequireLocalMode(ctx.HttpContext.RequestServices.GetRequiredService<IOptions<DupliServerOptions>>().Value.Auth.Mode);
            return await next(ctx);
        });
        local.RequireAntiforgeryForCookies();
        local.RequireRateLimiting(RateLimiting.AnonymousPolicy);

        local.MapGet("/setup", SetupStatusAsync);
        local.MapPost("/setup", SetupAsync);
        local.MapPost("/login/password", PasswordLoginAsync);
        local.MapPost("/login/totp", TotpLoginAsync);
        local.MapGet("/token/{token}", TokenInfoAsync);
        local.MapPost("/token", RedeemTokenAsync);
        local.MapPost("/forgot-password", ForgotPasswordAsync);
    }

    private static async Task<SetupStatusDto> SetupStatusAsync(LocalAccounts accounts, CancellationToken ct) =>
        new(await accounts.IsSetupRequiredAsync(ct));

    private static async Task<IResult> SetupAsync(SetupRequest request, HttpContext http, LocalAccounts accounts, CancellationToken ct)
    {
        var user = await accounts.SetupOwnerAsync(request.Email, request.DisplayName, request.Password, ct);
        await http.SignInAsync(OperatorAuth.CookieScheme, LocalAccounts.BuildPrincipal(user));
        return Results.NoContent();
    }

    private static async Task<LoginResultDto> PasswordLoginAsync(LocalLoginRequest request, HttpContext http, LocalAccounts accounts, CancellationToken ct)
    {
        var result = await accounts.PasswordSignInAsync(request.Email, request.Password, ct);
        switch (result.Status)
        {
            case LocalSignInStatus.TotpRequired:
                await http.SignInAsync(OperatorAuth.TwoFactorScheme, PendingTwoFactor(result.User!));
                return new LoginResultDto(true);
            case LocalSignInStatus.Success:
                await http.SignOutAsync(OperatorAuth.TwoFactorScheme);
                await http.SignInAsync(OperatorAuth.CookieScheme, LocalAccounts.BuildPrincipal(result.User!));
                return new LoginResultDto(false);
            default:
                // The same answer for an unknown email, a wrong password, a locked account and a pending invitation.
                throw ApiException.Unauthorized("Invalid email or password", "invalid_credentials");
        }
    }

    private static async Task<IResult> TotpLoginAsync(TotpLoginRequest request, HttpContext http, LocalAccounts accounts, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Code) == string.IsNullOrWhiteSpace(request.RecoveryCode))
            throw ApiException.BadRequest("Provide either a code or a recovery code", "invalid_code");

        var pending = await http.AuthenticateAsync(OperatorAuth.TwoFactorScheme);
        if (!pending.Succeeded || OperatorClaims.UserIdOf(pending.Principal) is not { } userId)
            throw ApiException.Unauthorized("The two-factor step has expired: sign in again", "mfa_expired");

        var user = await accounts.VerifyTotpAsync(userId, pending.Principal.FindFirstValue(LocalClaims.Stamp), request.Code, request.RecoveryCode, ct)
            ?? throw ApiException.Unauthorized("The code is wrong", "invalid_code");

        await http.SignOutAsync(OperatorAuth.TwoFactorScheme);
        await http.SignInAsync(OperatorAuth.CookieScheme, LocalAccounts.BuildPrincipal(user));
        return Results.NoContent();
    }

    private static ClaimsPrincipal PendingTwoFactor(Domain.Operators.OperatorUser user) => new(new ClaimsIdentity(
        [new Claim(OperatorClaims.UserId, user.Id.ToString()), new Claim(LocalClaims.Stamp, user.SecurityStamp)],
        OperatorAuth.TwoFactorScheme));

    private static async Task<TokenInfoDto> TokenInfoAsync(string token, LocalAccounts accounts, CancellationToken ct)
    {
        var info = await accounts.PeekTokenAsync(token, ct)
            ?? throw new ApiException(StatusCodes.Status404NotFound, "This link is invalid or has expired", "invalid_token");
        return new TokenInfoDto(info.Email, info.Purpose);
    }

    private static async Task<IResult> RedeemTokenAsync(RedeemTokenRequest request, LocalAccounts accounts, CancellationToken ct)
    {
        await accounts.RedeemTokenAsync(request.Token, request.Password, ct);
        return Results.NoContent();
    }

    /// <summary>Always 204, whether or not the account exists, so the endpoint cannot be used to list accounts.</summary>
    private static async Task<IResult> ForgotPasswordAsync(ForgotPasswordRequest request, HttpContext http, LocalAccounts accounts, CancellationToken ct)
    {
        await accounts.RequestPasswordResetAsync(request.Email, accounts.BaseUrl(http.Request), ct);
        return Results.NoContent();
    }
}

public sealed record SetupStatusDto(bool Required);

public sealed record SetupRequest(string? Email, string? DisplayName, string? Password);

public sealed record LocalLoginRequest(string? Email, string? Password);

public sealed record LoginResultDto(bool TotpRequired);

public sealed record TotpLoginRequest(string? Code, string? RecoveryCode);

public sealed record TokenInfoDto(string Email, string Purpose);

public sealed record RedeemTokenRequest(string? Token, string? Password);

public sealed record ForgotPasswordRequest(string? Email);
