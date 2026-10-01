using Dupli.Server.Api;
using Dupli.Server.Configuration;
using Dupli.Server.Restore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dupli.Server.Tests.Infrastructure;

// Dupli.Agent (namespace, from Agent.Core) would otherwise shadow the entity.
using Agent = Dupli.Server.Domain.Agents.Agent;

/// <summary>
/// Stands in for the real <see cref="RepositoryBrowser"/> where a test needs to see (or fail) the S3 credential
/// verification without a restic binary or a bucket. Registered through <see cref="DupliTestServer"/>'s
/// <c>configureServices</c> (see <see cref="Register"/>).
/// </summary>
public sealed class FakeRepositoryBrowser(
    IServiceScopeFactory scopes, IOptions<DupliServerOptions> options, IMemoryCache cache, ILoggerFactory loggerFactory)
    : RepositoryBrowser(scopes, options, cache, loggerFactory)
{
    private readonly object _gate = new();

    /// <summary>Every verification requested, in order: agent name and the candidate access key id / secret.</summary>
    public List<(string AgentName, string AccessKeyId, string SecretAccessKey)> Verified { get; } = [];

    /// <summary>Names of the agents whose verification fails with a 422, like restic rejecting the key.</summary>
    public HashSet<string> FailingAgents { get; } = [];

    /// <summary>Snapshots <see cref="FindSnapshotAsync"/> knows about (matched by full or short id, whatever the agent).</summary>
    public List<Dupli.Agent.Core.Backup.SnapshotInfo> Snapshots { get; } = [];

    /// <summary>Every snapshot lookup requested, in order: the agent whose repository was asked and the snapshot id.</summary>
    public List<(Guid AgentId, string SnapshotId)> Lookups { get; } = [];

    public static void Register(IServiceCollection services) =>
        services.AddSingleton<RepositoryBrowser>(sp => new FakeRepositoryBrowser(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IOptions<DupliServerOptions>>(),
            sp.GetRequiredService<IMemoryCache>(), sp.GetRequiredService<ILoggerFactory>()));

    public override Task VerifyCredentialsAsync(Agent agent, string accessKeyId, string secretAccessKey, CancellationToken ct)
    {
        lock (_gate)
        {
            Verified.Add((agent.Name, accessKeyId, secretAccessKey));
            if (FailingAgents.Contains(agent.Name))
                throw ApiException.UnprocessableEntity($"Could not list the repository with these credentials: fake failure for {agent.Name}");
        }
        return Task.CompletedTask;
    }

    public override Task<Dupli.Agent.Core.Backup.SnapshotInfo?> FindSnapshotAsync(Guid agentId, string snapshotId, CancellationToken ct)
    {
        lock (_gate)
        {
            Lookups.Add((agentId, snapshotId));
            return Task.FromResult(Snapshots.FirstOrDefault(s => s.Id == snapshotId || s.ShortId == snapshotId));
        }
    }
}
