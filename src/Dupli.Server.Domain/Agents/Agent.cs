using Dupli.Server.Domain.Secrets;

namespace Dupli.Server.Domain.Agents;

public enum AgentStatus
{
    /// <summary>Created by an operator, waiting for an agent to enroll with a token.</summary>
    Pending,
    Active,
    Disabled,

    /// <summary>Retired: no job runs on it and it cannot enroll or poll, but its repository stays readable
    /// (snapshot browse, source of a cross-agent restore). Kept until an Owner deletes it.</summary>
    Archived,
}

/// <summary>One Host. Owns exactly one restic repository at <c>{StorageTarget}/{StoragePrefix}</c>.</summary>
public sealed class Agent
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public AgentStatus Status { get; set; } = AgentStatus.Pending;

    public string? Hostname { get; set; }
    public string? MachineId { get; set; }
    public string? OsVersion { get; set; }
    public string? Version { get; set; }
    public string? ResticVersion { get; set; }

    /// <summary>Optional features reported by the agent's last heartbeat (<c>AgentCapabilities</c>); empty for agents
    /// that predate the field.</summary>
    public List<string> Capabilities { get; set; } = [];
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public DateTimeOffset? LastBackupAt { get; set; }
    public long? FreeDiskSpace { get; set; }

    /// <summary>Release platform (<c>windows_amd64</c>, <c>linux_amd64</c>, <c>linux_arm64</c>).</summary>
    public string Platform { get; set; } = "windows_amd64";

    /// <summary>Update channel: <c>dev</c>, <c>beta</c> or <c>stable</c> (default).</summary>
    public string Channel { get; set; } = "stable";

    /// <summary>Forces a specific agent version regardless of channel. Downgrade allowed.</summary>
    public string? PinnedAgentVersion { get; set; }

    /// <summary>Forces a specific restic version regardless of the current release.</summary>
    public string? PinnedResticVersion { get; set; }

    /// <summary>True when the process is supervised by the Launcher, i.e. it can apply updates.</summary>
    public bool LauncherManaged { get; set; }

    /// <summary>Outcome (<c>UpdateOutcome</c> name) of the last agent update attempted by the Launcher.</summary>
    public string? LastUpdateOutcome { get; set; }
    public string? LastUpdateVersion { get; set; }
    public string? LastUpdateError { get; set; }
    public DateTimeOffset? LastUpdateAt { get; set; }

    /// <summary>Why the desired restic version could not be activated (null when active or not attempted).</summary>
    public string? ResticUpdateError { get; set; }

    /// <summary>SHA-256 (hex) of the high-entropy agent secret. The secret itself is never stored.</summary>
    public string? SecretHash { get; set; }
    public DateTimeOffset? SecretRotatedAt { get; set; }

    public Guid StorageTargetId { get; set; }
    public StorageTarget? StorageTarget { get; set; }
    public required string StoragePrefix { get; set; }

    /// <summary>The vault secret (type <see cref="SecretType.S3"/>) holding this agent's S3 key. Shared by any
    /// number of agents; rotating its value rotates all of them, and the agent picks it up with the next job's
    /// credentials.</summary>
    public Guid S3SecretId { get; set; }
    public Secret? S3Secret { get; set; }

    /// <summary>Data Protection payload (escrow). Per agent, never shared: it is the key of this agent's own repository.</summary>
    public required string RepositoryPasswordProtected { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? EnrolledAt { get; set; }

    public DateTimeOffset? LastRetentionScheduledFor { get; set; }
    public DateTimeOffset? LastCheckScheduledFor { get; set; }
    public DateTimeOffset? LastRestoreTestScheduledFor { get; set; }

    /// <summary>Since when <see cref="Version"/> stopped matching the version DesiredVersionResolver resolves.
    /// Null when aligned (or not yet compared).</summary>
    public DateTimeOffset? OutdatedSince { get; set; }

    public bool IsOnline(DateTimeOffset now, TimeSpan offlineAfter) =>
        Status == AgentStatus.Active && LastHeartbeatAt is { } hb && now - hb <= offlineAfter;
}

public sealed class EnrollmentToken
{
    public Guid Id { get; set; }
    public Guid AgentId { get; set; }

    /// <summary>SHA-256 (hex) of the token; the token is shown once to the operator.</summary>
    public required string TokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }

    public bool IsUsable(DateTimeOffset now) => UsedAt is null && now < ExpiresAt;
}

/// <summary>S3 endpoint + bucket shared by many agents; each agent writes under its own prefix with its own key.</summary>
public sealed class StorageTarget
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string Endpoint { get; set; }
    public required string Bucket { get; set; }
    public string? Region { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A reusable PostgreSQL connection on an agent, referenced by policy sources via <c>ConnectionId</c>.
/// The password itself never appears here: it is a vault <see cref="Secret"/> (type
/// <see cref="SecretType.Postgres"/>) referenced by <see cref="PasswordSecretId"/>, and delivered to the agent
/// per job (see <c>JobCredentialsService</c>).
/// </summary>
public sealed class PgConnection
{
    public Guid Id { get; set; }
    public Guid AgentId { get; set; }
    public required string Name { get; set; }
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5432;
    public required string Username { get; set; }

    /// <summary>Null when no password has been chosen yet: the source then fails at backup time, like a missing password.</summary>
    public Guid? PasswordSecretId { get; set; }
    public string? BinDirectory { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
