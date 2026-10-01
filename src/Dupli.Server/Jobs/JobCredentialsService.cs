using System.Text.Json;
using Dupli.Contracts;
using Dupli.Contracts.Jobs;
using Dupli.Contracts.Policies;
using Dupli.Server.Api;
using Dupli.Server.Domain.Jobs;
using Dupli.Server.Domain.Secrets;
using Dupli.Server.Infrastructure.Database;
using Dupli.Server.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Dupli.Server.Jobs;

/// <summary>
/// Builds the just-in-time credentials for one Running job (<c>POST api/agents/jobs/{jobId}/credentials</c>):
/// the repository (the agent's password plus the S3 secret of the vault it points at) plus only the PostgreSQL
/// passwords that job's sources actually reference, scoped by job type. A restore that names another agent as its
/// source gets that agent's repository instead, with its <c>Location</c>. Never logs a value, only the secret ids issued.
/// </summary>
public sealed class JobCredentialsService(
    DupliDbContext db,
    SecretProtector protector,
    ILogger<JobCredentialsService> logger)
{
    public async Task<JobCredentialsResponse> GetAsync(Guid agentId, Guid jobId, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct) ?? throw ApiException.NotFound("Job");
        if (job.AgentId != agentId)
            throw ApiException.Forbidden("Agents can only fetch credentials for their own jobs");
        if (job.State != JobState.Running)
            throw ApiException.Conflict($"Job {jobId} is {job.State}, not Running");

        var payload = JsonSerializer.Deserialize<JobPayloadDto>(job.Payload, DupliJson.Options)
            ?? throw new InvalidOperationException($"Job {job.Id} has an empty payload");
        var secretIds = SecretIdsFor(payload);

        // A cross-agent restore reads the repository of another agent (the source), with the source's own keys and
        // location; everything else about the job (ownership above, PostgreSQL passwords below) stays the caller's.
        var repositoryAgentId = payload is RestoreJobPayload { SourceAgentId: { } source } && source != agentId ? source : agentId;
        var crossAgent = repositoryAgentId != agentId;

        var repositoryAgent = await db.Agents.AsNoTracking().Include(a => a.S3Secret).Include(a => a.StorageTarget)
            .SingleOrDefaultAsync(a => a.Id == repositoryAgentId, ct)
            ?? throw (crossAgent ? ApiException.Conflict($"Source agent {repositoryAgentId} of restore job {jobId} no longer exists") : ApiException.NotFound("Agent"));
        var s3Secret = repositoryAgent.S3Secret!;
        var repository = new JobRepositoryCredentialsDto
        {
            Password = protector.Unprotect(repositoryAgent.RepositoryPasswordProtected),
            AccessKeyId = s3Secret.AccessKeyId!,
            SecretAccessKey = protector.Unprotect(s3Secret.ValueProtected),
            Location = crossAgent
                ? new RepositoryLocationDto
                {
                    Endpoint = repositoryAgent.StorageTarget!.Endpoint,
                    Bucket = repositoryAgent.StorageTarget.Bucket,
                    Prefix = repositoryAgent.StoragePrefix,
                    Region = repositoryAgent.StorageTarget.Region,
                }
                : null,
        };

        var postgres = new Dictionary<string, string>();
        if (secretIds.Count > 0)
        {
            var rows = await db.Secrets.AsNoTracking()
                .Where(s => s.Type == SecretType.Postgres && secretIds.Contains(s.Id))
                .ToListAsync(ct);
            // A secret that no longer exists is simply omitted: only that source fails, like today.
            foreach (var row in rows)
                postgres[row.Id.ToString()] = protector.Unprotect(row.ValueProtected);
        }

        if (crossAgent)
            logger.LogWarning("Issued credentials for cross-agent restore job {JobId}: repository of source agent {SourceAgentId} ({SourceName}) " +
                              "(S3 secret {S3SecretId}) to target agent {AgentId} + postgres secrets [{Ids}]",
                jobId, repositoryAgentId, repositoryAgent.Name, s3Secret.Id, agentId, string.Join(", ", postgres.Keys));
        else
            logger.LogInformation("Issued credentials for job {JobId} (agent {AgentId}): repository (S3 secret {S3SecretId}) + postgres secrets [{Ids}]",
                jobId, agentId, s3Secret.Id, string.Join(", ", postgres.Keys));

        return new JobCredentialsResponse { Repository = repository, Postgres = postgres };
    }

    /// <summary>Which PostgreSQL vault secrets a job type needs (the sources' <c>PasswordSecret</c> is the secret id).
    /// Backup/restore only; retention, repository check and restore test never touch a live PostgreSQL connection,
    /// only the repository. A source without a password carries an empty id and is skipped.</summary>
    private static IReadOnlyList<Guid> SecretIdsFor(JobPayloadDto payload) => payload switch
    {
        BackupJobPayload backup => ParseIds(backup.Policy.Sources.OfType<PostgresSourceDto>().Select(s => s.PasswordSecret)),
        RestoreJobPayload { Postgres: { } pg } => ParseIds([pg.Source.PasswordSecret]),
        RestoreJobPayload => [],
        RetentionJobPayload or RepositoryCheckJobPayload or RestoreTestJobPayload => [],
        RestartAgentJobPayload => throw ApiException.BadRequest("RestartAgent jobs need no credentials"),
        _ => [],
    };

    private static List<Guid> ParseIds(IEnumerable<string> values) =>
        values.Select(v => Guid.TryParse(v, out var id) ? id : (Guid?)null).OfType<Guid>().Distinct().ToList();
}
