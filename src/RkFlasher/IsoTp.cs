using System;
using System.Threading;

namespace RkFlasher;

/// <summary>
/// ISO 15765-2 on one 29-bit ID pair, frames padded to 8 bytes.
///
/// A direct port of the transport that already identified the car's ECM:
/// single-frame requests, multi-frame responses with our own flow control
/// (30 00 00), and -- for the requests the flash sequence will later need --
/// segmented sends that honour the ECM's block size and STmin. The STmin
/// encoding quirk is intentional: values 0xF1-0xF9 mean tenths of a
/// millisecond, everything else up to 0x7F means milliseconds.
/// </summary>
public sealed class IsoTp
{
    private readonly ICanLink _link;
    private readonly uint _tx, _rx;
    private readonly byte _pad;

    public IsoTp(ICanLink link, uint txId, uint rxId, byte pad = 0x00)
    {
        _link = link; _tx = txId; _rx = rxId; _pad = pad;
    }

    /// <summary>
    /// When set, every payload sent ("> ...") and every payload received
    /// ("< ...") is reported here -- the flash log's wire record. Long
    /// payloads are cut to their first bytes plus the length, so a 2 MB
    /// transfer does not turn into a 6 MB log.
    /// </summary>
    public Action<string> Trace { get; set; }

    /// <summary>A payload as the trace shows it.</summary>
    public static string Describe(byte[] payload)
    {
        const int Shown = 12;
        if (payload.Length <= Shown)
            return BitConverter.ToString(payload);
        return BitConverter.ToString(payload, 0, Shown) + " ... (" + payload.Length + " bytes)";
    }

    // The last frames in each direction, kept so that a broken sequence can
    // be shown frame by frame in the log (the payload trace alone cannot say
    // which frames went missing).
    private const int RecentMax = 24;
    private readonly (long Ticks, bool Out, byte[] Data)[] _recent = new (long, bool, byte[])[RecentMax];
    private int _recentAt;
    private long _recentCount;

    private void Remember(bool outgoing, byte[] data)
    {
        _recent[_recentAt] = (System.Diagnostics.Stopwatch.GetTimestamp(), outgoing, data);
        _recentAt = (_recentAt + 1) % RecentMax;
        _recentCount++;
    }

    /// <summary>Writes the last frames to the trace, oldest first, with the gap before each.</summary>
    private void TraceRecent(string why)
    {
        if (Trace is null)
            return;
        Trace("! " + why + " -- the last frames (gap in ms before each):");
        int n = (int)Math.Min(_recentCount, RecentMax);
        long prev = 0;
        for (int i = 0; i < n; i++)
        {
            var r = _recent[(_recentAt - n + i + 2 * RecentMax) % RecentMax];
            double gap = prev == 0 ? 0 : (r.Ticks - prev) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            prev = r.Ticks;
            Trace(string.Format("!   {0} {1,7:F2}  {2}", r.Out ? ">" : "<", gap, BitConverter.ToString(r.Data)));
        }
    }

    private void Put(ReadOnlySpan<byte> data)
    {
        byte[] frame = new byte[8];
        data.CopyTo(frame);
        for (int i = data.Length; i < 8; i++)
            frame[i] = _pad;
        Remember(true, frame);
        _link.Send(_tx, frame);
    }

    private CanFrame? Get(long deadlineMs)
    {
        while (true)
        {
            long left = deadlineMs - Environment.TickCount64;
            if (left <= 0)
                return null;
            CanFrame? f = _link.Receive((int)Math.Min(left, int.MaxValue));
            if (f is not null && f.Value.Id == _rx && f.Value.Data.Length >= 1)
            {
                Remember(false, f.Value.Data);
                return f;
            }
        }
    }

