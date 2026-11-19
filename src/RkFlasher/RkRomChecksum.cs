using System;

namespace RkFlasher;

/// <summary>
/// The app image's 16-bit word checksum, as the firmware's own verifier at
/// ROM 0x2ADDC checks it after a rewrite: the app region (0x20000, size
/// 0x1E0000) splits in two, and the big-endian word sum of each half must be
/// zero by itself. Each half carries a balancing word six bytes before its
/// end (0x05FFFA and 0x1FFFFA). Fix sets the second (calibration edits);
/// FixBoth sets both (code patches). Port of tl-ecu tools/HondaFlash/RomChecksum.cs.
/// </summary>
public static class RkRomChecksum
{
    public const uint Base = 0x20000;
    public const uint AppSize = 0x1E0000;

    /// <summary>The two zero-sum halves, as absolute addresses.</summary>
    public static (uint Start, uint End)[] Regions() =>
        new[] { (Base, 0x60000u), (0x60000u, Base + AppSize) };

    /// <summary>Word sums of both regions. image is the app slice (length AppSize).</summary>
    public static ushort[] Sums(byte[] image)
    {
        (uint, uint)[] regions = Regions();
        var sums = new ushort[regions.Length];
        for (int r = 0; r < regions.Length; r++)
        {
            uint sum = 0;
            for (uint i = regions[r].Item1 - Base; i < regions[r].Item2 - Base; i += 2)
                sum = (sum + (uint)((image[i] << 8) + image[i + 1])) & 0xFFFF;
            sums[r] = (ushort)sum;
        }
        return sums;
    }

    public static bool IsValid(byte[] image) =>
        image.Length == AppSize
        && Array.TrueForAll(Sums(image), s => s == 0);

    /// <summary>
    /// Returns a copy with region 2's balancing word rewritten so the region
    /// sums to zero. Throws when region 1 does not already sum to zero: the
    /// tuner only edits calibration (region 2), so an unbalanced region 1
    /// there means the image itself is wrong.
    /// </summary>
    public static byte[] Fix(byte[] image)
    {
        ushort[] sums = Sums(image);
        if (sums[0] != 0)
            throw new RkFlasherException(string.Format(
                "0x{0:X}-0x{1:X} does not sum to zero; this writer only rebalances the second region",
                Base, 0x60000));
        byte[] fixedImage = (byte[])image.Clone();
        int i = (int)AppSize - 6;
        ushort current = (ushort)((fixedImage[i] << 8) | fixedImage[i + 1]);
        ushort balance = (ushort)(0 - (ushort)(sums[1] - current));
        fixedImage[i] = (byte)(balance >> 8);
        fixedImage[i + 1] = (byte)balance;
        return fixedImage;
    }

    /// <summary>Image offsets of the two balancing words (0x05FFFA and 0x1FFFFA).</summary>
    public static readonly int[] BalanceOffsets = { 0x60000 - 6 - (int)Base, (int)AppSize - 6 };

    /// <summary>
    /// Rebalances both regions. Each ends `0000 <balance> 0000 0000`:
    /// region 1's word sits at 0x05FFFA (the boot block's sweep at 0x6EE0
    /// sums that region before it starts the app), region 2's at 0x1FFFFA.
    /// For code patches that touch region 1; a stock image comes back
    /// unchanged.
    /// </summary>
    public static byte[] FixBoth(byte[] image)
    {
        byte[] fixedImage = (byte[])image.Clone();
        for (int r = 0; r < BalanceOffsets.Length; r++)
        {
            int i = BalanceOffsets[r];
            ushort current = (ushort)((fixedImage[i] << 8) | fixedImage[i + 1]);
            ushort balance = (ushort)(0 - (ushort)(Sums(fixedImage)[r] - current));
            fixedImage[i] = (byte)(balance >> 8);
            fixedImage[i + 1] = (byte)balance;
        }
        return fixedImage;
    }
}
