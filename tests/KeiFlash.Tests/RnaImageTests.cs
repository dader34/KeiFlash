using System;
using Xunit;

namespace KeiFlash.Tests;

/// <summary>
/// Honda's rewrite files for the Civic 1.8 (37805-RNA). Uses a real file
/// named by KEIFLASH_RNA_RWD (for example 37805-RNA-A680-M1.rwd.gz); skipped
/// when it is not set.
/// </summary>
public sealed class RnaImageTests
{
    private static RkFlashImage Load()
    {
        string path = Environment.GetEnvironmentVariable("KEIFLASH_RNA_RWD");
        return string.IsNullOrEmpty(path) ? null : new RkFlashImage(path);
    }

    [Fact]
    public void A_stock_civic_file_passes_its_own_checks()
    {
        RkFlashImage image = Load();
        if (image is null)
            return;
        Assert.True(image.IsRnaLayout);
        Assert.Equal(0x11, image.Ecu);
        Assert.Empty(image.Problems());
        Assert.False(image.Modified);
        Assert.NotNull(image.KeysFor("37805-RNA-A640"));
        Assert.Equal((0x0090, 0x8304, 0x3584), image.KeysFor("37805-RNA-A640").Value);
    }

    [Fact]
    public void A_civic_image_with_a_wrong_byte_sum_is_refused()
    {
        RkFlashImage image = Load();
        if (image is null)
            return;
        byte[] plain = (byte[])image.Plain.Clone();
        plain[0x100] ^= 0x01;
        image.ReplacePlain(plain);
        Assert.Contains(image.Problems(), p => p.Contains("byte checksum"));
        Assert.True(image.Modified);
    }
}
