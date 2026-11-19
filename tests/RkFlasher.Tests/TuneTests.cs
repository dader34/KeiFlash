using System;
using System.IO;
using Xunit;

namespace RkFlasher.Tests;

/// <summary>
/// The tuning side: definitions parsing, ROM-address editing against the
/// real app layout, and the two save paths -- a checksum-balanced .bin, and
/// a rewritten .rwd that re-decodes cleanly through the scramble it shipped
/// with. Everything runs on the synthetic fixture, no ECM involved.
/// </summary>
public sealed class TuneTests
{
    /// <summary>
    /// Definitions in the shape calmap.py emits: scalars carry 0x-prefixed
    /// addresses, tables bare hex -- both must parse to the same ROM space.
    /// The table points at the axis/data the 2 MB fixture plants below.
    /// </summary>
    const string DefsJson = @"
    {
      ""name"": ""test defs"",
      ""base"": ""37820-RK2-A960"",
      ""scalars"": [
        { ""id"": ""rev"", ""name"": ""Rev limit"",
          ""rom"": ""0x1C56FA"", ""type"": ""be16"", ""unit"": ""rpm"", ""stock"": 6500,
          ""peers"": { ""X950"": 6750 }, ""confidence"": ""likely"" },
        { ""id"": ""cal_id"", ""name"": ""Calibration ID"",
          ""rom"": ""0x1D1D00"", ""type"": ""ascii14"", ""stock"": ""37805-RK2-A960"",
          ""confidence"": ""certain"" }
      ],
      ""tables"": [
        { ""id"": ""t_00E0200"", ""name"": ""Table @E0200"",
          ""axis_rom"": ""E0200"", ""axis_n"": 6, ""axis_unit"": ""rpm"",
          ""data_rom"": ""E020C"", ""data_words"": 6, ""cols"": 6, ""rows"": 1,
          ""value_min"": 10, ""value_max"": 300, ""confidence"": ""shape-only"" }
      ]
    }";

    static readonly RkCalDefs Defs = RkCalDefs.Parse(DefsJson);

