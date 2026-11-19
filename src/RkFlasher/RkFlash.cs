using System;
using System.Diagnostics;
using System.Threading;

namespace RkFlasher;

/// <summary>
/// The write half of the reflash protocol, request for request as the write
/// routine of Honda's own HDS Rewrite tool runs it (J2534Reprogramming.exe,
/// routine 0x412630, re-read from the binary; table in tl-ecu
/// docs/hds-j2534-rewrite.md):
///
///     10 83               extended session, reply suppressed; 100 ms
///     27 01 / 27 02 kk    reflash-level security (NRC 37 retried for 13 s)
///     85 82               DTC setting off, reply suppressed; 100 ms
///     28 83 03            rx/tx off, reply suppressed; 100 ms
///     10 02               programming session
///     2E F1 00 01 00      bookkeeping write -- last step that can still be refused safely
///     31 01 FF 00         erase (7F 31 78 pending) -- point of no return
///     2E F1 01 ka kb kc   the scramble keys
///     34 00 44 <start:4> <size:4>   -> 74 20 <maxBlock:2>
///     36 nn <data>        blocks of maxBlock-2; nn counts from 1 and wraps; ack 76 nn
///     37                  transfer exit; 800 ms
///     31 01 FF 01         verify: the ECM decodes and checksums itself
///
/// and, as its own step once the ignition has been cycled (HDS 0x412bb0):
///
///     22 F1 81            once a second, up to 60 times, until the ECM
///                         answers; the answer must be the file's version
///
/// The three reply-suppressed requests go to the ECM's own address: HDS's
/// second channel is set up from the same tx/rx ids as the first, and the
/// binary holds no functional id. HDS sends them and never reads a reply.
///
/// The version read (22 F1 81) ahead of all this is HDS's INITIALIZE step.
///
/// What is NOT here because HDS does not do it: tester-present. Its write
/// routine sends none (the only 3E 00 sender, 0x412f90, is called from
/// elsewhere; PassThruStartPeriodicMsg is never called). keepAliveMs can
/// switch one on -- the boot block's 3E handler (0x23EC) just answers
/// 7E 00 -- but the default is HDS's: none.
///
/// Left out on purpose: HDS re-runs the whole sequence once more when a
/// step ends with a soft status, and its per-request descriptors carry a
/// count of 2 next to the 1000 ms timeout. Neither is copied: a resend
/// policy that is not fully understood has no place after an erase.
///
/// In the A960 boot block 2E F1 00 only stores a bookkeeping byte (handler
/// 0x1D200: length must be 5, answer 6E F1 00). A refusal stops the flash:
/// nothing has been erased yet, and HDS does not go on past it either.
/// </summary>
public static class RkFlash
{
    /// <summary>Appended to any failure once the erase request has gone out.</summary>
    public const string RecoverNote =
        "\nThe ECM may be erased and no longer holds a complete image. Its boot" +
        "\nblock is untouched and keeps answering: leave it powered (or power-" +
        "\ncycle it), then run the same file again.";

    /// <summary>Appended to a failure inside the programming session but before the erase.</summary>
    public const string NotErasedNote =
        "\nNothing was erased: the ECM still holds its image. Cycle ECM power to" +
        "\nleave the programming session before trying again.";

    /// <summary>A sensible gap between tester-present requests, for callers that switch them on.</summary>
    public const int KeepAliveMs = 2000;

    /// <summary>keepAliveMs value for "send none" -- what HDS does, and the default.</summary>
    public const int NoKeepAlive = -1;

    /// <summary>The pause HDS leaves after each of its three reply-suppressed requests.</summary>
    public const int StepDelayMs = 100;

    /// <summary>How long HDS keeps retrying the security handshake on NRC 37 (0x32C8).</summary>
    public const int SecurityRetryMs = 13_000;

    /// <summary>HDS's version check after the ignition cycle: this many tries, this far apart.</summary>
    public const int ConfirmTries = 60;
    public const int ConfirmIntervalMs = 1000;

    /// <summary>The pause HDS leaves between the transfer exit and the verify routine.</summary>
    public const int VerifyDelayMs = 800;

