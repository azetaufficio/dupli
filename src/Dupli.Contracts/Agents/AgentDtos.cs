using Dupli.Contracts.Tools;

namespace Dupli.Contracts.Agents;

/// <summary>First contact of a freshly installed agent, authenticated by a single-use enrollment token.</summary>
public sealed record RegisterAgentRequest
{
    public required string EnrollmentToken { get; init; }

    /// <summary>Stable machine identifier (MachineGuid on Windows). Binds the agent to one machine.</summary>
    public required string MachineId { get; init; }

    public required string Hostname { get; init; }
    public required string OsVersion { get; init; }
    public required string AgentVersion { get; init; }

    /// <summary>restic release platform (<c>windows_amd64</c>, <c>linux_amd64</c>, <c>linux_arm64</c>). Windows when omitted.</summary>
    public string? Platform { get; init; }
}

/// <summary>
/// Everything an agent needs to operate, minus business secrets: the agent persists only
/// <see cref="AgentSecret"/> (its identity towards the server) and fetches repository/database
/// credentials just in time, per job, from <c>POST api/agents/jobs/{jobId}/credentials</c>.
/// </summary>
public sealed class RegisterAgentResponse
{
    public required string AgentId { get; init; }
    public required string AgentSecret { get; init; }
    public required RepositoryDto Repository { get; init; }
    public required ToolManifestDto ResticManifest { get; init; }
    public int PollIntervalSeconds { get; init; } = 30;

    public override string ToString() => $"RegisterAgentResponse({AgentId})";
}

/// <summary>S3 location of the agent's restic repository (one repository per VM).</summary>
public sealed record RepositoryDto
{
    public required string Endpoint { get; init; }
    public required string Bucket { get; init; }
    public required string Prefix { get; init; }
    public string? Region { get; init; }
}

public sealed class AgentTokenRequest
{
    public required string AgentId { get; init; }
    public required string AgentSecret { get; init; }

    public override string ToString() => $"AgentTokenRequest({AgentId})";
}

public sealed record AgentTokenResponse
{
    public required string AccessToken { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed class RotateSecretResponse
{
    public required string AgentSecret { get; init; }

    public override string ToString() => "RotateSecretResponse";
}

public sealed record HeartbeatRequest
{
    public required string Hostname { get; init; }
    public required string Version { get; init; }
    public string? ResticVersion { get; init; }
    public required string OsVersion { get; init; }
    public DateTimeOffset? LastBackupAt { get; init; }
    public IReadOnlyList<string> RunningJobs { get; init; } = [];
    public long? FreeDiskSpace { get; init; }

    /// <summary>Release platform (<c>windows_amd64</c>, <c>linux_amd64</c>, ...). Older agents omit it.</summary>
    public string? Platform { get; init; }

    /// <summary>True when the process was started by the Launcher, i.e. it can apply agent updates.</summary>
    public bool LauncherManaged { get; init; }

    /// <summary>Outcome of the last agent update attempted by the Launcher, if any.</summary>
    public UpdateStatusDto? LastUpdate { get; init; }

    /// <summary>Why the desired restic version could not be activated (null when it is active or not attempted).</summary>
    public string? ResticUpdateError { get; init; }

    /// <summary>Legacy field: an agent older than the just-in-time credentials feature reports here the S3
    /// version it last applied out of band. The server ignores it: S3 keys now live in the secret vault and
    /// every agent gets the live one with each job's <c>JobCredentialsResponse</c>. Kept so older agents still
    /// deserialize against this contract.</summary>
    public int? StorageCredentialsVersion { get; init; }

    /// <summary>Optional features this agent build supports (<see cref="AgentCapabilities"/>). Older agents omit
    /// it: the server then treats them as supporting none, which is what gates features that need the agent to cooperate.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];
}

/// <summary>Feature flags an agent reports in its heartbeat. A flag, rather than a version comparison, because the
/// agent is the only one that knows what it can do (dev builds, pins and downgrades included).</summary>
public static class AgentCapabilities
{
    /// <summary>A restore job may carry <c>JobRepositoryCredentialsDto.Location</c> and the agent then restores from that
    /// repository instead of its own (cross-agent restore).</summary>
    public const string RestoreLocation = "restore.location";

    /// <summary>What this build supports.</summary>
    public static readonly IReadOnlyList<string> Supported = [RestoreLocation];
}

public sealed record HeartbeatResponse
{
    public required DateTimeOffset ServerTime { get; init; }
    public int PollIntervalSeconds { get; init; } = 30;

    /// <summary>Agent release the server wants this agent to run. Null: no release registered for its channel/platform.</summary>
    public ToolManifestDto? DesiredAgent { get; init; }

    /// <summary>restic release the server wants this agent to use.</summary>
    public ToolManifestDto? DesiredRestic { get; init; }

    /// <summary>Legacy field, constant: S3 credentials are no longer versioned (see
    /// <see cref="HeartbeatRequest.StorageCredentialsVersion"/>). Kept so older agents still deserialize it.</summary>
    public int StorageCredentialsVersion { get; init; } = 1;
}

public enum UpdateOutcome
{
    Succeeded,

    /// <summary>The new version crashed or never became healthy: the Launcher went back to the previous one.</summary>
    RolledBack,
}

public sealed record UpdateStatusDto
{
    public required string Version { get; init; }
    public required UpdateOutcome Outcome { get; init; }
    public string? Error { get; init; }
    public required DateTimeOffset At { get; init; }
}
