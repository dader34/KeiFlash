using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace RkFlasher;

/// <summary>
/// Read memory by address (23 14) and the full-ROM dump built on it.
///
/// The dispatcher accepts 1..4 bytes per request and checks only the upper
/// bound of the range: flash addresses must stay within 0x0-0x1FFFFF, RAM
/// within 0x40000000-0x4000FFFF. There is no lower bound -- which is the
/// whole point: every RWD bin covers 0x20000 up, and this service reads the
/// boot block below it (0x0-0x1FFFF) that no public dump contains.
///
///     23 14 a3 a2 a1 a0 n      -> 63 <n bytes>       (locked: 7F 23 33)
///
/// Full ROM = 524,288 four-byte requests; the boot block alone = 32,768.
/// </summary>
public static class RkRead
{
    /// <summary>First address past the flash map.</summary>
    public const uint FlashEnd = 0x200000;

    public sealed record DumpResult(long Bytes, string Sha256);

    /// <summary>
    /// One 23 14 request. Surfaces refusals as exceptions with the NRC;
    /// waits through response-pending (7F 23 78) up to a 10 s budget;
    /// retries once on silence, the way a dropped single frame recovers.
    /// </summary>
    public static byte[] ReadMemory(IsoTp uds, uint addr, int count, int timeoutMs = 1000)
    {
        if (count < 1 || count > 4)
            throw new ArgumentOutOfRangeException(nameof(count), "the dispatcher accepts 1..4 bytes per request");

        uds.Send(new byte[] { 0x23, 0x14,
            (byte)(addr >> 24), (byte)(addr >> 16), (byte)(addr >> 8), (byte)addr, (byte)count });

        long pendingDeadline = Environment.TickCount64 + 10_000;
        int misses = 0;
        while (true)
        {
            byte[] resp = uds.Receive(timeoutMs);
            if (resp is not null && resp.Length >= 3 && resp[0] == 0x7F
                && resp[1] == 0x23 && resp[2] == 0x78)
            {
                if (Environment.TickCount64 > pendingDeadline)
                    throw new RkFlasherException(
                        string.Format("read at 0x{0:X8} still pending after 10 s", addr));
                continue;                                   // response pending: the real one follows
            }
            if (resp is null)
            {
                if (++misses > 1)
                    throw new RkFlasherException(
                        string.Format("no reply to read at 0x{0:X8}", addr));
                continue;                                   // one dropped frame: ask once more
            }
            RkSecurity.CheckNegative(resp, 0x23);
            if (resp.Length != 1 + count || resp[0] != 0x63)
                throw new RkFlasherException(string.Format(
                    "unexpected reply to read at 0x{0:X8}: {1}", addr, BitConverter.ToString(resp)));
            return resp[1..];
        }
    }

    /// <summary>
    /// Walks start..endExclusive in four-byte requests (the last one may be
    /// short), writing the bytes to <paramref name="to"/> in order and hashing
    /// as it goes. Progress reports (done, total) on the calling thread.
    /// </summary>
    public static DumpResult DumpRom(IsoTp uds, uint start, uint endExclusive, Stream to,
                                     Action<long, long> progress = null,
                                     CancellationToken cancel = default)
    {
        if (endExclusive <= start)
            throw new ArgumentOutOfRangeException(nameof(endExclusive), "empty range");
        if (endExclusive > FlashEnd)
            throw new ArgumentOutOfRangeException(nameof(endExclusive),
                "the flash map ends at 0x1FFFFF");

        long total = endExclusive - start;
        long done = 0;
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (done < total)
        {
            cancel.ThrowIfCancellationRequested();
            int n = (int)Math.Min(4, total - done);
            byte[] chunk = ReadMemory(uds, (uint)(start + done), n);
            to.Write(chunk, 0, chunk.Length);
            sha.AppendData(chunk);
            done += n;
            progress?.Invoke(done, total);
        }
        return new DumpResult(done, Convert.ToHexString(sha.GetHashAndReset()));
    }
}
