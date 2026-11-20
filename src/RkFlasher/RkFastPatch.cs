using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RkFlasher;

/// <summary>
/// The fast read/write annexes as a data patch (defs/rk2-a960-fastpatch.json,
/// emitted by tl-ecu tools/emit_fastpatch.py). Each run names the bytes it
/// replaces, so the patch lands only on the code generation it was built
/// for -- a tuned calibration is fine, a different program is refused --
/// and the two ROM checksum words are rebalanced afterwards.
///
/// The patch reaches an ECM the ordinary way: flash the patched image once
/// with the stock path. From then on the ECM answers the fast requests,
/// for as long as every image written to it carries the patch.
/// </summary>
public sealed class RkFastPatch
{
    public sealed record Run(uint Address, byte[] Old, byte[] New);

    public string Name { get; private set; }
    public string BuiltFrom { get; private set; }
    public List<Run> Runs { get; } = new();

    /// <summary>
    /// The flash the patch owns, [Start, End): blank in a stock image. An
    /// older version of the patch found there is wiped before this one
    /// goes in. Zero-length when the file names none.
    /// </summary>
    public (uint Start, uint End) AnnexWindow { get; private set; }

    public static RkFastPatch Load(string path) => Parse(File.ReadAllText(path));

    public static RkFastPatch Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        var patch = new RkFastPatch
        {
            Name = root.TryGetProperty("name", out JsonElement n) ? n.GetString() : "",
            BuiltFrom = root.TryGetProperty("built_from", out JsonElement b) ? b.GetString() : "",
        };
        foreach (JsonElement r in root.GetProperty("runs").EnumerateArray())
        {
            string a = r.GetProperty("address").GetString();
            uint address = Convert.ToUInt32(a.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? a[2..] : a, 16);
            byte[] old = Convert.FromHexString(r.GetProperty("old").GetString());
            byte[] neu = Convert.FromHexString(r.GetProperty("new").GetString());
            if (old.Length != neu.Length || old.Length == 0)
                throw new RkFlasherException("fast patch: a run's old and new bytes differ in length");
            if (address < RkRomChecksum.Base || address + old.Length > RkRomChecksum.Base + RkRomChecksum.AppSize)
                throw new RkFlasherException(string.Format("fast patch: run at 0x{0:X} is outside the app", address));
            patch.Runs.Add(new Run(address, old, neu));
        }
        if (patch.Runs.Count == 0)
            throw new RkFlasherException("fast patch: no runs");
        if (root.TryGetProperty("annex_window", out JsonElement w) && w.GetArrayLength() == 2)
        {
            static uint Hex(string t) =>
                Convert.ToUInt32(t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? t[2..] : t, 16);
            uint lo = Hex(w[0].GetString()), hi = Hex(w[1].GetString());
            if (lo < RkRomChecksum.Base || hi <= lo || hi > RkRomChecksum.Base + RkRomChecksum.AppSize)
                throw new RkFlasherException("fast patch: annex window is outside the app");
            patch.AnnexWindow = (lo, hi);
        }
        return patch;
    }

    /// <summary>Walks up from the working directory for defs/*fastpatch*.json.</summary>
    public static string Find()
    {
        // next to the app (a published app carries its defs), then up from
        // the working directory (dotnet run from the repository)
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                string defs = Path.Combine(dir.FullName, "defs");
                if (!Directory.Exists(defs))
                    continue;
                string hit = Directory.GetFiles(defs, "*fastpatch*.json").OrderBy(p => p).FirstOrDefault();
                if (hit is not null)
                    return hit;
            }
        return null;
    }

    /// <summary>Every patch file in the defs folder Find() would use, in name order.</summary>
    public static List<string> FindAll()
    {
        string first = Find();
        if (first is null)
            return new List<string>();
        return Directory.GetFiles(Path.GetDirectoryName(first), "*fastpatch*.json").OrderBy(p => p).ToList();
    }

    /// <summary>
    /// The patch for this image out of several (one per program version):
    /// the one already installed in it, else the one that fits it. Null when
    /// none does; why is then the first patch's reason.
    /// </summary>
    public static RkFastPatch For(IReadOnlyList<RkFastPatch> patches, byte[] image, out string why)
    {
        why = null;
        foreach (RkFastPatch p in patches)
            if (p.IsInstalled(image))
                return p;
        foreach (RkFastPatch p in patches)
            if (p.WhyNot(image) is null)
                return p;
        if (patches.Count > 0)
            why = patches[0].WhyNot(image);
        return null;
    }

    private static bool Holds(byte[] image, uint address, byte[] bytes) =>
        image.AsSpan((int)(address - RkRomChecksum.Base), bytes.Length).SequenceEqual(bytes);

    private bool InWindow(uint a) => a >= AnnexWindow.Start && a < AnnexWindow.End;

    /// <summary>
    /// An older version of this patch, recognised by its hooks: a four-byte
    /// run outside the annex window is a hooked instruction, and in a
    /// patched image it is a plain branch into the window. When any hook
    /// reads so (and none reads as something else), the hooks are put back
    /// to their stock bytes and the window is blanked -- the image as it
    /// was before the old patch, less its two checksum words. Otherwise the
    /// image is returned as it is.
    /// </summary>
    private byte[] WithoutOlderPatch(byte[] image)
    {
        if (AnnexWindow.End == 0 || image.Length != RkRomChecksum.AppSize)
            return image;
        bool older = false;
        foreach (Run r in Runs)
        {
            if (r.Old.Length != 4 || InWindow(r.Address) || Holds(image, r.Address, r.Old))
                continue;
            int o = (int)(r.Address - RkRomChecksum.Base);
            uint word = (uint)(image[o] << 24 | image[o + 1] << 16 | image[o + 2] << 8 | image[o + 3]);
            if (word >> 26 != 18 || (word & 3) != 0)
                return image;                               // not a branch: something else lives here
            int disp = (int)(word & 0x03FFFFFC);
            if ((disp & 0x02000000) != 0)
                disp -= 0x04000000;
            if (!InWindow((uint)(r.Address + disp)))
                return image;
            older = true;
        }
        if (!older)
            return image;
        byte[] o2 = (byte[])image.Clone();
        foreach (Run r in Runs)
            if (r.Old.Length == 4 && !InWindow(r.Address))
                r.Old.CopyTo(o2, (int)(r.Address - RkRomChecksum.Base));
        Array.Fill(o2, (byte)0xFF, (int)(AnnexWindow.Start - RkRomChecksum.Base),
            (int)(AnnexWindow.End - AnnexWindow.Start));
        return o2;
    }

    /// <summary>The image carries an older version of the patch, which Apply would replace.</summary>
    public bool HasOlderVersion(byte[] image) =>
        !IsInstalled(image) && !ReferenceEquals(WithoutOlderPatch(image), image);

    /// <summary>Every run already reads as its new bytes.</summary>
    public bool IsInstalled(byte[] image) =>
        image.Length == RkRomChecksum.AppSize && Runs.All(r => Holds(image, r.Address, r.New));

    /// <summary>Why the patch cannot go onto this image, or null when it can.</summary>
    public string WhyNot(byte[] image)
    {
        if (image.Length != RkRomChecksum.AppSize)
            return "not an app image (0x1E0000 bytes)";
        if (IsInstalled(image))
            return "already installed";
        image = WithoutOlderPatch(image);
        foreach (Run r in Runs)
            if (!Holds(image, r.Address, r.Old) && !Holds(image, r.Address, r.New))
                return string.Format("the image differs from {0} at 0x{1:X6}: a different program, "
                    + "or that space is in use", BuiltFrom, r.Address);
        return null;
    }

    /// <summary>A patched, checksum-balanced copy. Throws when WhyNot says no.</summary>
    public byte[] Apply(byte[] image)
    {
        string no = WhyNot(image);
        if (no is not null)
            throw new RkFlasherException("fast patch refused: " + no);
        byte[] o = (byte[])WithoutOlderPatch(image).Clone();
        foreach (Run r in Runs)
            r.New.CopyTo(o, (int)(r.Address - RkRomChecksum.Base));
        return RkRomChecksum.FixBoth(o);
    }
}
