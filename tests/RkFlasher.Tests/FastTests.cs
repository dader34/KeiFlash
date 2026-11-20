using System.Collections.Generic;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace RkFlasher.Tests;

/// <summary>
/// The fast read/write clients against the emulated ECM. The annexes
/// themselves are proven in tl-ecu on the real boot block and app image
/// (tools/test_annex_read.py, test_annex_write.py); what is proven here is
/// this side of the wire: the codec, the request shapes, the planning, and
/// every way a session can end.
/// </summary>
public sealed class FastTests
{
    // ------------------------------------------------------------- codec
    private static byte[] Synthetic()
    {
        byte[] d = new byte[2048];
        for (int i = 0; i < 1024; i++)
            d[i] = (byte)i;
        Array.Fill(d, (byte)0xFF, 1024, 1024);
        return d;
    }

    [Fact]
    public void TheEncoderMakesTheSameChoicesAsTheEcm()
    {
        // Vector from tl-ecu tools/fastread.py encode(), which the emulator
        // proof compares byte for byte with the ECM-side encoder.
        var (stream, used) = RkPack.Encode(Synthetic(), 0x802);
        Assert.Equal(2048, used);
        Assert.Equal(328, stream.Length);
        Assert.Equal("7F000102030405060708090A0B0C0D0E", Convert.ToHexString(stream, 0, 16));
        Assert.Equal("BF42BF42BF42BF42BF429E42", Convert.ToHexString(stream, stream.Length - 12, 12));
        Assert.Equal(Synthetic(), RkPack.Decode(stream));
    }

    [Fact]
    public void PackedDataRoundTripsWhateverItIs()
    {
        var rng = new Random(7);
        foreach (int size in new[] { 1, 2, 3, 4, 100, 2048, 5000 })
        {
            byte[] noise = new byte[size];
            rng.NextBytes(noise);
            byte[] mixed = (byte[])noise.Clone();
            for (int i = size / 3; i < 2 * size / 3; i++)
                mixed[i] = (byte)(i % 5);
            foreach (byte[] data in new[] { noise, mixed, new byte[size] })
            {
                int pos = 0;
                while (pos < data.Length)                      // as a reader walks a range
                {
                    var (stream, used) = RkPack.Encode(data.AsSpan(pos), 0x7FF);
                    Assert.InRange(used, 1, data.Length - pos);
                    Assert.True(stream.Length <= 0x7FF);
                    Assert.Equal(data.AsSpan(pos, used).ToArray(), RkPack.Decode(stream));
                    pos += used;
                }
            }
        }
    }

    [Theory]
    [InlineData("05AABB")]              // literal run longer than the stream
    [InlineData("00AA80")]              // match without its distance
    [InlineData("00AA8005")]            // distance beyond what is decoded
    [InlineData("00AAC00000")]          // distance zero
    public void ADamagedStreamIsRefused(string hex)
    {
        Assert.Throws<RkFlasherException>(() => RkPack.Decode(Convert.FromHexString(hex)));
    }

    // -------------------------------------------------------------- read
    private static byte[] AppImage(int salt = 0)
    {
        byte[] app = RwdFixture.PlainImage();
        var rng = new Random(11 + salt);
        byte[] code = new byte[0x3000];
        rng.NextBytes(code);
        code.CopyTo(app, 0x1A0000 - 0x20000);                   // something that does not pack
        Array.Fill(app, (byte)0xFF, 0x1C0000 - 0x20000, 0x20000);   // a blank block
        return RkRomChecksum.Fix(app);
    }

    private static Bench FastBench(byte[] app)
    {
        var bench = new Bench();
        bench.Emu.FastAnnex = true;
        bench.Emu.App = (byte[])app.Clone();
        return bench;
    }

    private static byte Expected(byte[] app, uint a) =>
        a >= 0x20000 ? app[a - 0x20000] : Bench.At(a);

    [Fact]
    public void AStockImageSaysNoToTheProbe()
    {
        using var bench = new Bench();
        bench.Unlock();
        Assert.False(RkFastRead.IsSupported(bench.Uds));
        Assert.Equal(new byte[] { Bench.At(0x100) }, RkRead.ReadMemory(bench.Uds, 0x100, 1));   // still fine
    }

    [Fact]
    public void TheProbeNeedsTheGrantLikeEveryRead()
    {
        byte[] app = AppImage();
        using var bench = FastBench(app);
        var ex = Assert.Throws<RkFlasherException>(() => RkFastRead.IsSupported(bench.Uds));
        Assert.Contains("NRC 33", ex.Message);
        bench.Unlock();
        Assert.True(RkFastRead.IsSupported(bench.Uds));
    }

    [Fact]
    public void WideReadsAnswerExactlyWhatWasAsked()
    {
        byte[] app = AppImage();
        using var bench = FastBench(app);
        bench.Unlock();
        foreach (var (addr, n) in new[] { (0x20000u, 1), (0x1A0000u, 0x800), (0x1FF800u, 0x800), (0x1FFFFu, 2), (0u, 7) })
        {
            byte[] got = RkFastRead.ReadRaw(bench.Uds, addr, n);
            Assert.Equal(Enumerable.Range(0, n).Select(i => Expected(app, addr + (uint)i)), got);
        }
        var ex = Assert.Throws<RkFlasherException>(() =>
        {
            bench.Uds.Send(new byte[] { 0x23, 0x23, 0x1F, 0xF8, 0x01, 0x08, 0x00 });   // crosses the end
            RkSecurity.CheckNegative(bench.Uds.Receive(1000), 0x23);
        });
        Assert.Contains("NRC 31", ex.Message);
    }

