using System.Net;
using System.Net.Http.Json;
using Dupli.Contracts.Agents;
using Dupli.Contracts.Jobs;
using Dupli.Contracts.Policies;
using Dupli.Server.Api;
using Dupli.Server.Auth;
using Dupli.Server.Background;
using Dupli.Server.Domain.Agents;
using Dupli.Server.Domain.Jobs;
using Dupli.Server.Domain.Operators;
using Dupli.Server.Tests.Infrastructure;

namespace Dupli.Server.Tests;

/// <summary>
/// Archived agents: retired for good (secret revoked, nothing scheduled, no job accepted) while the repository
/// stays readable and the row stays until an Owner deletes it.
/// </summary>
[Collection(ServerCollection.Name)]
public sealed class AgentArchiveTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly DupliTestServer _server = new(postgres, authMode: "EntraId");

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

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

    private Task<HttpResponseMessage> ArchiveAsync(Guid agentId) => _server.Admin().PostAsync($"/api/admin/agents/{agentId}/archive", null);

    private async Task<AgentDto> GetAgentAsync(Guid agentId) =>
        await (await _server.Admin().GetAsync($"/api/admin/agents/{agentId}")).ReadAsync<AgentDto>();

    private async Task<List<JobDto>> JobsAsync(Guid agentId) =>
        (await (await _server.Admin().GetAsync($"/api/admin/jobs?agentId={agentId}")).ReadAsync<PagedDto<JobDto>>()).Items.ToList();

    private async Task<PolicyDto> HourlyPolicyAsync(Guid agentId) =>
        await (await _server.Admin().PostJsonAsync($"/api/admin/agents/{agentId}/policies", new PolicyRequest
        {
            Name = "hourly",
            Cron = "0 * * * *",
            Sources = [new PolicyDirectorySourceDto { SourceId = "docs", Paths = ["/data"] }],
        })).ReadAsync<PolicyDto>();

    [Fact]
    public async Task Archive_revokes_the_secret_cancels_open_jobs_and_stops_scheduling()
    {
        var agent = await _server.EnrollAsync();
        var policy = await HourlyPolicyAsync(agent.AgentId);
        var pending = await (await _server.Admin().PostAsync($"/api/admin/policies/{policy.Id}/run", null)).ReadAsync<JobDto>();
        var credentials = new AgentTokenRequest { AgentId = agent.Registration.AgentId, AgentSecret = agent.Registration.AgentSecret };

        Assert.Equal(HttpStatusCode.NoContent, (await ArchiveAsync(agent.AgentId)).StatusCode);

        Assert.Equal(AgentStatus.Archived, (await GetAgentAsync(agent.AgentId)).Status);
        var cancelled = Assert.Single(await JobsAsync(agent.AgentId));
        Assert.Equal(pending.Id, cancelled.Id);
        Assert.Equal(JobState.Cancelled, cancelled.State);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _server.CreateClient().PostJsonAsync("/api/agents/token", credentials)).StatusCode);

        // Neither the policy schedule nor the maintenance jobs (retention/check/restore-test) fire for it any more.
        _server.Time.Advance(TimeSpan.FromDays(40));
        await _server.TickAsync<JobScheduler>();
        Assert.Single(await JobsAsync(agent.AgentId));
    }

    [Fact]
    public async Task Archive_is_refused_while_a_job_is_running_and_works_once_it_ends()
    {
        var agent = await _server.EnrollAsync();
        var policy = await HourlyPolicyAsync(agent.AgentId);
        var job = await (await _server.Admin().PostAsync($"/api/admin/policies/{policy.Id}/run", null)).ReadAsync<JobDto>();
        await agent.Client.GetAsync($"/api/agents/{agent.AgentId}/jobs");
        await agent.Client.PostJsonAsync($"/api/jobs/{job.Id}/started", new JobStartedRequest { StartedAt = DateTimeOffset.UtcNow });

        Assert.Equal(HttpStatusCode.Conflict, (await ArchiveAsync(agent.AgentId)).StatusCode);
        Assert.Equal(AgentStatus.Active, (await GetAgentAsync(agent.AgentId)).Status);
        Assert.Equal(JobState.Running, Assert.Single(await JobsAsync(agent.AgentId)).State);

        await agent.Client.PostJsonAsync($"/api/jobs/{job.Id}/completed", new JobResultDto
        {
            Outcome = JobOutcome.Succeeded, StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow,
        });
        Assert.Equal(HttpStatusCode.NoContent, (await ArchiveAsync(agent.AgentId)).StatusCode);
    }

    [Fact]
    public async Task Only_an_active_or_disabled_agent_can_be_archived()
    {
        var pending = await _server.CreateAgentAsync("vm-pending");
        Assert.Equal(HttpStatusCode.Conflict, (await ArchiveAsync(pending.Id)).StatusCode);

        var disabled = await _server.EnrollAsync("vm-disabled", "machine-disabled");
        await _server.Admin().PostAsync($"/api/admin/agents/{disabled.AgentId}/disable", null);
        Assert.Equal(HttpStatusCode.NoContent, (await ArchiveAsync(disabled.AgentId)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ArchiveAsync(disabled.AgentId)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await ArchiveAsync(Guid.NewGuid())).StatusCode);
    }

    [Fact]
    public async Task Archive_needs_the_owner_role()
    {
        var agent = await _server.EnrollAsync();
        var owner = await _server.SignInAsync(DupliTestServer.BootstrapOwnerEmail);
        await SendAsync(owner, HttpMethod.Post, "/api/admin/users", new InviteOperatorRequest("op@dupli.test", OperatorRole.Operator));
        var operatorBrowser = await _server.SignInAsync("op@dupli.test");

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(operatorBrowser, HttpMethod.Post, $"/api/admin/agents/{agent.AgentId}/archive")).StatusCode);
        Assert.Equal(AgentStatus.Active, (await GetAgentAsync(agent.AgentId)).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(owner, HttpMethod.Post, $"/api/admin/agents/{agent.AgentId}/archive")).StatusCode);
    }

    [Fact]
    public async Task An_archived_agent_accepts_no_job_and_no_enrollment_until_it_is_enabled_again()
    {
        var agent = await _server.EnrollAsync();
        await ArchiveAsync(agent.AgentId);

        Assert.Equal(HttpStatusCode.Conflict,
            (await _server.Admin().PostJsonAsync($"/api/admin/agents/{agent.AgentId}/jobs", new RunSystemJobRequest(JobType.RepositoryCheck))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await _server.Admin().PostAsync($"/api/admin/agents/{agent.AgentId}/enrollment-tokens", null)).StatusCode);

        // Archive is not a dead end: enabling goes through the usual Disabled flow and back to Pending.
        Assert.Equal(HttpStatusCode.NoContent, (await _server.Admin().PostAsync($"/api/admin/agents/{agent.AgentId}/enable", null)).StatusCode);
        Assert.Equal(AgentStatus.Pending, (await GetAgentAsync(agent.AgentId)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _server.Admin().PostAsync($"/api/admin/agents/{agent.AgentId}/enrollment-tokens", null)).StatusCode);
    }

    [Fact]
    public async Task An_archived_agent_can_be_deleted_by_an_owner()
    {
        var agent = await _server.EnrollAsync();
        await ArchiveAsync(agent.AgentId);

        Assert.Equal(HttpStatusCode.NoContent, (await _server.Admin().DeleteAsync($"/api/admin/agents/{agent.AgentId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _server.Admin().GetAsync($"/api/admin/agents/{agent.AgentId}")).StatusCode);
    }
}