    /// <summary>A 2 MB dump: 128 KB of boot block, then the app slice with an axis + body planted in region 2.</summary>
    static string WriteDump()
    {
        byte[] plain = RwdFixture.PlainImage();
        var axis = new ushort[] { 1000, 1100, 1200, 1300, 1400, 1500 };
        var data = new ushort[] { 10, 40, 90, 160, 250, 300 };
        for (int i = 0; i < 6; i++)
        {
            plain[0xC0200 + 2 * i] = (byte)(axis[i] >> 8);      // ROM 0xE0200
            plain[0xC0201 + 2 * i] = (byte)axis[i];
            plain[0xC020C + 2 * i] = (byte)(data[i] >> 8);      // ROM 0xE020C
            plain[0xC020D + 2 * i] = (byte)data[i];
        }
        var whole = new byte[0x200000];
        plain.CopyTo(whole, 0x20000);
        string dir = Path.Combine(Path.GetTempPath(), "rkflasher-tune-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "dump.bin");
        File.WriteAllBytes(path, whole);
        return path;
    }

    [Fact]
    public void DefsParseBothAddressStyles()
    {
        Assert.Equal("test defs", Defs.Name);
        Assert.Equal(2, Defs.Scalars.Count);
        Assert.Single(Defs.Tables);

        var rev = Defs.Scalars[0];
        Assert.Equal(0x1C56FAu, rev.Rom);
        Assert.Equal("be16", rev.Type);
        Assert.Equal(6500, rev.Stock);
        Assert.Equal(6750, rev.Peers["X950"]);

        var calId = Defs.Scalars[1];
        Assert.Equal(0x1D1D00u, calId.Rom);
        Assert.Equal("ascii14", calId.Type);         // string stock is simply not a ushort
        Assert.Equal(0, calId.Stock);

        var table = Defs.Tables[0];
        Assert.Equal(0xE0200u, table.AxisRom);       // bare hex == 0x-prefixed space
        Assert.Equal(0xE020Cu, table.DataRom);
        Assert.Equal(6, table.AxisN);
        Assert.Equal("shape-only", table.Confidence);
    }

    [Fact]
    public void ABinOpensWithTheAppSlicedOut()
    {
        RkTuneImage tune = RkTuneImage.OpenBin(WriteDump());
        Assert.Null(tune.Source);
        // plain offset 0xC0000 == ROM 0xE0000: the fixture's version needle.
        Assert.Equal(RwdFixture.SourceVersion, tune.GetAscii(0xE0000u, 16));
        Assert.Equal((ushort)1000, tune.GetU16(0xE0200u));
    }

    [Fact]
    public void AWrongSizedBinIsRefused()
    {
        string path = Path.Combine(Path.GetTempPath(), "rkflasher-tune-" + Guid.NewGuid().ToString("N")[..8] + ".bin");
        File.WriteAllBytes(path, new byte[12345]);
        var ex = Assert.Throws<RkFlasherException>(() => RkTuneImage.OpenBin(path));
        Assert.Contains("expected a 2 MB dump", ex.Message);
    }

    [Fact]
    public void TableReadFollowsTheDefs()
    {
        RkTuneImage tune = RkTuneImage.OpenBin(WriteDump());
        (ushort[] axis, ushort[] data) = tune.ReadTable(Defs.Tables[0]);
        Assert.Equal(new ushort[] { 1000, 1100, 1200, 1300, 1400, 1500 }, axis);
        Assert.Equal(new ushort[] { 10, 40, 90, 160, 250, 300 }, data);
    }

    [Fact]
    public void ScalarEditsBalanceTheChecksumOnSave()
    {
        RkTuneImage tune = RkTuneImage.OpenBin(WriteDump());
        tune.SetU16(0x1C56FAu, 6750);                       // region 2: balanceable
        tune.SetAscii(0xE0100u, 16, "37820-RK2-TUNE");
        Assert.Equal(2, tune.Changes.Count);

        string bin = Path.ChangeExtension(WriteDump(), ".tuned.bin");
        tune.SaveBin(bin);

        Assert.True(RkRomChecksum.IsValid(File.ReadAllBytes(bin)));
        RkTuneImage reloaded = RkTuneImage.OpenBin(bin);
        Assert.Equal((ushort)6750, reloaded.GetU16(0x1C56FAu));
        Assert.Equal("37820-RK2-TUNE", reloaded.GetAscii(0xE0100u, 16).TrimEnd('\0'));
    }

    [Fact]
    public void ARegion1EditIsRefusedAtSave()
    {
        RkTuneImage tune = RkTuneImage.OpenBin(WriteDump());
        tune.SetU16(0x40000u, 1);                            // region 1: no balancing word exists
        string bin = Path.ChangeExtension(WriteDump(), ".bad.bin");
        Assert.Throws<RkFlasherException>(() => tune.SaveBin(bin));
        Assert.False(File.Exists(bin));
    }

    [Fact]
    public void ATunedRwdRoundTripsThroughTheScramble()
    {
        string original = RwdFixture.Write();
        RkTuneImage tune = RkTuneImage.OpenRwd(original);
        Assert.NotNull(tune.Source);
        Assert.True(ReferenceEquals(tune.Source.Plain, tune.Plain));  // edits are shared, not forked

        tune.SetU16(0x1C56FAu, 6750);
        string tunedRwd = Path.Combine(Path.GetDirectoryName(original)!, "tuned.rwd");
        tune.SaveRwd(tunedRwd);

        // The rewritten file must decode like the original shipped one.
        Assert.False(File.ReadAllBytes(tunedRwd).AsSpan().SequenceEqual(File.ReadAllBytes(original)));
        var image = new RkFlashImage(tunedRwd);
        Assert.Empty(image.Problems());                      // checksum + scramble round-trip
        Assert.Equal((0x1234, 0xAA55, 0x1111), image.KeysFor(RwdFixture.SourceVersion).Value);

        RkTuneImage reloaded = RkTuneImage.OpenRwd(tunedRwd);
        Assert.Equal((ushort)6750, reloaded.GetU16(0x1C56FAu));
        Assert.Equal(RwdFixture.SourceVersion, reloaded.GetAscii(0xE0000u, 16));   // untouched needle
    }

    [Fact]
    public void SaveRwdOnABareBinIsRefused()
    {
        RkTuneImage tune = RkTuneImage.OpenBin(WriteDump());
        var ex = Assert.Throws<RkFlasherException>(() =>
            tune.SaveRwd(Path.ChangeExtension(WriteDump(), ".rwd")));
        Assert.Contains("did not come from a rewrite file", ex.Message);
    }

    [Fact]
    public void ATunedRwdFlashesThroughTheEmulator()
    {
        // The full chain the tuning side promises: edit, save a rewrite file,
        // flash it -- and the tuned word is what lands in the ECM.
        string original = RwdFixture.Write();
        RkTuneImage tune = RkTuneImage.OpenRwd(original);
        tune.SetU16(0x1C56FAu, 6750);
        string tunedRwd = Path.Combine(Path.GetDirectoryName(original)!, "flash-tuned.rwd");
        tune.SaveRwd(tunedRwd);

        var image = new RkFlashImage(tunedRwd);
        Assert.Empty(image.Problems());
        using var bench = new Bench();
        bench.Emu.FlashImage = image;

        long sent = RkFlash.Flash(bench.Uds, image);

        Assert.Equal((long)image.Size, sent);
        int off = (int)(0x1C56FA - RkRomChecksum.Base);
        Assert.Equal(6750, (bench.Emu.FlashedMemory[off] << 8) | bench.Emu.FlashedMemory[off + 1]);
    }
}
