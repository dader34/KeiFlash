using System;
using System.Collections.Generic;

namespace RkFlasher;

/// <summary>
/// The packed-stream format of the fast read/write annexes (tl-ecu
/// tools/annex_read.py, annex_write.py; reference codec tools/fastread.py):
///
///     c &lt; 0x80     literal run, c+1 bytes follow            (1..128)
///     0x80-0xBF    match, length (c &amp; 0x3F) + 3 (3..66), 1-byte distance
///     0xC0-0xFF    match, same length field, 2-byte big-endian distance
///
/// Distances count back from the current output position. The encoder is
/// the ECM's own, choice for choice (greedy, one 512-slot hash of three
/// bytes), so what this side packs is what the ECM would have packed.
/// </summary>
public static class RkPack
{
    public const int MatchMin = 3, MatchMax = 66, HashSlots = 512;

    /// <summary>Strict decode: any malformed token is an error.</summary>
    public static byte[] Decode(ReadOnlySpan<byte> stream)
    {
        var o = new List<byte>(stream.Length * 2);
        int i = 0, n = stream.Length;
        while (i < n)
        {
            int c = stream[i++];
            if (c < 0x80)
            {
                int run = c + 1;
                if (i + run > n)
                    throw new RkFlasherException("packed stream: literal run of " + run + " overruns the stream");
                for (int k = 0; k < run; k++)
                    o.Add(stream[i + k]);
                i += run;
                continue;
            }
            int width = (c & 0x40) != 0 ? 2 : 1;
            if (i + width > n)
                throw new RkFlasherException("packed stream: match is missing its distance");
            int dist = width == 2 ? (stream[i] << 8) | stream[i + 1] : stream[i];
            i += width;
            if (dist < 1 || dist > o.Count)
                throw new RkFlasherException(string.Format(
                    "packed stream: match distance {0} with {1} bytes decoded", dist, o.Count));
            for (int k = (c & 0x3F) + MatchMin; k > 0; k--)
                o.Add(o[o.Count - dist]);
        }
        return o.ToArray();
    }

    /// <summary>
    /// The ECM's encoder. Stops when the source is used up or fewer than
    /// three bytes of output room remain. Returns the stream and how many
    /// source bytes it covers.
    /// </summary>
    public static (byte[] Stream, int Used) Encode(ReadOnlySpan<byte> data, int outMax)
    {
        var o = new List<byte>(Math.Min(outMax, data.Length + 16));
        var table = new int[HashSlots];
        int end = data.Length, src = 0, header = -1;
        while (src < end && o.Count <= outMax - 3)
        {
            int cand = -1;
            if (end - src >= 3)
            {
                uint v = (uint)(data[src] << 16 | data[src + 1] << 8 | data[src + 2]);
                int h = (int)(unchecked(v * 0x9E3779B1u) >> 23);
                int slot = table[h];
                table[h] = src + 1;
                if (slot != 0 && data[slot - 1] == data[src] && data[slot] == data[src + 1]
                    && data[slot + 1] == data[src + 2])
                    cand = slot - 1;
            }
            if (cand >= 0)
            {
                int length = 3;
                while (length < MatchMax && src + length < end && data[src + length] == data[cand + length])
                    length++;
                int dist = src - cand;
                if (dist < 0x100)
                {
                    o.Add((byte)(0x80 | (length - MatchMin)));
                    o.Add((byte)dist);
                }
                else
                {
                    o.Add((byte)(0xC0 | (length - MatchMin)));
                    o.Add((byte)(dist >> 8));
                    o.Add((byte)dist);
                }
                src += length;
                header = -1;
                continue;
            }
            if (header < 0)
            {
                header = o.Count;
                o.Add(0);
            }
            else
            {
                o[header]++;
            }
            o.Add(data[src++]);
            if (o[header] == 0x7F)
                header = -1;
        }
        return (o.ToArray(), src);
    }

    /// <summary>
    /// Packs the pages of one image for download format 0x11, where a match
    /// may also start in the flash BELOW the page: up to 0xFFFF bytes back,
    /// not before the image, and ending before the page starts (the kernel
    /// extension copies those bytes from flash). What flash holds below a
    /// page being written is the target itself -- unchanged blocks already
    /// are, changed ones are written in ascending order and their blank
    /// pages are erased flash -- so the target image is the history.
    ///
    /// The parse is cost-optimal for the token format (a dynamic programme
    /// over the page, hash chains over the image) rather than the ECM
    /// encoder's greedy one: the decoder does not care how a stream was
    /// chosen.
    /// </summary>
    public sealed class HistoryPacker
    {
        private const int Chain = 48, PageSize = 0x800, MaxDistance = 0xFFFF;
        private readonly byte[] _t;
        private readonly int[] _prev;

        public HistoryPacker(byte[] image)
        {
            _t = image;
            _prev = new int[image.Length];
            int[] head = new int[1 << 16];
            Array.Fill(head, -1);
            for (int i = 0; i + 2 < image.Length; i++)
            {
                int h = Hash(i);
                _prev[i] = head[h];
                head[h] = i;
            }
            for (int i = Math.Max(0, image.Length - 2); i < image.Length; i++)
                _prev[i] = -1;
        }