    /// <summary>Sends the whole image and returns the byte count transferred.</summary>
    public static long Flash(IsoTp uds, RkFlashImage image, bool recovery = false,
        Action<string> log = null, Action<long, long> progress = null,
        int timeoutMs = 2000, CancellationToken cancel = default,
        int keepAliveMs = NoKeepAlive, int verifyDelayMs = VerifyDelayMs,
        int stepDelayMs = StepDelayMs)
    {
        System.Collections.Generic.List<string> bad = image.Problems();
        if (bad.Count > 0)
            throw new RkFlasherException("image refused before touching the ECM:\n  - "
                + string.Join("\n  - ", bad));

        (ushort K0, ushort K1, ushort K2) keys;
        if (!recovery)
        {
            string version = RkIdentify.ReadVersion(uds, timeoutMs);
            if (version == null)
                throw new RkFlasherException(
                    "no version answer from the ECM");
            var k = image.KeysFor(version);
            if (k is null)
                throw new RkFlasherException(string.Format(
                    "ECM version '{0}' is not in the file's list [{1}] -- this file does not apply to it",
                    version, string.Join(", ", image.Versions)));
            keys = k.Value;
            log?.Invoke("ECM version '" + version + "'");
        }
        else
        {
            keys = image.SecurityKeys[image.SecurityKeys.Count - 1];
            log?.Invoke("recovery: skipping the version check, keys of "
                + image.Versions[image.Versions.Count - 1]);
        }

        // HDS sends its three reply-suppressed requests, waits, and moves on
        // without ever reading an answer. Same here -- but whatever does
        // arrive in that pause is logged, so a refusal is visible and cannot
        // be taken for the answer to the request that follows.
        void Quiet(byte[] payload, string what)
        {
            log?.Invoke(what + " sent");
            uds.Send(payload);
            long until = Environment.TickCount64 + stepDelayMs;
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                long left = until - Environment.TickCount64;
                if (left <= 0)
                    break;
                byte[] r = uds.Receive((int)left);
                if (r is not null)
                    log?.Invoke(what + " answered " + BitConverter.ToString(r)
                        + " (HDS does not read this reply) -- continuing");
            }
        }

        Quiet(new byte[] { 0x10, 0x83 }, "10 83");