    [Fact]
    public void APackedDumpOfTheWholeMapMatchesByteForByte()
    {
        byte[] app = AppImage();
        using var bench = FastBench(app);
        bench.Unlock();
        using var ms = new MemoryStream();
        long last = 0;
        RkRead.DumpResult r = RkFastRead.DumpRom(bench.Uds, 0, RkRead.FlashEnd, ms,
            progress: (done, total) => { Assert.True(done > last && done <= total); last = done; });
        byte[] dump = ms.ToArray();
        Assert.Equal(0x200000, r.Bytes);
        Assert.Equal(0x200000, dump.Length);
        for (uint a = 0; a < RkRead.FlashEnd; a += 97)
            Assert.Equal(Expected(app, a), dump[a]);
        Assert.Equal(app, dump[0x20000..]);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(dump)), r.Sha256);
        // far fewer requests than the 524,288 of the stock walk
        Assert.True(bench.Emu.Services.Count(s => s == 0x23) < 2000);
    }

    [Fact]
    public void APackedReadStopsAtTheEndOfFlash()
    {
        byte[] app = AppImage();
        using var bench = FastBench(app);
        bench.Unlock();
        byte[] tail = RkFastRead.ReadPacked(bench.Uds, 0x1FFF00, 0xFFFF);
        Assert.Equal(app[^0x100..], tail);
    }

    // ------------------------------------------------------------- patch
    private const string PatchJson = @"{ ""name"": ""test"", ""built_from"": ""fixture"", ""runs"": [
        { ""address"": ""0x0214F4"", ""old"": ""00000000"", ""new"": ""48000101"" },
        { ""address"": ""0x1E0700"", ""old"": ""0000000000000000"", ""new"": ""1122334455667788"" } ] }";

    [Fact]
    public void ThePatchLandsOnlyOnTheImageItWasBuiltFor()
    {
        RkFastPatch patch = RkFastPatch.Parse(PatchJson);
        byte[] plain = RwdFixture.PlainImage();
        Assert.Null(patch.WhyNot(plain));
        Assert.False(patch.IsInstalled(plain));

        byte[] patched = patch.Apply(plain);
        Assert.True(patch.IsInstalled(patched));
        Assert.True(RkRomChecksum.IsValid(patched));            // region 1 was touched and rebalanced
        Assert.Equal("already installed", patch.WhyNot(patched));
        Assert.Equal(Convert.FromHexString("48000101"), patched[0x14F4..0x14F8]);
        // nothing else moved but the two balancing words
        int[] changed = Enumerable.Range(0, plain.Length).Where(i => plain[i] != patched[i]).ToArray();
        Assert.All(changed, i => Assert.True(
            (i >= 0x14F4 && i < 0x14F8) || (i >= 0x1C0700 && i < 0x1C0708)
            || i / 2 * 2 == RkRomChecksum.BalanceOffsets[0] || i / 2 * 2 == RkRomChecksum.BalanceOffsets[1]));

        byte[] other = (byte[])plain.Clone();
        other[0x1C0702] = 0x99;                                 // that space is in use
        Assert.Contains("differs", patch.WhyNot(other));
        Assert.Throws<RkFlasherException>(() => patch.Apply(other));
    }

    private const string PatchJsonV2 = @"{ ""name"": ""test v2"", ""built_from"": ""fixture"",
        ""annex_window"": [""0x1E0700"", ""0x1E0800""], ""runs"": [
        { ""address"": ""0x0214F4"", ""old"": ""00000000"", ""new"": ""481BF210"" },
        { ""address"": ""0x1E0700"", ""old"": ""000000000000000000000000"", ""new"": ""AABBCCDDEEFF001122334455"" } ] }";
    private const string PatchJsonV1 = @"{ ""name"": ""test v1"", ""built_from"": ""fixture"",
        ""annex_window"": [""0x1E0700"", ""0x1E0800""], ""runs"": [
        { ""address"": ""0x0214F4"", ""old"": ""00000000"", ""new"": ""481BF20C"" },
        { ""address"": ""0x1E0700"", ""old"": ""0000000000000000"", ""new"": ""1122334455667788"" } ] }";

    [Fact]
    public void AnOlderPatchIsReplacedByTheCurrentOne()
    {
        // The fixture image is zeros where a real one is blank flash, so the
        // window is made blank first, as it is in every stock image.
        byte[] stock = RwdFixture.PlainImage();
        Array.Fill(stock, (byte)0xFF, 0x1E0700 - 0x20000, 0x100);
        stock = RkRomChecksum.FixBoth(stock);
        const string blank = "FFFFFFFFFFFFFFFFFFFFFFFF";
        RkFastPatch v1 = RkFastPatch.Parse(PatchJsonV1.Replace("0000000000000000", "FFFFFFFFFFFFFFFF"));
        RkFastPatch v2 = RkFastPatch.Parse(PatchJsonV2.Replace("000000000000000000000000", blank));

        byte[] old = v1.Apply(stock);
        Assert.False(v2.IsInstalled(old));
        Assert.True(v2.HasOlderVersion(old));
        Assert.Null(v2.WhyNot(old));
        Assert.Equal(v2.Apply(stock), v2.Apply(old));           // as if the old one had never been there
        Assert.False(v2.HasOlderVersion(stock));
        Assert.False(v2.HasOlderVersion(v2.Apply(stock)));

        byte[] foreign = (byte[])stock.Clone();
        foreign[0x14F4] = 0x38;                                 // not a branch into the window
        Assert.Contains("differs", v2.WhyNot(foreign));
        foreign = (byte[])stock.Clone();
        new byte[] { 0x48, 0x00, 0x10, 0x00 }.CopyTo(foreign, 0x14F4);   // a branch, but elsewhere
        Assert.Contains("differs", v2.WhyNot(foreign));
    }

    [Fact]
    public void TheShippedPatchFileParses()
    {
        // one patch file per program version; each has the same four runs
        var paths = RkFastPatch.FindAll();
        if (paths.Count == 0)
            return;                                             // run from a checkout without defs/
        foreach (string path in paths)
        {
            RkFastPatch patch = RkFastPatch.Load(path);
            Assert.Equal(4, patch.Runs.Count);
            Assert.Contains(patch.Runs, r => r.Address == 0x214F4 && r.Old.Length == 4);
        }
        RkFastPatch a960 = RkFastPatch.Load(paths.Single(x => x.Contains("a960")));
        Assert.Contains(a960.Runs, r => r.Address == 0x18F41C && r.Old.Length == 4);
        RkFastPatch p3070 = RkFastPatch.Load(paths.Single(x => x.Contains("3070")));
        Assert.Contains(p3070.Runs, r => r.Address == 0x1901F0 && r.Old.Length == 4);
    }

    [Fact]
    public void TheShippedPatchFitsTheRealStockImage()
    {
        // Needs the tl-ecu checkout next to this one (Honda data is not in git).
        string patchPath = RkFastPatch.FindAll().FirstOrDefault(x => x.Contains("a960"));
        string stock = patchPath is null ? null : Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(patchPath), "..", "..", "tl-ecu", "data", "37805-RK2-A960-M5.bin"));
        if (stock is null || !File.Exists(stock))
            return;
        RkFastPatch patch = RkFastPatch.Load(patchPath);
        byte[] plain = File.ReadAllBytes(stock);
        Assert.True(RkRomChecksum.IsValid(plain));
        Assert.Equal(plain, RkRomChecksum.FixBoth(plain));      // stock words are already the balance
        Assert.Null(patch.WhyNot(plain));

        byte[] patched = patch.Apply(plain);
        Assert.True(RkRomChecksum.IsValid(patched));
        Assert.True(patch.IsInstalled(patched));
        int differing = Enumerable.Range(0, plain.Length).Count(i => plain[i] != patched[i]);
        Assert.InRange(differing, 1000, patch.Runs.Sum(r => r.New.Length) + 4);
        // the launcher hook: the app entry no longer starts with mflr r0
        Assert.NotEqual(Convert.FromHexString("7C0802A6"), patched[0x14F4..0x14F8]);
    }

    // ------------------------------------------------------------- write
    private static (Bench Bench, RkFlashImage Image, byte[] Current) WriteBench(Func<byte[], byte[]> edit)
    {
        string rwd = RwdFixture.Write();
        var image = new RkFlashImage(rwd);
        byte[] current = AppImage();
        byte[] target = RkRomChecksum.Fix(edit((byte[])current.Clone()));
        image.ReplacePlain(target);
        var bench = FastBench(current);
        bench.Emu.FlashImage = image;
        return (bench, image, current);
    }

    private static byte[] TuneEdit(byte[] app)
    {
        for (int i = 0; i < 300; i++)
            app[0x1A4000 - 0x20000 + i] ^= 0x5A;                // one calibration block
        return app;
    }

    [Fact]
    public void ATuneChangeRewritesOnlyTheBlocksThatDiffer()
    {
        var (bench, image, current) = WriteBench(TuneEdit);
        using (bench)
        {
            bench.Unlock();
            Assert.True(RkFastWrite.Enter(bench.Uds));
            Assert.True(bench.Emu.FastKernel);
            int steps = 0;
            RkFastWrite.Result r = RkFastWrite.Flash(bench.Uds, image, current, progress: (d, t) => steps++);

            Assert.True(r.Fast);
            // the edited block plus the last one, which holds the balancing word
            Assert.Equal(new[] { (0x1A0000u, 0x1C0000u), (0x1E0000u, 0x200000u) }, bench.Emu.ErasedRanges);
            Assert.Equal(2, r.Blocks);
            Assert.Equal(r.Pages, steps);
            Assert.Equal(image.Plain, bench.Emu.App);
            Assert.True(bench.Emu.AppPresent);
            Assert.True(bench.Emu.FastKernel);                  // verified, still in the kernel...
            Assert.True(RkFlash.RequestRestart(bench.Uds));
            Assert.False(bench.Emu.FastKernel);                 // ...until it is asked to restart
            Assert.Equal(r.PayloadBytes, bench.Emu.FastPayloadBytes);
            Assert.True(r.PayloadBytes < (long)r.Pages * RkFastWrite.Page);
            Assert.Equal(RwdFixture.TargetVersion, RkIdentify.ReadVersion(bench.Uds));
        }
    }

    [Fact]
    public void WithNothingKnownEveryBlockIsRewrittenAndBlankPagesAreSkipped()
    {
        var (bench, image, _) = WriteBench(TuneEdit);
        using (bench)
        {
            bench.Unlock();
            Assert.True(RkFastWrite.Enter(bench.Uds));
            RkFastWrite.Result r = RkFastWrite.Flash(bench.Uds, image, null);

            Assert.Equal(new[] { (0x20000u, 0x200000u) }, bench.Emu.ErasedRanges);
            Assert.Equal(16, r.Blocks);
            Assert.Equal(960 - 64, r.Pages);                    // the blank block is not sent
            Assert.Equal(image.Plain, bench.Emu.App);
            Assert.True(bench.Emu.AppPresent);
        }
    }

    [Fact]
    public void TheSameImageIsNotWrittenAgain()
    {
        var (bench, image, _) = WriteBench(app => app);
        using (bench)
        {
            bench.Unlock();
            Assert.True(RkFastWrite.Enter(bench.Uds));
            RkFastWrite.Result r = RkFastWrite.Flash(bench.Uds, image, image.Plain);
            Assert.Equal(0, r.Blocks);
            Assert.Empty(bench.Emu.ErasedRanges);
            Assert.True(bench.Emu.AppPresent);
            // not even the arming erase: it would leave the ECM in its boot block
            Assert.DoesNotContain((byte)0x31, bench.Emu.Services);
            Assert.DoesNotContain((byte)0x2E, bench.Emu.Services);
            Assert.True(RkFlash.RequestRestart(bench.Uds));
            Assert.True(bench.Emu.AppPresent);
        }
    }

    [Fact]
    public void AnImageWithoutTheAnnexIsLeftAlone()
    {
        using var bench = new Bench();
        bench.Unlock();
        Assert.False(RkFastWrite.Enter(bench.Uds));
        Assert.False(bench.Emu.FastKernel);
        Assert.True(bench.Emu.AppPresent);
        Assert.Equal(new byte[] { Bench.At(0x100) }, RkRead.ReadMemory(bench.Uds, 0x100, 1));
    }

    [Fact]
    public void ATurningEngineRefusesTheTrigger()
    {
        var (bench, _, _) = WriteBench(TuneEdit);
        using (bench)
        {
            bench.Emu.EngineRpm = 700;
            bench.Unlock();
            var ex = Assert.Throws<RkFlasherException>(() => RkFastWrite.Enter(bench.Uds));
            Assert.Contains("engine", ex.Message);
            Assert.False(bench.Emu.FastKernel);
        }
    }

    [Fact]
    public void TheTriggerNeedsTheGrant()
    {
        var (bench, _, _) = WriteBench(TuneEdit);
        using (bench)
        {
            var ex = Assert.Throws<RkFlasherException>(() => RkFastWrite.Enter(bench.Uds));
            Assert.Contains("NRC 33", ex.Message);
        }
    }

    [Fact]
    public void AWrongClaimAboutTheEcmIsCaughtByItsVerify()
    {
        var (bench, image, current) = WriteBench(TuneEdit);
        using (bench)
        {
            // The ECM does not hold what the caller thinks: one byte differs
            // in a block the plan will therefore not rewrite.
            bench.Emu.App[0x90000 - 0x20000] ^= 0x01;
            bench.Unlock();
            Assert.True(RkFastWrite.Enter(bench.Uds));
            var ex = Assert.Throws<RkFlasherException>(() => RkFastWrite.Flash(bench.Uds, image, current));
            Assert.Contains("NRC 72", ex.Message);
            Assert.Contains("boot block", ex.Message);
            Assert.False(bench.Emu.AppPresent);                 // stays in its boot block
            Assert.True(bench.Emu.FastKernel);
        }
    }

    [Fact]
    public void AKernelThatWasNotExtendedGetsTheStockTransfer()
    {
        var (bench, image, current) = WriteBench(TuneEdit);
        using (bench)
        {
            bench.Emu.FastHookBroken = true;
            bench.Unlock();
            Assert.True(RkFastWrite.Enter(bench.Uds));
            string said = "";
            RkFastWrite.Result r = RkFastWrite.Flash(bench.Uds, image, current, log: l => said += l + "\n");
            Assert.False(r.Fast);
            Assert.Contains("NOT extended", said);
            Assert.Empty(bench.Emu.ErasedRanges);
            Assert.Equal(image.Plain, bench.Emu.FlashedMemory);
            Assert.True(bench.Emu.AppPresent);
        }
    }

    [Fact]
    public void ThePlanCountsBlocksAndPages()
    {
        byte[] current = AppImage();
        byte[] target = RkRomChecksum.Fix(TuneEdit((byte[])current.Clone()));
        RkFastWrite.Plan plan = RkFastWrite.MakePlan(target, current);
        Assert.Equal(2, plan.BlockCount);
        Assert.Equal(new[] { (0x1A0000u, 0x1C0000u), (0x1E0000u, 0x200000u) }, plan.Erase);
        Assert.Equal(128, plan.PageCount);
        Assert.All(plan.Write, w => Assert.Equal(0u, w.Address & 0x7FF));

        target[5] ^= 1;                                         // checksum no longer zero
        Assert.Throws<RkFlasherException>(() => RkFastWrite.MakePlan(target, current));
        byte[] noise = new byte[0x800];
        new Random(3).NextBytes(noise);
        Assert.Same(noise, RkFastWrite.Pack(noise));            // does not shrink: sent plain
        Assert.True(RkFastWrite.Pack(new byte[0x800]).Length < 0x80);
    }
}

