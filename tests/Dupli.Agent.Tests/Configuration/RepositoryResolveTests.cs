using Dupli.Agent.Configuration;
using Dupli.Agent.Core.Secrets;
using Dupli.Contracts.Jobs;

namespace Dupli.Agent.Tests.Configuration;

/// <summary>
/// <see cref="RepositoryConfigExtensions.Resolve"/>: the agent's own repository from <c>agent.json</c>, or, for a
/// cross-agent restore, the repository named by the job's credentials (<c>Location</c>).
/// </summary>
public sealed class RepositoryResolveTests
{
    private static readonly RepositoryConfig Own = new()
    {
        Endpoint = "http://own.test:9000", Bucket = "own-bucket", Prefix = "agents/own", Region = "eu-west-1",
    };

    private static JobCredentials Credentials(RepositoryLocationDto? location = null) => new(new JobCredentialsResponse
    {
        Repository = new JobRepositoryCredentialsDto
        {
            Password = "restic-pw", AccessKeyId = "AK", SecretAccessKey = "SK", Location = location,
        },
    });

    [Fact]
    public void Without_a_location_the_configured_repository_is_used()
    {
        var target = Own.Resolve(Credentials(), "/cache");

        Assert.Equal("s3:http://own.test:9000/own-bucket/agents/own", target.Repository);
        Assert.Equal("restic-pw", target.Password);
        Assert.Equal("eu-west-1", target.Environment["AWS_DEFAULT_REGION"]);
        Assert.Equal("/cache", target.Environment["RESTIC_CACHE_DIR"]);
    }

    [Fact]
    public void A_location_replaces_the_configured_repository_and_region_but_keeps_the_job_credentials()
    {
        var target = Own.Resolve(Credentials(new RepositoryLocationDto
        {
            Endpoint = "http://other.test:9000/", Bucket = "other-bucket", Prefix = "/agents/src/", Region = "us-east-1",
        }), "/cache");

        Assert.Equal("s3:http://other.test:9000/other-bucket/agents/src", target.Repository);
        Assert.Equal("AK", target.Environment["AWS_ACCESS_KEY_ID"]);
        Assert.Equal("SK", target.Environment["AWS_SECRET_ACCESS_KEY"]);
        Assert.Equal("us-east-1", target.Environment["AWS_DEFAULT_REGION"]);
        Assert.Equal("/cache", target.Environment["RESTIC_CACHE_DIR"]);
    }

    [Fact]
    public void A_location_wins_over_a_raw_repository_string_and_does_not_inherit_the_own_region()
    {
        var raw = new RepositoryConfig { Raw = "s3:http://raw.test/raw-bucket/raw", Region = "eu-west-1" };

        var target = raw.Resolve(Credentials(new RepositoryLocationDto { Endpoint = "http://other.test", Bucket = "b" }), null);

        Assert.Equal("s3:http://other.test/b", target.Repository);
        Assert.DoesNotContain("AWS_DEFAULT_REGION", target.Environment.Keys);
        Assert.DoesNotContain("RESTIC_CACHE_DIR", target.Environment.Keys);
    }

    [Fact]
    public void Disposing_the_credentials_forgets_the_location()
    {
        var credentials = Credentials(new RepositoryLocationDto { Endpoint = "http://other.test", Bucket = "b" });

        credentials.Dispose();

        Assert.Null(credentials.Location);
    }
}
