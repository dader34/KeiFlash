using System;
using System.IO;
using Xunit;

namespace KeiFlash.Tests;

/// <summary>Switching the rear sensor and catalyst trouble codes off in an image.</summary>
public sealed class DtcOffTests
{
    private static void Put(byte[] app, int at, uint word)
    {
        app[at] = (byte)(word >> 24);
        app[at + 1] = (byte)(word >> 16);
        app[at + 2] = (byte)(word >> 8);
        app[at + 3] = (byte)word;
    }

    /// <summary>One registration as the program writes it: group, level, code, 0, fault number, call.</summary>
    private static void Register(byte[] app, int at, ushort code, ushort level)
    {
        Put(app, at, 0x38E000A1);                // li r7, group
        Put(app, at + 4, 0x38C00000u | level);   // li r6, level
        Put(app, at + 8, 0x38A00000u | code);    // li r5, code
        Put(app, at + 12, 0x38800000);           // li r4, 0
        Put(app, at + 16, 0x3860007D);           // li r3, fault number
        Put(app, at + 20, 0x48000101);           // bl
    }

    private static byte[] Program(ushort level = 2, int copiesOfFirst = 1)
    {
        byte[] app = new byte[RkRomChecksum.AppSize];
        int at = 0xF0000 - (int)RkRomChecksum.Base;
        foreach (ushort code in RkDtcOff.Codes)
        {
            Register(app, at, code, level);
            at += 0x400;
        }
        for (int i = 1; i < copiesOfFirst; i++, at += 0x400)
            Register(app, at, RkDtcOff.Codes[0], level);
        Register(app, at, 0x0122, 2);            // a fault that must stay on
        return RkRomChecksum.FixBoth(app);
    }

    [Fact]
    public void Apply_sets_the_six_levels_to_zero_and_nothing_else()
    {
        byte[] stock = Program();
        Assert.True(RkDtcOff.IsSupported(stock));
        Assert.False(RkDtcOff.IsApplied(stock));

        byte[] off = RkDtcOff.Apply(stock);

        Assert.True(RkDtcOff.IsApplied(off));
        Assert.True(RkRomChecksum.IsValid(off));
        int changed = 0;
        for (int i = 0; i < stock.Length - 8; i++)
            if (stock[i] != off[i])
                changed++;
        Assert.Equal(6, changed);                // one byte per code: 02 -> 00
        foreach (int site in RkDtcOff.Sites(off, 0x0122))
            Assert.Equal(2, off[site + 3]);
    }

    [Fact]
    public void Applying_twice_changes_nothing_more()
    {
        byte[] off = RkDtcOff.Apply(Program());
        Assert.Equal(off, RkDtcOff.Apply(off));
    }

    [Fact]
    public void A_program_without_the_registrations_is_not_supported()
    {
        byte[] blank = RkRomChecksum.FixBoth(new byte[RkRomChecksum.AppSize]);
        Assert.False(RkDtcOff.IsSupported(blank));
        Assert.Throws<KeiFlashException>(() => RkDtcOff.Apply(blank));
    }

    [Fact]
    public void A_code_registered_twice_or_at_another_level_is_left_alone()
    {
        Assert.False(RkDtcOff.IsSupported(Program(copiesOfFirst: 2)));
        Assert.False(RkDtcOff.IsSupported(Program(level: 1)));
    }

    /// <summary>
    /// With KEIFLASH_DTC_STOCK and KEIFLASH_DTC_OFF naming a real app image
    /// and the same image patched by the reference tool, the two patchers
    /// must agree byte for byte. Skipped when the variables are not set.
    /// </summary>
    [Fact]
    public void Matches_the_reference_tool_on_a_real_image()
    {
        string a = Environment.GetEnvironmentVariable("KEIFLASH_DTC_STOCK");
        string b = Environment.GetEnvironmentVariable("KEIFLASH_DTC_OFF");
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return;
        Assert.Equal(File.ReadAllBytes(b), RkDtcOff.Apply(File.ReadAllBytes(a)));
        Assert.True(RkDtcOff.IsApplied(File.ReadAllBytes(b)));
    }
}
