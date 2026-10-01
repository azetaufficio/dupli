namespace Dupli.Server.Domain.Secrets;

public enum SecretType
{
    /// <summary>S3 access key (<see cref="Secret.AccessKeyId"/> + secret access key), used by agents to reach their repository.</summary>
    S3,

    /// <summary>PostgreSQL password, used by a <c>PgConnection</c>.</summary>
    Postgres,
}

/// <summary>
/// A reusable credential in the vault, referenced by agents (S3) and PostgreSQL connections. The value is
/// write-only: it is escrowed encrypted and delivered to an agent per job (see <c>JobCredentialsService</c>),
/// and never returned by any endpoint.
/// </summary>
public sealed class Secret
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public SecretType Type { get; set; }

    /// <summary>The S3 access key id, which is not secret and is shown to operators. Null for PostgreSQL secrets.</summary>
    public string? AccessKeyId { get; set; }

    /// <summary>Data Protection payload (escrow), same scheme as <c>Agent.RepositoryPasswordProtected</c>.</summary>
    public required string ValueProtected { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public required string CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public required string UpdatedBy { get; set; }
}
