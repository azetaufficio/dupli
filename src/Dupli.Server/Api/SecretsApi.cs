using System.Security.Claims;
using Dupli.Server.Auth;
using Dupli.Server.Domain.Secrets;
using Dupli.Server.Infrastructure.Database;
using Dupli.Server.Infrastructure.Security;
using Dupli.Server.Restore;
using Microsoft.EntityFrameworkCore;

namespace Dupli.Server.Api;

// Dupli.Agent (namespace, from Agent.Core) would otherwise shadow the entity.
using Agent = Dupli.Server.Domain.Agents.Agent;

/// <summary>
/// The secret vault under <c>/api/admin/secrets</c>: S3 keys and PostgreSQL passwords shared by agents and
/// connections. Operators can list and pick them; only Owners create, rotate and delete. No endpoint ever
/// returns a value.
/// </summary>
public static class SecretsApi
{
    public static void MapSecretsApi(this RouteGroupBuilder admin)
    {
        admin.MapGet("/secrets", ListAsync).RequireAuthorization(AuthConstants.OperatorPolicy);
        admin.MapGet("/secrets/{id:guid}/usage", UsageAsync).RequireAuthorization(AuthConstants.OperatorPolicy);
        admin.MapPost("/secrets", CreateAsync).RequireAuthorization(AuthConstants.OwnerPolicy);
        admin.MapPut("/secrets/{id:guid}", UpdateAsync).RequireAuthorization(AuthConstants.OwnerPolicy);
        admin.MapDelete("/secrets/{id:guid}", DeleteAsync).RequireAuthorization(AuthConstants.OwnerPolicy);
    }

    private static async Task<IEnumerable<SecretDto>> ListAsync(DupliDbContext db, CancellationToken ct)
    {
        var secrets = await db.Secrets.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
        var agentCounts = await db.Agents.AsNoTracking().GroupBy(a => a.S3SecretId)
            .Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        var connectionCounts = await db.PgConnections.AsNoTracking().Where(c => c.PasswordSecretId != null).GroupBy(c => c.PasswordSecretId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        return secrets.Select(s => ToDto(s, agentCounts.GetValueOrDefault(s.Id), connectionCounts.GetValueOrDefault(s.Id)));
    }

    private static async Task<SecretUsageDto> UsageAsync(Guid id, DupliDbContext db, CancellationToken ct)
    {
        if (!await db.Secrets.AnyAsync(s => s.Id == id, ct))
            throw ApiException.NotFound("Secret");
        return await UsageOfAsync(id, db, ct);
    }

    private static async Task<IResult> CreateAsync(
        CreateSecretRequest request, DupliDbContext db, SecretProtector protector, ClaimsPrincipal actor, TimeProvider time, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw ApiException.BadRequest("Name is required");
        if (!Enum.IsDefined(request.Type))
            throw ApiException.BadRequest("Unknown secret type");
        if (string.IsNullOrEmpty(request.Value))
            throw ApiException.BadRequest("Value is required");
        var accessKeyId = string.IsNullOrWhiteSpace(request.AccessKeyId) ? null : request.AccessKeyId.Trim();
        if (request.Type == SecretType.S3 && accessKeyId is null)
            throw ApiException.BadRequest("An S3 secret needs its access key id");
        if (request.Type != SecretType.S3 && accessKeyId is not null)
            throw ApiException.BadRequest("Only an S3 secret has an access key id");

        var now = time.GetUtcNow();
        var who = OperatorAuth.Actor(actor);
        var secret = new Secret
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            Type = request.Type,
            AccessKeyId = accessKeyId,
            ValueProtected = protector.Protect(request.Value),
            CreatedAt = now,
            CreatedBy = who,
            UpdatedAt = now,
            UpdatedBy = who,
        };
        db.Secrets.Add(secret);
        await AdminApi.SaveOrConflictAsync(db, "A secret with this name already exists", ct);
        return Results.Created($"/api/admin/secrets/{secret.Id}", ToDto(secret, 0, 0));
    }

