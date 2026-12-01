using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace KeiFlash;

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

    /// <summary>
    /// Probe UDS requestUpload (35): 35 00 44 addr:4 size:4. If the ECM supports
    /// it, the 75 reply names a maxNumberOfBlockLength and the dump could stream
    /// large blocks over 36 instead of 4 bytes at a time via 23. Read-only probe;
    /// nothing is transferred. Returns a human description of the reply.
    /// </summary>
    public static string ProbeUpload(IsoTp uds, uint addr = 0, uint size = 0x1000, int timeoutMs = 1500)
    {
        byte[] resp;
        try
        {
            uds.Send(new byte[] { 0x35, 0x00, 0x44,
                (byte)(addr >> 24), (byte)(addr >> 16), (byte)(addr >> 8), (byte)addr,
                (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size });
            resp = uds.Receive(timeoutMs);
        }
        catch (KeiFlashException ex)
        {
            // No flow control = the ECM did not accept the multi-frame request at all,
            // which in practice means 35 requestUpload is not supported here.
            return "35 requestUpload not supported (" + ex.Message + ")";
        }
        if (resp is null)
            return "35 requestUpload: no reply (service not supported, or silent)";
        if (resp.Length >= 3 && resp[0] == 0x7F && resp[1] == 0x35)
            return string.Format("35 requestUpload refused: NRC {0:X2} ({1})",
                resp[2], RkIdentify.Nrc.TryGetValue(resp[2], out string t) ? t : "?");
        if (resp[0] == 0x75)
        {
            // 75 lengthFormatId then maxNumberOfBlockLength bytes.
            int lfid = resp.Length > 1 ? resp[1] >> 4 : 0;
            long maxBlock = 0;
            for (int i = 0; i < lfid && 2 + i < resp.Length; i++)
                maxBlock = maxBlock << 8 | resp[2 + i];
            return string.Format("35 requestUpload ACCEPTED: maxBlockLength {0} bytes (reply {1}) "
                + "— a 36 upload path could be far faster than 23", maxBlock, BitConverter.ToString(resp));
        }
        return "35 requestUpload: unexpected reply " + BitConverter.ToString(resp);
    }

    public sealed record DumpResult(long Bytes, string Sha256);

    /// <summary>
    /// One 23 14 request. Surfaces refusals as exceptions with the NRC;
    /// waits through response-pending (7F 23 78) up to a 10 s budget;
    /// retries once on silence, the way a dropped single frame recovers.
    /// </summary>
    /// <summary>
    /// How many times a single 23 14 request is re-sent before giving up.
    /// A dropped request or reply over USB CAN is common on a long dump, so
    /// each miss RE-SENDS the request (the earlier code only re-waited).
    /// </summary>
    public const int ReadAttempts = 5;

    /// <summary>How often to send 3E tester-present during a dump, milliseconds.</summary>
    public const int KeepAliveMs = 2000;

    public static byte[] ReadMemory(IsoTp uds, uint addr, int count,
        int timeoutMs = 1000, Action<string> trace = null)
    {
        if (count < 1 || count > 4)
            throw new ArgumentOutOfRangeException(nameof(count), "the dispatcher accepts 1..4 bytes per request");

        byte[] request = { 0x23, 0x14,
            (byte)(addr >> 24), (byte)(addr >> 16), (byte)(addr >> 8), (byte)addr, (byte)count };

        for (int attempt = 1; ; attempt++)
        {
            uds.Send(request);
            long pendingDeadline = Environment.TickCount64 + 10_000;
            while (true)
            {
                byte[] resp = uds.Receive(timeoutMs);
                if (resp is not null && resp.Length >= 3 && resp[0] == 0x7F
                    && resp[1] == 0x23 && resp[2] == 0x78)
                {
                    if (Environment.TickCount64 > pendingDeadline)
                        throw new KeiFlashException(
                            string.Format("read at 0x{0:X8} still pending after 10 s", addr));
                    continue;                               // response pending: the real one follows
                }
                if (resp is null)
                {
                    if (attempt >= ReadAttempts)
                        throw new KeiFlashException(string.Format(
                            "no reply to read at 0x{0:X8} after {1} attempts", addr, ReadAttempts));
                    trace?.Invoke(string.Format("retry {0} at 0x{1:X8} (no reply)", attempt, addr));
                    break;                                  // re-send the request
                }
                RkSecurity.CheckNegative(resp, 0x23);       // a real NRC (e.g. 31 out of range) is not retried
                if (resp[0] != 0x63 || resp.Length < 2)
                {
                    if (attempt >= ReadAttempts)
                        throw new KeiFlashException(string.Format(
                            "unexpected reply to read at 0x{0:X8}: {1}", addr, BitConverter.ToString(resp)));
                    trace?.Invoke(string.Format("retry {0} at 0x{1:X8} (reply {2})",
                        attempt, addr, BitConverter.ToString(resp)));
                    break;
                }
                // Accept a reply even if it is shorter than asked; the caller advances by what it got.
                int got = Math.Min(count, resp.Length - 1);
                return resp[1..(1 + got)];
            }
        }
    }

    /// <summary>
    /// Walks start..endExclusive in four-byte requests (the last one may be
    /// short), writing the bytes to <paramref name="to"/> in order and hashing
    /// as it goes. Progress reports (done, total) on the calling thread.
    /// </summary>
    public static DumpResult DumpRom(IsoTp uds, uint start, uint endExclusive, Stream to,
                                     Action<long, long> progress = null,
                                     CancellationToken cancel = default,
                                     Action<string> trace = null,
                                     uint flashEnd = FlashEnd)
    {
        if (endExclusive <= start)
            throw new ArgumentOutOfRangeException(nameof(endExclusive), "empty range");
        if (endExclusive > flashEnd)
            throw new ArgumentOutOfRangeException(nameof(endExclusive),
                string.Format("the flash map ends at 0x{0:X}", flashEnd - 1));

        long total = endExclusive - start;
        long done = 0;
        long nextKeepAlive = Environment.TickCount64 + KeepAliveMs;
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (done < total)
        {
            cancel.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= nextKeepAlive)
            {
                // Keep the session + 27-level grant alive; without this a long dump
                // loses access partway through (the read goes silent mid-sweep).
                RkSecurity.TesterPresent(uds);
                nextKeepAlive = Environment.TickCount64 + KeepAliveMs;
            }
            int n = (int)Math.Min(4, total - done);
            byte[] chunk = ReadMemory(uds, (uint)(start + done), n, trace: trace);
            to.Write(chunk, 0, chunk.Length);
            sha.AppendData(chunk);
            done += chunk.Length == 0 ? n : chunk.Length;   // never stall if a 0-length slips through
            progress?.Invoke(done, total);
        }
        return new DumpResult(done, Convert.ToHexString(sha.GetHashAndReset()));
    }
}
