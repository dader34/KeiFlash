using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace KeiFlash;

/// <summary>
/// A rewrite file decoded and checked until it is ready for the wire: the
/// g2-g5 groups read out (ECU address, source versions, per-version security
/// keys, scramble keys), the firmware descrambled, and the plain image held
/// alongside the scrambled payload so a tuned bin can be re-encoded later.
/// Port of tl-ecu tools/HondaFlash/FlashImage.cs.
/// </summary>
public sealed class RkFlashImage
{
    public RwdFile Rwd { get; }
    public byte Ecu { get; }
    public List<string> Versions { get; }
    public List<(ushort K0, ushort K1, ushort K2)> SecurityKeys { get; }
    public byte[] FirmwareKeys { get; }
    public uint Start { get; }
    public uint Size { get; }

    /// <summary>The byte-per-byte substitution the writer must undo.</summary>
    public byte[] DecodeTable { get; }

    /// <summary>Its inverse: encode(plain) reproduces the file's scrambled bytes.</summary>
    public byte[] EncodeTable { get; }

    /// <summary>The descrambled image as it ships in the file.</summary>
    public byte[] Stock { get; }

    /// <summary>The image to write: the stock one until a bin is supplied or Plain is patched.</summary>
    public byte[] Plain { get; private set; }

    /// <summary>The bytes actually sent in the 36 transfer (scrambled on the wire).</summary>
    public byte[] Payload { get; private set; }

    public bool Modified => Rwd is null || !Payload.AsSpan().SequenceEqual(Rwd.Firmware);

    /// <summary>True for an image opened from a bare bin (no rewrite-file header).</summary>
    public bool FromBareBin => Rwd is null;

    /// <summary>
    /// Set when a bin's ROM checksum words were wrong and have been
    /// rebalanced on load: the two words that changed, for the log.
    /// </summary>
    public string ChecksumNote { get; private set; }

    // A bare bin applies to any ECM of its own family: the first ten
    // characters of the version it carries ("37805-RK2-").
    private string _family;

    /// <summary>The scramble and security constants every RK2 rewrite file carries.</summary>
    public static readonly byte[] Rk2FirmwareKeys = { 0xEC, 0x2D, 0xAA };
    public static readonly (ushort K0, ushort K1, ushort K2) Rk2SecurityKeys = (0x1234, 0xAA55, 0x1111);
    public const byte Rk2Ecu = 0x0E;

    /// <summary>Where the app image holds the version it reports (22 F1 81), as an image offset.</summary>
    public const int VersionOffset = 0x1D1D00 - 0x20000;

    /// <summary>
    /// The Civic 1.8 (37805-RNA) constants every one of Honda's files for it
    /// carries (A650-A680): ECM 0x11, image 0x8000+0xF8000, reflash keys
    /// 0090 8304 3584, scramble keys 41 36 36 applied as ((e ^ k2) + k1) - k0.
    /// </summary>
    public static readonly byte[] RnaFirmwareKeys = { 0x41, 0x36, 0x36 };
    public static readonly (ushort K0, ushort K1, ushort K2) RnaSecurityKeys = (0x0090, 0x8304, 0x3584);
    public const byte RnaEcu = 0x11;
    public const uint RnaStart = 0x8000, RnaSize = 0xF8000;
    private const string RnaScramble = "^+-";

    /// <summary>
    /// A plain image with no rewrite file around it: an app slice
    /// (0x1E0000 bytes, 0x20000 up) or a full 2 MB dump, whose boot block
    /// is dropped -- the reflash never writes below 0x20000.
    ///
    /// What a rewrite file would have supplied comes from the RK2 family's
    /// own constants: the reflash-level security keys (1234 AA55 1111, the
    /// same in every RK2 file) and the scramble keys of the A960 file. The
    /// ECM descrambles with whatever keys 2E F1 01 hands it -- its routine
    /// is ((e ^ k2) ^ k1) - k0 -- so the table below is the one it will
    /// apply. The version the image installs is read from the image itself.
    ///
    /// ROM checksum words that do not balance are corrected (both regions),
    /// and <see cref="ChecksumNote"/> says so.
    /// </summary>
    public static RkFlashImage FromBin(string binPath)
    {
        byte[] raw = File.ReadAllBytes(binPath);
        if (raw.Length == RnaSize)
            return FromRnaBin(raw);
        byte[] plain;
        if (raw.Length == RkRomChecksum.AppSize)
            plain = raw;
        else if (raw.Length == RkRomChecksum.Base + RkRomChecksum.AppSize)
            plain = raw[(int)RkRomChecksum.Base..];
        else
            throw new KeiFlashException(string.Format(
                "a bin must be the app image (0x{0:X} bytes) or a full dump (0x{1:X} bytes); this one is 0x{2:X}",
                RkRomChecksum.AppSize, RkRomChecksum.Base + RkRomChecksum.AppSize, raw.Length));
        return new RkFlashImage(plain);
    }

