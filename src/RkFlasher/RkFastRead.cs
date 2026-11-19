using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace RkFlasher;

/// <summary>
/// Wide and packed reads, for an ECM whose app image carries the fast-read
/// annex (tl-ecu tools/annex_read.py). Two single-frame requests next to
/// the stock 23 14, behind the same security grant:
///
///     23 23 a2 a1 a0 nH nL   -> 63 &lt;n bytes&gt;              n = 1..0x800
///     23 2C a2 a1 a0 nH nL   -> 63 sH sL &lt;packed stream&gt;   n = 1..0xFFFF
///
/// The packed form fills one reply with as many source bytes as fit (at
/// most n, clamped to the end of flash) and says how many it covered; the
/// reader advances by that. Every reply decodes by itself. Flash only
/// (0x0-0x1FFFFF); RAM stays with 23 14.
///
/// A stock image refuses both with NRC 31 -- that is how IsSupported tells.
/// </summary>
public static class RkFastRead
{
    public const byte FormatRaw = 0x23, FormatPacked = 0x2C;
    public const int RawMax = 0x800;

    private static byte[] Request(byte format, uint addr, int count) => new byte[]
    {
        0x23, format, (byte)(addr >> 16), (byte)(addr >> 8), (byte)addr, (byte)(count >> 8), (byte)count,
    };

    /// <summary>One request with the stock reader's retry policy; returns the positive reply.</summary>
    private static byte[] Ask(IsoTp uds, byte[] request, uint addr, int timeoutMs, Action<string> trace)
    {
        for (int attempt = 1; ; attempt++)
        {
            uds.Send(request);
            long pendingDeadline = Environment.TickCount64 + 10_000;
            while (true)
            {
                byte[] resp;
                try
                {
                    resp = uds.Receive(timeoutMs);
                }
                catch (RkFlasherException e) when (attempt < RkRead.ReadAttempts)
                {
                    trace?.Invoke(string.Format("retry {0} at 0x{1:X6} ({2})", attempt, addr, e.Message));
                    break;                                  // a torn multi-frame reply: ask again
                }
                if (resp is not null && resp.Length >= 3 && resp[0] == 0x7F
                    && resp[1] == 0x23 && resp[2] == 0x78)
                {
                    if (Environment.TickCount64 > pendingDeadline)
                        throw new RkFlasherException(string.Format("read at 0x{0:X6} still pending after 10 s", addr));
                    continue;
                }
                if (resp is null)
                {
                    if (attempt >= RkRead.ReadAttempts)
                        throw new RkFlasherException(string.Format(
                            "no reply to read at 0x{0:X6} after {1} attempts", addr, RkRead.ReadAttempts));
                    trace?.Invoke(string.Format("retry {0} at 0x{1:X6} (no reply)", attempt, addr));
                    break;
                }
                RkSecurity.CheckNegative(resp, 0x23);
                if (resp[0] != 0x63)
                    continue;                               // a stray reply to something else
                return resp;
            }
        }
    }

    /// <summary>23 23: up to 0x800 bytes as they are.</summary>
    public static byte[] ReadRaw(IsoTp uds, uint addr, int count, int timeoutMs = 2000, Action<string> trace = null)
    {
        if (count < 1 || count > RawMax)
            throw new ArgumentOutOfRangeException(nameof(count), "a wide read is 1..0x800 bytes");
        if (addr + (uint)count > RkRead.FlashEnd)
            throw new ArgumentOutOfRangeException(nameof(addr), "the flash map ends at 0x1FFFFF");
        byte[] resp = Ask(uds, Request(FormatRaw, addr, count), addr, timeoutMs, trace);
        if (resp.Length != 1 + count)
            throw new RkFlasherException(string.Format(
                "wide read at 0x{0:X6}: {1} bytes answered, {2} asked", addr, resp.Length - 1, count));
        return resp[1..];
    }

    /// <summary>
    /// 23 2C: as many bytes from addr as one reply holds, at most maxCount.
    /// The reply's own count and the decoded length must agree.
    /// </summary>
    public static byte[] ReadPacked(IsoTp uds, uint addr, int maxCount, int timeoutMs = 2000,
        Action<string> trace = null)
    {
        if (maxCount < 1 || maxCount > 0xFFFF)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "a packed read asks for 1..0xFFFF bytes");
        if (addr >= RkRead.FlashEnd)
            throw new ArgumentOutOfRangeException(nameof(addr), "the flash map ends at 0x1FFFFF");
        byte[] resp = Ask(uds, Request(FormatPacked, addr, maxCount), addr, timeoutMs, trace);
        if (resp.Length < 4)
            throw new RkFlasherException(string.Format("packed read at 0x{0:X6}: reply too short", addr));
        int said = (resp[1] << 8) | resp[2];
        byte[] data = RkPack.Decode(resp.AsSpan(3));
        if (said == 0 || data.Length != said || said > maxCount)
            throw new RkFlasherException(string.Format(
                "packed read at 0x{0:X6}: the reply says {1} bytes, its stream decodes to {2}",
                addr, said, data.Length));
        return data;
    }

    /// <summary>
    /// Does this ECM's image carry the annex? One byte is asked for; a stock
    /// image answers NRC 31 (it knows only format 14). Any other refusal
    /// (locked, wrong session) is a real error and is raised.
    /// </summary>
    public static bool IsSupported(IsoTp uds, int timeoutMs = 1500)
    {
        uds.Send(Request(FormatPacked, RkRomChecksum.Base, 1));
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            long left = deadline - Environment.TickCount64;
            byte[] resp = left > 0 ? uds.Receive((int)left) : null;
            if (resp is null)
                throw new RkFlasherException("no reply to the fast-read probe");
            if (resp.Length >= 3 && resp[0] == 0x7F && resp[1] == 0x23)
            {
                if (resp[2] == 0x78)
                    continue;
                if (resp[2] == 0x31)
                    return false;
                RkSecurity.CheckNegative(resp, 0x23);
            }
            if (resp[0] == 0x63)
                return true;
        }
    }

    /// <summary>
    /// The dump, packed: same contract as RkRead.DumpRom (bytes in order to
    /// the stream, SHA-256, progress, cancel, tester-present).
    /// </summary>
    public static RkRead.DumpResult DumpRom(IsoTp uds, uint start, uint endExclusive, Stream to,
        Action<long, long> progress = null, CancellationToken cancel = default, Action<string> trace = null)
    {
        if (endExclusive <= start)
            throw new ArgumentOutOfRangeException(nameof(endExclusive), "empty range");
        if (endExclusive > RkRead.FlashEnd)
            throw new ArgumentOutOfRangeException(nameof(endExclusive), "the flash map ends at 0x1FFFFF");

        long total = endExclusive - start, done = 0;
        long nextKeepAlive = Environment.TickCount64 + RkRead.KeepAliveMs;
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (done < total)
        {
            cancel.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= nextKeepAlive)
            {
                RkSecurity.TesterPresent(uds);
                nextKeepAlive = Environment.TickCount64 + RkRead.KeepAliveMs;
            }
            int ask = (int)Math.Min(0xFFFF, total - done);
            byte[] chunk = ReadPacked(uds, (uint)(start + done), ask, trace: trace);
            to.Write(chunk, 0, chunk.Length);
            sha.AppendData(chunk);
            done += chunk.Length;
            progress?.Invoke(done, total);
        }
        return new RkRead.DumpResult(done, Convert.ToHexString(sha.GetHashAndReset()));
    }
}
