using System.Net;
using System.Net.Http.Json;
using Dupli.Server.Api;
using Dupli.Server.Auth;
using Dupli.Server.Domain.Operators;
using Dupli.Server.Infrastructure.Database;
using Dupli.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dupli.Server.Tests;

/// <summary>The ProblemDetails fields the web UI relies on.</summary>
public sealed record ProblemBody(int Status, string? Detail, string? Code);

internal static class LocalAuthTestHelpers
{
    public const string OwnerEmail = "owner@dupli.test";
    public const string Password = "correct horse battery";

    public static async Task<ProblemBody> ProblemAsync(this HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ProblemBody>(Contracts.DupliJson.Options))!;

    public static async Task AssertProblemAsync(this HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await response.ProblemAsync()).Code);
    }

    public static string TokenOf(string url) => Uri.UnescapeDataString(url.Split("token=")[1]);

    public static async Task<UserInfoDto> UserAsync(this HttpClient browser) =>
        await (await browser.GetAsync("/bff/user")).ReadAsync<UserInfoDto>();

    public static Task<HttpResponseMessage> PostAsync(this HttpClient browser, string url, object? body = null) =>
        browser.SendWithXsrfAsync(HttpMethod.Post, url, body);

    /// <summary>Completes the setup wizard and returns the owner's browser.</summary>
    public static async Task<HttpClient> SetupOwnerAsync(this DupliTestServer server, string email = OwnerEmail, string password = Password)
    {
        var browser = server.Browser();
        var response = await browser.PostAsync("/bff/setup", new { email, displayName = "Owner", password });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return browser;
    }

    public static async Task<OperatorUserDto> InviteAsync(this HttpClient owner, string email, OperatorRole role = OperatorRole.Operator) =>
        await (await owner.PostAsync("/api/admin/users", new InviteOperatorRequest(email, role))).ReadAsync<OperatorUserDto>();

    public static async Task<HttpResponseMessage> RedeemAsync(this DupliTestServer server, string token, string password) =>
        await server.Browser().PostAsync("/bff/token", new { token, password });

    /// <summary>Invites a person and activates the invitation with the emailed/copied link.</summary>
    public static async Task<OperatorUserDto> InviteAndActivateAsync(
        this DupliTestServer server, HttpClient owner, string email, OperatorRole role = OperatorRole.Operator, string password = Password)
    {
        var invited = await owner.InviteAsync(email, role);
        var response = await server.RedeemAsync(TokenOf(invited.ActivationLink!.Url), password);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return invited;
    }

    /// <summary>Turns two-factor on for the signed-in browser; returns the base32 secret and the recovery codes.</summary>
    public static async Task<(string Secret, IReadOnlyList<string> RecoveryCodes)> EnableTotpAsync(this DupliTestServer server, HttpClient browser)
    {
        var enrollment = await (await browser.PostAsync("/api/me/totp/enroll")).ReadAsync<TotpEnrollmentDto>();
        var confirmed = await (await browser.PostAsync("/api/me/totp/confirm", new { code = server.TotpCode(enrollment.Secret) })).ReadAsync<RecoveryCodesDto>();
        // The confirmation used this time step: move on, like a person typing the next code.
        server.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        return (enrollment.Secret, confirmed.RecoveryCodes);
    }
}

