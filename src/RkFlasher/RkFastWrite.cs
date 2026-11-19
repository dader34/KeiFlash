using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace RkFlasher;

/// <summary>
/// Partial, packed reflash for an ECM whose app image carries the fast-write
/// annex (tl-ecu tools/annex_write.py). The annex starts the boot block's
/// own reprogramming kernel from the running app and extends its RAM copy;
/// everything on the wire after the trigger is that kernel:
///
///     23 5A A5 46 57 52 54            trigger, to the unlocked app. No reply:
///                                     the ECM resets and announces 50 02
///     2E F1 00 01 00                  stock pre-erase step
///     31 01 FF 00                     arming: answered 7F 31 72, erases nothing
///     31 01 FF 00 &lt;start:3&gt; &lt;end:3&gt;   one per run of changed flash blocks
///     2E F1 01 ka kb kc               stock scramble-key step
///     34 11 44 &lt;addr:4&gt; &lt;size:4&gt;      one per run of non-blank 0x800 pages
///                                     (34 10 for an older annex: NRC 31 to 34 11)
///     36 nn &lt;stream&gt;                  one page each: packed, or 0x800 plain bytes;
///                                     with 34 11 a match may reach back into the
///                                     flash below the page
///     37
///     31 01 FF 01                     stock verify: the word sum of the whole app
///
/// Only flash blocks that differ from what the ECM holds are erased, and
/// blank pages are not sent. "What the ECM holds" is the caller's claim
/// (a dump, or the image this app last wrote). A wrong claim is caught by
/// the kernel's verify, which then leaves the ECM in its boot block --
/// recoverable with the ordinary flash, like any interrupted write.
///
/// If the arming erase is answered positively the kernel was not extended
/// and has just erased the whole app. The session then carries on as the
/// stock transfer (scrambled, full image) and says so.
///
/// The trigger is refused, with nothing changed, when the engine is turning
/// (NRC 22), without the 27 41 grant (NRC 33), or by an image without the
/// annex (NRC 31) -- Enter returns false for that last one.
/// </summary>
public static class RkFastWrite
{
    public static readonly byte[] Trigger = { 0x23, 0x5A, 0xA5, 0x46, 0x57, 0x52, 0x54 };
    public const int Page = 0x800;
    public const byte FormatPacked = 0x10;
    /// <summary>Packed, and a match may reach back into the flash below the page.</summary>
    public const byte FormatHistory = 0x11;

    /// <summary>The erase blocks of the app area (MPC5554: L4, L5, M0, M1, H0-H11).</summary>
    public static readonly (uint Start, uint End)[] Blocks = MakeBlocks();

    private static (uint, uint)[] MakeBlocks()
    {
        var b = new List<(uint, uint)>
        {
            (0x20000, 0x30000), (0x30000, 0x40000), (0x40000, 0x60000), (0x60000, 0x80000),
        };
        for (uint a = 0x80000; a < 0x200000; a += 0x20000)
            b.Add((a, a + 0x20000));
        return b.ToArray();
    }

    public sealed class Plan
    {
        /// <summary>Runs of adjacent changed blocks, as [start, end) addresses.</summary>
        public List<(uint Start, uint End)> Erase { get; } = new();
        /// <summary>Runs of adjacent non-blank pages inside the changed blocks.</summary>
        public List<(uint Address, List<byte[]> Pages)> Write { get; } = new();
        public int BlockCount { get; set; }
        public int PageCount { get; set; }
    }

    public sealed record Result(bool Fast, int Blocks, int Pages, long PayloadBytes, double Seconds);

