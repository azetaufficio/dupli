using System.Net;
using System.Net.Http.Json;
using Dupli.Contracts.Agents;
using Dupli.Contracts.Jobs;
using Dupli.Server.Api;
using Dupli.Server.Auth;
using Dupli.Server.Domain.Jobs;
using Dupli.Server.Domain.Operators;
using Dupli.Server.Domain.Secrets;
using Dupli.Server.Restore;
using Dupli.Server.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Dupli.Server.Tests;

/// <summary>
/// Pointing an agent at another S3 secret of the vault: the endpoint (Owner only), the verification against the
/// agent's repository, the secret value never appearing in the admin DTO. There is no agent-facing "fetch the
/// storage credentials" endpoint: the agent picks up the current key with the next job's just-in-time credentials
/// (see <c>JobCredentialsTests</c>). Verification against the real repository (422 on the wrong key) is covered end
/// to end in <c>Dupli.IntegrationTests</c>, where a real restic binary and S3 (RustFS) are available.
/// </summary>
[Collection(ServerCollection.Name)]
public sealed class StorageCredentialsTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly DupliTestServer _server = new(postgres, authMode: "EntraId", configureServices: FakeRepositoryBrowser.Register);

    private FakeRepositoryBrowser Browser => (FakeRepositoryBrowser)_server.Services.GetRequiredService<RepositoryBrowser>();

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private Task<HttpClient> OwnerAsync() => _server.SignInAsync(DupliTestServer.BootstrapOwnerEmail);

    private static async Task<string> XsrfTokenAsync(HttpClient browser, string url = "/bff/user")
    {
        var response = await browser.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(OperatorAuth.XsrfCookie + "="));
        return Uri.UnescapeDataString(cookie.Split(';')[0][(OperatorAuth.XsrfCookie.Length + 1)..]);
    }

    /// <summary>An unsafe request as Angular sends it: JSON body plus the antiforgery header.</summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method, string url, object? body = null)
    {
        using var message = new HttpRequestMessage(method, url);
        if (body is not null)
            message.Content = JsonContent.Create(body, options: Contracts.DupliJson.Options);
        message.Headers.Add(OperatorAuth.XsrfHeader, await XsrfTokenAsync(browser));
        return await browser.SendAsync(message);
    }

    private async Task<HttpClient> InvitedAsync(string email, OperatorRole role)
    {
        await SendAsync(await OwnerAsync(), HttpMethod.Post, "/api/admin/users", new InviteOperatorRequest(email, role));
        return await _server.SignInAsync(email);
    }

    [Fact]
    public async Task Owner_can_switch_the_agent_to_another_secret_after_it_is_verified()
    {
        var agent = await _server.EnrollAsync();
        var other = await _server.CreateSecretAsync("Other S3", SecretType.S3, "new-key", "new-secret");
        var owner = await OwnerAsync();

        var response = await SendAsync(owner, HttpMethod.Put, $"/api/admin/agents/{agent.AgentId}/storage-credentials",
            new UpdateAgentStorageCredentialsRequest { S3SecretId = other.Id });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(("vm-01", "new-key", "new-secret"), Assert.Single(Browser.Verified));

        // The admin DTO shows which secret and key id are configured, never the secret access key.
        var details = await (await owner.GetAsync($"/api/admin/agents/{agent.AgentId}")).ReadAsync<AgentDto>();
        Assert.Equal(other.Id, details.S3SecretId);
        Assert.Equal("Other S3", details.S3SecretName);
        Assert.Equal("new-key", details.S3AccessKeyId);
        var raw = await (await owner.GetAsync($"/api/admin/agents/{agent.AgentId}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("new-secret", raw);
    }

    [Fact]
    public async Task A_secret_failing_verification_is_not_applied_unless_verification_is_skipped()
    {
        var agent = await _server.EnrollAsync();
        var other = await _server.CreateSecretAsync("Other S3", SecretType.S3, "new-key", "new-secret");
        var owner = await OwnerAsync();
        Browser.FailingAgents.Add("vm-01");

        var rejected = await SendAsync(owner, HttpMethod.Put, $"/api/admin/agents/{agent.AgentId}/storage-credentials",
            new UpdateAgentStorageCredentialsRequest { S3SecretId = other.Id });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal("S3 vm-01", (await (await owner.GetAsync($"/api/admin/agents/{agent.AgentId}")).ReadAsync<AgentDto>()).S3SecretName);

        var skipped = await SendAsync(owner, HttpMethod.Put, $"/api/admin/agents/{agent.AgentId}/storage-credentials",
            new UpdateAgentStorageCredentialsRequest { S3SecretId = other.Id, SkipVerification = true });
        Assert.Equal(HttpStatusCode.NoContent, skipped.StatusCode);
        Assert.Equal(other.Id, (await (await owner.GetAsync($"/api/admin/agents/{agent.AgentId}")).ReadAsync<AgentDto>()).S3SecretId);
    }

    [Fact]
    public async Task The_next_job_gets_the_credentials_of_the_new_secret()
    {
        var agent = await _server.EnrollAsync();
        var other = await _server.CreateSecretAsync("Other S3", SecretType.S3, "new-key", "new-secret");
        await SendAsync(await OwnerAsync(), HttpMethod.Put, $"/api/admin/agents/{agent.AgentId}/storage-credentials",
            new UpdateAgentStorageCredentialsRequest { S3SecretId = other.Id, SkipVerification = true });

        await _server.Admin().PostJsonAsync($"/api/admin/agents/{agent.AgentId}/jobs", new RunSystemJobRequest(JobType.RepositoryCheck));
        var jobId = Assert.Single(await (await agent.Client.GetAsync($"/api/agents/{agent.AgentId}/jobs")).ReadAsync<List<AgentJobDto>>()).JobId;
        await agent.Client.PostJsonAsync($"/api/jobs/{jobId}/started", new JobStartedRequest { StartedAt = DateTimeOffset.UtcNow });

        var credentials = await (await agent.Client.PostAsync($"/api/agents/jobs/{jobId}/credentials", null)).ReadAsync<JobCredentialsResponse>();
        Assert.Equal("new-key", credentials.Repository.AccessKeyId);
        Assert.Equal("new-secret", credentials.Repository.SecretAccessKey);
        Assert.Equal("repo-password-vm-01", credentials.Repository.Password); // the repository password stays the agent's own
    }

    [Fact]
    public async Task There_is_no_agent_facing_endpoint_to_fetch_storage_credentials_ahead_of_a_job()
    {
        var agent = await _server.EnrollAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await agent.Client.GetAsync("/api/agents/storage-credentials")).StatusCode);
    }

    [Fact]
    public async Task Unknown_or_non_s3_secrets_are_rejected_and_an_unknown_agent_is_404()
    {
        var agent = await _server.EnrollAsync();
        var postgresSecret = await _server.CreateSecretAsync("Pg", SecretType.Postgres);
        var owner = await OwnerAsync();

        var unknown = await SendAsync(owner, HttpMethod.Put, $"/api/admin/agents/{agent.AgentId}/storage-credentials",
            new UpdateAgentStorageCredentialsRequest { S3SecretId = Guid.NewGuid(), SkipVerification = true });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        var wrongType = await SendAsync(owner, HttpMethod.Put, $"/api/admin/agents/{agent.AgentId}/storage-credentials",
            new UpdateAgentStorageCredentialsRequest { S3SecretId = postgresSecret.Id, SkipVerification = true });
        Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);

        var missing = await SendAsync(owner, HttpMethod.Put, $"/api/admin/agents/{Guid.NewGuid()}/storage-credentials",
            new UpdateAgentStorageCredentialsRequest { S3SecretId = postgresSecret.Id, SkipVerification = true });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Operators_and_viewers_cannot_switch_the_storage_secret()
    {
        var agent = await _server.EnrollAsync();
        var other = await _server.CreateSecretAsync("Other S3");
        var request = new UpdateAgentStorageCredentialsRequest { S3SecretId = other.Id, SkipVerification = true };

        var operatorClient = await InvitedAsync("operator@dupli.test", OperatorRole.Operator);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(operatorClient, HttpMethod.Put, $"/api/admin/agents/{agent.AgentId}/storage-credentials", request)).StatusCode);

        var viewerClient = await InvitedAsync("viewer@dupli.test", OperatorRole.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(viewerClient, HttpMethod.Put, $"/api/admin/agents/{agent.AgentId}/storage-credentials", request)).StatusCode);
    }

    [Fact]
    public async Task A_legacy_agent_reporting_a_credentials_version_in_its_heartbeat_is_accepted_and_ignored()
    {
        var agent = await _server.EnrollAsync();

        var response = await agent.Client.PostJsonAsync("/api/agents/heartbeat",
            new HeartbeatRequest { Hostname = "vm-01", Version = "0.1.0", OsVersion = "Windows", StorageCredentialsVersion = 7 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("storageCredentialsVersion", await response.Content.ReadAsStringAsync()); // still on the wire for old agents
    }
}