/// <summary>1 Mbit/s: the bench-only rate switch of both fast paths.</summary>
public sealed class FastRateTests
{
    private static byte[] App()
    {
        byte[] app = RwdFixture.PlainImage();
        new Random(21).NextBytes(app.AsSpan(0x1A0000 - 0x20000, 0x2000));
        return RkRomChecksum.Fix(app);
    }

    private static Bench FastBench(byte[] app)
    {
        var bench = new Bench();
        bench.Emu.FastAnnex = true;
        bench.Emu.App = (byte[])app.Clone();
        return bench;
    }

    [Fact]
    public void AFastDumpRunsAtOneMegabitAndComesBack()
    {
        byte[] app = App();
        using var bench = FastBench(app);
        bench.Unlock();
        ICanLink link = bench.Bus.TesterLink;
        Assert.True(RkFastRate.SwitchApp(bench.Uds, link, RkFastRate.High));
        Assert.Equal(1_000_000, bench.Bus.EcuRate);
        Assert.Equal(1_000_000, bench.Bus.TesterRate);

        using var ms = new MemoryStream();
        RkFastRead.DumpRom(bench.Uds, 0x20000, RkRead.FlashEnd, ms);
        Assert.Equal(app, ms.ToArray());

        Assert.True(RkFastRate.SwitchApp(bench.Uds, link, RkFastRate.Normal));
        Assert.Equal(500_000, bench.Bus.EcuRate);
        Assert.Equal(500_000, bench.Bus.TesterRate);
        Assert.Equal(new byte[] { app[0] }, RkFastRead.ReadRaw(bench.Uds, 0x20000, 1));
    }