    /// <summary>
    /// What to erase and what to send. current null = unknown: everything.
    /// Both images are the app slice (0x20000-0x1FFFFF).
    /// </summary>
    public static Plan MakePlan(byte[] target, byte[] current)
    {
        if (target.Length != RkRomChecksum.AppSize)
            throw new RkFlasherException("the target is not an app image (0x1E0000 bytes)");
        if (current is not null && current.Length != RkRomChecksum.AppSize)
            throw new RkFlasherException("the current image is not an app image (0x1E0000 bytes)");
        if (!RkRomChecksum.IsValid(target))
            throw new RkFlasherException("the target's ROM checksums are not zero");

        var plan = new Plan();
        foreach (var (lo, hi) in Blocks)
        {
            int o = (int)(lo - RkRomChecksum.Base), n = (int)(hi - lo);
            if (current is not null && target.AsSpan(o, n).SequenceEqual(current.AsSpan(o, n)))
                continue;
            plan.BlockCount++;
            if (plan.Erase.Count > 0 && plan.Erase[^1].End == lo)
                plan.Erase[^1] = (plan.Erase[^1].Start, hi);
            else
                plan.Erase.Add((lo, hi));
            for (uint a = lo; a < hi; a += Page)
            {
                byte[] page = target.AsSpan((int)(a - RkRomChecksum.Base), Page).ToArray();
                if (Array.TrueForAll(page, x => x == 0xFF))
                    continue;                               // erased flash already reads so
                if (plan.Write.Count > 0
                    && plan.Write[^1].Address + (uint)(Page * plan.Write[^1].Pages.Count) == a)
                    plan.Write[^1].Pages.Add(page);
                else
                    plan.Write.Add((a, new List<byte[]> { page }));
                plan.PageCount++;
            }
        }
        return plan;
    }

    /// <summary>
    /// One page as its 36 payload: the packed stream, or the page itself
    /// when packing does not shrink it (0x800 bytes means "plain" to the ECM).
    /// </summary>
    public static byte[] Pack(byte[] page)
    {
        if (page.Length != Page)
            throw new ArgumentException("a page is 0x800 bytes", nameof(page));
        var (stream, used) = RkPack.Encode(page, Page + 2);
        if (used == Page && stream.Length < Page)
            return stream;
        return page;
    }

