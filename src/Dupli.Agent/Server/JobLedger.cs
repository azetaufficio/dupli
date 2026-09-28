using System.Text.Json;
using Dapper;
using Dupli.Contracts;
using Dupli.Contracts.Jobs;
using Dupli.Contracts.Policies;
using Microsoft.Data.Sqlite;

namespace Dupli.Agent.Server;

public enum LedgerState
{
    Received,
    Running,

    /// <summary>Result stored locally, not yet acknowledged by the server (outbox).</summary>
    Finished,
    Reported,
}

public sealed record PendingReport(string JobId, JobResultDto Result);

/// <summary>
/// Local SQLite ledger (<c>config\agent.db</c>): idempotency (a job id is executed at most once),
/// outbox for results the server has not acknowledged yet, crash recovery, and the last policy
/// specs received (so a CLI restore can still refuse to overwrite source paths).
/// </summary>
public sealed class JobLedger
{
    private readonly string _connectionString;

    public JobLedger(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        using var connection = Open();
        connection.Execute("""
            CREATE TABLE IF NOT EXISTS job (
                job_id       TEXT PRIMARY KEY,
                type         TEXT NOT NULL,
                state        TEXT NOT NULL,
                received_at  TEXT NOT NULL,
                started_at   TEXT NULL,
                finished_at  TEXT NULL,
                outcome      TEXT NULL,
                result       TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS policy (
                policy_id    TEXT PRIMARY KEY,
                spec         TEXT NOT NULL,
                updated_at   TEXT NOT NULL
            );
            """);
    }

    /// <summary>True when the job has never been started here and may run now.</summary>
    public bool TryBegin(string jobId, JobType type, DateTimeOffset now)
    {
        using var connection = Open();
        connection.Execute(
            "INSERT OR IGNORE INTO job (job_id, type, state, received_at) VALUES (@id, @type, @state, @now)",
            new { id = jobId, type = type.ToString(), state = nameof(LedgerState.Received), now = now.ToString("O") });
        return connection.ExecuteScalar<string?>("SELECT state FROM job WHERE job_id = @id", new { id = jobId })
            is nameof(LedgerState.Received);
    }

    public void MarkRunning(string jobId, DateTimeOffset now)
    {
        using var connection = Open();
        connection.Execute(
            "UPDATE job SET state = @state, started_at = @now WHERE job_id = @id",
            new { id = jobId, state = nameof(LedgerState.Running), now = now.ToString("O") });
    }

    public void MarkFinished(string jobId, JobResultDto result)
    {
        using var connection = Open();
        connection.Execute(
            "UPDATE job SET state = @state, finished_at = @at, outcome = @outcome, result = @result WHERE job_id = @id",
            new
            {
                id = jobId,
                state = nameof(LedgerState.Finished),
                at = result.CompletedAt.ToString("O"),
                outcome = result.Outcome.ToString(),
                result = JsonSerializer.Serialize(result, DupliJson.Options),
            });
    }

    public void MarkReported(string jobId)
    {
        using var connection = Open();
        connection.Execute("UPDATE job SET state = @state WHERE job_id = @id",
            new { id = jobId, state = nameof(LedgerState.Reported) });
    }

    public LedgerState? GetState(string jobId)
    {
        using var connection = Open();
        var s = connection.ExecuteScalar<string?>("SELECT state FROM job WHERE job_id = @id", new { id = jobId });
        return s is not null ? Enum.Parse<LedgerState>(s) : null;
    }

    /// <summary>Jobs left Running by a previous process: the agent restarted mid-job.</summary>
    public IReadOnlyList<(string JobId, DateTimeOffset StartedAt)> Interrupted()
    {
        using var connection = Open();
        return connection.Query<(string JobId, string StartedAt)>(
                "SELECT job_id AS JobId, COALESCE(started_at, received_at) AS StartedAt FROM job WHERE state = @state",
                new { state = nameof(LedgerState.Running) })
            .Select(r => (r.JobId, DateTimeOffset.Parse(r.StartedAt)))
            .ToList();
    }

    public IReadOnlyList<PendingReport> PendingReports()
    {
        using var connection = Open();
        return connection.Query<(string JobId, string Result)>(
                "SELECT job_id, result FROM job WHERE state = @state ORDER BY finished_at",
                new { state = nameof(LedgerState.Finished) })
            .Select(r => new PendingReport(r.JobId, JsonSerializer.Deserialize<JobResultDto>(r.Result, DupliJson.Options)!))
            .ToList();
    }

    public IReadOnlyList<string> RunningJobIds()
    {
        using var connection = Open();
        return connection.Query<string>("SELECT job_id FROM job WHERE state = @state",
            new { state = nameof(LedgerState.Running) }).ToList();
    }

    public DateTimeOffset? LastSuccessfulBackupAt()
    {
        using var connection = Open();
        var s = connection.ExecuteScalar<string?>("""
            SELECT MAX(finished_at) FROM job
            WHERE type = 'Backup' AND outcome IN ('Succeeded', 'SucceededWithWarnings')
            """);
        return s is not null ? DateTimeOffset.Parse(s) : null;
    }

    public void SavePolicy(PolicySpecDto policy, DateTimeOffset now)
    {
        using var connection = Open();
        connection.Execute(
            "INSERT INTO policy (policy_id, spec, updated_at) VALUES (@id, @spec, @now) " +
            "ON CONFLICT (policy_id) DO UPDATE SET spec = excluded.spec, updated_at = excluded.updated_at",
            new { id = policy.PolicyId, spec = JsonSerializer.Serialize(policy, DupliJson.Options), now = now.ToString("O") });
    }

    public IReadOnlyList<PolicySpecDto> KnownPolicies()
    {
        using var connection = Open();
        return connection.Query<string>("SELECT spec FROM policy ORDER BY policy_id")
            .Select(s => JsonSerializer.Deserialize<PolicySpecDto>(s, DupliJson.Options)!)
            .ToList();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