    [Fact]
    public void AnEcmThatRefusesStaysAtItsRateAndSoDoesTheAdapter()
    {
        using var bench = FastBench(App());                     // not unlocked: NRC 33
        string said = "";
        Assert.False(RkFastRate.SwitchApp(bench.Uds, bench.Bus.TesterLink, RkFastRate.High, l => said += l));
        Assert.Contains("refused", said);
        Assert.Equal(500_000, bench.Bus.EcuRate);
        Assert.Equal(500_000, bench.Bus.TesterRate);
        bench.Unlock();                                         // and the link still works
        Assert.True(RkFastRead.IsSupported(bench.Uds));
    }

    [Fact]
    public void AStockImageRefusesTheRateChange()
    {
        using var bench = new Bench();
        bench.Unlock();
        Assert.False(RkFastRate.SwitchApp(bench.Uds, bench.Bus.TesterLink, RkFastRate.High));
        Assert.Equal(500_000, bench.Bus.TesterRate);
    }

    [Fact]
    public void AFastWriteAtOneMegabitVerifiesAndRestartsAtTheNormalRate()
    {
        string rwd = RwdFixture.Write();
        var image = new RkFlashImage(rwd);
        byte[] current = App();
        byte[] target = (byte[])current.Clone();
        target[0x1A4000 - 0x20000] ^= 0x42;
        image.ReplacePlain(RkRomChecksum.Fix(target));
        using var bench = FastBench(current);
        bench.Emu.FlashImage = image;
        ICanLink link = bench.Bus.TesterLink;
        bench.Unlock();
        Assert.True(RkFastWrite.Enter(bench.Uds));
        string said = "";
        RkFastWrite.Result r = RkFastWrite.Flash(bench.Uds, image, current, l => said += l + "\n",
            highSpeedLink: link);
        Assert.True(r.Fast);
        Assert.Contains("1,000,000", said);
        Assert.Equal(1_000_000, bench.Bus.TesterRate);
        Assert.Equal(image.Plain, bench.Emu.App);

        // the caller's ending: restart at the fast rate, then the adapter goes back
        Assert.True(RkFlash.RequestRestart(bench.Uds));
        RkFastRate.AdapterToNormal(link);
        Assert.Equal(500_000, bench.Bus.TesterRate);
        Assert.Equal(500_000, bench.Bus.EcuRate);
        Assert.Equal(RwdFixture.TargetVersion, RkIdentify.ReadVersion(bench.Uds));
    }

