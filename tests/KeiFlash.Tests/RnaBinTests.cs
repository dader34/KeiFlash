using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace KeiFlash.Tests;

/// <summary>
/// A bare Civic 1.8 (37805-RNA) bin loads with the family's own constants and
/// encodes exactly as Honda's file does. The comparison with Honda's file uses
/// KEIFLASH_RNA_RWD and KEIFLASH_RNA_BIN (the same version) and is skipped when
/// they are not set.
/// </summary>
public sealed class RnaBinTests
{
    private static byte[] Image(string version = "37805-RNA-A680")
    {
        var plain = new byte[RkFlashImage.RnaSize];
        var rnd = new Random(7);
        rnd.NextBytes(plain);
        Encoding.ASCII.GetBytes(version).CopyTo(plain, 0x14F24);
        int sum = plain.Sum(b => b) & 0xFF;
        plain[0x100] = (byte)(plain[0x100] - sum);                 // balance the byte sum to zero
        return plain;
    }

    private static string Write(byte[] bytes)
    {
        string dir = Path.Combine(Path.GetTempPath(), "keiflash-rna-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "civic.bin");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void A_civic_bin_loads_with_the_family_constants()
    {
        RkFlashImage image = RkFlashImage.FromBin(Write(Image()));
        Assert.True(image.FromBareBin);
        Assert.True(image.IsRnaLayout);
        Assert.Equal(0x11, image.Ecu);
        Assert.Equal(0x8000u, image.Start);
        Assert.Equal(0xF8000u, image.Size);
        Assert.Empty(image.Problems());
        Assert.Equal((0x0090, 0x8304, 0x3584), image.KeysFor("37805-RNA-A640").Value);
        Assert.Null(image.KeysFor("37805-RK2-A960"));
    }

    [Fact]
    public void A_civic_bin_whose_bytes_do_not_sum_to_zero_is_refused()
    {
        byte[] plain = Image();
        plain[0x200] ^= 0x01;
        var ex = Assert.Throws<KeiFlashException>(() => RkFlashImage.FromBin(Write(plain)));
        Assert.Contains("sum", ex.Message);
    }

    [Fact]
    public void A_civic_sized_bin_without_a_civic_version_is_refused()
    {
        var ex = Assert.Throws<KeiFlashException>(() => RkFlashImage.FromBin(Write(new byte[RkFlashImage.RnaSize])));
        Assert.Contains("37805-RNA", ex.Message);
    }

    [Fact]
    public void A_stock_civic_bin_encodes_exactly_like_hondas_file()
    {
        string rwd = Environment.GetEnvironmentVariable("KEIFLASH_RNA_RWD");
        string bin = Environment.GetEnvironmentVariable("KEIFLASH_RNA_BIN");
        if (string.IsNullOrEmpty(rwd) || string.IsNullOrEmpty(bin))
            return;
        var honda = new RkFlashImage(rwd);
        RkFlashImage bare = RkFlashImage.FromBin(bin);
        Assert.Equal(honda.Stock, bare.Plain);
        Assert.Equal(honda.Rwd.Firmware, bare.Payload);
    }
}
