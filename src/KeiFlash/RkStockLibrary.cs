using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace KeiFlash;

/// <summary>
/// The stock programs: the original rewrite files, downloaded once (first-run
/// setup, if the box is ticked) into the app's data folder, so a recovery
/// flash has something to write without anyone hunting for a file.
///
/// The download source holds manifest.json and one gzip per file. Every file
/// is checked twice against the manifest (SHA-256 of the download, SHA-256 of
/// the unpacked rewrite file) and only then moved into place; the manifest is
/// written last, so a half-finished install is simply not listed.
/// </summary>
public static class RkStockLibrary
{
    public const string DefaultBaseUrl = "https://huggingface.co/datasets/scrindle/keiflash-stock/resolve/main/";

    /// <summary>The app's data folder (logs live in here too).</summary>
    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KeiFlash");

    public static string DefaultDirectory => Path.Combine(DataDirectory, "stock");

    public sealed record Entry(string File, long Bytes, string Sha256, long RwdBytes, string RwdSha256,
        byte Ecu, string Installs, IReadOnlyList<string> AppliesTo)
    {
        /// <summary>The unpacked file's name on disk.</summary>
        public string RwdName => File.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? File[..^3] : File;
    }

    public static List<Entry> ParseManifest(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        var list = new List<Entry>();
        foreach (JsonElement f in doc.RootElement.GetProperty("files").EnumerateArray())
        {
            string file = f.GetProperty("file").GetString();
            if (string.IsNullOrEmpty(file) || file != Path.GetFileName(file) || file.StartsWith('.'))
                throw new KeiFlashException("stock manifest: bad file name '" + file + "'");
            string ecu = f.GetProperty("ecu").GetString();
            list.Add(new Entry(file, f.GetProperty("bytes").GetInt64(), f.GetProperty("sha256").GetString(),
                f.GetProperty("rwd_bytes").GetInt64(), f.GetProperty("rwd_sha256").GetString(),
                Convert.ToByte(ecu.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? ecu[2..] : ecu, 16),
                f.GetProperty("installs").GetString(),
                f.GetProperty("applies_to").EnumerateArray().Select(v => v.GetString()).ToList()));
        }
        if (list.Count == 0)
            throw new KeiFlashException("stock manifest: no files");
        return list;
    }

    private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>
    /// Downloads what is missing. fetch maps a name ("manifest.json", a file
    /// name) to its bytes. Returns how many files are installed afterwards.
    /// </summary>
    public static int Install(Func<string, byte[]> fetch, string directory = null,
        Action<int, int, string> progress = null, CancellationToken cancel = default)
    {
        directory ??= DefaultDirectory;
        Directory.CreateDirectory(directory);
        byte[] manifestBytes = fetch("manifest.json");
        string manifest = System.Text.Encoding.UTF8.GetString(manifestBytes);
        List<Entry> entries = ParseManifest(manifest);
        int done = 0;
        foreach (Entry e in entries)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Invoke(done, entries.Count, e.Installs);
            string path = Path.Combine(directory, e.RwdName);
            if (!(File.Exists(path) && new FileInfo(path).Length == e.RwdBytes
                  && Hex(File.ReadAllBytes(path)) == e.RwdSha256))
            {
                byte[] gz = fetch(e.File);
                if (gz.LongLength != e.Bytes || Hex(gz) != e.Sha256)
                    throw new KeiFlashException(e.File + ": the download does not match the manifest");
                byte[] rwd;
                using (var src = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress))
                using (var dst = new MemoryStream())
                {
                    src.CopyTo(dst);
                    rwd = dst.ToArray();
                }
                if (rwd.LongLength != e.RwdBytes || Hex(rwd) != e.RwdSha256)
                    throw new KeiFlashException(e.File + ": the unpacked file does not match the manifest");
                string tmp = path + ".part";
                File.WriteAllBytes(tmp, rwd);
                File.Move(tmp, path, true);
            }
            done++;
        }
        File.WriteAllBytes(Path.Combine(directory, "manifest.json"), manifestBytes);
        progress?.Invoke(done, entries.Count, null);
        return done;
    }

    /// <summary>The stock programs on disk, newest version first. Empty when none were installed.</summary>
    public static List<Entry> Installed(string directory = null)
    {
        directory ??= DefaultDirectory;
        string manifest = Path.Combine(directory, "manifest.json");
        if (!File.Exists(manifest))
            return new List<Entry>();
        try
        {
            return ParseManifest(File.ReadAllText(manifest))
                .Where(e => File.Exists(Path.Combine(directory, e.RwdName)))
                .OrderByDescending(e => e.Installs, StringComparer.Ordinal).ToList();
        }
        catch (Exception)
        {
            return new List<Entry>();
        }
    }

    /// <summary>
    /// The stock programs for the ECM at this address (the rewrite file names
    /// its ECM: 0x0E and 0x10 are different transmissions' units), the
    /// production ones ("-A...") ahead of the others.
    /// </summary>
    public static List<Entry> For(byte ecu, string directory = null) =>
        Installed(directory).Where(e => e.Ecu == ecu)
            .OrderByDescending(e => e.Installs.Length > 10 && e.Installs[10] == 'A')
            .ThenByDescending(e => e.Installs, StringComparer.Ordinal).ToList();

    public static string PathOf(Entry e, string directory = null) =>
        Path.Combine(directory ?? DefaultDirectory, e.RwdName);

    /// <summary>A fetcher over HTTPS. Nothing about this machine or its user is sent.</summary>
    public static Func<string, byte[]> HttpFetcher(string baseUrl = DefaultBaseUrl)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("KeiFlash");
        return name =>
        {
            try
            {
                return http.GetByteArrayAsync(baseUrl + Uri.EscapeDataString(name)).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Threading.Tasks.TaskCanceledException)
            {
                throw new KeiFlashException("download of " + name + " failed: " + ex.Message);
            }
        };
    }
}

/// <summary>Whether first-run setup has been done (a marker file in the data folder).</summary>
public static class RkSetup
{
    /// <summary>
    /// The app was called RKFlasher before; its data folder (backups, stock
    /// programs, logs, the setup marker) is carried over once, by renaming
    /// it. Nothing happens when there is no old folder or a new one exists.
    /// </summary>
    public static bool MigrateOldData(string oldDirectory = null, string newDirectory = null)
    {
        oldDirectory ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RKFlasher");
        newDirectory ??= RkStockLibrary.DataDirectory;
        try
        {
            if (!Directory.Exists(oldDirectory) || Directory.Exists(newDirectory))
                return false;
            Directory.Move(oldDirectory, newDirectory);
            return true;
        }
        catch (Exception)
        {
            return false;                       // the old folder stays where it is; nothing is lost
        }
    }

    private static string Marker(string dataDirectory) =>
        Path.Combine(dataDirectory ?? RkStockLibrary.DataDirectory, "setup.json");

    public static bool Needed(string dataDirectory = null) => !File.Exists(Marker(dataDirectory));

    public static void MarkDone(bool stockInstalled, string dataDirectory = null)
    {
        Directory.CreateDirectory(dataDirectory ?? RkStockLibrary.DataDirectory);
        File.WriteAllText(Marker(dataDirectory),
            "{ \"setup\": 1, \"stock\": " + (stockInstalled ? "true" : "false") + " }\n");
    }
}
