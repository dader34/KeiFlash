using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace KeiFlash;

/// <summary>
/// The standard OBD services the ECM answers on its diagnostic address:
/// live values (mode 01), stored and pending trouble codes (modes 03 and
/// 07) and clearing them (mode 04). All are plain requests in the default
/// session; none needs an unlock.
/// </summary>
public static class RkObd
{
    /// <summary>
    /// One thing to read. A mode 01 value has a Pid and a Decode; a mode 06
    /// monitor result has a Monitor and a Test instead and is the test's
    /// value as a plain count.
    /// </summary>
    public sealed record Value(byte Pid, string Key, string Label, string Unit, string Format,
                               Func<byte[], double> Decode, bool Slow = false, byte Monitor = 0, byte Test = 0);

    private const double Stoich = 14.7;      // petrol; lambda 1.00

    private static double U16(byte[] d) => (d[0] << 8) | d[1];

    /// <summary>The values asked for; an ECM that does not answer one is simply not shown it.</summary>
    public static readonly Value[] Values =
    {
        new(0x0C, "rpm", "Engine speed", "rpm", "0", d => U16(d) / 4),
        new(0x0D, "speed_kmh", "Road speed", "km/h", "0", d => d[0]),
        new(0x49, "pedal_pct", "Pedal", "%", "0", d => d[0] * 100.0 / 255),
        new(0x11, "throttle_pct", "Throttle", "%", "0", d => d[0] * 100.0 / 255),
        new(0x4C, "throttle_cmd_pct", "Throttle commanded", "%", "0", d => d[0] * 100.0 / 255),
        new(0x04, "load_pct", "Load", "%", "0", d => d[0] * 100.0 / 255),
        new(0x43, "abs_load_pct", "Absolute load", "%", "0", d => U16(d) * 100.0 / 255),
        new(0x0E, "timing_deg", "Spark advance", "°", "0.0", d => d[0] / 2.0 - 64),
        new(0x10, "maf_gs", "Air flow", "g/s", "0.00", d => U16(d) / 100),
        new(0x0B, "map_kpa", "Manifold pressure", "kPa", "0", d => d[0]),
        new(0x34, "afr1", "Air-fuel ratio, bank 1", ":1", "0.00", d => U16(d) / 32768 * Stoich),
        new(0x38, "afr2", "Air-fuel ratio, bank 2", ":1", "0.00", d => U16(d) / 32768 * Stoich),
        new(0x44, "afr_target", "Air-fuel ratio, target", ":1", "0.00", d => U16(d) / 32768 * Stoich),
        new(0x06, "stft1_pct", "Short-term trim, bank 1", "%", "0.0", d => d[0] * 100.0 / 128 - 100),
        new(0x08, "stft2_pct", "Short-term trim, bank 2", "%", "0.0", d => d[0] * 100.0 / 128 - 100),
        new(0x07, "ltft1_pct", "Long-term trim, bank 1", "%", "0.0", d => d[0] * 100.0 / 128 - 100, Slow: true),
        new(0x09, "ltft2_pct", "Long-term trim, bank 2", "%", "0.0", d => d[0] * 100.0 / 128 - 100, Slow: true),
        new(0x15, "o2_rear1_v", "Rear oxygen sensor, bank 1", "V", "0.00", d => d[0] / 200.0, Slow: true),
        new(0x19, "o2_rear2_v", "Rear oxygen sensor, bank 2", "V", "0.00", d => d[0] / 200.0, Slow: true),
        new(0x05, "coolant_c", "Coolant", "°C", "0", d => d[0] - 40, Slow: true),
        new(0x0F, "intake_c", "Intake air", "°C", "0", d => d[0] - 40, Slow: true),
        new(0x3C, "cat1_c", "Catalyst, bank 1", "°C", "0", d => U16(d) / 10 - 40, Slow: true),
        new(0x3D, "cat2_c", "Catalyst, bank 2", "°C", "0", d => U16(d) / 10 - 40, Slow: true),
        new(0x33, "baro_kpa", "Barometric pressure", "kPa", "0", d => d[0], Slow: true),
        new(0x2C, "egr_cmd_pct", "EGR commanded", "%", "0", d => d[0] * 100.0 / 255, Slow: true),
        new(0x2E, "purge_pct", "Purge commanded", "%", "0", d => d[0] * 100.0 / 255, Slow: true),
        new(0x2F, "fuel_level_pct", "Fuel level", "%", "0", d => d[0] * 100.0 / 255, Slow: true),
        new(0x42, "battery_v", "Battery", "V", "0.0", d => U16(d) / 1000, Slow: true),
        new(0x1F, "run_s", "Run time", "s", "0", d => U16(d), Slow: true),
        // misfires counted in this drive cycle, per cylinder (mode 06, monitors A2-A7, test 0C)
        new(0, "misfire1", "Misfires, cylinder 1", "", "0", null, Slow: true, Monitor: 0xA2, Test: 0x0C),
        new(0, "misfire2", "Misfires, cylinder 2", "", "0", null, Slow: true, Monitor: 0xA3, Test: 0x0C),
        new(0, "misfire3", "Misfires, cylinder 3", "", "0", null, Slow: true, Monitor: 0xA4, Test: 0x0C),
        new(0, "misfire4", "Misfires, cylinder 4", "", "0", null, Slow: true, Monitor: 0xA5, Test: 0x0C),
        new(0, "misfire5", "Misfires, cylinder 5", "", "0", null, Slow: true, Monitor: 0xA6, Test: 0x0C),
        new(0, "misfire6", "Misfires, cylinder 6", "", "0", null, Slow: true, Monitor: 0xA7, Test: 0x0C),
    };

