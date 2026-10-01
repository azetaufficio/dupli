using Dupli.Server.Domain.Secrets;

namespace Dupli.Server.Api;

// Vault DTOs (admin API). The secret value is write-only: it appears in requests, never in a response.

public sealed class CreateSecretRequest
{
    public required string Name { get; init; }
    public required SecretType Type { get; init; }

    /// <summary>S3 only: the access key id (not secret). Must be absent for a PostgreSQL secret.</summary>
    public string? AccessKeyId { get; init; }

    /// <summary>The secret access key (S3) or the password (PostgreSQL).</summary>
    public required string Value { get; init; }

    public override string ToString() => $"CreateSecretRequest({Name})";
}

/// <summary>Rename and/or rotate. Absent <see cref="Value"/> (and <see cref="AccessKeyId"/>) keeps the stored one.
/// When an S3 key changes it is first verified against the repository of every agent using the secret, unless
/// <see cref="SkipVerification"/> (e.g. the bucket is unreachable from the server right now).</summary>
public sealed class UpdateSecretRequest
{
    public required string Name { get; init; }
    public string? AccessKeyId { get; init; }
    public string? Value { get; init; }
    public bool SkipVerification { get; init; }

    public override string ToString() => $"UpdateSecretRequest({Name})";
}

public sealed record SecretDto(
    Guid Id,
    string Name,
    SecretType Type,
    string? AccessKeyId,
    int AgentCount,
    int ConnectionCount,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);

public sealed record SecretAgentUsageDto(Guid Id, string Name);

public sealed record SecretConnectionUsageDto(Guid Id, string Name, Guid AgentId, string AgentName);

public sealed record SecretUsageDto(IReadOnlyList<SecretAgentUsageDto> Agents, IReadOnlyList<SecretConnectionUsageDto> Connections);