        // NRC 37 (required time delay not expired) is the one refusal HDS
        // retries, for 13 s; everything else ends the attempt.
        long securityStart = Environment.TickCount64;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                RkSecurity.Unlock01(uds, keys, log);
                break;
            }
            catch (RkFlasherException e) when (e.Message.Contains("NRC 37")
                && Environment.TickCount64 - securityStart <= SecurityRetryMs)
            {
            }
        }

        Quiet(new byte[] { 0x85, 0x82 }, "85 82");
        Quiet(new byte[] { 0x28, 0x83, 0x03 }, "28 83 03");

        // The erase request is the point of no return: everything before it
        // leaves the image in place, everything after may leave the ECM erased.
        bool opened = false, eraseSent = false;
        long total = image.Payload.Length;
        var sw = Stopwatch.StartNew();
        long nextKeepAlive = 0;
        bool keepAliveWarned = false;

        // 3E 00 when one is due. A missing or odd answer is logged once and
        // never aborts: after the erase, giving up over a keep-alive would be
        // worse than carrying on, and a dead session shows on the next step.
        void KeepAlive()
        {
            if (keepAliveMs < 0 || Environment.TickCount64 < nextKeepAlive)
                return;
            uds.Send(new byte[] { 0x3E, 0x00 });
            byte[] r = uds.Receive(timeoutMs);
            if ((r is null || r.Length < 1 || r[0] != 0x7E) && !keepAliveWarned)
            {
                keepAliveWarned = true;
                log?.Invoke("tester present (3E 00) answered "
                    + (r is null ? "nothing" : BitConverter.ToString(r)) + " -- continuing");
            }
            nextKeepAlive = Environment.TickCount64 + keepAliveMs;
        }

        try
        {
            Request(uds, new byte[] { 0x10, 0x02 }, timeoutMs, 0, "programming session", cancel);
            opened = true;
            nextKeepAlive = Environment.TickCount64 + keepAliveMs;
            log?.Invoke("programming session open");

            byte[] f100 = Request(uds, new byte[] { 0x2E, 0xF1, 0x00, 0x01, 0x00 },
                timeoutMs, 0, "2E F1 00", cancel);
            if (f100.Length < 3 || f100[0] != 0x6E || f100[1] != 0xF1 || f100[2] != 0x00)
                throw new RkFlasherException("unexpected reply to 2E F1 00: "
                    + BitConverter.ToString(f100));
            log?.Invoke("2E F1 00 01 00 accepted");

            log?.Invoke("erasing");
            eraseSent = true;

            Request(uds, new byte[] { 0x31, 0x01, 0xFF, 0x00 }, 10_000, 120_000, "erase", cancel);
            log?.Invoke("erased");
            KeepAlive();

            Request(uds, new byte[] { 0x2E, 0xF1, 0x01,
                image.FirmwareKeys[0], image.FirmwareKeys[1], image.FirmwareKeys[2] },
                timeoutMs, 0, "scramble keys", cancel);
            log?.Invoke("scramble keys accepted");

            byte[] resp = Request(uds, new byte[] { 0x34, 0x00, 0x44,
                (byte)(image.Start >> 24), (byte)(image.Start >> 16), (byte)(image.Start >> 8), (byte)image.Start,
                (byte)(image.Size >> 24), (byte)(image.Size >> 16), (byte)(image.Size >> 8), (byte)image.Size },
                timeoutMs, 0, "request download", cancel);
            if (resp.Length < 4 || resp[0] != 0x74 || resp[1] >> 4 == 0)
                throw new RkFlasherException("unexpected reply to 34: "
                    + BitConverter.ToString(resp));
            int maxBlock = 0;
            for (int i = 0; i < (resp[1] >> 4); i++)
                maxBlock = (maxBlock << 8) | resp[2 + i];
            int chunk = Math.Min(maxBlock, 0xFFF) - 2;
            log?.Invoke(string.Format("download accepted: 0x{0:X}+0x{1:X}, {2} data bytes per block",
                image.Start, image.Size, chunk));

            byte count = 0;
            for (long pos = 0; pos < total; pos += chunk)
            {
                cancel.ThrowIfCancellationRequested();
                KeepAlive();
                count++;
                int take = (int)Math.Min(chunk, total - pos);
                byte[] block = new byte[2 + take];
                block[0] = 0x36;
                block[1] = count;
                Array.Copy(image.Payload, pos, block, 2, take);
                byte[] ack = Request(uds, block, 5000, 0, null, cancel);
                if (ack.Length < 2 || ack[0] != 0x76 || ack[1] != count)
                    throw new RkFlasherException(string.Format(
                        "block {0} acknowledged as {1}", count,
                        ack.Length < 2 ? BitConverter.ToString(ack) : ack[1].ToString()));
                progress?.Invoke(Math.Min(pos + chunk, total), total);
            }
            log?.Invoke(string.Format("transferred {0:N0} bytes in {1:F1} s", total, sw.Elapsed.TotalSeconds));

            KeepAlive();
            Request(uds, new byte[] { 0x37 }, timeoutMs, 0, "transfer exit", cancel);
            log?.Invoke("transfer exit accepted; verifying");
            if (verifyDelayMs > 0 && cancel.WaitHandle.WaitOne(verifyDelayMs))
                cancel.ThrowIfCancellationRequested();
            Request(uds, new byte[] { 0x31, 0x01, 0xFF, 0x01 }, 10_000, 120_000, "verify", cancel);
            log?.Invoke("verify accepted");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (RkFlasherException e)
        {
            if (eraseSent)
                throw new RkFlasherException(e.Message + RecoverNote);
            if (opened)
                throw new RkFlasherException(e.Message + NotErasedNote);
            throw;
        }
        return total;
    }

    /// <summary>
    /// Asks the kernel to restart after a verified write: 11 01, answered
    /// 51 01 and followed by a reset within tens of milliseconds, after
    /// which the boot block starts the new app. Not part of HDS's sequence
    /// (it has the ignition cycled instead), but the boot block has the
    /// handler, and without it the wait never ends by itself: left alone
    /// the kernel resets about 2.7 s after the verify, but the version
    /// poll that follows a write keeps its session alive -- seen on the
    /// bench, reproduced on the tl-ecu emulator. Never throws; false means
    /// the ECM did not take it and the ignition has to be cycled.
    /// </summary>
    public static bool RequestRestart(IsoTp uds, Action<string> log = null, int timeoutMs = 1000)
    {
        try
        {
            uds.Send(new byte[] { 0x11, 0x01 });
            long deadline = Environment.TickCount64 + timeoutMs;
            while (true)
            {
                long left = deadline - Environment.TickCount64;
                byte[] resp = left > 0 ? uds.Receive((int)left) : null;
                if (resp is null)
                {
                    log?.Invoke("restart request (11 01): no answer");
                    return false;
                }
                if (resp.Length >= 1 && resp[0] == 0x51)
                {
                    log?.Invoke("restarting ECM...");
                    return true;
                }
                if (resp.Length >= 3 && resp[0] == 0x7F && resp[1] == 0x11 && resp[2] != 0x78)
                {
                    log?.Invoke("restart request (11 01) refused: NRC " + resp[2].ToString("X2"));
                    return false;
                }
            }
        }
        catch (RkFlasherException e)
        {
            log?.Invoke("restart request (11 01) failed: " + e.Message);
            return false;
        }
    }

    /// <summary>
    /// HDS's check after the write, once the ignition has been cycled: ask
    /// for the version once a second, up to 60 times, until the ECM answers,
    /// then require the file's own version. Returns that version. Throws if
    /// the ECM never answers or reports something else.
    /// </summary>
    public static string ConfirmVersion(IsoTp uds, RkFlashImage image, Action<string> log = null,
        int tries = ConfirmTries, int intervalMs = ConfirmIntervalMs, int timeoutMs = 1000,
        CancellationToken cancel = default)
    {
        string want = image.Versions[image.Versions.Count - 1];
        for (int i = 0; i < tries; i++)
        {
            cancel.ThrowIfCancellationRequested();
            string got = null;
            try
            {
                got = RkIdentify.ReadVersion(uds, timeoutMs);
            }
            catch (RkFlasherException)
            {
                // still in its boot block, or mid power cycle: not an answer yet
            }
            if (got != null)
            {
                if (got.Trim('\0', ' ', '.') != want)
                    throw new RkFlasherException(string.Format(
                        "the ECM reports '{0}' after the write; the file installs '{1}'", got, want));
                log?.Invoke("ECM reports '" + got + "'");
                return got;
            }
            if (cancel.WaitHandle.WaitOne(intervalMs))
                cancel.ThrowIfCancellationRequested();
        }
        throw new RkFlasherException(string.Format(
            "no version answer in {0} tries -- the ECM is not running the new image", tries));
    }

    /// <summary>
    /// Send, receive, and fold pending replies (7F sid 78) into a longer
    /// wait -- the erase and the verify answer "pending" for tens of
    /// seconds. A pending budget of 0 means the service is not expected to
    /// pend at all.
    /// </summary>
    /// <summary>Ceiling on "pending" for a service that should not pend at all.</summary>
    private const long UnexpectedPendingMs = 30_000;

    internal static byte[] Request(IsoTp uds, byte[] payload, int timeoutMs, long pendingBudgetMs,
        string what, CancellationToken cancel)
    {
        byte sid = payload[0];
        uds.Send(payload);
        long start = Environment.TickCount64;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            byte[] resp = uds.Receive(timeoutMs);
            if (resp is null)
                throw new RkFlasherException("no reply to " + (what ?? sid.ToString("X2")));
            if (resp.Length >= 1 && resp[0] == 0x7E)
                continue;                               // a late tester-present answer, not ours
            if (resp.Length >= 3 && resp[0] == 0x7F && resp[1] == sid && resp[2] == 0x78)
            {
                // Services not expected to pend still get a ceiling, so a
                // block that answers "pending" forever cannot hang the flash.
                long budget = pendingBudgetMs > 0 ? pendingBudgetMs : UnexpectedPendingMs;
                if (Environment.TickCount64 > start + budget)
                    throw new RkFlasherException((what ?? "request " + sid.ToString("X2"))
                        + " still pending after " + (budget / 1000) + " s");
                continue;
            }
            RkSecurity.CheckNegative(resp, sid);
            return resp;
        }
    }
}
