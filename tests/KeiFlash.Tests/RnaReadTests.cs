using Xunit;

namespace KeiFlash.Tests;

/// <summary>
/// Civic 1.8 reads: its level-41 key matches what the bench ECM accepted,
/// the TL's key is unchanged, and the family carries the 1 MB map.
/// </summary>
public sealed class RnaReadTests
{
    [Fact]
    public void The_civic_key_matches_the_bench_ecm()
    {
        // 37805-RNA-A680 on the bench: 67 41 9A A1 9A A7 01, key accepted with 67 42.
        Assert.Equal(0xA4D5B0C4u, RkSecurity.Key41(0x9AA19AA7, RkSecurity.RnaLevel41));
        Assert.Equal(0x01, RkSecurity.RnaLevel41.Alg);
    }

    [Fact]
    public void The_tl_key_is_unchanged()
    {
        Assert.Equal(0xF2F142F5u, RkSecurity.Key41(0x12345678));
        Assert.Equal(RkSecurity.Key41(0x12345678), RkSecurity.Key41(0x12345678, RkSecurity.Rk2Level41));
    }

    [Fact]
    public void The_civic_family_reads_with_its_own_key_and_map()
    {
        RkFamily f = RkFamily.Of("37805-RNA-A680");
        Assert.True(f.Reads);
        Assert.False(f.Full);
        Assert.Same(RkSecurity.RnaLevel41, f.ReadKeys);
        Assert.Equal(0x100000u, f.ReadEnd);
        Assert.False(RkFamily.Of("37805-RK1-H550").Reads);
    }
}