    [Fact]
    public void TheBusLosesFramesAcrossDifferentRates()
    {
        using var bench = new Bench();
        ((IBitrateLink)bench.Bus.TesterLink).SetBitrate(1_000_000);
        Assert.Null(RkIdentify.ReadVersion(bench.Uds, 200));    // the ECM never hears the request
        ((IBitrateLink)bench.Bus.TesterLink).SetBitrate(500_000);
        Assert.NotNull(RkIdentify.ReadVersion(bench.Uds, 1000));
    }
}

/// <summary>Download format 0x11: pages that refer back to flash below them.</summary>
public sealed class FastHistoryTests
{
    /// <summary>An app image whose pages repeat material from earlier pages, as real code does.</summary>
    private static byte[] RepetitiveApp()
    {
        byte[] app = RwdFixture.PlainImage();
        var rng = new Random(5);
        byte[] phrase = new byte[0x300];
        rng.NextBytes(phrase);
        for (int at = 0x1A0000 - 0x20000; at < 0x1A8000 - 0x20000; at += 0x400)
        {
            phrase.CopyTo(app, at);                             // the same 0x300 bytes every 0x400...
            rng.NextBytes(app.AsSpan(at + 0x300, 0x100));       // ...then 0x100 fresh ones
        }
        return RkRomChecksum.Fix(app);
    }

    [Fact]
    public void PagesDecodeAgainstTheFlashBelowThemAndAreSmaller()
    {
        byte[] app = RepetitiveApp();
        var packer = new RkPack.HistoryPacker(app);
        long with = 0, without = 0;
        for (int lo = 0x1A0000 - 0x20000; lo < 0x1A8000 - 0x20000; lo += RkFastWrite.Page)
        {
            byte[] page = app.AsSpan(lo, RkFastWrite.Page).ToArray();
            byte[] stream = packer.Pack(lo);
            Assert.True(stream.Length <= RkFastWrite.Page);
            if (stream.Length < RkFastWrite.Page)
                Assert.Equal(page, RkPack.DecodeWithHistory(stream, app, lo));
            with += stream.Length;
            without += RkFastWrite.Pack(page).Length;
        }
        Assert.True(with * 2 < without, $"{with} with history, {without} without");
    }