    /// <summary>
    /// Renames and/or rotates. A new S3 key is checked against the repository of every agent using the secret
    /// before anything is saved: one failure aborts the whole change (400, listing the agents), so a rotation
    /// can never leave some agents with a key that no longer works.
    /// </summary>
    private static async Task<SecretDto> UpdateAsync(
        Guid id, UpdateSecretRequest request, DupliDbContext db, SecretProtector protector, RepositoryBrowser browser,
        ClaimsPrincipal actor, TimeProvider time, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw ApiException.BadRequest("Name is required");
        var secret = await db.Secrets.SingleOrDefaultAsync(s => s.Id == id, ct) ?? throw ApiException.NotFound("Secret");
        var accessKeyId = string.IsNullOrWhiteSpace(request.AccessKeyId) ? null : request.AccessKeyId.Trim();
        if (secret.Type != SecretType.S3 && accessKeyId is not null)
            throw ApiException.BadRequest("Only an S3 secret has an access key id");

        var newValue = string.IsNullOrEmpty(request.Value) ? null : request.Value;
        var keyChanged = secret.Type == SecretType.S3 && (newValue is not null || (accessKeyId is not null && accessKeyId != secret.AccessKeyId));
        if (keyChanged && !request.SkipVerification)
            await VerifyAgentsAsync(secret, accessKeyId ?? secret.AccessKeyId!, newValue ?? protector.Unprotect(secret.ValueProtected), db, browser, ct);

        secret.Name = request.Name.Trim();
        if (accessKeyId is not null)
            secret.AccessKeyId = accessKeyId;
        if (newValue is not null)
            secret.ValueProtected = protector.Protect(newValue);
        secret.UpdatedAt = time.GetUtcNow();
        secret.UpdatedBy = OperatorAuth.Actor(actor);
        await AdminApi.SaveOrConflictAsync(db, "A secret with this name already exists", ct);

        var agentIds = await db.Agents.AsNoTracking().Where(a => a.S3SecretId == id).Select(a => a.Id).ToListAsync(ct);
        if (keyChanged)
            foreach (var agentId in agentIds)
                browser.Invalidate(agentId); // the cached snapshot lists were built with the old key
        var connectionCount = await db.PgConnections.AsNoTracking().CountAsync(c => c.PasswordSecretId == id, ct);
        return ToDto(secret, agentIds.Count, connectionCount);
    }

    private static async Task VerifyAgentsAsync(
        Secret secret, string accessKeyId, string secretAccessKey, DupliDbContext db, RepositoryBrowser browser, CancellationToken ct)
    {
        var agents = await db.Agents.AsNoTracking().Include(a => a.StorageTarget)
            .Where(a => a.S3SecretId == secret.Id).OrderBy(a => a.Name).ToListAsync(ct);

        async Task<string?> VerifyAsync(Agent agent)
        {
            try
            {
                await browser.VerifyCredentialsAsync(agent, accessKeyId, secretAccessKey, ct);
                return null;
            }
            catch (ApiException ex)
            {
                return $"{agent.Name}: {ex.Message}";
            }
        }

        var failures = (await Task.WhenAll(agents.Select(VerifyAsync))).OfType<string>().ToList();
        if (failures.Count > 0)
            throw ApiException.BadRequest(
                $"The new credentials do not work for {failures.Count} of {agents.Count} agent(s), nothing was saved. {string.Join(" | ", failures)}");
    }

    private static async Task<IResult> DeleteAsync(Guid id, DupliDbContext db, CancellationToken ct)
    {
        var secret = await db.Secrets.SingleOrDefaultAsync(s => s.Id == id, ct) ?? throw ApiException.NotFound("Secret");
        var usage = await UsageOfAsync(id, db, ct);
        if (usage.Agents.Count > 0 || usage.Connections.Count > 0)
            throw ApiException.Conflict(
                $"The secret is still in use by agents [{string.Join(", ", usage.Agents.Select(a => a.Name))}] "
                + $"and connections [{string.Join(", ", usage.Connections.Select(c => $"{c.AgentName} / {c.Name}"))}]");

        db.Secrets.Remove(secret);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<SecretUsageDto> UsageOfAsync(Guid id, DupliDbContext db, CancellationToken ct)
    {
        var agents = await db.Agents.AsNoTracking().Where(a => a.S3SecretId == id).OrderBy(a => a.Name)
            .Select(a => new SecretAgentUsageDto(a.Id, a.Name)).ToListAsync(ct);
        var connections = await db.PgConnections.AsNoTracking().Where(c => c.PasswordSecretId == id)
            .Join(db.Agents, c => c.AgentId, a => a.Id, (c, a) => new { c.Id, c.Name, AgentId = a.Id, AgentName = a.Name })
            .OrderBy(x => x.AgentName).ThenBy(x => x.Name).ToListAsync(ct);
        return new SecretUsageDto(agents, connections.Select(x => new SecretConnectionUsageDto(x.Id, x.Name, x.AgentId, x.AgentName)).ToList());
    }

    private static SecretDto ToDto(Secret s, int agentCount, int connectionCount) =>
        new(s.Id, s.Name, s.Type, s.AccessKeyId, agentCount, connectionCount, s.CreatedAt, s.CreatedBy, s.UpdatedAt, s.UpdatedBy);
}
