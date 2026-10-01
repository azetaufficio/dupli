using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using Amazon.Runtime;
using Amazon.S3;
using Dupli.Agent.Cli;
using Dupli.Agent.Configuration;
using Dupli.Agent.Core.Backup;
using Dupli.Agent.Core.Secrets;
using Dupli.Agent.Core.Tools;
using Dupli.Agent.Launcher;
using Dupli.Agent.Server;
using Dupli.Agent.Updates;
using Dupli.Contracts.Agents;
using Dupli.Contracts;
using Dupli.Contracts.Jobs;
using Dupli.Contracts.Policies;
using Dupli.Contracts.Tools;
using Dupli.Server.Api;
using Dupli.Server.Auth;
using Dupli.Server.Configuration;
using Dupli.Server.Domain.Jobs;
using Dupli.Server.Domain.Secrets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;

namespace Dupli.IntegrationTests;

/// <summary>
/// Server in-process (real PostgreSQL) + agent components (real restic, RustFS S3): enrollment,
/// run-now backup, idempotent redelivery, repository check, restore test, restart, and crash recovery (Interrupted).
/// </summary>
public sealed class AgentServerEndToEndTests : IAsyncLifetime
{
    private const string AdminKey = "it-admin-key";
    private const string S3AccessKey = "dupli-it";
    private const string S3SecretKey = "dupli-it-secret";
    private const string RepositoryPassword = "dupli-it-repo-password";
    private const string ResticVersion = "0.19.1";

    private static readonly Dictionary<string, (string Asset, string Sha256)> ResticAssets = new()
    {
        ["osx-arm64"] = ("restic_0.19.1_darwin_arm64.bz2", "7be0a144ccc377880f294204aa271d76e4b79554b42a751151d425ce6ebac143"),
        ["linux-x64"] = ("restic_0.19.1_linux_amd64.bz2", "f415415624dcc452f2a02b8c33641791a8c6d6d3b65bbb3543fcf9a25151585c"),
        ["win-x64"] = ("restic_0.19.1_windows_amd64.zip", "da948ad707ed690426473aaba2046cd61f8f90f6f0e7dab6be0d5796531de67d"),
    };

