using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace RkFlasher.Tests;

/// <summary>
/// The write half: key math, rewrite-file decoding, and the whole flash
/// sequence against the emulator, including the two states that matter on a
/// real bench -- an ECM the file does not apply to (refused untouched) and
/// an ECM left erased by a failed attempt (recoverable with the same file).
/// </summary>
public sealed class FlashTests
{
    private static RkFlashImage Image() => new(RwdFixture.Write());

    [Fact]
    public void Key01MatchesTheRomVerifierMath()
    {
        // The formula was proven against the ROM verifier at 0x18DE94 across
        // 168 seeds in tl-ecu; these two vectors are it on the RK constants.
        Assert.Equal((ushort)0xDA95, RkSecurity.Key01(0xC1A5, 0x1234, 0xAA55, 0x1111));
        Assert.Equal((ushort)0x21AF, RkSecurity.Key01(0x1234, 0x1234, 0xAA55, 0x1111));
    }

    [Fact]
    public void TheFileDecodesClean()
    {
        RkFlashImage image = Image();
        Assert.Empty(image.Problems());
        Assert.Equal(RkRomChecksum.Base, image.Start);
        Assert.Equal(RkRomChecksum.AppSize, image.Size);
        Assert.False(image.Modified);
        Assert.Equal(new[] { RwdFixture.SourceVersion, RwdFixture.TargetVersion }, image.Versions);
        Assert.Equal((0x1234, 0xAA55, 0x1111), image.KeysFor(RwdFixture.SourceVersion).Value);
        Assert.Null(image.KeysFor("37820-RK3-B000"));
        Assert.Equal(0x10, image.Ecu);
    }

    [Fact]
    public void ATruncatedFileIsRefused()
    {
        string path = RwdFixture.Write();
        byte[] whole = File.ReadAllBytes(path);
        var ex = Assert.Throws<RkFlasherException>(() => RwdFile.Parse(whole[..^500]));
        Assert.Contains("ends early", ex.Message);
    }

    [Fact]
    public void ABadChecksumIsRefusedBeforeTheWire()
    {
        string rwd = RwdFixture.Write();
        string bin = Path.ChangeExtension(rwd, ".bin");
        byte[] plain = RwdFixture.PlainImage();
        plain[0x1234] ^= 0xFF;                    // region 1: no balancing word can fix this
        File.WriteAllBytes(bin, plain);

        RkFlashImage image = new(rwd, bin);
        Assert.True(image.Modified);
        Assert.Contains(image.Problems(), p => p.Contains("checksum"));
        var ex = Assert.Throws<RkFlasherException>(() =>
        {
            using var bench = new Bench();
            RkFlash.Flash(bench.Uds, image);
        });
        Assert.Contains("refused before touching the ECM", ex.Message);
    }

    [Fact]
    public void TheWholeImageFlashes()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();            // answers as the source version
        bench.Emu.FlashImage = image;

        var log = new List<string>();
        long sent = RkFlash.Flash(bench.Uds, image, log: log.Add);

