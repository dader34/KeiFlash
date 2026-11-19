using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RkFlasher;

/// <summary>
/// Backups: the first read of an ECM that covers its whole program is kept
/// in the app's data folder, and a flash is not started until one exists.
/// In recovery mode the newest backup is offered to be written back.
///
/// A backup is the bin as read (full dump, or the app area) plus a small
/// .json beside it: when it was taken, the ECM's address, VIN and version.
/// The VIN ties a backup to its ECM; an ECM whose VIN could not be read is
/// matched by address alone.
/// </summary>
public static class RkBackup
{
    public static string DefaultDirectory => Path.Combine(RkStockLibrary.DataDirectory, "backups");

    public sealed record Entry(string Path, DateTime Taken, byte Ecu, string Vin, string Version, uint Start)
    {
        /// <summary>The date as the windows show it.</summary>
        public string When => Taken.ToString("d MMMM yyyy 'at' HH:mm", CultureInfo.CurrentCulture);
    }

    /// <summary>A read of [start, end) holds everything a flash writes.</summary>
    public static bool Covers(uint start, uint end) =>
        start <= RkRomChecksum.Base && end == RkRead.FlashEnd;

    private static string Clean(string s) =>
        new string((s ?? "").Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());

    /// <summary>Stores a read as a backup. image is the bytes of [start, 0x200000).</summary>
    public static Entry Save(byte[] image, uint start, byte ecu, string vin, string version,
        DateTime? taken = null, string directory = null)
    {
        if (!Covers(start, start + (uint)image.Length))
            throw new RkFlasherException("a backup has to cover the whole program (0x20000-0x1FFFFF)");
        directory ??= DefaultDirectory;
        Directory.CreateDirectory(directory);
        DateTime when = taken ?? DateTime.Now;
        vin = Clean(vin);
        version = Clean(version);
        string stem = string.Format("backup-{0}-{1:yyyyMMdd-HHmmss}",
            vin.Length > 0 ? vin : "ecm" + ecu.ToString("X2"), when);
        string bin = System.IO.Path.Combine(directory, stem + ".bin");
        for (int n = 2; File.Exists(bin); n++)
            bin = System.IO.Path.Combine(directory, stem + "-" + n + ".bin");
        File.WriteAllBytes(bin + ".part", image);
        File.Move(bin + ".part", bin);
        var entry = new Entry(bin, when, ecu, vin, version, start);
        File.WriteAllText(System.IO.Path.ChangeExtension(bin, ".json"), JsonSerializer.Serialize(new
        {
            taken = when.ToString("o", CultureInfo.InvariantCulture),
            ecu = "0x" + ecu.ToString("X2"),
            vin,
            version,
            start = "0x" + start.ToString("X"),
            bytes = image.Length,
        }, new JsonSerializerOptions { WriteIndented = true }));
        return entry;
    }

    /// <summary>Every backup on disk, newest first. A bin without its .json is not one.</summary>
    public static List<Entry> List(string directory = null)
    {
        directory ??= DefaultDirectory;
        var list = new List<Entry>();
        if (!Directory.Exists(directory))
            return list;
        foreach (string meta in Directory.GetFiles(directory, "backup-*.json"))
        {
            try
            {
                string bin = System.IO.Path.ChangeExtension(meta, ".bin");
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(meta));
                JsonElement r = doc.RootElement;
                uint start = Convert.ToUInt32(r.GetProperty("start").GetString()[2..], 16);
                if (!File.Exists(bin) || new FileInfo(bin).Length != r.GetProperty("bytes").GetInt64()
                    || !Covers(start, start + (uint)new FileInfo(bin).Length))
                    continue;
                list.Add(new Entry(bin,
                    DateTime.Parse(r.GetProperty("taken").GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind),
                    Convert.ToByte(r.GetProperty("ecu").GetString()[2..], 16),
                    r.GetProperty("vin").GetString(), r.GetProperty("version").GetString(), start));
            }
            catch (Exception)
            {
                // a damaged entry is simply not offered
            }
        }
        return list.OrderByDescending(e => e.Taken).ToList();
    }

    /// <summary>
    /// The newest backup of this ECM, or null. With a VIN: the same VIN at
    /// the same address. Without one (recovery mode cannot read it): the
    /// newest at that address.
    /// </summary>
    public static Entry For(byte ecu, string vin, string directory = null)
    {
        vin = Clean(vin);
        return List(directory).FirstOrDefault(e => e.Ecu == ecu && (vin.Length == 0 || e.Vin == vin));
    }

    /// <summary>Every backup of this ECM, newest first (same matching as For).</summary>
    public static List<Entry> AllFor(byte ecu, string vin, string directory = null)
    {
        vin = Clean(vin);
        return List(directory).Where(e => e.Ecu == ecu && (vin.Length == 0 || e.Vin == vin)).ToList();
    }

    // ---- the last ECM seen at each address ---------------------------------
    //
    // Recovery mode gives no VIN (the boot block knows only its own version),
    // so the app remembers which ECM it last identified or flashed at an
    // address. An ECM usually lands in recovery mode right after a flash
    // from this same Mac, and then that is the one.

    private static string LastSeenFile(string directory) =>
        System.IO.Path.Combine(directory ?? DefaultDirectory, "last-seen.json");

    /// <summary>Notes that the ECM at this address has this VIN. An empty VIN is not noted.</summary>
    public static void RememberSeen(byte ecu, string vin, string directory = null)
    {
        vin = Clean(vin);
        if (vin.Length == 0)
            return;
        try
        {
            var all = ReadSeen(directory);
            all["0x" + ecu.ToString("X2")] = vin;
            Directory.CreateDirectory(directory ?? DefaultDirectory);
            File.WriteAllText(LastSeenFile(directory),
                JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // a note that cannot be written only costs the convenience
        }
    }

    /// <summary>The VIN last noted for this address, or null.</summary>
    public static string LastSeenVin(byte ecu, string directory = null) =>
        ReadSeen(directory).TryGetValue("0x" + ecu.ToString("X2"), out string vin) ? vin : null;

    private static Dictionary<string, string> ReadSeen(string directory)
    {
        try
        {
            string path = LastSeenFile(directory);
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
                       ?? new Dictionary<string, string>();
        }
        catch (Exception)
        {
        }
        return new Dictionary<string, string>();
    }

    /// <summary>
    /// The backup to offer an ECM in recovery mode: that of the ECM last seen
    /// at this address when it has one (Known = true), otherwise the newest
    /// at the address (Known = false: the user has to check the VIN).
    /// </summary>
    public static (Entry Backup, bool Known) ForRecovery(byte ecu, string directory = null)
    {
        string vin = LastSeenVin(ecu, directory);
        if (!string.IsNullOrEmpty(vin) && For(ecu, vin, directory) is { } own)
            return (own, true);
        return (For(ecu, null, directory), false);
    }
}
