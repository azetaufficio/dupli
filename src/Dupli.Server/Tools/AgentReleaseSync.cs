using System.Reflection;
using Dupli.Server.Api;
using Dupli.Server.Background;
using Dupli.Server.Configuration;
using Dupli.Server.Domain.Tools;
using Dupli.Server.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dupli.Server.Tools;

/// <summary>
/// Keeps the agent release mirror aligned with this server: the server image is built from the same tag as the
/// agent assets, so a server running release X.Y.Z registers (and makes current) the agent X.Y.Z from GitHub.
/// Idempotent and cheap once every published platform is registered; builds that are not a tagged release
/// (<see cref="DevVersion"/>) do nothing.
/// </summary>
public sealed class AgentReleaseSync(
    DupliDbContext db,
    IHttpClientFactory httpClientFactory,
    IOptions<DupliServerOptions> options,
    TimeProvider time,
    ILogger<AgentReleaseSync> logger) : IPeriodicTask
{
    /// <summary>Version baked into untagged (main/PR) images.</summary>
    public const string DevVersion = "0.0.0-dev";

    public static string ServerVersion { get; } = ReadServerVersion();

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var releases = options.Value.Releases;
        var version = ServerVersion;
        if (!releases.AutoSync || version == DevVersion)
            return;

        var registered = await db.Releases.AsNoTracking()
            .Where(r => r.Product == ReleaseMirror.AgentProduct && r.Version == version)
            .Select(r => r.Platform)
            .ToListAsync(cancellationToken);
        if (AdminApi.PublishedPlatforms.All(registered.Contains))
            return;

        // A prerelease (0.2.0-beta.1) goes to the beta channel, a plain version to stable.
        var channel = version.Contains('-') ? "beta" : "stable";
        var imported = await AdminApi.ImportAgentReleaseCoreAsync(
            version, channel, makeCurrent: true, skipExisting: true,
            db, time, httpClientFactory, releases.GitHubRepository, cancellationToken);

        if (imported.Count > 0)
            logger.LogInformation("Mirrored agent release {Version} ({Platforms}) as current on {Channel}",
                version, string.Join(", ", imported.Select(r => r.Platform)), channel);
        else
            logger.LogWarning("No agent release assets on GitHub for server version {Version} yet; will retry", version);
    }

    private static string ReadServerVersion()
    {
        var info = typeof(AgentReleaseSync).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        // "0.2.0+<commit sha>" -> "0.2.0"
        return info?.Split('+')[0] ?? DevVersion;
    }
}
