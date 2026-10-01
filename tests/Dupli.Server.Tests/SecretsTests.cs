using System.Net;
using System.Net.Http.Json;
using Dupli.Server.Api;
using Dupli.Server.Auth;
using Dupli.Server.Domain.Operators;
using Dupli.Server.Domain.Secrets;
using Dupli.Server.Infrastructure.Database;
using Dupli.Server.Infrastructure.Security;
using Dupli.Server.Restore;
using Dupli.Server.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Dupli.Server.Tests;

/// <summary>
/// The secret vault API: CRUD, the value never leaving the server, 409 on a delete while in use, and the atomic
/// verification of an S3 rotation against every agent using the secret (the restic call itself is faked, see
/// <see cref="FakeRepositoryBrowser"/>; the real thing is covered in <c>Dupli.IntegrationTests</c>).
/// </summary>
[Collection(ServerCollection.Name)]
public sealed class SecretsTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly DupliTestServer _server = new(postgres, authMode: "EntraId", configureServices: FakeRepositoryBrowser.Register);

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private FakeRepositoryBrowser Browser => (FakeRepositoryBrowser)_server.Services.GetRequiredService<RepositoryBrowser>();

    private Task<HttpClient> OwnerAsync() => _server.SignInAsync(DupliTestServer.BootstrapOwnerEmail);

    private static async Task<string> XsrfTokenAsync(HttpClient browser)
    {
        var response = await browser.GetAsync("/bff/user");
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

    private async Task<string> StoredValueAsync(Guid secretId)
    {
        await using var scope = _server.Services.CreateAsyncScope();
        var db = _server.Scoped<DupliDbContext>(scope);
        var secret = await db.Secrets.FindAsync(secretId);
        return _server.Scoped<SecretProtector>(scope).Unprotect(secret!.ValueProtected);
    }

    private async Task<PgConnectionDto> CreateConnectionAsync(Guid agentId, Guid secretId, string name = "postgres@localhost:5432") =>
        await (await _server.Admin().PostJsonAsync($"/api/admin/agents/{agentId}/connections", new PgConnectionRequest
        {
            Name = name, Username = "postgres", PasswordSecretId = secretId,
        })).ReadAsync<PgConnectionDto>();

    [Fact]
    public async Task Owner_can_create_list_rename_and_delete_and_the_value_is_never_returned()
    {
        var owner = await OwnerAsync();
        var create = await SendAsync(owner, HttpMethod.Post, "/api/admin/secrets",
            new CreateSecretRequest { Name = "Main S3", Type = SecretType.S3, AccessKeyId = " AK-main ", Value = "SK-very-secret" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.ReadAsync<SecretDto>();
        Assert.Equal(SecretType.S3, created.Type);
        Assert.Equal("AK-main", created.AccessKeyId);
        Assert.Equal(DupliTestServer.BootstrapOwnerEmail, created.CreatedBy);
        Assert.Equal("SK-very-secret", await StoredValueAsync(created.Id)); // escrowed, decryptable by the server

        var listRaw = await (await owner.GetAsync("/api/admin/secrets")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("SK-very-secret", listRaw);
        var listed = Assert.Single(System.Text.Json.JsonSerializer.Deserialize<List<SecretDto>>(listRaw, Contracts.DupliJson.Options)!);
        Assert.Equal((0, 0), (listed.AgentCount, listed.ConnectionCount));

        var renamed = await SendAsync(owner, HttpMethod.Put, $"/api/admin/secrets/{created.Id}", new UpdateSecretRequest { Name = "Renamed S3" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var renamedBody = await renamed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("SK-very-secret", renamedBody);
        Assert.Equal("Renamed S3", System.Text.Json.JsonSerializer.Deserialize<SecretDto>(renamedBody, Contracts.DupliJson.Options)!.Name);
        Assert.Equal("SK-very-secret", await StoredValueAsync(created.Id)); // no value sent: unchanged

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(owner, HttpMethod.Delete, $"/api/admin/secrets/{created.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(owner, HttpMethod.Delete, $"/api/admin/secrets/{created.Id}")).StatusCode);
    }

    [Theory]
    [InlineData("", SecretType.S3, "AK", "v")]
    [InlineData("n", SecretType.S3, null, "v")] // an S3 secret needs its access key id
    [InlineData("n", SecretType.Postgres, "AK", "v")] // only S3 has one
    [InlineData("n", SecretType.Postgres, null, "")]
    public async Task Invalid_secrets_are_rejected(string name, SecretType type, string? accessKeyId, string value)
    {
        var response = await _server.Admin().PostJsonAsync("/api/admin/secrets",
            new CreateSecretRequest { Name = name, Type = type, AccessKeyId = accessKeyId, Value = value });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Duplicate_name_conflicts()
    {
        await _server.CreateSecretAsync("Same name");
        var second = await _server.Admin().PostJsonAsync("/api/admin/secrets",
            new CreateSecretRequest { Name = "Same name", Type = SecretType.Postgres, Value = "v" });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Only_an_owner_writes_and_viewers_do_not_even_list()
    {
        var secret = await _server.CreateSecretAsync("Shared");
        var operatorClient = await InvitedAsync("operator@dupli.test", OperatorRole.Operator);
        var viewerClient = await InvitedAsync("viewer@dupli.test", OperatorRole.Viewer);

        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/admin/secrets")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync($"/api/admin/secrets/{secret.Id}/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/api/admin/secrets")).StatusCode);

        foreach (var client in new[] { operatorClient, viewerClient })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Post, "/api/admin/secrets",
                new CreateSecretRequest { Name = "x", Type = SecretType.Postgres, Value = "v" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Put, $"/api/admin/secrets/{secret.Id}",
                new UpdateSecretRequest { Name = "x" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Delete, $"/api/admin/secrets/{secret.Id}")).StatusCode);
        }
    }

    [Fact]
    public async Task A_secret_in_use_cannot_be_deleted_and_the_conflict_lists_its_users()
    {
        var s3 = await _server.CreateSecretAsync("Shared S3");
        var pg = await _server.CreateSecretAsync("Shared pg", SecretType.Postgres);
        var first = await _server.CreateAgentAsync("vm-first", s3.Id);
        var second = await _server.CreateAgentAsync("vm-second", s3.Id);
        await CreateConnectionAsync(second.Id, pg.Id, "main");

        var s3Delete = await _server.Admin().DeleteAsync($"/api/admin/secrets/{s3.Id}");
        Assert.Equal(HttpStatusCode.Conflict, s3Delete.StatusCode);
        var s3Detail = await s3Delete.Content.ReadAsStringAsync();
        Assert.Contains("vm-first", s3Detail);
        Assert.Contains("vm-second", s3Detail);

        var pgDelete = await _server.Admin().DeleteAsync($"/api/admin/secrets/{pg.Id}");
        Assert.Equal(HttpStatusCode.Conflict, pgDelete.StatusCode);
        Assert.Contains("vm-second / main", await pgDelete.Content.ReadAsStringAsync());

        var usage = await (await _server.Admin().GetAsync($"/api/admin/secrets/{s3.Id}/usage")).ReadAsync<SecretUsageDto>();
        Assert.Equal(["vm-first", "vm-second"], usage.Agents.Select(a => a.Name));
        Assert.Empty(usage.Connections);
        var pgUsage = await (await _server.Admin().GetAsync($"/api/admin/secrets/{pg.Id}/usage")).ReadAsync<SecretUsageDto>();
        Assert.Equal("main", Assert.Single(pgUsage.Connections).Name);

        var listed = (await (await _server.Admin().GetAsync("/api/admin/secrets")).ReadAsync<List<SecretDto>>()).ToDictionary(s => s.Id);
        Assert.Equal(2, listed[s3.Id].AgentCount);
        Assert.Equal(1, listed[pg.Id].ConnectionCount);

        // Once the last user moves away the secret can go.
        var other = await _server.CreateSecretAsync("Other S3");
        foreach (var agent in new[] { first, second })
            await _server.Admin().PutJsonAsync($"/api/admin/agents/{agent.Id}/storage-credentials",
                new UpdateAgentStorageCredentialsRequest { S3SecretId = other.Id, SkipVerification = true });
        Assert.Equal(HttpStatusCode.NoContent, (await _server.Admin().DeleteAsync($"/api/admin/secrets/{s3.Id}")).StatusCode);
    }

    [Fact]
    public async Task Rotating_an_s3_secret_verifies_every_agent_using_it_before_saving()
    {
        var shared = await _server.CreateSecretAsync("Shared S3", SecretType.S3, "AK-shared", "SK-v1");
        await _server.CreateAgentAsync("vm-first", shared.Id);
        await _server.CreateAgentAsync("vm-second", shared.Id);
        await _server.CreateAgentAsync("vm-unrelated"); // has its own secret: not verified

        var response = await _server.Admin().PutJsonAsync($"/api/admin/secrets/{shared.Id}",
            new UpdateSecretRequest { Name = "Shared S3", AccessKeyId = "AK-shared-2", Value = "SK-v2" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["vm-first", "vm-second"], Browser.Verified.Select(v => v.AgentName).Order());
        Assert.All(Browser.Verified, v => Assert.Equal(("AK-shared-2", "SK-v2"), (v.AccessKeyId, v.SecretAccessKey)));
        Assert.Equal("SK-v2", await StoredValueAsync(shared.Id));
        var saved = (await (await _server.Admin().GetAsync("/api/admin/secrets")).ReadAsync<List<SecretDto>>()).Single(s => s.Id == shared.Id);
        Assert.Equal("AK-shared-2", saved.AccessKeyId);
    }

    [Fact]
    public async Task A_rotation_failing_on_one_agent_saves_nothing_and_names_the_failing_agents()
    {
        var shared = await _server.CreateSecretAsync("Shared S3", SecretType.S3, "AK-shared", "SK-v1");
        await _server.CreateAgentAsync("vm-good", shared.Id);
        await _server.CreateAgentAsync("vm-bad", shared.Id);
        Browser.FailingAgents.Add("vm-bad");

        var response = await _server.Admin().PutJsonAsync($"/api/admin/secrets/{shared.Id}",
            new UpdateSecretRequest { Name = "Renamed too", Value = "SK-v2" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var detail = await response.Content.ReadAsStringAsync();
        Assert.Contains("vm-bad", detail);
        Assert.DoesNotContain("vm-good:", detail);
        Assert.Equal("SK-v1", await StoredValueAsync(shared.Id));
        Assert.Equal("Shared S3", (await (await _server.Admin().GetAsync("/api/admin/secrets")).ReadAsync<List<SecretDto>>()).Single(s => s.Id == shared.Id).Name);
    }

    [Fact]
    public async Task Rename_and_skipped_verification_do_not_touch_the_repositories()
    {
        var shared = await _server.CreateSecretAsync("Shared S3", SecretType.S3, "AK-shared", "SK-v1");
        await _server.CreateAgentAsync("vm-first", shared.Id);
        Browser.FailingAgents.Add("vm-first");

        var rename = await _server.Admin().PutJsonAsync($"/api/admin/secrets/{shared.Id}", new UpdateSecretRequest { Name = "Just a rename" });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);

        var skipped = await _server.Admin().PutJsonAsync($"/api/admin/secrets/{shared.Id}",
            new UpdateSecretRequest { Name = "Just a rename", Value = "SK-v2", SkipVerification = true });
        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);

        Assert.Empty(Browser.Verified);
        Assert.Equal("SK-v2", await StoredValueAsync(shared.Id));
    }

    [Fact]
    public async Task Rotating_a_postgres_secret_needs_no_verification()
    {
        var pg = await _server.CreateSecretAsync("Pg", SecretType.Postgres, value: "pg-v1");
        var agent = await _server.CreateAgentAsync();
        await CreateConnectionAsync(agent.Id, pg.Id);

        var response = await _server.Admin().PutJsonAsync($"/api/admin/secrets/{pg.Id}", new UpdateSecretRequest { Name = "Pg", Value = "pg-v2" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(Browser.Verified);
        Assert.Equal("pg-v2", await StoredValueAsync(pg.Id));
    }

    [Fact]
    public async Task Creating_an_agent_needs_an_existing_s3_secret()
    {
        var pg = await _server.CreateSecretAsync("Pg", SecretType.Postgres);
        var storage = await (await _server.Admin().PostJsonAsync("/api/admin/storage-targets",
            new CreateStorageTargetRequest("rustfs", "http://localhost:9000", "backups", null))).ReadAsync<StorageTargetDto>();

        foreach (var secretId in new[] { Guid.NewGuid(), pg.Id })
        {
            var response = await _server.Admin().PostJsonAsync("/api/admin/agents", new CreateAgentRequest
            {
                Name = "vm-x", StorageTargetId = storage.Id, StoragePrefix = "agents/vm-x", S3SecretId = secretId,
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }
}