    /// <summary>
    /// A bare Civic 1.8 image (0x8000-0xFFFFF). Its bytes must already sum to
    /// zero: this layout has no checksum word KeiFlash can safely rebalance.
    /// </summary>
    private static RkFlashImage FromRnaBin(byte[] plain)
    {
        int at = IndexOf(plain, Encoding.ASCII.GetBytes("37805-RNA-"));
        string version = at < 0 || at + 14 > plain.Length ? "" : Encoding.ASCII.GetString(plain, at, 14);
        if (!System.Text.RegularExpressions.Regex.IsMatch(version, "^37805-RNA-[A-Z0-9]{4}$"))
            throw new KeiFlashException("no 37805-RNA version string in the image -- not a Civic 1.8 image");
        if (ByteSum(plain) != 0)
            throw new KeiFlashException(string.Format(
                "the image's bytes sum to 0x{0:X2}; a Civic image must sum to zero -- rebuild it with the sum balanced",
                ByteSum(plain)));
        return new RkFlashImage(plain, version);
    }

    private static int IndexOf(byte[] hay, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= hay.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && hay[i + j] == needle[j])
                j++;
            if (j == needle.Length)
                return i;
        }
        return -1;
    }

    private RkFlashImage(byte[] plain, string rnaVersion)
    {
        _family = rnaVersion[..10];
        Ecu = RnaEcu;
        Versions = new List<string> { rnaVersion };
        SecurityKeys = new List<(ushort, ushort, ushort)> { RnaSecurityKeys };
        FirmwareKeys = (byte[])RnaFirmwareKeys.Clone();
        Start = RnaStart;
        Size = RnaSize;
        DecodeTable = Scramble.DecoderTable(FirmwareKeys[2], FirmwareKeys[1], FirmwareKeys[0], RnaScramble);
        EncodeTable = new byte[256];
        for (int e = 0; e < 256; e++)
            EncodeTable[DecodeTable[e]] = (byte)e;
        Stock = plain;
        Plain = plain;
        Payload = Scramble.Translate(Plain, EncodeTable);
    }

    private RkFlashImage(byte[] plain)
    {
        string version = Encoding.ASCII.GetString(plain, VersionOffset, 14);
        if (!System.Text.RegularExpressions.Regex.IsMatch(version, "^[0-9]{5}-[A-Z0-9]{3}-[A-Z0-9]{4}$"))
            throw new KeiFlashException(string.Format(
                "no version string at 0x{0:X} of the image -- not an RK2 app image this writer knows",
                VersionOffset + RkRomChecksum.Base));
        _family = version[..10];
        Ecu = Rk2Ecu;
        Versions = new List<string> { version };
        SecurityKeys = new List<(ushort, ushort, ushort)> { Rk2SecurityKeys };
        FirmwareKeys = (byte[])Rk2FirmwareKeys.Clone();
        Start = RkRomChecksum.Base;
        Size = RkRomChecksum.AppSize;
        DecodeTable = Scramble.DecoderTable(FirmwareKeys[2], FirmwareKeys[1], FirmwareKeys[0], "^^-");
        EncodeTable = new byte[256];
        for (int e = 0; e < 256; e++)
            EncodeTable[DecodeTable[e]] = (byte)e;

        if (!RkRomChecksum.IsValid(plain))
        {
            ushort[] before = RkRomChecksum.Sums(plain);
            byte[] balanced = RkRomChecksum.FixBoth(plain);
            var words = new List<string>();
            for (int r = 0; r < RkRomChecksum.BalanceOffsets.Length; r++)
            {
                int i = RkRomChecksum.BalanceOffsets[r];
                if (plain[i] != balanced[i] || plain[i + 1] != balanced[i + 1])
                    words.Add(string.Format("0x{0:X6}: {1:X2}{2:X2} -> {3:X2}{4:X2}", i + RkRomChecksum.Base,
                        plain[i], plain[i + 1], balanced[i], balanced[i + 1]));
            }
            ChecksumNote = string.Format("ROM checksums corrected (region sums were {0:X4} / {1:X4}): {2}",
                before[0], before[1], string.Join(", ", words));
            plain = balanced;
        }
        Stock = plain;
        Plain = plain;
        Payload = Scramble.Translate(Plain, EncodeTable);
    }

    public RkFlashImage(string rwdPath, string binPath = null)
    {
        Rwd = RwdFile.Parse(RwdFile.Load(rwdPath));

        if (Rwd.Groups[2].Count < 1 || Rwd.Groups[2][0].Length < 1)
            throw new KeiFlashException("the file's group 2 (ECU address) is empty");
        Ecu = Rwd.Groups[2][0][0];

        Versions = Rwd.Groups[3]
            .Select(item => Encoding.ASCII.GetString(item).Trim('\0', ' ', '.'))
            .Where(v => v.Length > 0)
            .ToList();
        if (Versions.Count == 0)
            throw new KeiFlashException("the file's group 3 (source versions) is empty");

        SecurityKeys = Rwd.Groups[4]
            .Select(item => (Be.U16(item, 0), Be.U16(item, 2), Be.U16(item, 4)))
            .ToList();
        if (SecurityKeys.Count != Versions.Count)
            throw new KeiFlashException(string.Format(
                "group 4 has {0} key sets for {1} versions -- one per version expected",
                SecurityKeys.Count, Versions.Count));

        if (Rwd.Groups[5].Count < 1 || Rwd.Groups[5][0].Length != 3)
            throw new KeiFlashException("the file's group 5 (scramble keys) must hold 3 bytes");
        FirmwareKeys = Rwd.Groups[5][0];

        Start = Rwd.Start;
        Size = Rwd.Size;

        var found = Scramble.Decode(Rwd.Firmware, FirmwareKeys,
            Versions.Select(v => Encoding.ASCII.GetBytes(v)).ToList())
            ?? throw new KeiFlashException(
                "no scramble table decoded the file (searched for the listed part numbers)");
        Stock = found.Plain;
        DecodeTable = found.Table;

        EncodeTable = new byte[256];
        for (int e = 0; e < 256; e++)
            EncodeTable[DecodeTable[e]] = (byte)e;

        // A bin replaces the plain image (a tuned copy); otherwise flash what shipped.
        Plain = binPath is null ? Stock : File.ReadAllBytes(binPath);
        Payload = Rwd.Firmware;
        if (binPath is not null)
            RebuildPayload();
    }

    /// <summary>A rewrite file for the Civic 1.8's ECM: 0x8000+0xF8000, versions 37805-RNA-….</summary>
    public bool IsRnaLayout =>
        Start == 0x8000 && Size == 0xF8000 && Versions is not null && Versions.Count > 0
        && Versions.All(v => v.StartsWith("37805-RNA", StringComparison.OrdinalIgnoreCase));

    private static int ByteSum(byte[] b)
    {
        int s = 0;
        foreach (byte x in b)
            s += x;
        return s & 0xFF;
    }

    /// <summary>The security keys the ECM's current version unlocks with.</summary>
    public (ushort K0, ushort K1, ushort K2)? KeysFor(string version)
    {
        string v0 = (version ?? "").Trim('\0', ' ', '.');
        if (_family is not null)
            return v0.StartsWith(_family, StringComparison.Ordinal) ? SecurityKeys[0] : null;
        int i = Versions.FindIndex(v => v == v0);
        return i < 0 ? null : SecurityKeys[i];
    }

    /// <summary>Swap in a tuned plain image and re-encode the payload for it.</summary>
    public void ReplacePlain(byte[] newPlain)
    {
        Plain = newPlain;
        RebuildPayload();
    }

    /// <summary>Re-encode Plain with the file's scramble. Call after patching Plain.</summary>
    public void RebuildPayload()
    {
        Payload = Scramble.Translate(Plain, EncodeTable);
    }

    /// <summary>
    /// Everything checked before a single byte goes out, so a bad file is
    /// refused on the desk instead of half-way through an erase: the file
    /// must carry exactly the app region, its word checksum must be valid,
    /// and the scramble must round-trip (patched images included).
    /// </summary>
    public List<string> Problems()
    {
        var bad = new List<string>();
        if (IsRnaLayout)
        {
            // Civic 1.8 (37805-RNA): 0x8000-0xFFFFF, and every byte sums to zero.
            if (Plain.Length != Size)
                bad.Add(string.Format("the image is {0:X} bytes; the file header says {1:X}", Plain.Length, Size));
            else if (ByteSum(Plain) != 0)
                bad.Add(string.Format("byte checksum: the image sums to 0x{0:X2}; it must be zero", ByteSum(Plain)));
            if (!Scramble.Translate(Payload, DecodeTable).AsSpan().SequenceEqual(Plain))
                bad.Add("the scramble does not round-trip: the payload would not decode back to this image");
            return bad;
        }
        if (Start != RkRomChecksum.Base || Size != RkRomChecksum.AppSize)
            bad.Add(string.Format("the file writes 0x{0:X}+0x{1:X}; the app region is 0x{2:X}+0x{3:X}",
                Start, Size, RkRomChecksum.Base, RkRomChecksum.AppSize));
        if (Plain.Length != Size)
            bad.Add(string.Format("the image is {0:X} bytes; the file header says {1:X}",
                Plain.Length, Size));
        else if (!RkRomChecksum.IsValid(Plain))
            bad.Add(string.Format(
                "word checksum: 0x{0:X}-0x{1:X} sums to 0x{2:X4}, 0x{1:X}-0x{3:X} to 0x{4:X4}; both must be zero",
                RkRomChecksum.Base, 0x60000, RkRomChecksum.Sums(Plain)[0],
                RkRomChecksum.Base + RkRomChecksum.AppSize, RkRomChecksum.Sums(Plain)[1]));
        if (!Scramble.Translate(Payload, DecodeTable).AsSpan().SequenceEqual(Plain))
            bad.Add("the scramble does not round-trip: the payload would not decode back to this image");
        return bad;
    }
}
