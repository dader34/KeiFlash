using System;
using System.Collections.Generic;
using System.IO.Compression;
using System.IO;

namespace RkFlasher;

/// <summary>
/// Honda .rwd rewrite file (the 0x5A format every RK update ships in).
/// Port of tl-ecu tools/HondaFlash/Rwd.cs, itself a port of tools/rwd.py
/// and reference/HondaReflashTool/Class_RWD.cs:
///
///   0x00  5a 0d 0a          magic
///   g0..g5                  [count][items], item = [len][bytes]
///         g2 = ECU address byte, g3 = source versions (16 B each),
///         g4 = security keys per version (3 x BE16), g5 = 3 scramble keys
///   BE32 start, BE32 size, size bytes of scrambled firmware, BE32 checksum
/// </summary>
public sealed class RwdFile
{
    public required List<List<byte[]>> Groups { get; init; }
    public required uint Start { get; init; }
    public required uint Size { get; init; }
    public required byte[] Firmware { get; init; }
    public required uint Checksum { get; init; }

    /// <summary>File bytes, gunzipped when the name ends in .gz.</summary>
    public static byte[] Load(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        if (!path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            return raw;
        using var gz = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    public static RwdFile Parse(byte[] data)
    {
        if (data.Length < 3 || data[0] != 0x5A || data[1] != 0x0D || data[2] != 0x0A)
            throw new RkFlasherException("not a 0x5A rewrite file (starts "
                + BitConverter.ToString(data, 0, Math.Min(3, data.Length)) + ")");
        int idx = 3;
        var groups = new List<List<byte[]>>();
        for (int g = 0; g < 6; g++)
        {
            Require(data, idx, 1);
            var items = new List<byte[]>();
            int count = data[idx++];
            for (int i = 0; i < count; i++)
            {
                Require(data, idx, 1);
                int len = data[idx++];
                Require(data, idx, len);
                items.Add(data[idx..(idx + len)]);
                idx += len;
            }
            groups.Add(items);
        }
        Require(data, idx, 8);
        uint start = Be.U32(data, idx);
        uint size = Be.U32(data, idx + 4);
        idx += 8;
        Require(data, idx, (int)size + 4);
        byte[] fw = data[idx..(idx + (int)size)];
        idx += (int)size;
        uint chk = Be.U32(data, idx);
        idx += 4;
        if (idx != data.Length)
            throw new RkFlasherException("rewrite file has " + (data.Length - idx) + " trailing bytes");
        return new RwdFile { Groups = groups, Start = start, Size = size, Firmware = fw, Checksum = chk };
    }

    /// <summary>
    /// Serialize back to file bytes. The firmware defaults to what parsed;
    /// a re-encoded payload (tuned image) is passed in so the container
    /// stays an immutable record of the file it came from.
    /// </summary>
    public byte[] ToBytes(byte[] firmware = null)
    {
        byte[] fw = firmware ?? Firmware;
        using var ms = new MemoryStream();
        ms.WriteByte(0x5A);
        ms.WriteByte(0x0D);
        ms.WriteByte(0x0A);
        foreach (List<byte[]> group in Groups)
        {
            ms.WriteByte((byte)group.Count);
            foreach (byte[] item in group)
            {
                if (item.Length > 255)
                    throw new RkFlasherException("a header item grew past 255 bytes");
                ms.WriteByte((byte)item.Length);
                ms.Write(item, 0, item.Length);
            }
        }
        ms.Write(Be.Bytes(Start));
        ms.Write(Be.Bytes(Size));
        ms.Write(fw, 0, fw.Length);
        ms.Write(Be.Bytes(Checksum));
        return ms.ToArray();
    }

    private static void Require(byte[] data, int idx, int n)
    {
        if (idx < 0 || n < 0 || idx > data.Length - n)
            throw new RkFlasherException("the rewrite file ends early (wanted "
                + n + " bytes at " + idx + ", have " + data.Length + ")");
    }
}

/// <summary>
/// The firmware "scramble": a 256-byte substitution table
///   dec[e] = (((e op1 ka) op2 kb) op3 kc) &amp; 0xFF
/// with ka..kc the g5 bytes (either order). Known vendor operator triples
/// are tried first, then every combination; the right table is the one whose
/// output contains a listed part number.
/// </summary>
public static class Scramble
{
    static readonly string[] Known = { "^+-", "+^+", "++^", "^^-" };
    const string AllOps = "^&|+-*/";

    static long? Calc(char op, long a, long b) => op switch
    {
        '^' => a ^ b,
        '&' => a & b,
        '|' => a | b,
        '+' => a + b,
        '-' => a - b,
        '*' => a * b,
        '/' => b == 0 ? null : (long)Math.Floor((double)a / b),   // Python // (floor)
        _ => throw new ArgumentException(op.ToString()),
    };

    public static byte[] DecoderTable(byte ka, byte kb, byte kc, string ops)
    {
        byte[] t = new byte[256];
        for (int e = 0; e < 256; e++)
        {
            long? v = Calc(ops[0], e, ka);
            if (v is null) return null;
            v = Calc(ops[1], v.Value, kb);
            if (v is null) return null;
            v = Calc(ops[2], v.Value, kc);
            if (v is null) return null;
            t[e] = (byte)(v.Value & 0xFF);
        }
        return t;
    }

    static IEnumerable<string> OpTriples()
    {
        foreach (string k in Known) yield return k;
        foreach (char a in AllOps)
            foreach (char b in AllOps)
                foreach (char c in AllOps)
                {
                    string s = new string(new[] { a, b, c });
                    if (Array.IndexOf(Known, s) < 0) yield return s;
                }
    }

    public static byte[] Translate(byte[] data, byte[] table)
    {
        byte[] o = new byte[data.Length];
        for (int i = 0; i < data.Length; i++)
            o[i] = table[data[i]];
        return o;
    }

    /// <summary>Returns (plain image, decode table), or null when no table fits.</summary>
    public static (byte[] Plain, byte[] Table)? Decode(byte[] fw, byte[] keys, IReadOnlyList<byte[]> searches)
    {
        var tried = new HashSet<string>();
        (byte, byte, byte)[] orders = { (keys[2], keys[1], keys[0]), (keys[0], keys[1], keys[2]) };
        foreach ((byte ka, byte kb, byte kc) in orders)
            foreach (string ops in OpTriples())
            {
                byte[] table = DecoderTable(ka, kb, kc, ops);
                if (table is null || !tried.Add(Convert.ToHexString(table))) continue;
                byte[] plain = Translate(fw, table);
                foreach (byte[] needle in searches)
                    if (plain.AsSpan().IndexOf(needle) >= 0)
                        return (plain, table);
            }
        return null;
    }
}

internal static class Be
{
    public static uint U32(byte[] b, int i) =>
        (uint)(b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]);
    public static ushort U16(byte[] b, int i) => (ushort)(b[i] << 8 | b[i + 1]);
    public static byte[] Bytes(uint v) =>
        new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
}