        Assert.Equal((long)image.Size, sent);
        Assert.True(bench.Emu.FlashedMemory.AsSpan().SequenceEqual(image.Plain));
        Assert.True(bench.Emu.AppPresent);
        Assert.Equal(RwdFixture.TargetVersion, bench.Emu.Version);
        // The sequence Honda's own tool runs, 36 logged once for the transfer.
        Assert.Equal(new byte[] { 0x22, 0x10, 0x27, 0x27, 0x85, 0x28, 0x10, 0x2E, 0x31, 0x2E, 0x34, 0x36, 0x37, 0x31 },
            bench.Emu.Services);
        Assert.Equal(RwdFixture.TargetVersion, RkIdentify.ReadVersion(bench.Uds));
        Assert.Contains(log, line => line.Contains("verify accepted"));
    }

    [Fact]
    public void TesterPresentIsInterleavedLikeTheDealerTool()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;

        // keepAliveMs 0: one is due at every opportunity, so the count is exact
        // enough to show where they go -- after the erase, before every block,
        // before the transfer exit.
        long sent = RkFlash.Flash(bench.Uds, image, keepAliveMs: 0);

        int blocks = (int)Math.Ceiling(image.Size / (double)(bench.Emu.MaxBlock - 2));
        Assert.Equal((long)image.Size, sent);
        Assert.Equal(blocks + 2, bench.Emu.TesterPresentCount);
        Assert.Equal(blocks + 2, bench.Emu.TesterPresentAnswered);   // the 3E 00 form, as HDS sends it
        Assert.True(bench.Emu.FlashedMemory.AsSpan().SequenceEqual(image.Plain));
        // 3E is not part of the reflash sequence proper
        Assert.Equal(new byte[] { 0x22, 0x10, 0x27, 0x27, 0x85, 0x28, 0x10, 0x2E, 0x31, 0x2E, 0x34, 0x36, 0x37, 0x31 },
            bench.Emu.Services);
    }

    [Fact]
    public void TheQuietingRequestsGoOutLikeTheDealerTool()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;

        var log = new List<string>();
        RkFlash.Flash(bench.Uds, image, log: log.Add, verifyDelayMs: 0);

        Assert.True(bench.Emu.DtcSettingOff);                // 85 82
        Assert.True(bench.Emu.CommsDisabled);                // 28 83 03
        Assert.Equal((byte)0x03, bench.Emu.CommsType);
        // all three were reply-suppressed: nothing came back to log
        Assert.DoesNotContain(log, line => line.Contains("HDS does not read this reply"));
    }

    [Fact]
    public void NoTesterPresentByDefaultLikeTheDealerTool()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;

        RkFlash.Flash(bench.Uds, image, verifyDelayMs: 0);

        Assert.Equal(0, bench.Emu.TesterPresentCount);
    }

    [Fact]
    public void ADelayNotExpiredIsRetriedLikeTheDealerTool()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        bench.Emu.DelayNotExpired = 3;                       // three NRC 37s, then a seed

        long sent = RkFlash.Flash(bench.Uds, image, verifyDelayMs: 0);

        Assert.Equal((long)image.Size, sent);
        Assert.True(bench.Emu.AppPresent);
    }

    [Fact]
    public void TheVersionIsConfirmedAfterTheWrite()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        RkFlash.Flash(bench.Uds, image, verifyDelayMs: 0);

        Assert.Equal(RwdFixture.TargetVersion,
            RkFlash.ConfirmVersion(bench.Uds, image, intervalMs: 10));

        // an ECM that came back with something else is an error, not a pass
        bench.Emu.Version = RwdFixture.SourceVersion;
        var ex = Assert.Throws<RkFlasherException>(() =>
            RkFlash.ConfirmVersion(bench.Uds, image, intervalMs: 10));
        Assert.Contains("after the write", ex.Message);

        // and one that never answers runs out of tries
        bench.Emu.AppPresent = false;
        ex = Assert.Throws<RkFlasherException>(() =>
            RkFlash.ConfirmVersion(bench.Uds, image, tries: 3, intervalMs: 10, timeoutMs: 100));
        Assert.Contains("3 tries", ex.Message);
    }

    [Fact]
    public void TheBookkeepingWriteGoesWhereTheDealerToolPutsIt()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;

        RkFlash.Flash(bench.Uds, image, verifyDelayMs: 0);

        Assert.Equal((byte)0x00, bench.Emu.F100Value);       // 2E F1 00 01 00
        Assert.True(bench.Emu.F100BeforeErase);              // after 10 02, ahead of the erase
    }

    [Fact]
    public void ARefusedBookkeepingWriteStopsBeforeTheErase()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        bench.Emu.RefuseF100 = true;

        var ex = Assert.Throws<RkFlasherException>(() => RkFlash.Flash(bench.Uds, image));
        Assert.Contains("NRC 31", ex.Message);
        Assert.Contains("Nothing was erased", ex.Message);
        Assert.DoesNotContain("run the same file again", ex.Message);
        Assert.True(bench.Emu.AppPresent);                   // the image is still there
        Assert.Equal(new byte[] { 0x22, 0x10, 0x27, 0x27, 0x85, 0x28, 0x10, 0x2E }, bench.Emu.Services);
    }

    [Fact]
    public void TheVerifyWaitsLikeTheDealerTool()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;

        RkFlash.Flash(bench.Uds, image);                     // default pause

        Assert.NotNull(bench.Emu.VerifyGapMs);
        Assert.True(bench.Emu.VerifyGapMs >= RkFlash.VerifyDelayMs - 50,
            "verify came " + bench.Emu.VerifyGapMs + " ms after the transfer exit");
    }

    [Fact]
    public void NoneGoOutBeforeTheProgrammingSession()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        bench.Emu.Version = "37820-RK3-B000";        // refused at the version check

        Assert.Throws<RkFlasherException>(() => RkFlash.Flash(bench.Uds, image, keepAliveMs: 0));
        Assert.Equal(0, bench.Emu.TesterPresentCount);
    }

    [Fact]
    public void AnEcmSilentOnTesterPresentStillFlashes()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        bench.Emu.AnswerTesterPresent = false;

        // Only a few keep-alives fall due; each waits out its timeout, is
        // logged once, and the flash carries on rather than abandoning an
        // erased ECM over a keep-alive.
        var log = new List<string>();
        long sent = RkFlash.Flash(bench.Uds, image, log: log.Add, timeoutMs: 50, keepAliveMs: 5);

        Assert.Equal((long)image.Size, sent);
        Assert.True(bench.Emu.AppPresent);
        Assert.True(bench.Emu.TesterPresentCount > 0);
        Assert.Single(log, line => line.Contains("tester present"));
    }

    [Fact]
    public void AnEcmOutsideTheListIsLeftUntouched()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        bench.Emu.Version = "37820-RK3-B000";

        var ex = Assert.Throws<RkFlasherException>(() => RkFlash.Flash(bench.Uds, image));
        Assert.Contains("not in the file's list", ex.Message);
        Assert.True(bench.Emu.AppPresent);        // refused before the session, let alone the erase
        Assert.Equal(new byte[] { 0x22 }, bench.Emu.Services);
    }

    [Fact]
    public void AnErasedEcmWithoutRecoveryIsRefused()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        bench.Emu.AppPresent = false;             // what a failed attempt leaves behind

        Assert.Throws<RkFlasherException>(() => RkFlash.Flash(bench.Uds, image));
        Assert.False(bench.Emu.AppPresent);
        Assert.Equal(new byte[] { 0x22 }, bench.Emu.Services);
    }

    [Fact]
    public void RecoveryFlashesAnErasedEcm()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        bench.Emu.AppPresent = false;

        long sent = RkFlash.Flash(bench.Uds, image, recovery: true);

        Assert.Equal((long)image.Size, sent);
        Assert.True(bench.Emu.FlashedMemory.AsSpan().SequenceEqual(image.Plain));
        Assert.True(bench.Emu.AppPresent);
        Assert.Equal(RwdFixture.TargetVersion, bench.Emu.Version);
    }

    [Fact]
    public void AFailedBlockLeavesItErasedAndRecoverable()
    {
        RkFlashImage image = Image();
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        bench.Emu.FailAtBlock = 5;

        var ex = Assert.Throws<RkFlasherException>(() => RkFlash.Flash(bench.Uds, image));
        Assert.Contains("NRC 72", ex.Message);
        Assert.Contains("boot", ex.Message);      // the recovery note is attached
        Assert.False(bench.Emu.AppPresent);

        // The same file, run again in recovery mode, finishes the job.
        bench.Emu.FailAtBlock = null;             // the fault was a one-off, not the ECM's state
        long sent = RkFlash.Flash(bench.Uds, image, recovery: true);
        Assert.Equal((long)image.Size, sent);
        Assert.True(bench.Emu.AppPresent);
        Assert.True(bench.Emu.FlashedMemory.AsSpan().SequenceEqual(image.Plain));
    }

    [Fact]
    public void Security01RejectsAWrongKey()
    {
        using var bench = new Bench();
        RkSecurity.EnterSession(bench.Uds);
        ushort seed = RkSecurity.RequestSeed01(bench.Uds);
        Assert.Equal(0xC1A5, seed);

        var ex = Assert.Throws<RkFlasherException>(() =>
            RkSecurity.Unlock01(bench.Uds, (0x1111, 0x2222, 0x3333)));
        Assert.Contains("NRC 35", ex.Message);
        Assert.Contains("cycle ECM power", ex.Message);

        // In the emulator the penalty is only a fresh seed; the right keys still work.
        RkSecurity.Unlock01(bench.Uds, (0x1234, 0xAA55, 0x1111));
    }

    [Fact]
    public void AZeroSeedMeansAlreadyGranted()
    {
        using var bench = new Bench();
        bench.Emu.Seed01 = 0;
        RkSecurity.EnterSession(bench.Uds);

        var log = new List<string>();
        Assert.Equal((ushort)0, RkSecurity.Unlock01(bench.Uds, (0x1234, 0xAA55, 0x1111), log.Add));
        Assert.Contains("already granted", log.Single());

        bench.Uds.Send(new byte[] { 0x10, 0x02 });            // the grant opens programming
        byte[] resp = bench.Uds.Receive(500);
        Assert.NotNull(resp);
        Assert.Equal(0x50, resp[0]);
    }

    [Fact]
    public void ASessionChangeReLocksSecurity()
    {
        using var bench = new Bench();
        RkSecurity.EnterSession(bench.Uds);
        RkSecurity.Unlock01(bench.Uds, (0x1234, 0xAA55, 0x1111));

        RkSecurity.EnterSession(bench.Uds);                  // re-entering 10 03 clears the grant
        bench.Uds.Send(new byte[] { 0x10, 0x02 });
        byte[] resp = bench.Uds.Receive(500);
        Assert.NotNull(resp);
        Assert.Equal(new byte[] { 0x7F, 0x10, 0x33 }, resp); // NRC 33: the lesson from the bench
    }
}