    /// <summary>Same discovery as <c>PolicyRunnerEndToEndTests</c>: skip the PostgreSQL test where pg_dump is absent.</summary>
    private static readonly string? PgBin = new[]
        {
            Environment.GetEnvironmentVariable("DUPLI_TEST_PG_BIN"),
            "/opt/homebrew/opt/libpq/bin",
            "/usr/lib/postgresql/18/bin",
            "/usr/bin",
        }
        .FirstOrDefault(d => d is not null && File.Exists(Path.Combine(d, OperatingSystem.IsWindows() ? "pg_dump.exe" : "pg_dump")));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "dupli-it", Guid.NewGuid().ToString("N"));
    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:18-alpine").Build();
    private readonly IContainer _s3 = new ContainerBuilder("rustfs/rustfs:1.0.0")
        .WithEnvironment("RUSTFS_ACCESS_KEY", S3AccessKey)
        .WithEnvironment("RUSTFS_SECRET_KEY", S3SecretKey)
        .WithPortBinding(9000, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9000).ForPath("/health")))
        .Build();

    private ServerFactory _server = null!;
    private readonly ILoggerFactory _loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Information));

    private string S3Endpoint => $"http://{_s3.Hostname}:{_s3.GetMappedPublicPort(9000)}";

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_db.StartAsync(), _s3.StartAsync());
        using var s3 = new AmazonS3Client(new BasicAWSCredentials(S3AccessKey, S3SecretKey),
            new AmazonS3Config { ServiceURL = S3Endpoint, ForcePathStyle = true });
        await s3.PutBucketAsync("backups");

        _server = new ServerFactory(_db.GetConnectionString(), Path.Combine(_root, "server"));
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        await Task.WhenAll(_db.DisposeAsync().AsTask(), _s3.DisposeAsync().AsTask());
        _loggers.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Enrolled_agent_backs_up_on_demand_and_recovers_from_a_crash()
    {
        var admin = _server.CreateClient();
        admin.DefaultRequestHeaders.Add(AuthConstants.AdminKeyHeader, AdminKey);

        // Operator: storage target, pending agent with its S3 key, enrollment token, policy.
        var storage = await Read<StorageTargetDto>(await admin.PostAsJsonAsync("/api/admin/storage-targets",
            new CreateStorageTargetRequest("rustfs", S3Endpoint, "backups", "us-east-1"), DupliJson.Options));
        var s3Secret = await CreateSecretAsync(admin, "it S3", SecretType.S3, S3AccessKey, S3SecretKey);
        var agent = await Read<AgentDto>(await admin.PostAsJsonAsync("/api/admin/agents", new CreateAgentRequest
        {
            Name = "vm-it", StorageTargetId = storage.Id, StoragePrefix = "agents/vm-it",
            S3SecretId = s3Secret.Id, RepositoryPassword = RepositoryPassword,
        }, DupliJson.Options));
        var token = await Read<EnrollmentTokenDto>(await admin.PostAsync($"/api/admin/agents/{agent.Id}/enrollment-tokens", null));

        // Enrollment returns the restic build of the agent's platform: make sure the test host's one is published
        // (Windows and Linux are seeded; e.g. macOS is not). Conflict = already there.
        var (asset, assetSha) = ResticAssets[RuntimeInformation.RuntimeIdentifier];
        var release = await admin.PostAsJsonAsync("/api/admin/releases/restic", new CreateReleaseRequest(
            ResticVersion, ResticPlatform.Current, $"https://github.com/restic/restic/releases/download/v{ResticVersion}/{asset}", assetSha),
            DupliJson.Options);
        Assert.True(release.IsSuccessStatusCode || release.StatusCode == System.Net.HttpStatusCode.Conflict, await release.Content.ReadAsStringAsync());

        var data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "invoice.txt"), "INV-001");
        var policy = await Read<PolicyDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agent.Id}/policies", new PolicyRequest
        {
            Name = "nightly", Cron = "0 2 * * *",
            Sources = [new PolicyDirectorySourceDto { SourceId = "data", Paths = [data] }],
        }, DupliJson.Options));

        // Agent: enrollment stores only the agent secret, nowhere else (not even in agent.json).
        var paths = new AgentPaths(Path.Combine(_root, "agent"));
        var secrets = new MemorySecretStore();
        var enrolled = await AgentEnrollment.EnrollAsync("http://localhost", token.Token, paths, secrets,
            _server.CreateClient(), NullLogger.Instance, CancellationToken.None);
        Assert.Equal(agent.Id.ToString(), enrolled.Server!.AgentId);
        Assert.DoesNotContain(S3SecretKey, await File.ReadAllTextAsync(paths.ConfigFile));
        Assert.Equal([SecretNames.AgentSecret], secrets.Names());

        // The mirror serves the Windows build; the test host needs its own platform's restic.
        var config = enrolled with { ResticManifest = LocalResticManifest() };
        var (loop, runtime, ledger) = CreateAgent(paths, config, secrets);
        var repository = RepositoryFor(config, RepositoryPassword);

        // Run now → assigned → backed up → reported.
        var job = await Read<JobDto>(await admin.PostAsync($"/api/admin/policies/{policy.Id}/run", null));
        await loop.RunOnceAsync(CancellationToken.None);

        var finished = await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{job.Id}"));
        Assert.Equal(JobState.Succeeded, finished.State);
        var run = Assert.Single((await Read<PagedDto<RunDto>>(await admin.GetAsync($"/api/admin/runs?policyId={policy.Id}"))).Items);
        var snapshotId = Assert.Single(run.Items).SnapshotId;

        var snapshots = await runtime.Engine.ListSnapshotsAsync(repository, [BackupTags.Policy(policy.Id.ToString())], CancellationToken.None);
        Assert.Contains(snapshots, s => s.Id == snapshotId);
        Assert.Equal(LedgerState.Reported, ledger.GetState(job.Id.ToString()));

        // Heartbeat runs on its own loop in production; drive it explicitly to observe its effect on the server.
        await loop.HeartbeatAsync(CancellationToken.None);
        var status = await Read<AgentDto>(await admin.GetAsync($"/api/admin/agents/{agent.Id}"));
        Assert.True(status.Online);
        Assert.NotNull(status.LastBackupAt);

        // Repository check through the same channel.
        var check = await Read<JobDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agent.Id}/jobs",
            new RunSystemJobRequest(JobType.RepositoryCheck), DupliJson.Options));
        await loop.RunOnceAsync(CancellationToken.None);
        Assert.Equal(JobState.Succeeded, (await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{check.Id}"))).State);

        // Restore test: the sampled file is restored, verified and reported per item; nothing is left behind.
        var restoreTest = await Read<JobDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agent.Id}/jobs",
            new RunSystemJobRequest(JobType.RestoreTest), DupliJson.Options));
        await loop.RunOnceAsync(CancellationToken.None);
        var tested = await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{restoreTest.Id}"));
        Assert.Equal(JobState.Succeeded, tested.State);
        var verified = Assert.Single(tested.Items);
        Assert.EndsWith("invoice.txt", verified.Item);
        Assert.Equal(snapshotId, verified.SnapshotId);
        Assert.Equal("INV-001".Length, verified.BytesProcessed);
        Assert.False(Directory.Exists(Path.Combine(paths.Tmp, "restore-test", restoreTest.Id.ToString())));

        // Restart: reported as succeeded first, then the process would exit.
        var restart = await Read<JobDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agent.Id}/jobs",
            new RunSystemJobRequest(JobType.RestartAgent), DupliJson.Options));
        await loop.RunOnceAsync(CancellationToken.None);
        Assert.Equal(JobState.Succeeded, (await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{restart.Id}"))).State);
        Assert.Equal(1, _restarter.Restarts);

        // Crash mid-job: the job is Running locally when the process dies.
        var crashed = await Read<JobDto>(await admin.PostAsync($"/api/admin/policies/{policy.Id}/run", null));
        var client = CreateClient(config, secrets);
        var delivered = Assert.Single(await client.GetJobsAsync(CancellationToken.None));
        Assert.True(ledger.TryBegin(delivered.JobId, delivered.Type, DateTimeOffset.UtcNow));
        ledger.MarkRunning(delivered.JobId, DateTimeOffset.UtcNow);
        await client.StartedAsync(delivered.JobId, DateTimeOffset.UtcNow, CancellationToken.None);

        // Restarted agent: reports Interrupted and does not execute the job again.
        var (restarted, _, _) = CreateAgent(paths, config, secrets);
        await restarted.RunOnceAsync(CancellationToken.None);

        var interrupted = await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{crashed.Id}"));
        Assert.Equal(JobState.Failed, interrupted.State);
        Assert.StartsWith("Interrupted", interrupted.Error);
        Assert.Single(await runtime.Engine.ListSnapshotsAsync(repository, [BackupTags.Policy(policy.Id.ToString())], CancellationToken.None));
    }

    [SkippableFact]
    public async Task Agent_stages_the_release_desired_by_the_server_and_reports_a_rollback()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake agent package is a shell script");

        var admin = _server.CreateClient();
        admin.DefaultRequestHeaders.Add(AuthConstants.AdminKeyHeader, AdminKey);
        var (agentId, paths, secrets, config) = await EnrollAgentAsync(admin, "vm-update");

        // A "new agent build" that only answers `version`; published from a local file (AllowInsecureSources).
        const string newVersion = "9.9.9";
        var package = Path.Combine(_root, "dupli-agent_9.9.9");
        await File.WriteAllTextAsync(package, $"#!/bin/sh\necho {newVersion}\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(package, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var sha = VersionFiles.Sha256Of(package);
        await Read<ReleaseDto>(await admin.PostAsJsonAsync("/api/admin/releases/agent", new CreateAgentReleaseRequest(
            newVersion, ResticPlatform.Current, "stable", new Uri(package).AbsoluteUri, sha), DupliJson.Options));

        var files = new VersionFiles(paths);
        var (loop, _, _) = CreateAgent(paths, config, secrets, withUpdates: true);
        // The desired version comes from the heartbeat response; RunOnceAsync applies it once idle.
        await loop.HeartbeatAsync(CancellationToken.None);
        await loop.RunOnceAsync(CancellationToken.None);

        // Downloaded through the server mirror, verified, staged; the process hands over to the Launcher.
        Assert.Equal(1, _restarter.UpdateExits);
        var pending = files.ReadPending()!;
        Assert.Equal(newVersion, pending.Version);
        Assert.Equal(sha, pending.Sha256);
        Assert.Equal(sha, VersionFiles.Sha256Of(pending.ExePath));

        var status = await Read<AgentDto>(await admin.GetAsync($"/api/admin/agents/{agentId}"));
        Assert.Equal(newVersion, status.DesiredAgentVersion);
        Assert.True(status.LauncherManaged);
        Assert.Equal(ResticPlatform.Current, status.Platform);

        // The Launcher rolled 9.9.9 back: the agent reports it and does not try again.
        files.DeletePending();
        files.WriteUpdateState(new UpdateStateFile
        {
            Last = new UpdateStatusDto { Version = newVersion, Outcome = UpdateOutcome.RolledBack, Error = "exited with code 1 during probation", At = DateTimeOffset.UtcNow },
            FailedVersions = [newVersion],
        });
        var (restarted, _, _) = CreateAgent(paths, config, secrets, withUpdates: true);
        await restarted.HeartbeatAsync(CancellationToken.None);
        await restarted.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, _restarter.UpdateExits);
        Assert.Null(files.ReadPending());
        status = await Read<AgentDto>(await admin.GetAsync($"/api/admin/agents/{agentId}"));
        Assert.Equal("RolledBack", status.LastUpdateOutcome?.ToString());
        Assert.Equal(newVersion, status.LastUpdateVersion);
        Assert.Contains("probation", status.LastUpdateError);
    }

    /// <summary>Operator creates storage target + agent + token (and the host's restic release); the agent enrolls.</summary>
    [Fact]
    public async Task Operator_browses_snapshots_from_the_server_and_restores_on_the_agent()
    {
        var admin = _server.CreateClient();
        admin.DefaultRequestHeaders.Add(AuthConstants.AdminKeyHeader, AdminKey);
        var (agentId, paths, secrets, config) = await EnrollAgentAsync(admin, "vm-restore");

        var data = Directory.CreateDirectory(Path.Combine(_root, "restore-data")).FullName;
        Directory.CreateDirectory(Path.Combine(data, "sub"));
        await File.WriteAllTextAsync(Path.Combine(data, "a.txt"), "top");
        await File.WriteAllTextAsync(Path.Combine(data, "sub", "b.txt"), "nested");
        var policy = await Read<PolicyDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agentId}/policies", new PolicyRequest
        {
            Name = "files", Cron = "0 2 * * *",
            Sources = [new PolicyDirectorySourceDto { SourceId = "data", Paths = [data] }],
        }, DupliJson.Options));
        var (loop, _, _) = CreateAgent(paths, config, secrets);
        await Read<JobDto>(await admin.PostAsync($"/api/admin/policies/{policy.Id}/run", null));
        await loop.RunOnceAsync(CancellationToken.None);

        // The server reads the repository itself (restic from its mirror, escrowed credentials).
        var snapshot = Assert.Single(await Read<List<SnapshotDto>>(await admin.GetAsync($"/api/admin/agents/{agentId}/snapshots")));
        Assert.Equal((policy.Id, "files", "data", "dir"), (snapshot.PolicyId!.Value, snapshot.PolicyName, snapshot.SourceId, snapshot.Type));
        var root = Assert.Single(snapshot.Paths);

        var tree = await Read<List<SnapshotNodeDto>>(await admin.GetAsync(
            $"/api/admin/agents/{agentId}/snapshots/{snapshot.ShortId}/tree?path={Uri.EscapeDataString(root)}"));
        Assert.Equal(new[] { "sub", "a.txt" }, tree.Select(n => n.Name).ToArray());

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await admin.GetAsync(
            $"/api/admin/agents/{agentId}/snapshots/{snapshot.ShortId}/tree?path={Uri.EscapeDataString(root + "/../x")}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await admin.PostAsJsonAsync($"/api/admin/agents/{agentId}/restores",
            new CreateRestoreRequest { SnapshotId = "deadbeef" }, DupliJson.Options)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/admin/agents/{agentId}/restores",
            new CreateRestoreRequest { SnapshotId = snapshot.Id, NewDatabase = "copy" }, DupliJson.Options)).StatusCode);

        // Restore only the sub directory into a new directory: executed by the agent.
        var target = Path.Combine(_root, "restored");
        var restore = await Read<JobDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agentId}/restores",
            new CreateRestoreRequest { SnapshotId = snapshot.Id, Includes = [root + "/sub"], TargetDirectory = target },
            DupliJson.Options));
        Assert.Equal(JobType.Restore, restore.Type);
        await loop.RunOnceAsync(CancellationToken.None);

        var done = await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{restore.Id}"));
        Assert.Equal(JobState.Succeeded, done.State);
        Assert.Equal(target, Assert.Single(done.Items).Location);
        var restoredRoot = Path.Combine(target, root.TrimStart('/'));
        Assert.Equal("nested", await File.ReadAllTextAsync(Path.Combine(restoredRoot, "sub", "b.txt")));
        Assert.False(File.Exists(Path.Combine(restoredRoot, "a.txt")));

        // Never over existing data: a non-empty target and a backed-up path are both refused by the agent.
        foreach (var (refused, reason) in new[] { (target, "not empty"), (data, "coincides with") })
        {
            var job = await Read<JobDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agentId}/restores",
                new CreateRestoreRequest { SnapshotId = snapshot.Id, TargetDirectory = refused }, DupliJson.Options));
            await loop.RunOnceAsync(CancellationToken.None);
            var failed = await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{job.Id}"));
            Assert.Equal(JobState.Failed, failed.State);
            Assert.Contains(reason, failed.Error);
        }
        Assert.Equal("top", await File.ReadAllTextAsync(Path.Combine(data, "a.txt")));
    }

    /// <summary>
    /// Disaster recovery: agent A backs up and is then archived (its VM is gone); the Owner restores A's snapshot
    /// onto agent B, which opens A's repository with the key and location it is handed for that one job and writes
    /// the files into its own directory. B's own (never used) repository is not touched.
    /// </summary>
    [Fact]
    public async Task Owner_restores_the_snapshot_of_an_archived_agent_onto_another_agent()
    {
        var admin = _server.CreateClient();
        admin.DefaultRequestHeaders.Add(AuthConstants.AdminKeyHeader, AdminKey);
        var (sourceId, sourcePaths, sourceSecrets, sourceConfig) = await EnrollAgentAsync(admin, "vm-dr-src");
        var (targetId, targetPaths, targetSecrets, targetConfig) = await EnrollAgentAsync(admin, "vm-dr-dst");

        var data = Directory.CreateDirectory(Path.Combine(_root, "dr-data")).FullName;
        Directory.CreateDirectory(Path.Combine(data, "sub"));
        await File.WriteAllTextAsync(Path.Combine(data, "a.txt"), "top");
        await File.WriteAllTextAsync(Path.Combine(data, "sub", "b.txt"), "nested");
        var policy = await Read<PolicyDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{sourceId}/policies", new PolicyRequest
        {
            Name = "files", Cron = "0 2 * * *",
            Sources = [new PolicyDirectorySourceDto { SourceId = "data", Paths = [data] }],
        }, DupliJson.Options));
        var (sourceLoop, _, _) = CreateAgent(sourcePaths, sourceConfig, sourceSecrets);
        await Read<JobDto>(await admin.PostAsync($"/api/admin/policies/{policy.Id}/run", null));
        await sourceLoop.RunOnceAsync(CancellationToken.None);

        // The target reports what it can do with its heartbeat; the source's VM "dies" and the agent is archived.
        var (targetLoop, _, _) = CreateAgent(targetPaths, targetConfig, targetSecrets);
        await targetLoop.HeartbeatAsync(CancellationToken.None);
        Assert.Contains(AgentCapabilities.RestoreLocation, (await Read<AgentDto>(await admin.GetAsync($"/api/admin/agents/{targetId}"))).Capabilities);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await admin.PostAsync($"/api/admin/agents/{sourceId}/archive", null)).StatusCode);

        // Still browsable by the server; restorable only elsewhere.
        var snapshot = Assert.Single(await Read<List<SnapshotDto>>(await admin.GetAsync($"/api/admin/agents/{sourceId}/snapshots")));
        var root = Assert.Single(snapshot.Paths);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/admin/agents/{sourceId}/restores",
            new CreateRestoreRequest { SnapshotId = snapshot.Id }, DupliJson.Options)).StatusCode);

        var target = Path.Combine(_root, "dr-restored");
        var restore = await Read<JobDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{sourceId}/restores",
            new CreateRestoreRequest { SnapshotId = snapshot.Id, Includes = [root + "/sub"], TargetDirectory = target, TargetAgentId = targetId },
            DupliJson.Options));
        Assert.Equal(targetId, restore.AgentId);
        Assert.Equal(sourceId, restore.SourceAgentId);
        await targetLoop.RunOnceAsync(CancellationToken.None);

        var done = await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{restore.Id}"));
        Assert.True(done.State == JobState.Succeeded, done.Error);
        Assert.Equal(target, Assert.Single(done.Items).Location);
        var restoredRoot = Path.Combine(target, root.TrimStart('/'));
        Assert.Equal("nested", await File.ReadAllTextAsync(Path.Combine(restoredRoot, "sub", "b.txt")));
        Assert.False(File.Exists(Path.Combine(restoredRoot, "a.txt")));

        // The source's key and location were used for that job only: nothing was stored on the target.
        Assert.Equal([SecretNames.AgentSecret], targetSecrets.Names());
    }

    /// <summary>
    /// A secret rotation with a wrong key is rejected (400, a real read-only restic listing against RustFS per
    /// agent using it) and saves nothing; the right key is accepted; switching the agent to another secret is
    /// verified the same way (422); the very next job already gets the current key from
    /// <c>JobCredentialsService</c> (no heartbeat-driven fetch, no local secret store write) and succeeds.
    /// Note: RustFS in this harness has a single access key, so "the new key" is the same value as the old one;
    /// what this proves is the protocol end to end and that a job started after the rotation re-reads the
    /// current secrets (JobExecutor no longer captures a fixed RepositoryTarget at process startup).
    /// </summary>
    [Fact]
    public async Task Owner_rotates_the_agents_S3_secret_and_the_next_backup_succeeds_with_no_local_write()
    {
        var admin = _server.CreateClient();
        admin.DefaultRequestHeaders.Add(AuthConstants.AdminKeyHeader, AdminKey);
        var (agentId, paths, secrets, config) = await EnrollAgentAsync(admin, "vm-rotate");

        var data = Directory.CreateDirectory(Path.Combine(_root, "rotate-data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "a.txt"), "hello");
        var policy = await Read<PolicyDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agentId}/policies", new PolicyRequest
        {
            Name = "rotate", Cron = "0 2 * * *",
            Sources = [new PolicyDirectorySourceDto { SourceId = "data", Paths = [data] }],
        }, DupliJson.Options));

        // Verification lists an existing repository: back up once first, with the original key.
        var (loop, _, _) = CreateAgent(paths, config, secrets);
        var firstJob = await Read<JobDto>(await admin.PostAsync($"/api/admin/policies/{policy.Id}/run", null));
        await loop.RunOnceAsync(CancellationToken.None);
        Assert.Equal(JobState.Succeeded, (await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{firstJob.Id}"))).State);

        var s3Secret = Assert.Single(await Read<List<SecretDto>>(await admin.GetAsync("/api/admin/secrets")));
        var rejected = await admin.PutAsJsonAsync($"/api/admin/secrets/{s3Secret.Id}",
            new UpdateSecretRequest { Name = s3Secret.Name, Value = "wrong-secret" }, DupliJson.Options);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("vm-rotate", await rejected.Content.ReadAsStringAsync());

        var accepted = await admin.PutAsJsonAsync($"/api/admin/secrets/{s3Secret.Id}",
            new UpdateSecretRequest { Name = s3Secret.Name, Value = S3SecretKey }, DupliJson.Options);
        Assert.Equal(System.Net.HttpStatusCode.OK, accepted.StatusCode);

        var wrongSecret = await CreateSecretAsync(admin, "wrong S3", SecretType.S3, S3AccessKey, "wrong-secret");
        var switchRejected = await admin.PutAsJsonAsync($"/api/admin/agents/{agentId}/storage-credentials",
            new UpdateAgentStorageCredentialsRequest { S3SecretId = wrongSecret.Id }, DupliJson.Options);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, switchRejected.StatusCode);
        Assert.Equal(s3Secret.Id, (await Read<AgentDto>(await admin.GetAsync($"/api/admin/agents/{agentId}"))).S3SecretId);

        var goodSecret = await CreateSecretAsync(admin, "good S3", SecretType.S3, S3AccessKey, S3SecretKey);
        var switched = await admin.PutAsJsonAsync($"/api/admin/agents/{agentId}/storage-credentials",
            new UpdateAgentStorageCredentialsRequest { S3SecretId = goodSecret.Id }, DupliJson.Options);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, switched.StatusCode);
        Assert.Equal(goodSecret.Id, (await Read<AgentDto>(await admin.GetAsync($"/api/admin/agents/{agentId}"))).S3SecretId);

        // No heartbeat-driven fetch any more: the very next job's credentials already carry the new key.
        var job = await Read<JobDto>(await admin.PostAsync($"/api/admin/policies/{policy.Id}/run", null));
        await loop.RunOnceAsync(CancellationToken.None);
        var finished = await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{job.Id}"));
        Assert.Equal(JobState.Succeeded, finished.State);

        // Never written locally, whichever key was actually used.
        Assert.Equal([SecretNames.AgentSecret], secrets.Names());
    }

    /// <summary>
    /// PostgreSQL password chosen from the vault (<c>PgConnectionRequest.PasswordSecretId</c>, escrowed server-side)
    /// instead of <c>dupli-agent secret set</c>: the agent fetches it with the job's credentials and never
    /// writes it to its local secret store.
    /// </summary>
    [SkippableFact]
    public async Task Backup_of_a_postgres_source_uses_the_password_set_through_the_admin_api()
    {
        Skip.If(PgBin is null, "pg_dump not available");

        var admin = _server.CreateClient();
        admin.DefaultRequestHeaders.Add(AuthConstants.AdminKeyHeader, AdminKey);
        var (agentId, paths, secrets, config) = await EnrollAgentAsync(admin, "vm-pg");

        await using var pg = new PostgreSqlBuilder("postgres:18-alpine").WithPassword("s3kr3t-pg").Build();
        await pg.StartAsync();
        var cs = new Npgsql.NpgsqlConnectionStringBuilder(pg.GetConnectionString());

        var pgSecret = await CreateSecretAsync(admin, "pg-it password", SecretType.Postgres, null, "s3kr3t-pg");
        var connection = await Read<PgConnectionDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agentId}/connections", new PgConnectionRequest
        {
            Name = "pg-it",
            Host = cs.Host!,
            Port = cs.Port,
            Username = cs.Username!,
            BinDirectory = PgBin,
            PasswordSecretId = pgSecret.Id,
        }, DupliJson.Options));
        Assert.Equal(pgSecret.Id, connection.PasswordSecretId);

        var policy = await Read<PolicyDto>(await admin.PostAsJsonAsync($"/api/admin/agents/{agentId}/policies", new PolicyRequest
        {
            Name = "pg-nightly", Cron = "0 2 * * *",
            Sources = [new PolicyPostgresSourceDto { SourceId = "pg", ConnectionId = connection.Id }],
        }, DupliJson.Options));

        var (loop, _, _) = CreateAgent(paths, config, secrets);
        var job = await Read<JobDto>(await admin.PostAsync($"/api/admin/policies/{policy.Id}/run", null));
        await loop.RunOnceAsync(CancellationToken.None);

        var finished = await Read<JobDto>(await admin.GetAsync($"/api/admin/jobs/{job.Id}"));
        Assert.Equal(JobState.Succeeded, finished.State);
        Assert.Contains(finished.Items, i => i.SourceId == "pg");

        // The password never touches the agent's local secret store: fetched per job, released at the end.
        Assert.Equal([SecretNames.AgentSecret], secrets.Names());
    }

    private async Task<(Guid AgentId, AgentPaths Paths, MemorySecretStore Secrets, AgentConfig Config)> EnrollAgentAsync(HttpClient admin, string name)
    {
        var storage = await Read<StorageTargetDto>(await admin.PostAsJsonAsync("/api/admin/storage-targets",
            new CreateStorageTargetRequest("rustfs-" + name, S3Endpoint, "backups", "us-east-1"), DupliJson.Options));
        var s3Secret = await CreateSecretAsync(admin, "S3 " + name, SecretType.S3, S3AccessKey, S3SecretKey);
        var agent = await Read<AgentDto>(await admin.PostAsJsonAsync("/api/admin/agents", new CreateAgentRequest
        {
            Name = name, StorageTargetId = storage.Id, StoragePrefix = "agents/" + name,
            S3SecretId = s3Secret.Id, RepositoryPassword = RepositoryPassword,
        }, DupliJson.Options));
        var token = await Read<EnrollmentTokenDto>(await admin.PostAsync($"/api/admin/agents/{agent.Id}/enrollment-tokens", null));

        var (asset, assetSha) = ResticAssets[RuntimeInformation.RuntimeIdentifier];
        var release = await admin.PostAsJsonAsync("/api/admin/releases/restic", new CreateReleaseRequest(
            ResticVersion, ResticPlatform.Current, $"https://github.com/restic/restic/releases/download/v{ResticVersion}/{asset}", assetSha),
            DupliJson.Options);
        Assert.True(release.IsSuccessStatusCode || release.StatusCode == System.Net.HttpStatusCode.Conflict, await release.Content.ReadAsStringAsync());

        var paths = new AgentPaths(Path.Combine(_root, name));
        var secrets = new MemorySecretStore();
        var enrolled = await AgentEnrollment.EnrollAsync("http://localhost", token.Token, paths, secrets,
            _server.CreateClient(), NullLogger.Instance, CancellationToken.None);
        return (agent.Id, paths, secrets, enrolled with { ResticManifest = LocalResticManifest() });
    }

    private readonly CountingRestarter _restarter = new();

    private (ServerAgentLoop Loop, AgentRuntime Runtime, JobLedger Ledger) CreateAgent(
        AgentPaths paths, AgentConfig config, ISecretStore secrets, bool withUpdates = false)
    {
        var runtime = AgentRuntimeFactory.Build(paths, config, _loggers, TimeProvider.System, secrets);
        var ledger = new JobLedger(paths.LedgerFile);
        var executor = new JobExecutor(runtime, ledger, TimeProvider.System, _loggers.CreateLogger<JobExecutor>());
        var updates = withUpdates ? CreateUpdates(paths, runtime) : null;
        var loop = new ServerAgentLoop(CreateClient(config, secrets), ledger, executor, config, paths, TimeProvider.System,
            _restarter, _loggers.CreateLogger<ServerAgentLoop>(), updates);
        return (loop, runtime, ledger);
    }

    /// <summary>Same wiring as the agent host, with the agent HTTP pointing at the in-process server.</summary>
    private AgentUpdates CreateUpdates(AgentPaths paths, AgentRuntime runtime)
    {
        var files = new VersionFiles(paths);
        var agentUpdater = new AgentUpdater(files, paths, _server.CreateClient(), runtime.Processes,
            new AuthenticodeVerifier(new UpdateConfig()), TimeProvider.System, _loggers.CreateLogger<AgentUpdater>())
        {
            LauncherManagedOverride = true,
        };
        var resticUpdater = new ResticUpdater(runtime.Restic, runtime.ResticTools, paths, TimeProvider.System, _loggers);
        return new AgentUpdates(agentUpdater, resticUpdater, runtime.Restic, files,
            new LauncherHealthReporter(files, TimeProvider.System, _loggers.CreateLogger<LauncherHealthReporter>()));
    }

    /// <summary>
    /// Builds the <see cref="RepositoryTarget"/> a job would get from the server for verification purposes,
    /// exactly the way <see cref="Dupli.Agent.Server.JobExecutor"/> does per job: <c>RepositoryConfig.Resolve</c>
    /// fed by a <see cref="JobCredentials"/> built from the known test secrets (never persisted by the agent).
    /// </summary>
    private static RepositoryTarget RepositoryFor(AgentConfig config, string repositoryPassword) =>
        config.Repository.Resolve(new JobCredentials(new JobCredentialsResponse
        {
            Repository = new JobRepositoryCredentialsDto { Password = repositoryPassword, AccessKeyId = S3AccessKey, SecretAccessKey = S3SecretKey },
        }), null);

    private ServerClient CreateClient(AgentConfig config, ISecretStore secrets) =>
        new(_server.CreateClient(), config.Server!, secrets, TimeProvider.System, _loggers.CreateLogger<ServerClient>());

    private static ToolManifestDto LocalResticManifest()
    {
        var (asset, sha) = ResticAssets[RuntimeInformation.RuntimeIdentifier];
        return new ToolManifestDto
        {
            Version = ResticVersion,
            DownloadUrl = $"https://github.com/restic/restic/releases/download/v{ResticVersion}/{asset}",
            Sha256 = sha,
        };
    }

    private static async Task<SecretDto> CreateSecretAsync(HttpClient admin, string name, SecretType type, string? accessKeyId, string value) =>
        await Read<SecretDto>(await admin.PostAsJsonAsync("/api/admin/secrets",
            new CreateSecretRequest { Name = name, Type = type, AccessKeyId = accessKeyId, Value = value }, DupliJson.Options));

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(DupliJson.Options))!;
    }

    private sealed class ServerFactory(string connectionString, string dataDir) : WebApplicationFactory<DupliServerOptions>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Dupli", connectionString);
            builder.UseSetting("Dupli:RunBackgroundServices", "false");
            builder.UseSetting("DataProtection:FileSystem:Path", Path.Combine(dataDir, "keys"));
            builder.UseSetting("Dupli:ToolMirrorPath", Path.Combine(dataDir, "tools"));
            builder.UseSetting("Dupli:Admin:ApiKey", AdminKey);
            builder.UseSetting("Dupli:RateLimiting:PermitLimit", "100000");
            builder.UseSetting("Dupli:Releases:AllowInsecureSources", "true");
        }
    }

    private sealed class CountingRestarter : IAgentRestarter
    {
        public int Restarts { get; private set; }
        public int UpdateExits { get; private set; }

        public void Restart() => Restarts++;

        public void ExitForUpdate() => UpdateExits++;
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        private readonly ConcurrentDictionary<string, string> _values = new();

        public string? Get(string name) => _values.TryGetValue(name, out var v) ? v : null;

        public void Set(string name, string value) => _values[name] = value;

        public IReadOnlyList<string> Names() => _values.Keys.Order().ToList();
    }
}