    /// <summary>Sends one payload, waiting for flow control when segmented.</summary>
    public void Send(byte[] payload, int timeoutMs = 2000)
    {
        Trace?.Invoke("> " + Describe(payload));
        int n = payload.Length;
        if (n <= 7)
        {
            Span<byte> sf = stackalloc byte[n + 1];
            sf[0] = (byte)n;
            payload.AsSpan().CopyTo(sf[1..]);
            Put(sf);
            return;
        }
        if (n > 0xFFF)
            throw new RkFlasherException("ISO-TP payload too long: " + n);

        Span<byte> ff = stackalloc byte[8];
        ff[0] = (byte)(0x10 | (n >> 8));
        ff[1] = (byte)(n & 0xFF);
        payload.AsSpan(0, 6).CopyTo(ff[2..]);
        Put(ff);

        int pos = 6, seq = 1, blockLeft = 0;
        double gapMs = 0;
        bool needFc = true;
        while (pos < n)
        {
            if (needFc)
            {
                int waits = 0;
                CanFrame fcFrame = default;
                while (true)
                {
                    CanFrame? fc = Get(Environment.TickCount64 + timeoutMs);
                    if (fc is null)
                        throw new RkFlasherException("ISO-TP: no flow control from the ECU");
                    int kind = fc.Value.Data[0] >> 4;
                    if (kind != 3)
                        continue;                       // stray frame while waiting
                    int status = fc.Value.Data[0] & 15;
                    if (status == 1)
                    {                                   // ClearToSend==wait
                        if (++waits > 50)
                            throw new RkFlasherException("ISO-TP: ECU keeps asking to wait");
                        continue;
                    }
                    if (status == 2)
                        throw new RkFlasherException("ISO-TP: ECU reports buffer overflow");
                    fcFrame = fc.Value;
                    break;
                }
                byte[] d = fcFrame.Data;
                blockLeft = d.Length > 1 ? d[1] : (byte)0;
                int st = d.Length > 2 ? d[2] : 0;
                gapMs = st <= 0x7F ? st
                      : st is >= 0xF1 and <= 0xF9 ? (st - 0xF0) / 10.0
                      : 0.0;
                needFc = false;
            }
            int len = Math.Min(7, n - pos);
            byte[] cf = new byte[len + 1];
            cf[0] = (byte)(0x20 | seq);
            payload.AsSpan(pos, len).CopyTo(cf.AsSpan(1));
            Put(cf);
            pos += 7;
            seq = (seq + 1) & 15;
            if (gapMs > 0)
                Thread.Sleep((int)Math.Ceiling(gapMs));
            if (blockLeft > 0 && --blockLeft == 0 && pos < n)
                needFc = true;
        }
    }

    /// <summary>Collects one payload; null on timeout. Throws on a broken sequence.</summary>
    public byte[] Receive(int timeoutMs)
    {
        byte[] payload;
        try
        {
            payload = ReceiveCore(timeoutMs);
        }
        catch (RkFlasherException e)
        {
            TraceRecent(e.Message);
            throw;
        }
        if (payload is not null)
            Trace?.Invoke("< " + Describe(payload));
        return payload;
    }

    private byte[] ReceiveCore(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            CanFrame? got = Get(deadline);
            if (got is null)
                return null;
            byte[] f = got.Value.Data;
            int kind = f[0] >> 4;
            if (kind == 0)                             // single frame
            {
                int n = f[0] & 15;
                if (n >= 1 && n <= 7 && f.Length > n)
                {
                    byte[] payload = new byte[n];
                    Array.Copy(f, 1, payload, 0, n);
                    return payload;
                }
            }
            else if (kind == 1 && f.Length >= 8)       // first frame
            {
                int total = ((f[0] & 15) << 8) | f[1];
                byte[] buf = new byte[Math.Max(total, 6)];
                Array.Copy(f, 2, buf, 0, 6);
                int have = 6, seq = 1;
                Put(new byte[] { 0x30, 0x00, 0x00 });
                while (have < total)
                {
                    CanFrame? cf = Get(Environment.TickCount64 + 1000);
                    if (cf is null)
                        throw new RkFlasherException(
                            "ISO-TP: response stopped after " + have + " of " + total + " bytes");
                    byte[] c = cf.Value.Data;
                    if ((c[0] >> 4) != 2)
                        continue;                       // stray frame mid-response
                    if ((c[0] & 15) != seq)
                        throw new RkFlasherException(string.Format(
                            "ISO-TP: consecutive frame {0:X}, expected {1:X}", c[0] & 15, seq));
                    int len = Math.Min(7, total - have);
                    Array.Copy(c, 1, buf, have, len);
                    have += len;
                    seq = (seq + 1) & 15;
                }
                byte[] payload = new byte[total];
                Array.Copy(buf, payload, total);
                return payload;
            }
            // stray flow control / consecutive frames: ignore
        }
    }
}
