using System;
using System.Collections.Generic;
using System.Linq;

namespace KeiFlash;

/// <summary>
/// Honda's data list: service 22 with identifiers 26xx, up to three per
/// request, answered in the default session with no unlock. Each
/// identifier returns 54 bytes: 6 bytes of validity bits, then 48 data
/// bytes. Far faster than asking for standard values one at a time: one
/// request carries about forty values.
///
/// Only fields whose meaning and scaling were settled against a running
/// engine are listed (37805-RK2-A960; see the data-list notes in the
/// research repository).
/// </summary>
public static class RkDataList
{
    public const int BlockLength = 54;
    private const int Flags = 6;                    // validity bytes ahead of the data
    private const double Stoich = 14.7;

    /// <summary>The identifiers asked for together, every round.</summary>
    public static readonly ushort[] Fast = { 0x2610, 0x2611, 0x2612 };

    /// <summary>
    /// One value in a block. Blank is a raw value the ECM uses for "nothing
    /// to report" (a trim byte of 0 while fuelling is open loop, a target
    /// of 0): such a reading is left out instead of shown as a number.
    /// </summary>
    public sealed record Field(ushort Id, int Offset, int Size, string Key, string Label, string Unit, string Format,
                               Func<int, double> Scale, int? Blank = null);

    public static readonly Field[] Fields =
    {
        new(0x2610, 0, 2, "rpm", "Engine speed", "rpm", "0", x => x / 4.0),
        new(0x2610, 12, 1, "speed_kmh", "Road speed", "km/h", "0", x => x),
        new(0x2610, 2, 1, "throttle_pct", "Throttle", "%", "0.0", x => x * 100.0 / 255),
        new(0x2610, 3, 1, "rel_throttle_pct", "Throttle, relative", "%", "0.0", x => x * 100.0 / 255),
        new(0x2610, 13, 1, "load_pct", "Load", "%", "0", x => x * 100.0 / 255),
        new(0x2610, 33, 2, "abs_load_pct", "Absolute load", "%", "0", x => x * 100.0 / 255),
        new(0x2610, 15, 1, "timing_deg", "Spark advance", "°", "0.0", x => x / 2.0 - 64),
        new(0x2610, 28, 2, "maf_gs", "Air flow", "g/s", "0.00", x => x / 100.0),
        new(0x2610, 9, 1, "map_kpa", "Manifold pressure", "kPa", "0", x => x),
        new(0x2610, 11, 1, "baro_kpa", "Barometric pressure", "kPa", "0", x => x),
        new(0x2610, 5, 1, "coolant_c", "Coolant", "°C", "0", x => x - 40),
        new(0x2610, 7, 1, "intake_c", "Intake air", "°C", "0", x => x - 40),
        new(0x2610, 16, 1, "battery_v", "Battery", "V", "0.0", x => x / 10.0),
        new(0x2610, 18, 2, "inj1_raw", "Injection duration 1 (raw)", "", "0", x => x),
        new(0x2612, 23, 2, "inj2_raw", "Injection duration 2 (raw)", "", "0", x => x),
        // Bank 1 is read from the copy the ECM flags as supported (bytes 12-23).
        new(0x2611, 14, 2, "afr1", "Air-fuel ratio, bank 1", ":1", "0.00", x => x / 32768.0 * Stoich),
        new(0x2611, 26, 2, "afr2", "Air-fuel ratio, bank 2", ":1", "0.00", x => x / 32768.0 * Stoich),
        new(0x2611, 18, 2, "afr_target", "Air-fuel ratio, target", ":1", "0.00", x => x / 32768.0 * Stoich, Blank: 0),
        new(0x2611, 16, 1, "stft1_pct", "Short-term trim, bank 1", "%", "0.0", x => (x - 128) * 100.0 / 128, Blank: 0),
        new(0x2611, 28, 1, "stft2_pct", "Short-term trim, bank 2", "%", "0.0", x => (x - 128) * 100.0 / 128, Blank: 0),
        new(0x2611, 17, 1, "ltft1_pct", "Long-term trim, bank 1", "%", "0.0", x => (x - 128) * 100.0 / 128, Blank: 0),
        new(0x2611, 29, 1, "ltft2_pct", "Long-term trim, bank 2", "%", "0.0", x => (x - 128) * 100.0 / 128, Blank: 0),
        // 1 open loop (not ready), 2 closed loop, 4 open loop (load), 8 open loop (fault), 16 closed loop (fault)
        new(0x2611, 20, 1, "fuel_status1", "Fuel loop status, bank 1", "", "0", x => x),
        new(0x2611, 32, 1, "fuel_status2", "Fuel loop status, bank 2", "", "0", x => x),
        new(0x2610, 8, 1, "map_sensor_v", "Manifold sensor", "V", "0.00", x => x * 5.0 / 255),
        new(0x2610, 4, 1, "coolant_sensor_v", "Coolant sensor", "V", "0.00", x => x * 5.0 / 255),
        new(0x2610, 6, 1, "intake_sensor_v", "Intake air sensor", "V", "0.00", x => x * 5.0 / 255),
    };