    /// <summary>One request, waiting through "response pending". Null when the ECM stays silent.</summary>
    public static byte[] Ask(IsoTp uds, byte[] request, int timeoutMs = 300)
    {
        uds.Send(request);
        for (int i = 0; i < 20; i++)
        {
            byte[] r = uds.Receive(timeoutMs);
            if (r is null)
                return null;
            if (r.Length >= 3 && r[0] == 0x7F && r[2] == 0x78)
                continue;
            return r;
        }
        return null;
    }

    public static string CodeName(byte hi, byte lo) =>
        string.Format("{0}{1}{2:X}{3:X2}", "PCBU"[hi >> 6], (hi >> 4) & 3, hi & 15, lo);

    /// <summary>The codes in a mode 03 or 07 reply; null when the reply is not that mode's answer.</summary>
    public static List<string> ParseCodes(byte[] reply, byte mode)
    {
        if (reply is null || reply.Length < 1 || reply[0] != 0x40 + mode)
            return null;
        int at = reply.Length % 2 == 0 ? 2 : 1;        // on CAN a count byte follows the mode
        var codes = new List<string>();
        for (; at + 1 < reply.Length; at += 2)
            if (reply[at] != 0 || reply[at + 1] != 0)
                codes.Add(CodeName(reply[at], reply[at + 1]));
        return codes;
    }

    /// <summary>Stored and pending codes; a list is null when the ECM did not answer that request.</summary>
    public static (List<string> Stored, List<string> Pending) ReadCodes(IsoTp uds) =>
        (ParseCodes(Ask(uds, new byte[] { 0x03 }, 600), 0x03), ParseCodes(Ask(uds, new byte[] { 0x07 }, 600), 0x07));

    /// <summary>Clears stored codes and the monitors' results. True when the ECM confirmed.</summary>
    public static bool ClearCodes(IsoTp uds)
    {
        byte[] r = Ask(uds, new byte[] { 0x04 }, 2000);
        return r is not null && r.Length >= 1 && r[0] == 0x44;
    }

    /// <summary>One live value; null when the ECM does not answer it.</summary>
    public static double? Read(IsoTp uds, Value v, int timeoutMs = 120)
    {
        if (v.Monitor != 0)
            return TestValue(Ask(uds, new byte[] { 0x06, v.Monitor }, Math.Max(timeoutMs, 300)), v.Monitor, v.Test);
        byte[] r = Ask(uds, new byte[] { 0x01, v.Pid }, timeoutMs);
        if (r is null || r.Length < 3 || r[0] != 0x41 || r[1] != v.Pid)
            return null;
        try
        {
            return v.Decode(r[2..]);
        }
        catch (IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// One test's value from a mode 06 reply: after the 46, records of
    /// monitor, test, unit, value(2), minimum(2), maximum(2). Null when the
    /// reply is not that monitor's or does not carry the test.
    /// </summary>
    public static double? TestValue(byte[] reply, byte monitor, byte test)
    {
        if (reply is null || reply.Length < 1 || reply[0] != 0x46)
            return null;
        for (int at = 1; at + 9 <= reply.Length; at += 9)
            if (reply[at] == monitor && reply[at + 1] == test)
                return (reply[at + 3] << 8) | reply[at + 4];
        return null;
    }

    public static string Show(Value v, double value) => value.ToString(v.Format, CultureInfo.InvariantCulture);
}

/// <summary>A recording of live values: one CSV row per round of readings.</summary>
public sealed class RkLiveLog : IDisposable
{
    public static string DefaultDirectory => Path.Combine(RkStockLibrary.DataDirectory, "recordings");

    public string FilePath { get; }
    private readonly StreamWriter _out;
    private readonly (string Key, string Format)[] _columns;

    public RkLiveLog(IEnumerable<RkObd.Value> values, string directory = null, DateTime? now = null)
        : this(values.Select(v => (v.Key, v.Format)), directory, now)
    {
    }

    /// <summary>Columns by key and number format, in the order given.</summary>
    public RkLiveLog(IEnumerable<(string Key, string Format)> columns, string directory = null, DateTime? now = null)
    {
        _columns = columns.ToArray();
        directory ??= DefaultDirectory;
        Directory.CreateDirectory(directory);
        FilePath = Path.Combine(directory, "live-" + (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss") + ".csv");
        _out = new StreamWriter(FilePath);
        _out.WriteLine("t," + string.Join(",", _columns.Select(c => c.Key)));
    }

    public void Write(double seconds, IReadOnlyDictionary<string, double> latest)
    {
        _out.WriteLine(seconds.ToString("0.000", CultureInfo.InvariantCulture) + "," + string.Join(",",
            _columns.Select(c => latest.TryGetValue(c.Key, out double x) ? x.ToString(c.Format, CultureInfo.InvariantCulture) : "")));
    }

    private StreamWriter _raw;

    /// <summary>
    /// The undecoded data-list blocks for this moment, written next to the
    /// recording as <c>…-blocks.csv</c>: time, then each block in hex.
    /// </summary>
    public void WriteBlocks(double seconds, IReadOnlyList<ushort> ids, IReadOnlyDictionary<ushort, byte[]> blocks)
    {
        if (_raw is null)
        {
            _raw = new StreamWriter(Path.ChangeExtension(FilePath, null) + "-blocks.csv");
            _raw.WriteLine("t," + string.Join(",", ids.Select(i => i.ToString("X4"))));
        }
        _raw.WriteLine(seconds.ToString("0.000", CultureInfo.InvariantCulture) + "," + string.Join(",",
            ids.Select(i => blocks.TryGetValue(i, out byte[] b) ? Convert.ToHexString(b) : "")));
    }

    public void Dispose()
    {
        _raw?.Dispose();
        _out.Dispose();
    }
}
