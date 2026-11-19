using System;
using System.IO;
using System.Text;
using Xunit;

namespace RkFlasher.Tests;

/// <summary>
/// Flashing a bare bin: no rewrite file around it, the family's constants
/// stand in for the header, and checksum words that do not balance are
/// corrected on load.
/// </summary>
public sealed class BinFlashTests
{
    private const string BinVersion = "37820-RK2-A970";

    private static byte[] Plain(Action<byte[]> edit = null)
    {
        byte[] plain = RwdFixture.PlainImage();
        Encoding.ASCII.GetBytes(BinVersion).CopyTo(plain, RkFlashImage.VersionOffset);
        edit?.Invoke(plain);
        return plain;
    }

    private static string Write(byte[] bytes)
    {
        string dir = Path.Combine(Path.GetTempPath(), "rkflasher-bin-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "image.bin");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void ABalancedBinLoadsAsItIs()
    {
        byte[] plain = RkRomChecksum.FixBoth(Plain());
        RkFlashImage image = RkFlashImage.FromBin(Write(plain));
        Assert.True(image.FromBareBin);
        Assert.Null(image.ChecksumNote);
        Assert.Equal(plain, image.Plain);
        Assert.Empty(image.Problems());
        Assert.Equal(new[] { BinVersion }, image.Versions);
        Assert.Equal(RkFlashImage.Rk2SecurityKeys, image.KeysFor("37820-RK2-A910").Value);   // same family
        Assert.Null(image.KeysFor("37820-RK3-A910"));
        Assert.Null(image.KeysFor(null));
    }

    [Fact]
    public void WrongChecksumWordsAreCorrectedInBothRegions()
    {
        byte[] plain = Plain(p =>
        {
            p[0x1234] ^= 0x5A;              // region 1 (0x20000-0x5FFFF)
            p[0x1A0000 - 0x20000] ^= 0x33;  // region 2
        });
        Assert.False(RkRomChecksum.IsValid(plain));

        RkFlashImage image = RkFlashImage.FromBin(Write(plain));
        Assert.True(RkRomChecksum.IsValid(image.Plain));
        Assert.Empty(image.Problems());
        Assert.Contains("0x05FFFA", image.ChecksumNote);
        Assert.Contains("0x1FFFFA", image.ChecksumNote);
        // only the two balancing words moved
        for (int i = 0; i < plain.Length; i++)
            if (plain[i] != image.Plain[i])
                Assert.Contains(i & ~1, RkRomChecksum.BalanceOffsets);
    }

    [Fact]
    public void AFullDumpLosesItsBootBlock()
    {
        byte[] plain = RkRomChecksum.FixBoth(Plain());
        byte[] full = new byte[0x200000];
        new Random(5).NextBytes(full.AsSpan(0, 0x20000));
        plain.CopyTo(full, 0x20000);
        RkFlashImage image = RkFlashImage.FromBin(Write(full));
        Assert.Equal(plain, image.Plain);
        Assert.Equal(0x20000u, image.Start);
        Assert.Equal(0x1E0000u, image.Size);
    }

    [Theory]
    [InlineData(0x1000)]
    [InlineData(0x1E0001)]
    [InlineData(0x100000)]
    public void AnOddSizedBinIsRefused(int size)
    {
        var ex = Assert.Throws<RkFlasherException>(() => RkFlashImage.FromBin(Write(new byte[size])));
        Assert.Contains("app image", ex.Message);
    }

    [Fact]
    public void ABinWithoutAVersionStringIsRefused()
    {
        var ex = Assert.Throws<RkFlasherException>(() => RkFlashImage.FromBin(Write(RwdFixture.PlainImage())));
        Assert.Contains("no version string", ex.Message);
    }

    [Fact]
    public void ABinFlashesThroughTheStockSequence()
    {
        RkFlashImage image = RkFlashImage.FromBin(Write(Plain(p => p[0x1A0010 - 0x20000] = 0x77)));
        Assert.NotNull(image.ChecksumNote);
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        long sent = RkFlash.Flash(bench.Uds, image, stepDelayMs: 1, verifyDelayMs: 1);
        Assert.Equal(0x1E0000, sent);
        Assert.Equal(image.Plain, bench.Emu.FlashedMemory);      // descrambled with the keys the bin handed over
        Assert.True(bench.Emu.AppPresent);
        Assert.Equal(BinVersion, RkFlash.ConfirmVersion(bench.Uds, image, tries: 3, intervalMs: 1));
    }

    [Fact]
    public void TheKernelRestartsOnRequestAfterAWrite()
    {
        RkFlashImage image = RkFlashImage.FromBin(Write(Plain()));
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        RkFlash.Flash(bench.Uds, image, stepDelayMs: 1, verifyDelayMs: 1);
        string said = "";
        Assert.True(RkFlash.RequestRestart(bench.Uds, l => said += l));
        Assert.Contains("restarting ECM", said);
        Assert.Equal(1, bench.Emu.ResetRequests);
        Assert.Equal(BinVersion, RkFlash.ConfirmVersion(bench.Uds, image, tries: 3, intervalMs: 1));
    }

    [Fact]
    public void ARefusedRestartIsReportedNotThrown()
    {
        using var bench = new Bench();                          // running app, default session: no such service
        string said = "";
        Assert.False(RkFlash.RequestRestart(bench.Uds, l => said += l));
        Assert.Contains("refused", said);
    }

    [Fact]
    public void ABinForAnotherFamilyIsRefusedBeforeAnythingIsSent()
    {
        RkFlashImage image = RkFlashImage.FromBin(Write(Plain(p =>
            Encoding.ASCII.GetBytes("37820-RK9-A970").CopyTo(p, RkFlashImage.VersionOffset))));
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        var ex = Assert.Throws<RkFlasherException>(() => RkFlash.Flash(bench.Uds, image, stepDelayMs: 1));
        Assert.Contains("does not apply", ex.Message);
        Assert.True(bench.Emu.AppPresent);
        Assert.DoesNotContain((byte)0x31, bench.Emu.Services);
    }

    [Fact]
    public void ABinGoesThroughTheFastPathToo()
    {
        byte[] current = RkRomChecksum.FixBoth(Plain());
        RkFlashImage image = RkFlashImage.FromBin(Write(Plain(p => p[0x1A0010 - 0x20000] = 0x77)));
        using var bench = new Bench();
        bench.Emu.FastAnnex = true;
        bench.Emu.App = (byte[])current.Clone();
        bench.Emu.FlashImage = image;
        bench.Unlock();
        Assert.True(RkFastWrite.Enter(bench.Uds));
        RkFastWrite.Result r = RkFastWrite.Flash(bench.Uds, image, current);
        Assert.True(r.Fast);
        Assert.Equal(new[] { (0x1A0000u, 0x1C0000u), (0x1E0000u, 0x200000u) }, bench.Emu.ErasedRanges);
        Assert.Equal(image.Plain, bench.Emu.App);
        Assert.True(bench.Emu.AppPresent);
    }

    [Fact]
    public void TheRealBinScramblesToTheRealRewriteFile()
    {
        // Needs the tl-ecu checkout next to this one (Honda data is not in git).
        string defs = RkFastPatch.Find();
        string data = defs is null ? null : Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(defs), "..", "..", "tl-ecu", "data"));
        string bin = data is null ? null : Path.Combine(data, "37805-RK2-A960-M5.bin");
        string rwd = data is null ? null : Path.Combine(data, "37805-RK2-A960-M5.rwd");
        if (bin is null || !File.Exists(bin) || !File.Exists(rwd))
            return;
        RkFlashImage fromBin = RkFlashImage.FromBin(bin);
        var fromRwd = new RkFlashImage(rwd);
        Assert.Null(fromBin.ChecksumNote);
        Assert.Equal("37805-RK2-A960", fromBin.Versions[0]);
        Assert.Equal(fromRwd.FirmwareKeys, fromBin.FirmwareKeys);
        Assert.Equal(fromRwd.DecodeTable, fromBin.DecodeTable);
        Assert.Equal(fromRwd.Payload, fromBin.Payload);          // byte for byte what Honda's file sends
        Assert.Equal(fromRwd.KeysFor("37805-RK2-A910"), fromBin.KeysFor("37805-RK2-A910"));
        Assert.Equal(fromRwd.Ecu, fromBin.Ecu);
    }
}
