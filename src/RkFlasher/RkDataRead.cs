using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RkFlasher;

/// <summary>
/// Reads the ECM's plain identification values with service 22 (read data
/// by identifier) in the default session. Nothing else is ever sent: no
/// session change, no security access, no write. An identifier the ECM
/// does not support is simply reported as such.
/// </summary>
public static class RkDataRead
{
    /// <summary>The identifiers asked, in order. Standard UDS identification DIDs.</summary>
    public static readonly (ushort Did, string Name)[] Identifiers =
    {
        (0xF181, "calibration ID"),
        (0xF190, "VIN"),
        (0xF187, "part number"),
        (0xF18C, "serial number"),
        (0xF110, "ECU identification"),
    };

    /// <summary>Value is null when the ECM refused or stayed silent; Note says which.</summary>
    public sealed record Item(ushort Did, string Name, byte[] Value, string Note)
    {
        /// <summary>Printable ASCII as text, anything else as hex.</summary>
        public string Text => Value == null ? null : Format(Value);
    }

    /// <summary>
    /// Printable ASCII as text, anything else as hex. This ECM puts a length
    /// byte in front of some strings (VIN: 0x11 + 17 characters, F110: 0x0E +
    /// 14 characters, then zero padding); that form is shown as its text.
    /// </summary>
    public static string Format(byte[] value)
    {
        static bool Pad(byte b) => b == 0 || b == 0x20 || b == 0xFF;
        static bool Printable(byte b) => b >= 0x20 && b < 0x7F;

        if (value.Length >= 2 && value[0] >= 1 && value[0] <= value.Length - 1
            && value.Skip(1).Take(value[0]).All(Printable)
            && value.Skip(1 + value[0]).All(Pad))
            return Encoding.ASCII.GetString(value, 1, value[0]).Trim();

        byte[] trimmed = value.Reverse().SkipWhile(Pad).Reverse().ToArray();
        if (trimmed.Length > 0 && trimmed.All(Printable))
            return Encoding.ASCII.GetString(trimmed).Trim();
        return value.Length == 0 ? "(empty)" : BitConverter.ToString(value).Replace("-", " ");
    }

    /// <summary>
    /// One 22 request. Returns the data bytes, or throws RkFlasherException
    /// with the reason (negative response, wrong reply). Returns null on silence.
    /// </summary>
    public static byte[] ReadDid(IsoTp uds, ushort did, int timeoutMs = 1500)
    {
        byte hi = (byte)(did >> 8), lo = (byte)did;
        uds.Send(new byte[] { 0x22, hi, lo });
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            int left = (int)(deadline - Environment.TickCount64);
            if (left <= 0)
                return null;
            byte[] resp = uds.Receive(left);
            if (resp == null)
                return null;
            if (resp.Length >= 3 && resp[0] == 0x7F && resp[1] == 0x22)
            {
                if (resp[2] == 0x78)                     // response pending: keep waiting
                {
                    deadline = Environment.TickCount64 + 5000;
                    continue;
                }
                throw new RkFlasherException(string.Format("NRC {0:X2} ({1})", resp[2],
                    RkIdentify.Nrc.TryGetValue(resp[2], out string text) ? text : "?"));
            }
            if (resp.Length >= 3 && resp[0] == 0x62 && resp[1] == hi && resp[2] == lo)
                return resp.Skip(3).ToArray();
            // a reply to something else: not ours
        }
    }

    /// <summary>Asks every identifier in <see cref="Identifiers"/> and logs the ones that answer.</summary>
    public static List<Item> ReadAll(ICanLink link, byte ecu, Action<string> log, int timeoutMs = 1500)
    {
        var uds = new IsoTp(link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
        var items = new List<Item>();
        foreach (var (did, name) in Identifiers)
        {
            Item item;
            try
            {
                byte[] value = ReadDid(uds, did, timeoutMs);
                item = value == null
                    ? new Item(did, name, null, "no answer")
                    : new Item(did, name, value, null);
            }
            catch (RkFlasherException e)
            {
                item = new Item(did, name, null, e.Message);
            }
            items.Add(item);
            if (item.Value != null)
                log?.Invoke(string.Format("{0:X4} {1}: {2}", did, name, item.Text));
        }
        return items;
    }
}
