using System;
using System.Collections.Generic;

namespace KeiFlash;

/// <summary>
/// Switches the rear oxygen sensor and catalyst trouble codes off in an RK2
/// program.
///
/// Every monitor registers its fault with the ECM's fault manager by a
/// short run of instructions that loads the code into r5 and a level into
/// r6 (stock 2) before the call. With level 0 the manager never stores the
/// code, never reports it as pending and does not count it for the lamp;
/// nothing else about the monitor changes. The sites are found by pattern,
/// so this needs no per-version addresses.
/// </summary>
public static class RkDtcOff
{
    /// <summary>Rear sensor voltage low, rear sensor stuck lean, catalyst efficiency; both banks.</summary>
    public static readonly ushort[] Codes = { 0x0137, 0x0157, 0x2270, 0x2272, 0x0420, 0x0430 };

    private const uint LiR5 = 0x38A00000, LiR6 = 0x38C00000;
    private const int ScanStart = 0x60000 - (int)RkRomChecksum.Base, ScanEnd = 0x1A0000 - (int)RkRomChecksum.Base;

    private static uint Word(byte[] app, int at) =>
        (uint)((app[at] << 24) | (app[at + 1] << 16) | (app[at + 2] << 8) | app[at + 3]);

    /// <summary>Image offsets of the `li r6, level` of each registration of one code.</summary>
    public static List<int> Sites(byte[] app, ushort code)
    {
        var found = new List<int>();
        uint want = LiR5 | code;
        for (int a = ScanStart; a < ScanEnd; a += 4)
        {
            if (Word(app, a) != want)
                continue;
            int call = -1;
            for (int k = 1; k < 8 && call < 0; k++)        // a call must follow closely
            {
                uint w = Word(app, a + 4 * k);
                if (w >> 26 == 18 && (w & 1) != 0)
                    call = a + 4 * k;
            }
            if (call < 0)
                continue;
            int level = -1;
            for (int k = -8; k < 8; k++)
            {
                int at = a + 4 * k;
                if (at < call && (Word(app, at) & 0xFFFF0000) == LiR6)
                    level = at;
            }
            if (level >= 0)
                found.Add(level);
        }
        return found;
    }

    /// <summary>
    /// The level site of each of the given codes, or null when this is not
    /// a program the switch understands (a code missing, registered twice,
    /// or at a level other than the stock 2 or the patched 0).
    /// </summary>
    private static int[] AllSites(byte[] app, IReadOnlyList<ushort> codes)
    {
        if (app is null || app.Length != RkRomChecksum.AppSize)
            return null;
        var sites = new int[codes.Count];
        for (int i = 0; i < codes.Count; i++)
        {
            List<int> s = Sites(app, codes[i]);
            if (s.Count != 1)
                return null;
            uint level = Word(app, s[0]) & 0xFFFF;
            if (level != 2 && level != 0)
                return null;
            sites[i] = s[0];
        }
        return sites;
    }

    /// <summary>True when every one of these codes can be found in this program.</summary>
    public static bool IsSupported(byte[] app, IReadOnlyList<ushort> codes = null) => AllSites(app, codes ?? Codes) is not null;

    /// <summary>True when every one of these codes is already off.</summary>
    public static bool IsApplied(byte[] app, IReadOnlyList<ushort> codes = null)
    {
        int[] sites = AllSites(app, codes ?? Codes);
        if (sites is null || sites.Length == 0)
            return false;
        foreach (int s in sites)
            if ((Word(app, s) & 0xFFFF) != 0)
                return false;
        return true;
    }

    /// <summary>Which of the known codes this program already has off.</summary>
    public static List<ushort> OffIn(byte[] app)
    {
        var off = new List<ushort>();
        foreach (ushort code in Codes)
            if (IsApplied(app, new[] { code }))
                off.Add(code);
        return off;
    }

    /// <summary>A copy with these codes off (all six by default) and the checksums rebalanced.</summary>
    public static byte[] Apply(byte[] app, IReadOnlyList<ushort> codes = null)
    {
        int[] sites = AllSites(app, codes ?? Codes)
            ?? throw new KeiFlashException("the trouble-code registrations were not found in this program");
        byte[] patched = (byte[])app.Clone();
        foreach (int s in sites)
        {
            patched[s + 2] = 0;
            patched[s + 3] = 0;
        }
        return RkRomChecksum.FixBoth(patched);
    }

    public static string Name(ushort code) => "P" + code.ToString("X4");
}
