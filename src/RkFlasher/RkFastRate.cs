using System;

namespace RkFlasher;

/// <summary>
/// 1 Mbit/s for the fast paths -- bench only: every node on the bus has to
/// follow, so on the car (500 kbit/s, shared) it must stay off.
///
/// The ECM's CAN controller runs from its 8 MHz crystal with 16 time quanta
/// per bit (CTRL 0x00AB0004, the same in the boot block and the app). The
/// annexes can rewrite just the bit-timing fields: 8 quanta, sample point
/// 75 %, gives 1 Mbit/s. Both forms answer at the NEW rate, so the adapter
/// is retimed right after the request and listens for the answer there;
/// the ECM keeps retransmitting it until someone acknowledges.
///
///     app     23 42 pp ss 00 qq 00        -> 63 42
///     kernel  31 01 FF 02 pp ss 00 qq     -> 71 01 FF 02   (after arming)
///
/// pp = prescaler-1, ss = RJW/PSEG1/PSEG2, qq = PROPSEG. A reset puts the
/// ECM back at 500 kbit/s by itself.
/// </summary>
public static class RkFastRate
{
    public const int Normal = 500_000, High = 1_000_000;

    private static readonly byte[] Timing500k = { 0x00, 0xAB, 0x00, 0x04 };
    private static readonly byte[] Timing1M = { 0x00, 0x51, 0x00, 0x01 };

    private static byte[] Timing(int bitrate) => bitrate == High ? Timing1M
        : bitrate == Normal ? Timing500k
        : throw new ArgumentOutOfRangeException(nameof(bitrate), "500000 or 1000000");

    /// <summary>The running app, behind its 27 41 grant.</summary>
    public static bool SwitchApp(IsoTp uds, ICanLink link, int bitrate, Action<string> log = null)
    {
        byte[] t = Timing(bitrate);
        return Switch(uds, link, bitrate, new byte[] { 0x23, 0x42, t[0], t[1], t[2], t[3], 0x00 },
            r => r.Length >= 2 && r[0] == 0x63 && r[1] == 0x42, log);
    }

    /// <summary>The extended kernel, after the arming erase and before anything is erased.</summary>
    public static bool SwitchKernel(IsoTp uds, ICanLink link, int bitrate, Action<string> log = null)
    {
        byte[] t = Timing(bitrate);
        return Switch(uds, link, bitrate, new byte[] { 0x31, 0x01, 0xFF, 0x02, t[0], t[1], t[2], t[3] },
            r => r.Length >= 4 && r[0] == 0x71 && r[3] == 0x02, log);
    }

    /// <summary>
    /// True: both ends are at the new rate. False: the ECM refused or the
    /// adapter cannot retime, both ends still at the old rate. Throws when
    /// the ECM answers at neither rate -- it has to be power-cycled.
    /// </summary>
    private static bool Switch(IsoTp uds, ICanLink link, int bitrate, byte[] request,
        Func<byte[], bool> isOk, Action<string> log)
    {
        if (link is not IBitrateLink rate)
        {
            log?.Invoke("this adapter cannot change its bit rate while open -- staying at 500 kbit/s");
            return false;
        }
        int old = rate.Bitrate;
        if (old == bitrate)
            return true;
        uds.Send(request);
        rate.SetBitrate(bitrate);
        byte[] resp = Await(uds, isOk, 1500);
        if (resp is not null && isOk(resp))
        {
            log?.Invoke(string.Format("CAN at {0:N0} bit/s", bitrate));
            return true;
        }
        // Nothing good at the new rate: the ECM did not follow. A refusal may
        // already be in hand (it can beat the adapter's changeover); otherwise
        // whatever the ECM said at the old rate is still being retransmitted.
        rate.SetBitrate(old);
        if (resp is null)
            resp = Await(uds, isOk, 1500);
        if (resp is not null && resp.Length >= 3 && resp[0] == 0x7F)
        {
            log?.Invoke(string.Format("the ECM refused the bit-rate change (NRC {0:X2}) -- staying at {1:N0} bit/s",
                resp[2], old));
            return false;
        }
        throw new RkFlasherException(string.Format(
            "the ECM answered at neither {0:N0} nor {1:N0} bit/s after a bit-rate change."
            + "\nCycle ECM power; it comes back at 500 kbit/s.", bitrate, old));
    }

    private static byte[] Await(IsoTp uds, Func<byte[], bool> isOk, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            long left = deadline - Environment.TickCount64;
            if (left <= 0)
                return null;
            byte[] resp;
            try
            {
                resp = uds.Receive((int)left);
            }
            catch (RkFlasherException)
            {
                continue;                                   // fragments from the changeover
            }
            if (resp is null)
                return null;
            if (isOk(resp) || (resp.Length >= 3 && resp[0] == 0x7F && resp[2] != 0x78))
                return resp;
        }
    }

    /// <summary>Puts the adapter (only) back at 500 kbit/s, after the ECM has restarted.</summary>
    public static void AdapterToNormal(ICanLink link)
    {
        if (link is IBitrateLink rate && rate.Bitrate != Normal)
            rate.SetBitrate(Normal);
    }
}