    /// <summary>
    /// Sends the trigger to an app that is already in the extended session
    /// with the 27 41 grant, and waits for the kernel's 50 02. False: this
    /// image has no annex (NRC 31), nothing happened.
    /// </summary>
    public static bool Enter(IsoTp uds, Action<string> log = null, int announceMs = 5000,
        CancellationToken cancel = default)
    {
        uds.Send(Trigger);
        long deadline = Environment.TickCount64 + announceMs;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            long left = deadline - Environment.TickCount64;
            if (left <= 0)
                throw new RkFlasherException(
                    "the fast-write trigger was sent but the kernel never announced its session (50 02)."
                    + "\nCycle ECM power and identify again.");
            byte[] resp = uds.Receive((int)Math.Min(left, 500));
            if (resp is null)
                continue;
            if (resp.Length >= 3 && resp[0] == 0x7F && resp[1] == 0x23)
            {
                switch (resp[2])
                {
                    case 0x31: return false;
                    case 0x22: throw new RkFlasherException(
                        "fast write refused: the engine is turning (NRC 22). Stop the engine first.");
                    case 0x33: throw new RkFlasherException(
                        "fast write refused: the 27 41 grant is not open (NRC 33).");
                    default: RkSecurity.CheckNegative(resp, 0x23); break;
                }
            }
            if (resp.Length >= 2 && resp[0] == 0x50 && resp[1] == 0x02)
            {
                log?.Invoke("kernel session announced (50 02)");
                return true;
            }
        }
    }

    /// <summary>
    /// The session after Enter returned true. image supplies the target
    /// (image.Plain), the scramble keys and -- for the stock fallback -- the
    /// scrambled payload. current: what the ECM holds, or null.
    /// </summary>
    /// <remarks>
    /// With highSpeedLink given, the kernel is switched to 1 Mbit/s after
    /// arming (see RkFastRate). It stays there until it restarts, so the
    /// caller sends its restart request and then puts the adapter back.
    /// </remarks>
    public static Result Flash(IsoTp uds, RkFlashImage image, byte[] current,
        Action<string> log = null, Action<long, long> progress = null,
        int timeoutMs = 2000, CancellationToken cancel = default,
        ICanLink highSpeedLink = null)
    {
        List<string> bad = image.Problems();
        if (bad.Count > 0)
            throw new RkFlasherException("image refused:\n  - " + string.Join("\n  - ", bad));
        Plan plan = MakePlan(image.Plain, current);
        var sw = Stopwatch.StartNew();
        bool erasing = false;
        long payload = 0;
        try
        {
            // Nothing to write: stop before the arming erase. That erase
            // writes nothing to flash, but the kernel clears its "start the
            // app" word on the way in (seen on the bench: the ECM came back
            // in its boot block), and only a passed verify sets it again.
            if (plan.BlockCount == 0)
            {
                log?.Invoke("the ECM already holds this image: nothing erased, nothing written");
                return new Result(true, 0, 0, 0, sw.Elapsed.TotalSeconds);
            }

            byte[] f100 = RkFlash.Request(uds, new byte[] { 0x2E, 0xF1, 0x00, 0x01, 0x00 },
                timeoutMs, 0, "2E F1 00", cancel);
            if (f100.Length < 3 || f100[0] != 0x6E)
                throw new RkFlasherException("unexpected reply to 2E F1 00: " + BitConverter.ToString(f100));

            bool armed;
            try
            {
                // On an extended kernel this erases nothing and is refused.
                RkFlash.Request(uds, new byte[] { 0x31, 0x01, 0xFF, 0x00 }, 10_000, 120_000, "arming", cancel);
                armed = false;
                erasing = true;
            }
            catch (RkFlasherException e) when (e.Message.Contains("NRC 72"))
            {
                armed = true;
            }
            if (!armed)
            {
                log?.Invoke("the kernel was NOT extended: the arming erase ran as a full erase."
                    + " Continuing with the stock transfer of the whole image.");
                long sent = StockTail(uds, image, log, progress, timeoutMs, cancel);
                return new Result(false, Blocks.Length, (int)(sent / Page), sent, sw.Elapsed.TotalSeconds);
            }
            // Bench only: the extended kernel can retime its CAN controller.
            // Done before anything is erased. (The arming step has already
            // cleared the "start the app" word, so a failure from here on
            // leaves the ECM in its boot block until a flash is verified.)
            if (highSpeedLink is not null)
                RkFastRate.SwitchKernel(uds, highSpeedLink, RkFastRate.High, log);

            erasing = true;
            foreach (var (lo, hi) in plan.Erase)
                RkFlash.Request(uds, new byte[] { 0x31, 0x01, 0xFF, 0x00,
                    (byte)(lo >> 16), (byte)(lo >> 8), (byte)lo, (byte)(hi >> 16), (byte)(hi >> 8), (byte)hi },
                    10_000, 120_000, "erase", cancel);

            RkFlash.Request(uds, new byte[] { 0x2E, 0xF1, 0x01,
                image.FirmwareKeys[0], image.FirmwareKeys[1], image.FirmwareKeys[2] },
                timeoutMs, 0, "scramble keys", cancel);

            int done = 0;
            // Format 0x11 lets a page refer back to flash already written,
            // which is worth about a quarter of the bytes on a full image.
            // An older extension answers it with NRC 31 (nothing changed)
            // and gets its pages packed one by one.
            byte format = FormatHistory;
            var packer = new RkPack.HistoryPacker(image.Plain);
            foreach (var (addr, pages) in plan.Write)
            {
                uint size = (uint)(Page * pages.Count);
                byte[] Download(byte fmt) => RkFlash.Request(uds, new byte[] { 0x34, fmt, 0x44,
                    (byte)(addr >> 24), (byte)(addr >> 16), (byte)(addr >> 8), (byte)addr,
                    (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size },
                    timeoutMs, 0, "request download", cancel);
                byte[] resp;
                try
                {
                    resp = Download(format);
                }
                catch (RkFlasherException e) when (format == FormatHistory && e.Message.Contains("NRC 31"))
                {
                    format = FormatPacked;
                    packer = null;
                    resp = Download(format);
                }
                if (resp.Length < 2 || resp[0] != 0x74)
                    throw new RkFlasherException("unexpected reply to 34: " + BitConverter.ToString(resp));
                byte count = 0;                             // the 36 sequence byte: wraps
                int index = 0;                              // the page's place in this run: does not
                foreach (byte[] page in pages)
                {
                    cancel.ThrowIfCancellationRequested();
                    count++;
                    byte[] body = packer is not null
                        ? packer.Pack((int)(addr - RkRomChecksum.Base) + Page * index)
                        : Pack(page);
                    index++;
                    payload += body.Length;
                    byte[] block = new byte[2 + body.Length];
                    block[0] = 0x36;
                    block[1] = count;
                    body.CopyTo(block, 2);
                    byte[] ack = RkFlash.Request(uds, block, 5000, 0, null, cancel);
                    if (ack.Length < 2 || ack[0] != 0x76 || ack[1] != count)
                        throw new RkFlasherException(string.Format(
                            "page at 0x{0:X6} acknowledged as {1}", addr + (uint)(Page * (index - 1)),
                            BitConverter.ToString(ack)));
                    progress?.Invoke(++done, plan.PageCount);
                }
            }
            log?.Invoke(string.Format("{0} pages, {1:N0} bytes on the wire for {2:N0} of image, {3:F1} s",
                plan.PageCount, payload, (long)plan.PageCount * Page, sw.Elapsed.TotalSeconds));

            RkFlash.Request(uds, new byte[] { 0x37 }, timeoutMs, 0, "transfer exit", cancel);
            RkFlash.Request(uds, new byte[] { 0x31, 0x01, 0xFF, 0x01 }, 10_000, 120_000, "verify", cancel);
            log?.Invoke("verify accepted");
            return new Result(true, plan.BlockCount, plan.PageCount, payload, sw.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (RkFlasherException e)
        {
            if (erasing)
                throw new RkFlasherException(e.Message
                    + "\nThe ECM no longer holds a complete image and stays in its boot block."
                    + "\nRun the ordinary flash (fast path off) with the same file.");
            throw new RkFlasherException(e.Message + RkFlash.NotErasedNote);
        }
    }

    /// <summary>The stock transfer from a session that is already erased.</summary>
    private static long StockTail(IsoTp uds, RkFlashImage image, Action<string> log,
        Action<long, long> progress, int timeoutMs, CancellationToken cancel)
    {
        RkFlash.Request(uds, new byte[] { 0x2E, 0xF1, 0x01,
            image.FirmwareKeys[0], image.FirmwareKeys[1], image.FirmwareKeys[2] },
            timeoutMs, 0, "scramble keys", cancel);
        byte[] resp = RkFlash.Request(uds, new byte[] { 0x34, 0x00, 0x44,
            (byte)(image.Start >> 24), (byte)(image.Start >> 16), (byte)(image.Start >> 8), (byte)image.Start,
            (byte)(image.Size >> 24), (byte)(image.Size >> 16), (byte)(image.Size >> 8), (byte)image.Size },
            timeoutMs, 0, "request download", cancel);
        if (resp.Length < 4 || resp[0] != 0x74 || resp[1] >> 4 == 0)
            throw new RkFlasherException("unexpected reply to 34: " + BitConverter.ToString(resp));
        int maxBlock = 0;
        for (int i = 0; i < (resp[1] >> 4); i++)
            maxBlock = (maxBlock << 8) | resp[2 + i];
        int chunk = Math.Min(maxBlock, 0xFFF) - 2;
        long total = image.Payload.Length;
        byte count = 0;
        for (long pos = 0; pos < total; pos += chunk)
        {
            cancel.ThrowIfCancellationRequested();
            count++;
            int take = (int)Math.Min(chunk, total - pos);
            byte[] block = new byte[2 + take];
            block[0] = 0x36;
            block[1] = count;
            Array.Copy(image.Payload, pos, block, 2, take);
            byte[] ack = RkFlash.Request(uds, block, 5000, 0, null, cancel);
            if (ack.Length < 2 || ack[0] != 0x76 || ack[1] != count)
                throw new RkFlasherException("block " + count + " acknowledged as " + BitConverter.ToString(ack));
            progress?.Invoke(Math.Min(pos + chunk, total), total);
        }
        RkFlash.Request(uds, new byte[] { 0x37 }, timeoutMs, 0, "transfer exit", cancel);
        if (cancel.WaitHandle.WaitOne(RkFlash.VerifyDelayMs))
            cancel.ThrowIfCancellationRequested();
        RkFlash.Request(uds, new byte[] { 0x31, 0x01, 0xFF, 0x01 }, 10_000, 120_000, "verify", cancel);
        log?.Invoke("verify accepted (stock transfer)");
        return total;
    }
}
