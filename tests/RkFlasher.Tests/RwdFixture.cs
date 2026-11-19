using System;
using System.IO;
using System.Text;

namespace RkFlasher.Tests;

/// <summary>
/// A synthetic rewrite file with the real format's every field, small enough
/// to reason about: two versions (the emulator's stock one plus a target),
/// the ROM's own key constants, and a plain image that is all zeros except
/// the two version strings -- so region 1 sums to zero untouched, and only
/// region 2 needs its balancing word. The scramble is the first candidate
/// the decoder tries (reversed key order, the "^+-" operator triple), which
/// keeps image parsing off the slow search path in every test.
/// </summary>
public static class RwdFixture
{
    public const string SourceVersion = "37820-RK2-A960";   // what the emulator reports
    public const string TargetVersion = "37820-RK2-A970";   // what a good flash installs

    public static byte[] PlainImage()
    {
        byte[] plain = new byte[RkRomChecksum.AppSize];
        Encoding.ASCII.GetBytes(SourceVersion).CopyTo(plain, 0xC0000);   // region 2
        Encoding.ASCII.GetBytes(TargetVersion).CopyTo(plain, 0xC0100);
        return RkRomChecksum.Fix(plain);
    }

    /// <summary>Writes the .rwd to a fresh temp dir and returns its path.</summary>
    public static string Write()
    {
        byte[] plain = PlainImage();
        byte[] table = Scramble.DecoderTable(0x3C, 0xA7, 0x5A, "^+-");
        byte[] encode = new byte[256];
        for (int e = 0; e < 256; e++)
            encode[table[e]] = (byte)e;
        byte[] payload = Scramble.Translate(plain, encode);

        using var ms = new MemoryStream();
        ms.WriteByte(0x5A); ms.WriteByte(0x0D); ms.WriteByte(0x0A);
        void Group(params byte[][] items)
        {
            ms.WriteByte((byte)items.Length);
            foreach (byte[] item in items)
            {
                ms.WriteByte((byte)item.Length);
                ms.Write(item, 0, item.Length);
            }
        }
        Group();                                            // g0: empty
        Group();                                            // g1: empty
        Group(new byte[] { 0x10 });                         // g2: ECU address
        Group(Pad16(SourceVersion), Pad16(TargetVersion));  // g3: source versions
        Group(KeysItem(), KeysItem());                      // g4: one key set per version
        Group(new byte[] { 0x5A, 0xA7, 0x3C });             // g5: scramble keys
        ms.Write(Be.Bytes(RkRomChecksum.Base));
        ms.Write(Be.Bytes(RkRomChecksum.AppSize));
        ms.Write(payload, 0, payload.Length);
        ms.Write(Be.Bytes(0));                              // container checksum: unchecked

        string dir = Path.Combine(Path.GetTempPath(), "rkflasher-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, TargetVersion + ".rwd");
        File.WriteAllBytes(path, ms.ToArray());
        return path;
    }

    private static byte[] Pad16(string s)
    {
        byte[] b = new byte[16];
        Encoding.ASCII.GetBytes(s).CopyTo(b, 0);
        return b;
    }

    private static byte[] KeysItem() => new byte[] { 0x12, 0x34, 0xAA, 0x55, 0x11, 0x11 };
}