[Collection(ServerCollection.Name)]
public sealed class LocalAuthTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Strong = LocalAuthTestHelpers.Password;
    private const string Owner = LocalAuthTestHelpers.OwnerEmail;

    private readonly DupliTestServer _server = new(postgres, "Local", new Dictionary<string, string?>
    {
        ["Dupli:Auth:Local:PublicBaseUrl"] = "https://dupli.lan/",
    });

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private Task<HttpResponseMessage> LoginAsync(string email, string password, HttpClient? browser = null) =>
        (browser ?? _server.Browser()).PostAsync("/bff/login/password", new { email, password });

    // Setup wizard ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Setup_wizard_creates_the_first_owner_signs_in_and_closes()
    {
        var browser = _server.Browser();
        var before = await browser.UserAsync();
        Assert.Equal("Local", before.Mode);
        Assert.False(before.Authenticated);
        Assert.True(before.SetupRequired);
        Assert.True((await (await browser.GetAsync("/bff/setup")).ReadAsync<SetupStatusDto>()).Required);

        Assert.Equal(HttpStatusCode.NoContent,
            (await browser.PostAsync("/bff/setup", new { email = Owner, displayName = "Ada", password = Strong })).StatusCode);

        var after = await browser.UserAsync();
        Assert.True(after.Authenticated);
        Assert.Equal(OperatorRole.Owner, after.Role);
        Assert.Equal("Ada", after.Name);
        Assert.Equal(Owner, after.Email);
        Assert.False(after.SetupRequired);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/admin/agents")).StatusCode);

        Assert.False((await (await _server.Browser().GetAsync("/bff/setup")).ReadAsync<SetupStatusDto>()).Required);
        await (await _server.Browser().PostAsync("/bff/setup", new { email = "second@dupli.test", password = Strong }))
            .AssertProblemAsync(HttpStatusCode.Conflict, "setup_closed");

        // The stored hash is not the password.
        var stored = await _server.LoadOperatorUserAsync(Owner);
        Assert.NotNull(stored.PasswordHash);
        Assert.DoesNotContain(Strong, stored.PasswordHash);
    }

    [Fact]
    public async Task Setup_is_closed_when_users_already_exist()
    {
        await _server.SeedLocalUserAsync("someone@dupli.test", Strong);
        Assert.False((await _server.Browser().UserAsync()).SetupRequired);
        await (await _server.Browser().PostAsync("/bff/setup", new { email = Owner, password = Strong }))
            .AssertProblemAsync(HttpStatusCode.Conflict, "setup_closed");
    }

    [Fact]
    public async Task Concurrent_setup_requests_create_exactly_one_owner()
    {
        var attempts = Enumerable.Range(0, 6).Select(i =>
            _server.Browser().PostAsync("/bff/setup", new { email = $"owner{i}@dupli.test", password = Strong })).ToList();
        var responses = await Task.WhenAll(attempts);

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.NoContent);
        foreach (var rejected in responses.Where(r => r.StatusCode != HttpStatusCode.NoContent))
            await rejected.AssertProblemAsync(HttpStatusCode.Conflict, "setup_closed");

        await using var scope = _server.Services.CreateAsyncScope();
        Assert.Equal(1, await _server.Scoped<DupliDbContext>(scope).OperatorUsers.CountAsync());
    }

    [Fact]
    public async Task Setup_requires_an_antiforgery_token_and_a_valid_email()
    {
        var anonymous = _server.Browser();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await anonymous.PostAsJsonAsync("/bff/setup", new { email = Owner, password = Strong })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.PostAsync("/bff/setup", new { email = "not-an-email", password = Strong })).StatusCode);
        Assert.True((await anonymous.UserAsync()).SetupRequired);
    }

    // Password policy ------------------------------------------------------------------------------------

    [Fact]
    public async Task Password_length_is_checked_for_setup_activation_and_change()
    {
        var browser = _server.Browser();
        await (await browser.PostAsync("/bff/setup", new { email = Owner, password = new string('a', 9) }))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "password_too_short");
        await (await browser.PostAsync("/bff/setup", new { email = Owner, password = new string('a', 129) }))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "password_too_long");
        Assert.True((await browser.UserAsync()).SetupRequired);

        // No composition rules: exactly 10 lowercase letters are fine, so are 128 characters.
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync("/bff/setup", new { email = Owner, password = new string('a', 10) })).StatusCode);

        var invited = await browser.InviteAsync("anna@dupli.test");
        var token = LocalAuthTestHelpers.TokenOf(invited.ActivationLink!.Url);
        await (await _server.RedeemAsync(token, "short")).AssertProblemAsync(HttpStatusCode.BadRequest, "password_too_short");
        // A refused password does not burn the link.
        Assert.Equal(HttpStatusCode.NoContent, (await _server.RedeemAsync(token, new string('b', 128))).StatusCode);

        await (await browser.PostAsync("/api/me/password", new { currentPassword = new string('a', 10), newPassword = "tiny" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "password_too_short");
        Assert.Equal(HttpStatusCode.NoContent,
            (await browser.PostAsync("/api/me/password", new { currentPassword = new string('a', 10), newPassword = new string('c', 128) })).StatusCode);
    }

    // Sign-in ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Password_sign_in_opens_a_session_and_a_wrong_password_does_not()
    {
        await _server.SeedLocalUserAsync(Owner, Strong, language: "it");

        var browser = _server.Browser();
        var result = await (await LoginAsync(Owner.ToUpperInvariant(), Strong, browser)).ReadAsync<LoginResultDto>();
        Assert.False(result.TotpRequired);

        var user = await browser.UserAsync();
        Assert.True(user.Authenticated);
        Assert.Equal(OperatorRole.Owner, user.Role);
        Assert.Equal("it", user.Language);
        Assert.NotNull((await _server.LoadOperatorUserAsync(Owner)).LastLoginAt);

        var wrong = _server.Browser();
        await (await LoginAsync(Owner, "wrong password!", wrong)).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");
        Assert.False((await wrong.UserAsync()).Authenticated);
    }

    [Fact]
    public async Task Every_refused_sign_in_looks_the_same()
    {
        var owner = await _server.SetupOwnerAsync();
        var invited = await owner.InviteAsync("pending@dupli.test");
        var disabled = await _server.InviteAndActivateAsync(owner, "off@dupli.test");
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/api/admin/users/{disabled.Id}/disable")).StatusCode);
        Assert.False(invited.Bound);

        var refusals = new List<ProblemBody>();
        foreach (var (email, password) in new[]
                 {
                     ("nobody@dupli.test", Strong),          // unknown account
                     (Owner, "not the password"),            // wrong password
                     ("pending@dupli.test", Strong),         // invitation not activated
                     ("off@dupli.test", Strong),             // disabled, with the right password
                     ("", ""),
                 })
        {
            var response = await LoginAsync(email, password);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            refusals.Add(await response.ProblemAsync());
        }

        Assert.All(refusals, p => Assert.Equal("invalid_credentials", p.Code));
        Assert.Single(refusals.Select(p => p.Detail).Distinct());
    }

    [Fact]
    public async Task A_disabled_user_loses_the_open_session()
    {
        var owner = await _server.SetupOwnerAsync();
        var invited = await _server.InviteAndActivateAsync(owner, "anna@dupli.test");
        var anna = await _server.LocalSignInAsync("anna@dupli.test", Strong);
        Assert.Equal(HttpStatusCode.OK, (await anna.GetAsync("/api/admin/agents")).StatusCode);

        await (await owner.PostAsync($"/api/admin/users/{invited.Id}/disable")).ReadAsync<OperatorUserDto>();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anna.GetAsync("/api/admin/agents")).StatusCode);
        await (await LoginAsync("anna@dupli.test", Strong)).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");

        // Enabling does not resurrect the old cookie: the stamp changed when the user was disabled.
        await (await owner.PostAsync($"/api/admin/users/{invited.Id}/enable")).ReadAsync<OperatorUserDto>();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anna.GetAsync("/api/admin/agents")).StatusCode);
        await _server.LocalSignInAsync("anna@dupli.test", Strong);
    }

    [Fact]
    public async Task Roles_apply_to_local_sessions()
    {
        var owner = await _server.SetupOwnerAsync();
        await _server.InviteAndActivateAsync(owner, "viewer@dupli.test", OperatorRole.Viewer);
        var viewer = await _server.LocalSignInAsync("viewer@dupli.test", Strong);

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/admin/agents")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/admin/users")).StatusCode);
    }

    // Security stamp --------------------------------------------------------------------------------------

    [Fact]
    public async Task Changing_the_password_ends_the_other_sessions_but_not_this_one()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        var here = await _server.LocalSignInAsync(Owner, Strong);
        var elsewhere = await _server.LocalSignInAsync(Owner, Strong);
        Assert.Equal(HttpStatusCode.OK, (await elsewhere.GetAsync("/api/admin/agents")).StatusCode);

        await (await here.PostAsync("/api/me/password", new { currentPassword = "wrong wrong wrong", newPassword = "a brand new password" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "wrong_password");
        Assert.Equal(HttpStatusCode.OK, (await elsewhere.GetAsync("/api/admin/agents")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await here.PostAsync("/api/me/password", new { currentPassword = Strong, newPassword = "a brand new password" })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await here.GetAsync("/api/admin/agents")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await elsewhere.GetAsync("/api/admin/agents")).StatusCode);
        await (await LoginAsync(Owner, Strong)).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");
        await _server.LocalSignInAsync(Owner, "a brand new password");
    }

    // Activation and reset links ----------------------------------------------------------------------------

    [Fact]
    public async Task Invitation_is_activated_with_a_single_use_link_that_does_not_sign_in()
    {
        var owner = await _server.SetupOwnerAsync();
        var invited = await owner.InviteAsync("anna@dupli.test", OperatorRole.Viewer);

        Assert.False(invited.Bound);
        var link = invited.ActivationLink!;
        Assert.Equal(OperatorTokenPurpose.Activation, link.Purpose);
        Assert.StartsWith("https://dupli.lan/activate?token=", link.Url);
        Assert.True(link.EmailSent);
        Assert.Equal(_server.Time.GetUtcNow().AddDays(7), link.ExpiresAt);
        var mail = Assert.Single(_server.Notifications.Sent);
        Assert.Contains(link.Url, mail.Body);

        var token = LocalAuthTestHelpers.TokenOf(link.Url);
        var info = await (await _server.Browser().GetAsync($"/bff/token/{Uri.EscapeDataString(token)}")).ReadAsync<TokenInfoDto>();
        Assert.Equal(new TokenInfoDto("anna@dupli.test", OperatorTokenPurpose.Activation), info);

        // Only the hash is stored.
        await using (var scope = _server.Services.CreateAsyncScope())
            Assert.DoesNotContain(await _server.Scoped<DupliDbContext>(scope).OperatorUserTokens.Select(t => t.TokenHash).ToListAsync(), h => h.Contains(token));

        var redeemer = _server.Browser();
        Assert.Equal(HttpStatusCode.NoContent, (await redeemer.PostAsync("/bff/token", new { token, password = Strong })).StatusCode);
        Assert.False((await redeemer.UserAsync()).Authenticated);

        await (await _server.RedeemAsync(token, "another password!")).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_token");
        await (await _server.Browser().GetAsync($"/bff/token/{Uri.EscapeDataString(token)}")).AssertProblemAsync(HttpStatusCode.NotFound, "invalid_token");

        var listed = (await (await owner.GetAsync("/api/admin/users")).ReadAsync<List<OperatorUserDto>>()).Single(u => u.Id == invited.Id);
        Assert.True(listed.Bound);
        var anna = await _server.LocalSignInAsync("anna@dupli.test", Strong);
        Assert.Equal(OperatorRole.Viewer, (await anna.UserAsync()).Role);
    }

    [Fact]
    public async Task Expired_unknown_and_superseded_tokens_are_refused()
    {
        var owner = await _server.SetupOwnerAsync();
        var invited = await owner.InviteAsync("anna@dupli.test");
        var first = LocalAuthTestHelpers.TokenOf(invited.ActivationLink!.Url);

        // A new link for the same purpose replaces the unused one.
        var second = await (await owner.PostAsync($"/api/admin/users/{invited.Id}/activation-link")).ReadAsync<ActivationLinkDto>();
        Assert.Equal(OperatorTokenPurpose.Activation, second.Purpose);
        await (await _server.RedeemAsync(first, Strong)).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_token");
        await (await _server.RedeemAsync("no-such-token", Strong)).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_token");
        await (await _server.RedeemAsync("", Strong)).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_token");

        var token = LocalAuthTestHelpers.TokenOf(second.Url);
        _server.Time.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        await (await _server.Browser().GetAsync($"/bff/token/{token}")).AssertProblemAsync(HttpStatusCode.NotFound, "invalid_token");
        await (await _server.RedeemAsync(token, Strong)).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_token");

        // An expired link is replaced by asking for a new one (the owner's own 8 hour session ran out meanwhile too).
        owner = await _server.LocalSignInAsync(Owner, Strong);
        var third = await (await owner.PostAsync($"/api/admin/users/{invited.Id}/activation-link")).ReadAsync<ActivationLinkDto>();
        Assert.Equal(HttpStatusCode.NoContent, (await _server.RedeemAsync(LocalAuthTestHelpers.TokenOf(third.Url), Strong)).StatusCode);
    }

    [Fact]
    public async Task A_token_of_the_wrong_purpose_for_the_account_state_is_refused()
    {
        var owner = await _server.SetupOwnerAsync();
        var invited = await owner.InviteAsync("anna@dupli.test");
        var active = await _server.InviteAndActivateAsync(owner, "bob@dupli.test");

        // A reset link for an account that never had a password, an activation link for one that has.
        string resetForPending = "reset-for-pending", activationForActive = "activation-for-active";
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = _server.Scoped<DupliDbContext>(scope);
            var now = _server.Time.GetUtcNow();
            db.OperatorUserTokens.Add(new OperatorUserToken
            {
                Id = Guid.NewGuid(), UserId = invited.Id, Purpose = OperatorTokenPurpose.PasswordReset,
                TokenHash = Infrastructure_Hash(resetForPending), ExpiresAt = now.AddHours(1), CreatedAt = now, CreatedBy = "test",
            });
            db.OperatorUserTokens.Add(new OperatorUserToken
            {
                Id = Guid.NewGuid(), UserId = active.Id, Purpose = OperatorTokenPurpose.Activation,
                TokenHash = Infrastructure_Hash(activationForActive), ExpiresAt = now.AddHours(1), CreatedAt = now, CreatedBy = "test",
            });
            await db.SaveChangesAsync();
        }

        await (await _server.Browser().GetAsync($"/bff/token/{resetForPending}")).AssertProblemAsync(HttpStatusCode.NotFound, "invalid_token");
        await (await _server.RedeemAsync(resetForPending, Strong)).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_token");
        await (await _server.RedeemAsync(activationForActive, "hijacked password")).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_token");
        await _server.LocalSignInAsync("bob@dupli.test", Strong);
    }

    private static string Infrastructure_Hash(string secret) => Dupli.Server.Infrastructure.Security.SecretHashing.Hash(secret);

    [Fact]
    public async Task Owner_link_for_an_active_user_is_a_one_hour_password_reset_and_a_disabled_user_has_none()
    {
        var owner = await _server.SetupOwnerAsync();
        var invited = await _server.InviteAndActivateAsync(owner, "anna@dupli.test");
        _server.Notifications.Sent.Clear();

        var link = await (await owner.PostAsync($"/api/admin/users/{invited.Id}/activation-link")).ReadAsync<ActivationLinkDto>();
        Assert.Equal(OperatorTokenPurpose.PasswordReset, link.Purpose);
        Assert.Equal(_server.Time.GetUtcNow().AddHours(1), link.ExpiresAt);
        Assert.True(link.EmailSent);
        Assert.Single(_server.Notifications.Sent);

        _server.Notifications.IsConfigured = false;
        Assert.False((await (await owner.PostAsync($"/api/admin/users/{invited.Id}/activation-link")).ReadAsync<ActivationLinkDto>()).EmailSent);

        await owner.PostAsync($"/api/admin/users/{invited.Id}/disable");
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsync($"/api/admin/users/{invited.Id}/activation-link")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsync($"/api/admin/users/{Guid.NewGuid()}/activation-link")).StatusCode);
    }

    [Fact]
    public async Task Invitation_link_is_not_emailed_without_a_mail_channel()
    {
        var owner = await _server.SetupOwnerAsync();
        _server.Notifications.IsConfigured = false;
        var invited = await owner.InviteAsync("anna@dupli.test");
        Assert.False(invited.ActivationLink!.EmailSent);
        Assert.Empty(_server.Notifications.Sent);
    }

    [Fact]
    public async Task A_failing_mail_channel_does_not_fail_the_invitation()
    {
        var owner = await _server.SetupOwnerAsync();
        _server.Notifications.ThrowOnSend = true;
        var invited = await owner.InviteAsync("anna@dupli.test");
        Assert.False(invited.ActivationLink!.EmailSent);
        Assert.StartsWith("https://dupli.lan/activate?token=", invited.ActivationLink.Url);
    }

    // Forgot password -------------------------------------------------------------------------------------

    [Fact]
    public async Task Forgot_password_answers_the_same_for_every_address_and_mails_only_real_accounts()
    {
        await _server.SeedLocalUserAsync(Owner, Strong, language: "it");
        var owner = await _server.LocalSignInAsync(Owner, Strong);
        var pending = await owner.InviteAsync("pending@dupli.test");
        var off = await _server.InviteAndActivateAsync(owner, "off@dupli.test");
        await owner.PostAsync($"/api/admin/users/{off.Id}/disable");
        _server.Notifications.Sent.Clear();

        Assert.True((await _server.Browser().UserAsync()).PasswordResetAvailable);

        foreach (var email in new[] { "nobody@dupli.test", "pending@dupli.test", "off@dupli.test", "", "not-an-email" })
        {
            var response = await _server.Browser().PostAsync("/bff/forgot-password", new { email });
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
        Assert.Empty(_server.Notifications.Sent);
        Assert.False(pending.Bound);

        var known = await _server.Browser().PostAsync("/bff/forgot-password", new { email = Owner.ToUpperInvariant() });
        Assert.Equal(HttpStatusCode.NoContent, known.StatusCode);
        Assert.Empty(await known.Content.ReadAsStringAsync());

        var mail = Assert.Single(_server.Notifications.Sent);
        Assert.Contains("Reimposta", mail.Subject); // the user's language
        Assert.Contains("https://dupli.lan/activate?token=", mail.Body);
    }

    [Fact]
    public async Task Forgot_password_sends_nothing_without_a_mail_channel_and_says_so_in_user_info()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        _server.Notifications.IsConfigured = false;

        Assert.False((await _server.Browser().UserAsync()).PasswordResetAvailable);
        Assert.Equal(HttpStatusCode.NoContent, (await _server.Browser().PostAsync("/bff/forgot-password", new { email = Owner })).StatusCode);
        Assert.Empty(_server.Notifications.Sent);
    }

    [Fact]
    public async Task Email_reset_sets_a_new_password_ends_sessions_and_keeps_two_factor()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        var session = await _server.LocalSignInAsync(Owner, Strong);
        var (secret, _) = await _server.EnableTotpAsync(session);
        _server.Notifications.Sent.Clear();

        await _server.Browser().PostAsync("/bff/forgot-password", new { email = Owner });
        await _server.Browser().PostAsync("/bff/forgot-password", new { email = Owner });
        // Two requests, two mails; only the latest link works.
        Assert.Equal(2, _server.Notifications.Sent.Count);
        var tokens = _server.Notifications.Sent.Select(n => LocalAuthTestHelpers.TokenOf(n.Body.Split('\n').Single(l => l.Contains("token=")))).ToList();
        await (await _server.RedeemAsync(tokens[0], "the first reset link")).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_token");

        var info = await (await _server.Browser().GetAsync($"/bff/token/{tokens[1]}")).ReadAsync<TokenInfoDto>();
        Assert.Equal(OperatorTokenPurpose.PasswordReset, info.Purpose);
        Assert.Equal(HttpStatusCode.NoContent, (await _server.RedeemAsync(tokens[1], "a freshly reset password")).StatusCode);

        // The open session is gone, the new password works, and it still asks for the second factor.
        Assert.Equal(HttpStatusCode.Unauthorized, (await session.GetAsync("/api/admin/agents")).StatusCode);
        var browser = _server.Browser();
        Assert.True((await (await LoginAsync(Owner, "a freshly reset password", browser)).ReadAsync<LoginResultDto>()).TotpRequired);
        Assert.False((await browser.UserAsync()).Authenticated);
        await _server.LocalSignInAsync(Owner, "a freshly reset password", totp: _server.TotpCode(secret));
        Assert.NotNull((await _server.LoadOperatorUserAsync(Owner)).TotpEnabledAt);
    }

    // Two-factor ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Totp_enrollment_confirmation_and_sign_in()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        var session = await _server.LocalSignInAsync(Owner, Strong);

        Assert.Equal(new TotpStatusDto(false, 0), await (await session.GetAsync("/api/me/totp")).ReadAsync<TotpStatusDto>());
        var enrollment = await (await session.PostAsync("/api/me/totp/enroll")).ReadAsync<TotpEnrollmentDto>();
        Assert.StartsWith($"otpauth://totp/Dupli:{Uri.EscapeDataString(Owner)}?secret={enrollment.Secret}", enrollment.OtpauthUri);
        Assert.Equal(32, enrollment.Secret.Length);

        // Pending until a code proves it: still not asked at sign-in, and the secret is not stored in clear.
        Assert.False((await (await session.GetAsync("/api/me/totp")).ReadAsync<TotpStatusDto>()).Enabled);
        var stored = await _server.LoadOperatorUserAsync(Owner);
        Assert.NotNull(stored.TotpSecretProtected);
        Assert.DoesNotContain(enrollment.Secret, stored.TotpSecretProtected);
        Assert.Null(stored.TotpEnabledAt);
        Assert.False((await (await LoginAsync(Owner, Strong)).ReadAsync<LoginResultDto>()).TotpRequired);

        await (await session.PostAsync("/api/me/totp/confirm", new { code = "000000" })).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_code");
        var codes = (await (await session.PostAsync("/api/me/totp/confirm", new { code = _server.TotpCode(enrollment.Secret) })).ReadAsync<RecoveryCodesDto>()).RecoveryCodes;
        Assert.Equal(10, codes.Count);
        Assert.Equal(10, codes.Distinct().Count());
        Assert.Equal(new TotpStatusDto(true, 10), await (await session.GetAsync("/api/me/totp")).ReadAsync<TotpStatusDto>());

        // Cannot enroll again while enabled.
        Assert.Equal(HttpStatusCode.Conflict, (await session.PostAsync("/api/me/totp/enroll")).StatusCode);

        // Sign-in now needs the code.
        _server.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        var browser = _server.Browser();
        Assert.True((await (await LoginAsync(Owner, Strong, browser)).ReadAsync<LoginResultDto>()).TotpRequired);
        Assert.False((await browser.UserAsync()).Authenticated);

        await (await browser.PostAsync("/bff/login/totp", new { code = "000000" })).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_code");
        var code = _server.TotpCode(enrollment.Secret);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync("/bff/login/totp", new { code })).StatusCode);
        Assert.True((await browser.UserAsync()).Authenticated);

        // The same code cannot be used twice, even in a new sign-in within the same step.
        var replay = _server.Browser();
        await LoginAsync(Owner, Strong, replay);
        await (await replay.PostAsync("/bff/login/totp", new { code })).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_code");
    }

    [Fact]
    public async Task Totp_code_outside_the_window_is_refused_and_an_adjacent_step_is_accepted()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        var (secret, _) = await _server.EnableTotpAsync(await _server.LocalSignInAsync(Owner, Strong));

        var stale = _server.TotpCode(secret);
        _server.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds * 3));
        var browser = _server.Browser();
        await LoginAsync(Owner, Strong, browser);
        await (await browser.PostAsync("/bff/login/totp", new { code = stale })).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_code");

        // The code of the previous step (clock drift) still counts.
        var drifted = _server.TotpCode(secret, stepOffset: -1);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync("/bff/login/totp", new { code = drifted })).StatusCode);
    }

    [Fact]
    public async Task Second_step_without_a_pending_sign_in_or_with_an_expired_one_is_mfa_expired()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        var (secret, codes) = await _server.EnableTotpAsync(await _server.LocalSignInAsync(Owner, Strong));

        await (await _server.Browser().PostAsync("/bff/login/totp", new { code = _server.TotpCode(secret) }))
            .AssertProblemAsync(HttpStatusCode.Unauthorized, "mfa_expired");

        // Exactly one of code and recoveryCode.
        var browser = _server.Browser();
        await LoginAsync(Owner, Strong, browser);
        await (await browser.PostAsync("/bff/login/totp", new { })).AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_code");
        await (await browser.PostAsync("/bff/login/totp", new { code = "123456", recoveryCode = codes[0] }))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_code");

        // The pending sign-in is bound to the password it was started with: a password change in between voids it.
        var stale = _server.Browser();
        await LoginAsync(Owner, Strong, stale);
        var stamp = await _server.LoadOperatorUserAsync(Owner);
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = _server.Scoped<DupliDbContext>(scope);
            await db.OperatorUsers.Where(u => u.Id == stamp.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "rotated"));
        }
        await (await stale.PostAsync("/bff/login/totp", new { code = _server.TotpCode(secret) }))
            .AssertProblemAsync(HttpStatusCode.Unauthorized, "mfa_expired");
    }

    [Fact]
    public async Task Recovery_codes_work_once_and_can_be_regenerated_with_the_password()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        var session = await _server.LocalSignInAsync(Owner, Strong);
        var (_, codes) = await _server.EnableTotpAsync(session);

        var first = await _server.LocalSignInAsync(Owner, Strong, recoveryCode: codes[0].ToUpperInvariant());
        Assert.True((await first.UserAsync()).Authenticated);
        Assert.Equal(new TotpStatusDto(true, 9), await (await session.GetAsync("/api/me/totp")).ReadAsync<TotpStatusDto>());

        var reuse = _server.Browser();
        await LoginAsync(Owner, Strong, reuse);
        await (await reuse.PostAsync("/bff/login/totp", new { recoveryCode = codes[0] })).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_code");
        await (await reuse.PostAsync("/bff/login/totp", new { recoveryCode = "aaaa-bbbb-cccc" })).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_code");

        await (await session.PostAsync("/api/me/totp/recovery-codes", new { password = "not the password" })).AssertProblemAsync(HttpStatusCode.BadRequest, "wrong_password");
        var fresh = (await (await session.PostAsync("/api/me/totp/recovery-codes", new { password = Strong })).ReadAsync<RecoveryCodesDto>()).RecoveryCodes;
        Assert.Equal(10, fresh.Count);
        Assert.Empty(fresh.Intersect(codes));
        Assert.Equal(new TotpStatusDto(true, 10), await (await session.GetAsync("/api/me/totp")).ReadAsync<TotpStatusDto>());

        // The old ones are void, the new ones work.
        var old = _server.Browser();
        await LoginAsync(Owner, Strong, old);
        await (await old.PostAsync("/bff/login/totp", new { recoveryCode = codes[1] })).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_code");
        await _server.LocalSignInAsync(Owner, Strong, recoveryCode: fresh[0]);
    }

    [Fact]
    public async Task Disabling_totp_needs_the_password_and_removes_the_second_step()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        var session = await _server.LocalSignInAsync(Owner, Strong);
        await _server.EnableTotpAsync(session);

        await (await session.PostAsync("/api/me/totp/disable", new { password = "nope nope nope" })).AssertProblemAsync(HttpStatusCode.BadRequest, "wrong_password");
        Assert.True((await (await session.GetAsync("/api/me/totp")).ReadAsync<TotpStatusDto>()).Enabled);

        Assert.Equal(HttpStatusCode.NoContent, (await session.PostAsync("/api/me/totp/disable", new { password = Strong })).StatusCode);
        Assert.Equal(new TotpStatusDto(false, 0), await (await session.GetAsync("/api/me/totp")).ReadAsync<TotpStatusDto>());
        Assert.False((await (await LoginAsync(Owner, Strong)).ReadAsync<LoginResultDto>()).TotpRequired);

        // Recovery codes make no sense without totp.
        Assert.Equal(HttpStatusCode.Conflict, (await session.PostAsync("/api/me/totp/recovery-codes", new { password = Strong })).StatusCode);
    }

    [Fact]
    public async Task Owner_can_reset_a_users_totp_which_ends_the_users_sessions()
    {
        var owner = await _server.SetupOwnerAsync();
        var invited = await _server.InviteAndActivateAsync(owner, "anna@dupli.test");
        var anna = await _server.LocalSignInAsync("anna@dupli.test", Strong);
        await _server.EnableTotpAsync(anna);
        var annaListed = (await (await owner.GetAsync("/api/admin/users")).ReadAsync<List<OperatorUserDto>>()).Single(u => u.Id == invited.Id);
        Assert.True(annaListed.TotpEnabled);

        Assert.Equal(HttpStatusCode.Forbidden, (await anna.SendWithXsrfAsync(HttpMethod.Delete, $"/api/admin/users/{invited.Id}/totp")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendWithXsrfAsync(HttpMethod.Delete, $"/api/admin/users/{invited.Id}/totp")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.SendWithXsrfAsync(HttpMethod.Delete, $"/api/admin/users/{Guid.NewGuid()}/totp")).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anna.GetAsync("/api/admin/agents")).StatusCode);
        Assert.False((await (await LoginAsync("anna@dupli.test", Strong)).ReadAsync<LoginResultDto>()).TotpRequired);
        Assert.False((await (await owner.GetAsync("/api/admin/users")).ReadAsync<List<OperatorUserDto>>()).Single(u => u.Id == invited.Id).TotpEnabled);
    }

    [Fact]
    public async Task The_admin_key_can_reset_totp_and_issue_links_but_has_no_account_of_its_own()
    {
        var anna = await _server.SeedLocalUserAsync("anna@dupli.test", Strong);
        var session = await _server.LocalSignInAsync("anna@dupli.test", Strong);
        await _server.EnableTotpAsync(session);

        var admin = _server.Admin();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/users/{anna.Id}/totp")).StatusCode);
        var link = await (await admin.PostAsync($"/api/admin/users/{anna.Id}/activation-link", null)).ReadAsync<ActivationLinkDto>();
        Assert.Equal(OperatorTokenPurpose.PasswordReset, link.Purpose);

        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/me/totp")).StatusCode);
    }

    // Lockout and rate limiting -------------------------------------------------------------------------

    [Fact]
    public async Task Ten_consecutive_failures_lock_the_account_for_fifteen_minutes_without_telling()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);

        var wrong = await LoginAsync(Owner, "wrong password 0");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var expected = await wrong.ProblemAsync();
        for (var i = 1; i < 10; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(Owner, $"wrong password {i}")).StatusCode);

        // Locked now: even the right password is refused, with the same answer as a wrong one.
        var locked = await LoginAsync(Owner, Strong);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        var body = await locked.ProblemAsync();
        Assert.Equal(expected.Code, body.Code);
        Assert.Equal(expected.Detail, body.Detail);
        var stored = await _server.LoadOperatorUserAsync(Owner);
        Assert.Equal(_server.Time.GetUtcNow().AddMinutes(15), stored.LockoutUntil);

        _server.Time.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(Owner, Strong)).StatusCode);

        // Refusals during the lockout do not extend it.
        _server.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(Owner, Strong)).StatusCode);
        Assert.Null((await _server.LoadOperatorUserAsync(Owner)).LockoutUntil);
    }

    [Fact]
    public async Task A_successful_sign_in_resets_the_failure_counter()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 9; i++)
                await LoginAsync(Owner, "wrong password!");
            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(Owner, Strong)).StatusCode);
        }
        Assert.Equal(0, (await _server.LoadOperatorUserAsync(Owner)).FailedLoginCount);
    }

    [Fact]
    public async Task A_password_reset_lifts_the_lockout()
    {
        var owner = await _server.SetupOwnerAsync();
        var anna = await _server.InviteAndActivateAsync(owner, "anna@dupli.test");
        for (var i = 0; i < 10; i++)
            await LoginAsync("anna@dupli.test", "wrong password!");
        await (await LoginAsync("anna@dupli.test", Strong)).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");

        _server.Notifications.Sent.Clear();
        await _server.Browser().PostAsync("/bff/forgot-password", new { email = "anna@dupli.test" });
        var url = Assert.Single(_server.Notifications.Sent).Body.Split('\n').Single(l => l.Contains("token="));
        Assert.Equal(HttpStatusCode.NoContent, (await _server.RedeemAsync(LocalAuthTestHelpers.TokenOf(url), "a new password!")).StatusCode);

        await _server.LocalSignInAsync("anna@dupli.test", "a new password!");
        Assert.Equal(anna.Id, (await _server.LoadOperatorUserAsync("anna@dupli.test")).Id);
    }

    [Fact]
    public async Task An_owner_link_lifts_the_lockout()
    {
        var owner = await _server.SetupOwnerAsync();
        var anna = await _server.InviteAndActivateAsync(owner, "anna@dupli.test");
        for (var i = 0; i < 10; i++)
            await LoginAsync("anna@dupli.test", "wrong password!");
        Assert.NotNull((await _server.LoadOperatorUserAsync("anna@dupli.test")).LockoutUntil);

        await owner.PostAsync($"/api/admin/users/{anna.Id}/activation-link");
        var stored = await _server.LoadOperatorUserAsync("anna@dupli.test");
        Assert.Null(stored.LockoutUntil);
        Assert.Equal(0, stored.FailedLoginCount);
        await _server.LocalSignInAsync("anna@dupli.test", Strong);
    }

    [Fact]
    public async Task Failed_sign_ins_for_unknown_accounts_create_nothing()
    {
        for (var i = 0; i < 12; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("ghost@dupli.test", "whatever whatever")).StatusCode);
        await using var scope = _server.Services.CreateAsyncScope();
        Assert.Equal(0, await _server.Scoped<DupliDbContext>(scope).OperatorUsers.CountAsync());
    }

    [Fact]
    public async Task Bff_login_is_rate_limited_per_ip()
    {
        await using var limited = new DupliTestServer(postgres, "Local", new Dictionary<string, string?>
        {
            ["Dupli:RateLimiting:PermitLimit"] = "3",
            ["Dupli:RateLimiting:Window"] = "00:10:00",
        });
        var browser = limited.Browser();
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync("/bff/login/password", new { email = "x@dupli.test", password = "whatever whatever" })).StatusCode);

        var rejected = await browser.PostAsync("/bff/login/password", new { email = "x@dupli.test", password = "whatever whatever" });
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.True(rejected.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await browser.PostAsync("/bff/forgot-password", new { email = "x@dupli.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await browser.PostAsync("/bff/token", new { token = "x", password = "whatever whatever" })).StatusCode);
    }

    // Mode and break-glass ----------------------------------------------------------------------------------

    [Fact]
    public async Task Break_glass_still_opens_in_local_mode_and_can_reset_a_user()
    {
        var anna = await _server.SeedLocalUserAsync("anna@dupli.test", Strong, OperatorRole.Owner);
        var browser = _server.Browser();
        Assert.Equal(HttpStatusCode.NoContent,
            (await browser.PostAsJsonAsync("/bff/admin-login", new BreakGlassLoginRequest(DupliTestServer.AdminKey))).StatusCode);

        var link = await (await browser.SendWithXsrfAsync(HttpMethod.Post, $"/api/admin/users/{anna.Id}/activation-link", xsrfFrom: "/bff/admin-session"))
            .ReadAsync<ActivationLinkDto>();
        Assert.Equal(HttpStatusCode.NoContent, (await _server.RedeemAsync(LocalAuthTestHelpers.TokenOf(link.Url), "reset by break-glass")).StatusCode);
        await _server.LocalSignInAsync("anna@dupli.test", "reset by break-glass");
    }

    [Fact]
    public async Task Local_endpoints_are_closed_when_the_mode_is_none()
    {
        await using var none = new DupliTestServer(postgres, "None");
        var browser = none.Browser();
        await (await browser.GetAsync("/bff/setup")).AssertProblemAsync(HttpStatusCode.NotFound, "local_mode_only");
        await (await browser.PostAsync("/bff/setup", new { email = Owner, password = Strong })).AssertProblemAsync(HttpStatusCode.NotFound, "local_mode_only");
        await (await browser.PostAsync("/bff/login/password", new { email = Owner, password = Strong })).AssertProblemAsync(HttpStatusCode.NotFound, "local_mode_only");
        await (await browser.GetAsync("/bff/token/abc")).AssertProblemAsync(HttpStatusCode.NotFound, "local_mode_only");
        await (await browser.PostAsync("/bff/forgot-password", new { email = Owner })).AssertProblemAsync(HttpStatusCode.NotFound, "local_mode_only");
        var info = await browser.UserAsync();
        Assert.False(info.SetupRequired);
        Assert.False(info.PasswordResetAvailable);
    }
}

/// <summary>Defaults and tunables of Local mode: failures counted across password and TOTP, link base from the request.</summary>
[Collection(ServerCollection.Name)]
public sealed class LocalAuthSettingsTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly DupliTestServer _server = new(postgres, "Local", new Dictionary<string, string?>
    {
        ["Dupli:Auth:Local:MaxFailedAttempts"] = "3",
        ["Dupli:Auth:Local:LockoutDuration"] = "00:05:00",
        ["Dupli:Auth:Local:ActivationTokenLifetime"] = "00:30:00",
    });

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private const string Strong = LocalAuthTestHelpers.Password;
    private const string Owner = LocalAuthTestHelpers.OwnerEmail;

    [Fact]
    public async Task Password_and_totp_failures_count_together_and_the_limits_are_configurable()
    {
        await _server.SeedLocalUserAsync(Owner, Strong);
        var (secret, _) = await _server.EnableTotpAsync(await _server.LocalSignInAsync(Owner, Strong));

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _server.Browser().PostAsync("/bff/login/password", new { email = Owner, password = "wrong password!" })).StatusCode);

        var browser = _server.Browser();
        Assert.True((await (await browser.PostAsync("/bff/login/password", new { email = Owner, password = Strong })).ReadAsync<LoginResultDto>()).TotpRequired);
        await (await browser.PostAsync("/bff/login/totp", new { code = "000000" })).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_code");
        // The third failure locks: the right code is refused as well, as a plain wrong code.
        await (await browser.PostAsync("/bff/login/totp", new { code = "000001" })).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_code");
        await (await browser.PostAsync("/bff/login/totp", new { code = _server.TotpCode(secret) })).AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_code");
        await (await _server.Browser().PostAsync("/bff/login/password", new { email = Owner, password = Strong }))
            .AssertProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");

        _server.Time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        await _server.LocalSignInAsync(Owner, Strong, totp: _server.TotpCode(secret));
    }

    [Fact]
    public async Task Link_base_defaults_to_the_request_and_lifetimes_follow_the_configuration()
    {
        var owner = await _server.SetupOwnerAsync();
        var invited = await owner.InviteAsync("anna@dupli.test");

        Assert.StartsWith("http://localhost/activate?token=", invited.ActivationLink!.Url);
        Assert.Equal(_server.Time.GetUtcNow().AddMinutes(30), invited.ActivationLink.ExpiresAt);

        _server.Time.Advance(TimeSpan.FromMinutes(31));
        await (await _server.RedeemAsync(LocalAuthTestHelpers.TokenOf(invited.ActivationLink.Url), Strong))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "invalid_token");
    }
}