    [Fact]
    public void AMatchNeverRunsFromFlashIntoThePageBeingWritten()
    {
        // Decoding against an image whose page (and everything above) is
        // still erased must give the same bytes: the ECM reads real flash.
        byte[] app = RepetitiveApp();
        var packer = new RkPack.HistoryPacker(app);
        for (int lo = 0x1A0000 - 0x20000; lo < 0x1A8000 - 0x20000; lo += RkFastWrite.Page)
        {
            byte[] stream = packer.Pack(lo);
            if (stream.Length == RkFastWrite.Page)
                continue;
            byte[] flash = (byte[])app.Clone();
            Array.Fill(flash, (byte)0xFF, lo, flash.Length - lo);
            Assert.Equal(app.AsSpan(lo, RkFastWrite.Page).ToArray(), RkPack.DecodeWithHistory(stream, flash, lo));
        }
    }

    [Fact]
    public void ADamagedStreamPadsInsteadOfFailing()
    {
        byte[] app = RepetitiveApp();
        byte[] page = RkPack.DecodeWithHistory(new byte[] { 0x01, 0xAA, 0xBB, 0xC5 }, app, 0x1000);
        Assert.Equal(0xAA, page[0]);
        Assert.Equal(0xBB, page[1]);
        Assert.All(page[2..], x => Assert.Equal(0xFF, x));
    }

    private static (Bench, RkFlashImage, byte[]) Session(bool history)
    {
        byte[] target = RepetitiveApp();
        var image = new RkFlashImage(RwdFixture.Write());
        image.ReplacePlain(target);
        byte[] current = RkRomChecksum.Fix(RwdFixture.PlainImage());
        var bench = new Bench();
        bench.Emu.FastAnnex = true;
        bench.Emu.FastHistory = history;
        bench.Emu.App = (byte[])current.Clone();
        bench.Emu.FlashImage = image;
        bench.Unlock();
        Assert.True(RkFastWrite.Enter(bench.Uds));
        return (bench, image, current);
    }

    [Fact]
    public void AFastWriteUsesTheHistoryFormatAndAnOlderAnnexGetsThePlainOne()
    {
        var (a, imageA, currentA) = Session(history: true);
        var (b, imageB, currentB) = Session(history: false);
        using (a)
        using (b)
        {
            RkFastWrite.Result withHistory = RkFastWrite.Flash(a.Uds, imageA, currentA);
            RkFastWrite.Result older = RkFastWrite.Flash(b.Uds, imageB, currentB);
            Assert.True(withHistory.Fast && older.Fast);
            Assert.Equal(imageA.Plain, a.Emu.App);
            Assert.Equal(imageB.Plain, b.Emu.App);
            Assert.True(withHistory.PayloadBytes < older.PayloadBytes,
                $"{withHistory.PayloadBytes} with history, {older.PayloadBytes} without");
        }
    }

    /// <summary>
    /// Not a unit test: with RK_REAL_APP naming a real app image and
    /// RK_STREAMS_OUT a file, writes every page's stream (address, length,
    /// bytes) so the tl-ecu reference decoder can check them.
    /// </summary>
    [Fact]
    public void RealImageStreamsForTheReferenceDecoder()
    {
        string src = Environment.GetEnvironmentVariable("RK_REAL_APP");
        string dst = Environment.GetEnvironmentVariable("RK_STREAMS_OUT");
        if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst))
            return;
        byte[] app = File.ReadAllBytes(src);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var packer = new RkPack.HistoryPacker(app);
        using var o = new BinaryWriter(File.Create(dst));
        foreach (var (addr, pages) in RkFastWrite.MakePlan(app, null).Write)
            for (int i = 0; i < pages.Count; i++)
            {
                int lo = (int)(addr - RkRomChecksum.Base) + RkFastWrite.Page * i;
                byte[] s = packer.Pack(lo);
                o.Write(lo);
                o.Write(s.Length);
                o.Write(s);
            }
        o.Write(-1);
        o.Write((int)sw.ElapsedMilliseconds);
    }
}

public sealed class FastLongRunTests
{
    [Fact]
    public void ARunOfMoreThan255PagesKeepsItsPlaceWhenTheSequenceByteWraps()
    {
        // 300 adjacent non-blank pages in one download: the 36 counter wraps
        // at 256, the page offsets must not.
        byte[] target = RwdFixture.PlainImage();
        var rng = new Random(9);
        int from = 0x80000 - 0x20000;
        for (int i = 0; i < 300; i++)
            rng.NextBytes(target.AsSpan(from + i * RkFastWrite.Page, 64));
        target = RkRomChecksum.Fix(target);
        var image = new RkFlashImage(RwdFixture.Write());
        image.ReplacePlain(target);
        using var bench = new Bench();
        bench.Emu.FastAnnex = true;
        bench.Emu.App = RkRomChecksum.Fix(RwdFixture.PlainImage());
        bench.Emu.FlashImage = image;
        bench.Unlock();
        Assert.True(RkFastWrite.Enter(bench.Uds));
        RkFastWrite.Result r = RkFastWrite.Flash(bench.Uds, image, null);
        Assert.True(r.Fast);
        Assert.Equal(target, bench.Emu.App);
    }
}

