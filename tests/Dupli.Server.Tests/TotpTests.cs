using Dupli.Server.Auth;

namespace Dupli.Server.Tests;

public sealed class TotpTests
{
    // RFC 6238 appendix B (SHA-1 secret "12345678901234567890"); the RFC lists 8 digits, we use the last 6.
    private static readonly byte[] RfcSecret = "12345678901234567890"u8.ToArray();

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    public void Matches_the_rfc_6238_test_vectors(long unixSeconds, string expected) =>
        Assert.Equal(expected, Totp.Compute(RfcSecret, unixSeconds / Totp.StepSeconds));

    [Fact]
    public void Base32_round_trips_and_matches_the_rfc_4648_vectors()
    {
        Assert.Equal("MZXW6YQ", Totp.ToBase32("foob"u8));
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.ToBase32(RfcSecret));
        Assert.Equal(RfcSecret, Totp.FromBase32("gezd gnbv".Replace(" ", "") + "GY3TQOJQGEZDGNBVGY3TQOJQ"));

        var random = Totp.NewSecret();
        Assert.Equal(random, Totp.FromBase32(Totp.ToBase32(random)));
    }

    [Fact]
    public void Accepts_one_step_of_drift_either_way_but_not_two_and_never_a_replay()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var step = Totp.StepOf(now);

        Assert.Equal(step, Totp.Verify(RfcSecret, Totp.Compute(RfcSecret, step), now, null));
        Assert.Equal(step - 1, Totp.Verify(RfcSecret, Totp.Compute(RfcSecret, step - 1), now, null));
        Assert.Equal(step + 1, Totp.Verify(RfcSecret, Totp.Compute(RfcSecret, step + 1), now, null));
        Assert.Null(Totp.Verify(RfcSecret, Totp.Compute(RfcSecret, step - 2), now, null));
        Assert.Null(Totp.Verify(RfcSecret, Totp.Compute(RfcSecret, step + 2), now, null));

        // The same step (or an older one) is not accepted twice.
        Assert.Null(Totp.Verify(RfcSecret, Totp.Compute(RfcSecret, step), now, lastUsedStep: step));
        Assert.Null(Totp.Verify(RfcSecret, Totp.Compute(RfcSecret, step - 1), now, lastUsedStep: step));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    public void Rejects_malformed_codes(string? code) =>
        Assert.Null(Totp.Verify(RfcSecret, code, DateTimeOffset.UtcNow, null));
}