    /// <summary>`22` followed by the identifiers.</summary>
    public static byte[] Request(IReadOnlyList<ushort> ids)
    {
        var r = new byte[1 + 2 * ids.Count];
        r[0] = 0x22;
        for (int i = 0; i < ids.Count; i++)
        {
            r[1 + 2 * i] = (byte)(ids[i] >> 8);
            r[2 + 2 * i] = (byte)ids[i];
        }
        return r;
    }

    /// <summary>
    /// The blocks in a reply to Request(ids), by identifier; null when the
    /// reply is not the positive answer to exactly those identifiers.
    /// </summary>
    public static Dictionary<ushort, byte[]> Parse(byte[] reply, IReadOnlyList<ushort> ids)
    {
        int each = 2 + BlockLength;
        if (reply is null || reply.Length != 1 + each * ids.Count || reply[0] != 0x62)
            return null;
        var blocks = new Dictionary<ushort, byte[]>();
        for (int i = 0; i < ids.Count; i++)
        {
            int at = 1 + each * i;
            if (((reply[at] << 8) | reply[at + 1]) != ids[i])
                return null;
            blocks[ids[i]] = reply[(at + 2)..(at + each)];
        }
        return blocks;
    }

    /// <summary>One field's value from its block; null when the ECM has nothing to report there.</summary>
    public static double? Value(Field f, byte[] block)
    {
        int raw = 0;
        for (int i = 0; i < f.Size; i++)
            raw = (raw << 8) | block[Flags + f.Offset + i];
        return raw == f.Blank ? null : f.Scale(raw);
    }

    /// <summary>
    /// True when the ECM flags this data byte as one it supports: the six
    /// leading bytes hold one bit per data byte, most significant first.
    /// Unflagged bytes are often filled all the same, so this is recorded
    /// for study and not used to hide values.
    /// </summary>
    public static bool Flagged(byte[] block, int offset) =>
        (block[offset >> 3] & (0x80 >> (offset & 7))) != 0;

    /// <summary>Asks for the fast identifiers once. Null when this ECM does not answer the data list.</summary>
    public static Dictionary<ushort, byte[]> ReadBlocks(IsoTp uds, int timeoutMs = 300) =>
        Parse(RkObd.Ask(uds, Request(Fast), timeoutMs), Fast);

    /// <summary>The values in a set of blocks, by key; fields with nothing to report are left out.</summary>
    public static Dictionary<string, double> Decode(Dictionary<ushort, byte[]> blocks)
    {
        var values = new Dictionary<string, double>();
        foreach (Field f in Fields)
            if (blocks.TryGetValue(f.Id, out byte[] b) && Value(f, b) is double v)
                values[f.Key] = v;
        return values;
    }

    /// <summary>ReadBlocks and Decode in one step.</summary>
    public static Dictionary<string, double> Read(IsoTp uds, int timeoutMs = 300)
    {
        Dictionary<ushort, byte[]> blocks = ReadBlocks(uds, timeoutMs);
        return blocks is null ? null : Decode(blocks);
    }

    public static string Show(Field f, double value) =>
        value.ToString(f.Format, System.Globalization.CultureInfo.InvariantCulture);
}