public sealed class RealPatchUpgradeCheck
{
    /// <summary>
    /// Not a unit test: with RK_OLD_APP (an app image carrying an older
    /// patch) and RK_NEW_APP (the same image freshly patched), checks that
    /// the shipped patch file upgrades the one into the other.
    /// </summary>
    [Fact]
    public void TheShippedPatchUpgradesARealOlderImage()
    {
        string oldPath = Environment.GetEnvironmentVariable("RK_OLD_APP");
        string newPath = Environment.GetEnvironmentVariable("RK_NEW_APP");
        if (string.IsNullOrEmpty(oldPath) || string.IsNullOrEmpty(newPath))
            return;
        string dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "defs", "rk2-a960-fastpatch.json")))
            dir = Path.GetDirectoryName(dir);
        RkFastPatch patch = RkFastPatch.Load(Path.Combine(dir, "defs", "rk2-a960-fastpatch.json"));
        byte[] old = File.ReadAllBytes(oldPath), want = File.ReadAllBytes(newPath);
        Assert.True(patch.HasOlderVersion(old));
        Assert.Equal(want, patch.Apply(old));
    }
}

public sealed class RecoveryModeTests
{
    [Fact]
    public void ABootBlockAnsweringIsRecoveryMode()
    {
        using var bench = new Bench(0x0E);
        bench.Emu.AppPresent = false;
        bench.Emu.BootVersion = "37805-RK2-A910";
        ICanLink link = bench.Bus.TesterLink;
        Assert.Equal("37805-RK2-A910", RkIdentify.ReadVersion(bench.Uds));
        var items = RkDataRead.ReadAll(link, 0x0E, null, 500);
        Assert.True(RkIdentify.InRecovery(link, 0x0E, items, 500));
    }

    [Fact]
    public void ARunningProgramIsNotAndIsNotAskedForASeed()
    {
        using var bench = new Bench(0x0E);
        bench.Emu.Dids[0xF110] = new byte[] { 0x0E, (byte)'3', (byte)'7' };
        ICanLink link = bench.Bus.TesterLink;
        var items = RkDataRead.ReadAll(link, 0x0E, null, 500);
        Assert.False(RkIdentify.InRecovery(link, 0x0E, items, 500));
        Assert.DoesNotContain((byte)0x27, bench.Emu.Services);
    }

    [Fact]
    public void AProgramWithoutTheHardwareIdentifierIsStillNotRecoveryMode()
    {
        using var bench = new Bench(0x0E);                          // F110 refused, but 27 41 offers a seed
        ICanLink link = bench.Bus.TesterLink;
        var items = RkDataRead.ReadAll(link, 0x0E, null, 500);
        Assert.False(RkIdentify.InRecovery(link, 0x0E, items, 500));
    }
}

public sealed class RealBinCheck
{
    /// <summary>Not a unit test: with RK_CHECK_BIN set, loads that bin the way Flash ECM does.</summary>
    [Fact]
    public void ARealBinLoadsAndCarriesTheShippedPatch()
    {
        string path = Environment.GetEnvironmentVariable("RK_CHECK_BIN");
        if (string.IsNullOrEmpty(path))
            return;
        RkFlashImage image = RkFlashImage.FromBin(path);
        Assert.Empty(image.Problems());
        Assert.Null(image.ChecksumNote);                        // checksums were already right
        string dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "defs", "rk2-a960-fastpatch.json")))
            dir = Path.GetDirectoryName(dir);
        RkFastPatch patch = RkFastPatch.Load(Path.Combine(dir, "defs", "rk2-a960-fastpatch.json"));
        Assert.True(patch.IsInstalled(image.Plain));
        Assert.Equal(File.ReadAllBytes(path), image.Plain);
    }
}

public sealed class RecoveryModeSessionTests
{
    [Fact]
    public void RecoveryIsRecognisedWhateverSessionTheBootBlockIsIn()
    {
        // Outside the extended session the boot block refuses 27 41 with
        // NRC 7F, not 12; both mean "no program here".
        using var bench = new Bench(0x0E);
        bench.Emu.AppPresent = false;
        bench.Emu.BootVersion = "37805-RK2-A910";
        ICanLink link = bench.Bus.TesterLink;
        bench.Uds.Send(new byte[] { 0x27, 0x41 });
        Assert.Equal(new byte[] { 0x7F, 0x27, 0x7F }, bench.Uds.Receive(500));
        var items = RkDataRead.ReadAll(link, 0x0E, null, 500);
        Assert.True(RkIdentify.InRecovery(link, 0x0E, items, 500));
    }
}

public sealed class SecurityLevelTests
{
    [Fact]
    public void KeysMatchTheRomVerifiedReference()
    {
        // tl-ecu tools/test_security_access.py: the same formulas, run against the ROM's own verifiers
        static int Rol(int x, int n) => ((x & 0xFFFF) << n | (x & 0xFFFF) >> (16 - n)) & 0xFFFF;
        static int Ror(int x, int n) => ((x & 0xFFFF) >> n | (x & 0xFFFF) << (16 - n)) & 0xFFFF;
        foreach (ushort s in new ushort[] { 0x0001, 0x1234, 0x4C1D, 0x8000, 0xFFFF })
        {
            Assert.Equal((ushort)((Rol(s + 0x2D33, 2) + ((s + 0xC266) & 0xFFFF) + 0xF293) & 0xFFFF), RkSecurity.Key03(s));
            Assert.Equal((ushort)((Rol(s + 0xB147, 3) * Ror(s + 0x25DA, 2)) & 0xFFFF), RkSecurity.Key05(s));
        }
        Assert.Equal(0xF2F142F5u, RkSecurity.Key41(0x12345678));
    }

