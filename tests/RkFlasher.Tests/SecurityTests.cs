using System;
using Xunit;
using RkFlasher;

namespace RkFlasher.Tests;

public class SecurityTests
{
    [Fact]
    public void Key41MatchesTheRomVerifier()
    {
        // Known answer, run against the A960 and H550 verifier routines in the
        // tl-ecu emulator (ROM 0x18DBC0 / RK1 0x14bab4). The vector pins the
        // constants, the rotations and the final adder together.
        Assert.Equal(0xF2F142F5u, RkSecurity.Key41(0x12345678));
    }

    [Fact]
    public void SessionIsEnteredAndLeft()
    {
        using var bench = new Bench();
        RkSecurity.EnterSession(bench.Uds);          // accepted without complaint
    }

    [Fact]
    public void SeedNamesTheMasterAlgorithm()
    {
        using var bench = new Bench(seed41: 0xDEADBEEF);
        RkSecurity.EnterSession(bench.Uds);
        var (seed, alg) = RkSecurity.RequestSeed41(bench.Uds);
        Assert.Equal(0xDEADBEEFu, seed);
        Assert.Equal(0x0D, alg);
    }

    [Fact]
    public void UnlockOpensReadByAddress()
    {
        using var bench = new Bench();
        bench.Unlock();
        Assert.True(bench.Emu.Unlocked);

        byte[] data = RkRead.ReadMemory(bench.Uds, 0x100, 4);   // gated: throws if still locked
        Assert.Equal(4, data.Length);
    }

    [Fact]
    public void Unlock41HelperDoesTheWholeHandshake()
    {
        using var bench = new Bench(seed41: 0x01020304);
        RkSecurity.EnterSession(bench.Uds);
        uint seed = RkSecurity.Unlock41(bench.Uds);
        Assert.Equal(0x01020304u, seed);
        Assert.True(bench.Emu.Unlocked);
    }

    [Fact]
    public void WrongKeyIsRefused()
    {
        using var bench = new Bench();
        RkSecurity.EnterSession(bench.Uds);
        var (seed, alg) = RkSecurity.RequestSeed41(bench.Uds);

        var ex = Assert.Throws<RkFlasherException>(
            () => RkSecurity.SendKey42(bench.Uds, RkSecurity.Key41(seed) ^ 1, alg));

        Assert.Contains("NRC 35", ex.Message);
        Assert.Contains("invalid key", ex.Message);
        Assert.False(bench.Emu.Unlocked);
    }

    [Fact]
    public void KeyWithoutSeedIsASequenceError()
    {
        using var bench = new Bench();
        RkSecurity.EnterSession(bench.Uds);

        var ex = Assert.Throws<RkFlasherException>(
            () => RkSecurity.SendKey42(bench.Uds, 0, RkSecurity.Alg41));

        Assert.Contains("NRC 24", ex.Message);
        Assert.Contains("request sequence error", ex.Message);
    }

    [Fact]
    public void ReadByAddressIsDeniedBeforeUnlock()
    {
        using var bench = new Bench();
        RkSecurity.EnterSession(bench.Uds);

        var ex = Assert.Throws<RkFlasherException>(
            () => RkRead.ReadMemory(bench.Uds, 0x100, 4));

        Assert.Contains("NRC 33", ex.Message);
        Assert.Contains("security access denied", ex.Message);
    }

    [Fact]
    public void Unlock41_WhenAlreadyUnlocked_ReturnsZeroSeedWithoutError()
    {
        using var bench = new Bench(seed41: 0x175FB9A2);
        bench.Unlock();                                   // first unlock succeeds
        Assert.True(bench.Emu.Unlocked);
        // a second unlock on the already-granted ECM must not throw (zero seed)
        uint seed = RkSecurity.Unlock41(bench.Uds);
        Assert.Equal(0u, seed);
        Assert.True(bench.Emu.Unlocked);                  // still unlocked, read-by-address open
    }
}
