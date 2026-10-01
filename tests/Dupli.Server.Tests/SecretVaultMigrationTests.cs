using Dapper;
using DbUp;
using Dupli.Server.Infrastructure.Database;
using Dupli.Server.Infrastructure.Security;
using Dupli.Server.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Dupli.Server.Tests;

/// <summary>
/// Exercises 0012_secret_vault.sql in isolation: applies every earlier script, seeds agents with inline S3 keys
/// and escrowed PostgreSQL passwords the way the old schema stored them (real <see cref="SecretProtector"/>
/// ciphertexts), then runs the migration and checks every secret survived: same plaintext, correct links, old
/// columns and table gone.
/// </summary>
[Collection(ServerCollection.Name)]
public sealed class SecretVaultMigrationTests(PostgresFixture postgres) : IDisposable
{
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "dupli-tests", "vault-migration", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_keys, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Agent_s3_keys_and_escrowed_postgres_passwords_move_into_the_vault_with_their_ciphertext()
    {
        var protector = new SecretProtector(DataProtectionProvider.Create(new DirectoryInfo(_keys)));
        var connectionString = postgres.ConnectionString($"dupli_migrate_{Guid.NewGuid():N}");
        EnsureDatabase.For.PostgresqlDatabase(connectionString);
        var baseline = PgConnectionMigrationTests.UpgradeUpTo(connectionString, 11);
        Assert.True(baseline.Successful, baseline.Error?.ToString());

        var storageTargetId = Guid.NewGuid();
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        var connectionMain = Guid.NewGuid();
        var connectionSecond = Guid.NewGuid();
        var connectionNoPassword = Guid.NewGuid();
        var s3A = protector.Protect("SK-a");
        var s3B = protector.Protect("SK-b");
        var pgShared = protector.Protect("pg-shared");

        await using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync();
            const string sql = """
                INSERT INTO storage_target (id, name, endpoint, bucket, created_at)
                VALUES (@storageTargetId, 'rustfs', 'http://localhost:9000', 'backups', now());

                -- A has had its key rotated (0007 columns), B never.
                INSERT INTO agent (id, name, status, storage_target_id, storage_prefix, s3_access_key_id, s3_secret_key_protected,
                                   repository_password_protected, created_at, s3_credentials_version, s3_credentials_updated_at, s3_credentials_updated_by)
                VALUES (@agentA, 'vm-a', 'Active', @storageTargetId, 'agents/vm-a', 'AK-a', @s3A, 'repo-a', now(), 2, '2026-01-02T03:04:05Z', 'someone@dupli.test'),
                       (@agentB, 'vm-b', 'Active', @storageTargetId, 'agents/vm-b', 'AK-b', @s3B, 'repo-b', now(), 1, NULL, NULL);

                -- Two connections of A share one escrowed password; B has a connection whose password was never set.
                INSERT INTO pg_connection (id, agent_id, name, host, port, username, password_secret, created_at, updated_at)
                VALUES (@connectionMain, @agentA, 'main', 'localhost', 5432, 'postgres', 'shared-secret', now(), now()),
                       (@connectionSecond, @agentA, 'second', 'localhost', 5433, 'postgres', 'shared-secret', now(), now()),
                       (@connectionNoPassword, @agentB, 'nopass', 'localhost', 5432, 'postgres', 'never-set', now(), now());

                INSERT INTO agent_secret (agent_id, name, value_protected, updated_at)
                VALUES (@agentA, 'shared-secret', @pgShared, '2026-02-03T04:05:06Z'),
                       -- Left behind by a deleted connection: no longer referenced, dropped by the migration.
                       (@agentA, 'orphan', 'orphan-protected', now());
                """;
            await conn.ExecuteAsync(sql, new { storageTargetId, agentA, agentB, connectionMain, connectionSecond, connectionNoPassword, s3A, s3B, pgShared });
        }

        DatabaseMigrator.Migrate(connectionString, NullLogger.Instance);

        await using var verify = new NpgsqlConnection(connectionString);
        await verify.OpenAsync();

        var secrets = (await verify.QueryAsync<(Guid Id, string Name, string Type, string? AccessKeyId, string ValueProtected, string UpdatedBy)>(
            "SELECT id, name, type, access_key_id, value_protected, updated_by FROM secret ORDER BY name")).ToDictionary(s => s.Name);
        Assert.Equal(["vm-a / main", "vm-a S3", "vm-b S3"], secrets.Keys.Order()); // the orphan is gone; the shared password is one secret

        var a = secrets["vm-a S3"];
        Assert.Equal(("S3", "AK-a", "someone@dupli.test"), (a.Type, a.AccessKeyId, a.UpdatedBy));
        Assert.Equal(s3A, a.ValueProtected); // ciphertext copied as-is...
        Assert.Equal("SK-a", protector.Unprotect(a.ValueProtected)); // ...and still decryptable
        var b = secrets["vm-b S3"];
        Assert.Equal(("AK-b", "migration"), (b.AccessKeyId, b.UpdatedBy));
        Assert.Equal("SK-b", protector.Unprotect(b.ValueProtected));
        var pg = secrets["vm-a / main"];
        Assert.Equal(("Postgres", null), (pg.Type, pg.AccessKeyId));
        Assert.Equal("pg-shared", protector.Unprotect(pg.ValueProtected));

        var agentSecrets = (await verify.QueryAsync<(Guid Agent, Guid Secret)>("SELECT id, s3_secret_id FROM agent")).ToDictionary(x => x.Agent, x => x.Secret);
        Assert.Equal(a.Id, agentSecrets[agentA]);
        Assert.Equal(b.Id, agentSecrets[agentB]);

        var links = (await verify.QueryAsync<(Guid Id, Guid? Secret)>("SELECT id, password_secret_id FROM pg_connection")).ToDictionary(x => x.Id, x => x.Secret);
        Assert.Equal(pg.Id, links[connectionMain]);
        Assert.Equal(pg.Id, links[connectionSecond]);
        Assert.Null(links[connectionNoPassword]);

        // The legacy columns and table are gone.
        Assert.Equal(0, await verify.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_name IN ('agent', 'pg_connection')
              AND column_name IN ('s3_access_key_id', 's3_secret_key_protected', 's3_credentials_version',
                                  's3_credentials_applied_version', 's3_credentials_updated_at', 's3_credentials_updated_by', 'password_secret')
            """));
        Assert.Null(await verify.ExecuteScalarAsync<string?>("SELECT to_regclass('agent_secret')::text"));

        // A secret in use cannot be deleted at the database level either.
        await Assert.ThrowsAsync<PostgresException>(() => verify.ExecuteAsync("DELETE FROM secret WHERE id = @id", new { id = a.Id }));
    }
}