    [Fact]
    public void AStockEcmAcceptsEveryLevel()
    {
        using var bench = new Bench();
        var said = new List<string>();
        var r = RkSecurity.CheckLevels(bench.Uds, RkFlashImage.Rk2SecurityKeys, said.Add, 500);
        Assert.Equal(new byte[] { 0x03, 0x05, 0x01, 0x41 }, r.Select(x => x.Level).ToArray());
        Assert.All(r, x => Assert.True(x.Accepted, x.Outcome));
        Assert.Equal(4, said.Count);
    }

    [Fact]
    public void AChangedReadKeyShowsOnLevel41Only()
    {
        using var bench = new Bench();
        bench.Emu.Key41Adder = 0x1234ABCD;                      // what a tuner's lock would look like
        var r = RkSecurity.CheckLevels(bench.Uds, RkFlashImage.Rk2SecurityKeys, null, 500);
        Assert.True(r.Single(x => x.Level == 0x03).Accepted);
        Assert.True(r.Single(x => x.Level == 0x05).Accepted);
        Assert.True(r.Single(x => x.Level == 0x01).Accepted);
        var l41 = r.Single(x => x.Level == 0x41);
        Assert.False(l41.Accepted);
        Assert.Contains("REFUSED", l41.Outcome);
        Assert.False(bench.Emu.Unlocked);
    }

    [Fact]
    public void AChangedLevel03ShowsThereAndTheRestStillWork()
    {
        using var bench = new Bench();
        bench.Emu.Level03Changed = true;
        var r = RkSecurity.CheckLevels(bench.Uds, RkFlashImage.Rk2SecurityKeys, null, 500);
        Assert.False(r.Single(x => x.Level == 0x03).Accepted);
        Assert.True(r.Single(x => x.Level == 0x05).Accepted);
        Assert.True(r.Single(x => x.Level == 0x41).Accepted);
    }
}

public sealed class PatchChoiceTests
{
    private const string ForA = @"{ ""name"": ""for A"", ""built_from"": ""a"", ""runs"": [
        { ""address"": ""0x0214F4"", ""old"": ""00000000"", ""new"": ""481BF210"" } ] }";
    private const string ForB = @"{ ""name"": ""for B"", ""built_from"": ""b"", ""runs"": [
        { ""address"": ""0x0214F4"", ""old"": ""11223344"", ""new"": ""481BF660"" } ] }";

    [Fact]
    public void ThePatchThatFitsTheImageIsChosen()
    {
        var patches = new List<RkFastPatch> { RkFastPatch.Parse(ForA), RkFastPatch.Parse(ForB) };
        byte[] a = RwdFixture.PlainImage();                              // zeros at the site: fits A
        byte[] b = (byte[])a.Clone();
        new byte[] { 0x11, 0x22, 0x33, 0x44 }.CopyTo(b, 0x14F4);         // fits B
        byte[] neither = (byte[])a.Clone();
        neither[0x14F4] = 0x99;

        Assert.Equal("for A", RkFastPatch.For(patches, a, out string why).Name);
        Assert.Null(why);
        Assert.Equal("for B", RkFastPatch.For(patches, b, out _).Name);
        Assert.Null(RkFastPatch.For(patches, neither, out why));
        Assert.NotNull(why);
        // an image that already carries one of them names that one
        byte[] patched = patches[1].Apply(RkRomChecksum.FixBoth(b));
        Assert.Equal("for B", RkFastPatch.For(patches, patched, out _).Name);
    }
}

public sealed class ShippedPatchesCheck
{
    /// <summary>
    /// Not a unit test: with RK_STOCK_A (stock A960 app bin) and RK_STOCK_B
    /// (stock 3070 app bin), checks that the shipped patch files each fit
    /// their own program and neither fits the other.
    /// </summary>
    [Fact]
    public void EachShippedPatchFitsOnlyItsOwnProgram()
    {
        string pa = Environment.GetEnvironmentVariable("RK_STOCK_A"), pb = Environment.GetEnvironmentVariable("RK_STOCK_B");
        if (string.IsNullOrEmpty(pa) || string.IsNullOrEmpty(pb))
            return;
        string dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "defs", "rk2-a960-fastpatch.json")))
            dir = Path.GetDirectoryName(dir);
        var patches = Directory.GetFiles(Path.Combine(dir, "defs"), "*fastpatch*.json").OrderBy(p => p)
            .Select(RkFastPatch.Load).ToList();
        Assert.Equal(2, patches.Count);
        byte[] a = File.ReadAllBytes(pa), b = File.ReadAllBytes(pb);
        RkFastPatch forA = RkFastPatch.For(patches, a, out _), forB = RkFastPatch.For(patches, b, out _);
        Assert.NotNull(forA);
        Assert.NotNull(forB);
        Assert.NotSame(forA, forB);
        Assert.NotNull(forA.WhyNot(b));
        Assert.NotNull(forB.WhyNot(a));
        byte[] patchedB = forB.Apply(b);
        Assert.True(RkRomChecksum.IsValid(patchedB));
        Assert.Same(forB, RkFastPatch.For(patches, patchedB, out _));
        Assert.Equal(File.ReadAllBytes(Environment.GetEnvironmentVariable("RK_PATCHED_B")), patchedB);
    }
}