        private int Hash(int i) =>
            (int)((uint)((_t[i] << 16 | _t[i + 1] << 8 | _t[i + 2]) * 0x9E3779B1u) >> 16);

        /// <summary>The page at this offset of the image: its stream, or the page itself when no stream is shorter.</summary>
        public byte[] Pack(int lo)
        {
            if (lo < 0 || lo % PageSize != 0 || lo + PageSize > _t.Length)
                throw new ArgumentOutOfRangeException(nameof(lo));
            int hi = lo + PageSize;
            const int Big = 1 << 30;
            int[] any = new int[PageSize + 1];       // cheapest from i, any token
            int[] run = new int[PageSize + 1];       // cheapest from i inside a literal run
            int[] match = new int[PageSize + 1];     // cheapest from i starting with a match
            int[] len = new int[PageSize], dist = new int[PageSize];
            for (int i = PageSize - 1; i >= 0; i--)
            {
                int p = lo + i, best = Big;
                if (hi - p >= MatchMin)
                {
                    int l2 = 0, d2 = 0, l3 = 0, d3 = 0, tried = 0;
                    for (int q = _prev[p]; q >= 0 && tried < Chain; q = _prev[q])
                    {
                        int d = p - q;
                        if (d > MaxDistance)
                            break;
                        int lim = Math.Min(MatchMax, hi - p);
                        if (q < lo)
                            lim = Math.Min(lim, lo - q);
                        if (lim < MatchMin || _t[q] != _t[p] || _t[q + 1] != _t[p + 1] || _t[q + 2] != _t[p + 2])
                            continue;
                        int n = MatchMin;
                        while (n < lim && _t[q + n] == _t[p + n])
                            n++;
                        tried++;
                        if (d < 0x100 && n > l2) { l2 = n; d2 = d; }
                        if (n > l3) { l3 = n; d3 = d; }
                        if (l2 == MatchMax)
                            break;
                    }
                    for (int n = MatchMin; n <= l2; n++)
                        if (2 + any[i + n] < best) { best = 2 + any[i + n]; len[i] = n; dist[i] = d2; }
                    for (int n = Math.Max(MatchMin, l2 + 1); n <= l3; n++)
                        if (3 + any[i + n] < best) { best = 3 + any[i + n]; len[i] = n; dist[i] = d3; }
                }
                match[i] = best;
                run[i] = Math.Min(best, 1 + run[i + 1]);
                any[i] = Math.Min(best, 2 + run[i + 1]);
            }

            var o = new List<byte>(PageSize);
            int header = -1;
            for (int i = 0; i < PageSize;)
            {
                bool inRun = header >= 0 && o[header] < 0x7F;
                if (match[i] <= (inRun ? 1 : 2) + run[i + 1])
                {
                    if (dist[i] < 0x100)
                    {
                        o.Add((byte)(0x80 | (len[i] - MatchMin)));
                        o.Add((byte)dist[i]);
                    }
                    else
                    {
                        o.Add((byte)(0xC0 | (len[i] - MatchMin)));
                        o.Add((byte)(dist[i] >> 8));
                        o.Add((byte)dist[i]);
                    }
                    i += len[i];
                    header = -1;
                    continue;
                }
                if (inRun)
                    o[header]++;
                else
                {
                    header = o.Count;
                    o.Add(0);
                }
                o.Add(_t[lo + i]);
                i++;
            }
            byte[] page = _t.AsSpan(lo, PageSize).ToArray();
            if (o.Count >= PageSize)
                return page;
            byte[] stream = o.ToArray();
            if (!DecodeWithHistory(stream, _t, lo).AsSpan().SequenceEqual(page))
                throw new RkFlasherException("packer: a stream does not decode to its page");
            return stream;
        }
    }

    /// <summary>
    /// The kernel extension's format-0x11 decoder: one 0x800-byte page, a
    /// match that reaches before the page reads flash (image) below offset
    /// lo. Like the ECM it never fails: what a damaged stream leaves open
    /// stays 0xFF.
    /// </summary>
    public static byte[] DecodeWithHistory(ReadOnlySpan<byte> stream, byte[] image, int lo)
    {
        const int PageSize = 0x800;
        byte[] o = new byte[PageSize];
        Array.Fill(o, (byte)0xFF);
        int at = 0, i = 0, n = stream.Length;
        while (i < n && at < PageSize)
        {
            int c = stream[i++];
            if (c < 0x80)
            {
                for (int k = c + 1; k > 0 && at < PageSize; k--)
                {
                    if (i >= n)
                        return Pad(o, at);
                    o[at++] = stream[i++];
                }
                continue;
            }
            int width = (c & 0x40) != 0 ? 2 : 1;
            if (i + width > n)
                return Pad(o, at);
            int dist = width == 2 ? (stream[i] << 8) | stream[i + 1] : stream[i];
            i += width;
            if (dist == 0 || lo + at - dist < 0)
                return Pad(o, at);
            for (int k = (c & 0x3F) + MatchMin; k > 0 && at < PageSize; k--, at++)
                o[at] = at - dist >= 0 ? o[at - dist] : image[lo + at - dist];
        }
        return Pad(o, at);
    }

    private static byte[] Pad(byte[] o, int at)
    {
        Array.Fill(o, (byte)0xFF, at, o.Length - at);
        return o;
    }
}
