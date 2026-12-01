using System;

namespace KeiFlash;

/// <summary>
/// Which kind of engine computer answered, from the program version it
/// reports (F181). Everything beyond identify, trouble codes and standard
/// live data is built for one family: the 3.7 TL's 37805-RK2 (MPC5554).
/// Other families are named so the user knows what is connected, and the
/// family-specific features are kept off for them, except where noted:
/// the Civic 1.8 also gets reads (its own level-41 key) and flashing.
/// </summary>
public sealed record RkFamily(string Prefix, string Name, bool Full, bool StockFlash = false,
    RkSecurity.Level41 ReadKeys = null, uint ReadEnd = RkRead.FlashEnd)
{
    private static readonly RkFamily[] Known =
    {
        new("37805-RK2", "Acura TL 3.7 (RK2)", true),
        new("37805-RK1", "Acura TL 3.5 (RK1)", false),
        new("37805-RNA", "Honda Civic 1.8 (RNA)", false, StockFlash: true,
            ReadKeys: RkSecurity.RnaLevel41, ReadEnd: RnaFlashEnd),
    };

    /// <summary>The Civic 1.8's flash: 1 MB, boot block 0x0-0x7FFF, program 0x8000 up.</summary>
    public const uint RnaFlashEnd = 0x100000;

    /// <summary>True for a family outside the TL's set that can still be read.</summary>
    public bool Reads => ReadKeys is not null;

    /// <summary>The family of a reported version; an unknown family when nothing matches; null for no version.</summary>
    public static RkFamily Of(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;
        string v = version.Trim('\0', ' ', '.');
        foreach (RkFamily f in Known)
            if (v.StartsWith(f.Prefix, StringComparison.OrdinalIgnoreCase))
                return f;
        return new RkFamily(v.Length >= 9 ? v[..9] : v, "an ECM KeiFlash does not know", false);
    }

    /// <summary>The log line for a family that only gets the basic features.</summary>
    public string Limits => StockFlash
        ? Name + ": identify, trouble codes, standard live data, reading"
          + (Reads ? "" : " (off)") + ", and flashing Honda's rewrite files or a modified image of this ECM's "
          + "own layout. The security check and the fast flash are built for the TL 3.7 (37805-RK2) and stay "
          + "off for this ECM."
        : Name + ": identify, trouble codes and standard live data only. Reading, flashing and the security check "
          + "are built for the TL 3.7 (37805-RK2) and stay off for this ECM.";
}
