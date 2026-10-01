using System.Net;
using System.Net.Http.Json;
using Dupli.Agent.Core.Backup;
using Dupli.Contracts.Agents;
using Dupli.Contracts.Jobs;
using Dupli.Contracts.Policies;
using Dupli.Server.Api;
using Dupli.Server.Auth;
using Dupli.Server.Domain.Operators;
using Dupli.Server.Domain.Secrets;
using Dupli.Server.Restore;
using Dupli.Server.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Dupli.Server.Tests;

/// <summary>
/// Restore of a snapshot of agent A onto agent B (disaster recovery): who may ask, what B must be, and the
/// credentials/location B is handed for the job (the restic side is covered in <c>Dupli.IntegrationTests</c>).
/// </summary>
[Collection(ServerCollection.Name)]
public sealed class CrossAgentRestoreTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string SnapshotId = "abcdef1234567890abcdef1234567890abcdef1234567890abcdef1234567890";

    private readonly DupliTestServer _server = new(postgres, authMode: "EntraId", configureServices: FakeRepositoryBrowser.Register);

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private FakeRepositoryBrowser Browser => (FakeRepositoryBrowser)_server.Services.GetRequiredService<RepositoryBrowser>();

    private static async Task<string> XsrfTokenAsync(HttpClient browser)
    {
        var response = await browser.GetAsync("/bff/user");
        response.EnsureSuccessStatusCode();
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(OperatorAuth.XsrfCookie + "="));
        return Uri.UnescapeDataString(cookie.Split(';')[0][(OperatorAuth.XsrfCookie.Length + 1)..]);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method, string url, object? body = null)
    {
        using var message = new HttpRequestMessage(method, url);
        if (body is not null)
            message.Content = JsonContent.Create(body, options: Contracts.DupliJson.Options);
        message.Headers.Add(OperatorAuth.XsrfHeader, await XsrfTokenAsync(browser));
        return await browser.SendAsync(message);
    }

    private async Task<HttpClient> OperatorBrowserAsync()
    {
        await SendAsync(await _server.SignInAsync(DupliTestServer.BootstrapOwnerEmail), HttpMethod.Post, "/api/admin/users",
            new InviteOperatorRequest("op@dupli.test", OperatorRole.Operator));
        return await _server.SignInAsync("op@dupli.test");
    }

    /// <summary>Enrolled agent whose heartbeat reports the cross-agent restore capability (a current build).</summary>
    private async Task<EnrolledAgent> EnrollCapableAsync(string name)
    {
        var agent = await _server.EnrollAsync(name, $"machine-{name}");
        await HeartbeatAsync(agent, AgentCapabilities.Supported);
        return agent;
    }

    private static Task HeartbeatAsync(EnrolledAgent agent, IReadOnlyList<string> capabilities) =>
        agent.Client.PostJsonAsync("/api/agents/heartbeat",
            new HeartbeatRequest { Hostname = "h", Version = "1.0.0", OsVersion = "o", Capabilities = capabilities });

    private void GivenSnapshot(string[]? tags = null) =>
        Browser.Snapshots.Add(new SnapshotInfo(SnapshotId, SnapshotId[..8], DateTimeOffset.UtcNow, "WIN-SRC", ["C:\\data"], tags ?? ["type=dir"]));

    private static CreateRestoreRequest Restore(Guid? target, Guid? connectionId = null, string? newDatabase = null) => new()
    {
        SnapshotId = SnapshotId[..8],
        TargetAgentId = target,
        ConnectionId = connectionId,
        NewDatabase = newDatabase,
    };

    private Task<HttpResponseMessage> RestoreAsync(Guid sourceId, CreateRestoreRequest request) =>
        _server.Admin().PostJsonAsync($"/api/admin/agents/{sourceId}/restores", request);

    private async Task<PgConnectionDto> CreateConnectionAsync(Guid agentId, string password)
    {
        var secret = await _server.CreateSecretAsync($"pg {Guid.NewGuid():N}", SecretType.Postgres, value: password);
        return await (await _server.Admin().PostJsonAsync($"/api/admin/agents/{agentId}/connections", new PgConnectionRequest
        {
            Name = "postgres@localhost:5432", Username = "postgres", PasswordSecretId = secret.Id,
        })).ReadAsync<PgConnectionDto>();
    }

    private async Task ArchiveAsync(Guid agentId) =>
        Assert.Equal(HttpStatusCode.NoContent, (await _server.Admin().PostAsync($"/api/admin/agents/{agentId}/archive", null)).StatusCode);

    /// <summary>Polls and starts the (only) job of <paramref name="agent"/>.</summary>
    private static async Task<AgentJobDto> ToRunningAsync(EnrolledAgent agent)
    {
        var job = Assert.Single(await (await agent.Client.GetAsync($"/api/agents/{agent.AgentId}/jobs")).ReadAsync<List<AgentJobDto>>());
        await agent.Client.PostJsonAsync($"/api/jobs/{job.JobId}/started", new JobStartedRequest { StartedAt = DateTimeOffset.UtcNow });
        return job;
    }

    private static Task<HttpResponseMessage> CredentialsAsync(EnrolledAgent agent, string jobId) =>
        agent.Client.PostAsync($"/api/agents/jobs/{jobId}/credentials", null);

    [Fact]
    public async Task Restore_of_an_archived_agent_onto_another_gets_the_source_credentials_and_location_and_the_target_policies()
    {
        var source = await EnrollCapableAsync("vm-src");
        var target = await EnrollCapableAsync("vm-dst");
        foreach (var (agent, name, path) in new[] { (source, "src-policy", "/src-data"), (target, "dst-policy", "/dst-data") })
            await _server.Admin().PostJsonAsync($"/api/admin/agents/{agent.AgentId}/policies", new PolicyRequest
            {
                Name = name, Cron = "0 2 * * *", Sources = [new PolicyDirectorySourceDto { SourceId = "docs", Paths = [path] }],
            });
        GivenSnapshot();
        await ArchiveAsync(source.AgentId);

        var response = await RestoreAsync(source.AgentId, Restore(target.AgentId));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = await response.ReadAsync<JobDto>();
        Assert.Equal(target.AgentId, queued.AgentId);
        Assert.Equal(source.AgentId, queued.SourceAgentId);
        Assert.Equal("vm-src", queued.SourceAgentName);
        Assert.Equal(source.AgentId, Assert.Single(Browser.Lookups).AgentId);

        var job = await ToRunningAsync(target);
        var payload = Assert.IsType<RestoreJobPayload>(job.Payload);
        Assert.Equal(source.AgentId, payload.SourceAgentId);
        Assert.Equal("dst-policy", Assert.Single(payload.Policies).Name);

        var credentials = await (await CredentialsAsync(target, job.JobId)).ReadAsync<JobCredentialsResponse>();
        Assert.Equal("repo-password-vm-src", credentials.Repository.Password);
        Assert.Equal("AK-vm-src", credentials.Repository.AccessKeyId);
        Assert.Equal("SK-vm-src", credentials.Repository.SecretAccessKey);
        var location = Assert.IsType<RepositoryLocationDto>(credentials.Repository.Location);
        Assert.Equal("http://localhost:9000", location.Endpoint);
        Assert.Equal("backups", location.Bucket);
        Assert.Equal("agents/vm-src", location.Prefix);
        Assert.Equal("us-east-1", location.Region);
    }

    [Fact]
    public async Task The_source_can_be_disabled_or_offline_and_naming_the_same_agent_is_a_plain_restore()
    {
        var source = await EnrollCapableAsync("vm-src");
        GivenSnapshot();

        // Naming the route agent as target is the same-agent flow: no source recorded, no location handed out.
        var same = await (await RestoreAsync(source.AgentId, Restore(source.AgentId))).ReadAsync<JobDto>();
        Assert.Equal(source.AgentId, same.AgentId);
        Assert.Null(same.SourceAgentId);
        var job = await ToRunningAsync(source);
        var credentials = await (await CredentialsAsync(source, job.JobId)).ReadAsync<JobCredentialsResponse>();
        Assert.Null(credentials.Repository.Location);
        Assert.Equal("repo-password-vm-src", credentials.Repository.Password);

        // Same agent, no target at all: unchanged.
        await source.Client.PostJsonAsync($"/api/jobs/{job.JobId}/completed", new JobResultDto
        {
            Outcome = JobOutcome.Succeeded, StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow,
        });
        Assert.Equal(HttpStatusCode.Accepted, (await RestoreAsync(source.AgentId, Restore(null))).StatusCode);

        var target = await EnrollCapableAsync("vm-dst");
        await _server.Admin().PostAsync($"/api/admin/agents/{source.AgentId}/disable", null);
        Assert.Equal(HttpStatusCode.Accepted, (await RestoreAsync(source.AgentId, Restore(target.AgentId))).StatusCode);
    }

    [Fact]
    public async Task Same_agent_restore_still_needs_the_agent_to_be_active()
    {
        var source = await EnrollCapableAsync("vm-src");
        GivenSnapshot();
        await ArchiveAsync(source.AgentId);

        Assert.Equal(HttpStatusCode.Conflict, (await RestoreAsync(source.AgentId, Restore(null))).StatusCode);
    }

    [Fact]
    public async Task An_operator_can_restore_on_the_same_agent_but_not_onto_another()
    {
        var source = await EnrollCapableAsync("vm-src");
        var target = await EnrollCapableAsync("vm-dst");
        GivenSnapshot();
        var operatorBrowser = await OperatorBrowserAsync();

        var cross = await SendAsync(operatorBrowser, HttpMethod.Post, $"/api/admin/agents/{source.AgentId}/restores", Restore(target.AgentId));
        Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
        Assert.Empty(Browser.Lookups);

        var same = await SendAsync(operatorBrowser, HttpMethod.Post, $"/api/admin/agents/{source.AgentId}/restores", Restore(null));
        Assert.Equal(HttpStatusCode.Accepted, same.StatusCode);
    }

    [Fact]
    public async Task The_target_must_exist_and_be_active()
    {
        var source = await EnrollCapableAsync("vm-src");
        GivenSnapshot();

        Assert.Equal(HttpStatusCode.NotFound, (await RestoreAsync(source.AgentId, Restore(Guid.NewGuid()))).StatusCode);

        var neverEnrolled = await _server.CreateAgentAsync("vm-new");
        Assert.Equal(HttpStatusCode.Conflict, (await RestoreAsync(source.AgentId, Restore(neverEnrolled.Id))).StatusCode);

        var disabled = await EnrollCapableAsync("vm-off");
        await _server.Admin().PostAsync($"/api/admin/agents/{disabled.AgentId}/disable", null);
        Assert.Equal(HttpStatusCode.Conflict, (await RestoreAsync(source.AgentId, Restore(disabled.AgentId))).StatusCode);

        var archived = await EnrollCapableAsync("vm-old");
        await ArchiveAsync(archived.AgentId);
        Assert.Equal(HttpStatusCode.Conflict, (await RestoreAsync(source.AgentId, Restore(archived.AgentId))).StatusCode);
    }

    [Fact]
    public async Task A_target_that_does_not_report_the_capability_is_refused_until_it_does()
    {
        var source = await EnrollCapableAsync("vm-src");
        var old = await _server.EnrollAsync("vm-old", "machine-old"); // never reported a capability: an older build
        GivenSnapshot();

        var refused = await RestoreAsync(source.AgentId, Restore(old.AgentId));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("update it", await refused.Content.ReadAsStringAsync());

        await HeartbeatAsync(old, [AgentCapabilities.RestoreLocation]);
        Assert.Equal(HttpStatusCode.Accepted, (await RestoreAsync(source.AgentId, Restore(old.AgentId))).StatusCode);

        // The agent list tells the UI which agents qualify.
        var agents = await (await _server.Admin().GetAsync("/api/admin/agents")).ReadAsync<List<AgentDto>>();
        Assert.All(agents.Where(a => a.Name is "vm-old" or "vm-src"), a => Assert.Contains(AgentCapabilities.RestoreLocation, a.Capabilities));
    }

    [Fact]
    public async Task The_connection_must_belong_to_the_target_agent()
    {
        var source = await EnrollCapableAsync("vm-src");
        var target = await EnrollCapableAsync("vm-dst");
        GivenSnapshot(["type=pg", "db=app", "source=pg"]);
        var sourceConnection = await CreateConnectionAsync(source.AgentId, "src-pw");
        var targetConnection = await CreateConnectionAsync(target.AgentId, "dst-pw");

        var wrong = await RestoreAsync(source.AgentId, Restore(target.AgentId, sourceConnection.Id, "app_copy"));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);

        var accepted = await RestoreAsync(source.AgentId, Restore(target.AgentId, targetConnection.Id, "app_copy"));
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        // Repository from the source, PostgreSQL password from the target's connection.
        var job = await ToRunningAsync(target);
        var credentials = await (await CredentialsAsync(target, job.JobId)).ReadAsync<JobCredentialsResponse>();
        Assert.Equal("repo-password-vm-src", credentials.Repository.Password);
        Assert.Equal("dst-pw", Assert.Single(credentials.Postgres).Value);
    }

    [Fact]
    public async Task Only_the_target_agent_may_fetch_the_credentials_of_a_cross_agent_restore()
    {
        var source = await EnrollCapableAsync("vm-src");
        var target = await EnrollCapableAsync("vm-dst");
        var bystander = await EnrollCapableAsync("vm-other");
        GivenSnapshot();
        await RestoreAsync(source.AgentId, Restore(target.AgentId));
        var job = await ToRunningAsync(target);

        Assert.Equal(HttpStatusCode.Forbidden, (await CredentialsAsync(bystander, job.JobId)).StatusCode);
        // The source is not special either: the job is not its own.
        Assert.Equal(HttpStatusCode.Forbidden, (await CredentialsAsync(source, job.JobId)).StatusCode);
    }

    [Fact]
    public async Task One_pending_restore_per_target_agent()
    {
        var source = await EnrollCapableAsync("vm-src");
        var target = await EnrollCapableAsync("vm-dst");
        GivenSnapshot();

        Assert.Equal(HttpStatusCode.Accepted, (await RestoreAsync(source.AgentId, Restore(target.AgentId))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await RestoreAsync(source.AgentId, Restore(target.AgentId))).StatusCode);
        // The source has none pending of its own.
        Assert.Equal(HttpStatusCode.Accepted, (await RestoreAsync(source.AgentId, Restore(null))).StatusCode);
    }

    [Fact]
    public async Task A_source_deleted_before_the_job_runs_is_a_conflict_not_a_leak_of_another_repository()
    {
        var source = await EnrollCapableAsync("vm-src");
        var target = await EnrollCapableAsync("vm-dst");
        GivenSnapshot();
        await ArchiveAsync(source.AgentId);
        await RestoreAsync(source.AgentId, Restore(target.AgentId));
        var job = await ToRunningAsync(target);

        Assert.Equal(HttpStatusCode.NoContent, (await _server.Admin().DeleteAsync($"/api/admin/agents/{source.AgentId}")).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await CredentialsAsync(target, job.JobId)).StatusCode);
    }

    [Fact]
    public async Task The_job_list_shows_the_source_agent_of_a_cross_agent_restore()
    {
        var source = await EnrollCapableAsync("vm-src");
        var target = await EnrollCapableAsync("vm-dst");
        GivenSnapshot();
        await RestoreAsync(source.AgentId, Restore(target.AgentId));

        var page = await (await _server.Admin().GetAsync($"/api/admin/jobs?agentId={target.AgentId}&type=Restore")).ReadAsync<PagedDto<JobDto>>();

        var job = Assert.Single(page.Items);
        Assert.Equal(source.AgentId, job.SourceAgentId);
        Assert.Equal("vm-src", job.SourceAgentName);
    }
}
