using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace KeiFlash.Tests;

public sealed class StockLibraryTests
{
    private static string Sha(byte[] d) => Convert.ToHexString(SHA256.HashData(d)).ToLowerInvariant();

    private static byte[] Gz(byte[] d)
    {
        using var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest))
            z.Write(d);
        return ms.ToArray();
    }

    /// <summary>A source with three files: two for 0x0E, one for 0x10.</summary>
    private static Dictionary<string, byte[]> Source()
    {
        var files = new Dictionary<string, byte[]>();
        var rows = new List<string>();
        foreach (var (name, ecu, installs) in new[]
        {
            ("37805-RK2-A950-M5.rwd.gz", "0x0E", "37805-RK2-A950"),
            ("37805-RK2-X950-M5.rwd.gz", "0x0E", "37805-RK2-X950"),
            ("37805-RK2-A960-M5.rwd.gz", "0x0E", "37805-RK2-A960"),
            ("37805-RK2-A130-M5.rwd.gz", "0x10", "37805-RK2-A130"),
        })
        {
            byte[] rwd = Encoding.ASCII.GetBytes("rewrite file " + installs + new string('.', 500));
            byte[] gz = Gz(rwd);
            files[name] = gz;
            rows.Add($@"{{ ""file"": ""{name}"", ""bytes"": {gz.Length}, ""sha256"": ""{Sha(gz)}"",
                ""rwd_bytes"": {rwd.Length}, ""rwd_sha256"": ""{Sha(rwd)}"", ""ecu"": ""{ecu}"",
                ""installs"": ""{installs}"", ""applies_to"": [""{installs}""] }}");
        }
        files["manifest.json"] = Encoding.UTF8.GetBytes(
            @"{ ""format"": 1, ""files"": [" + string.Join(",", rows) + "] }");
        return files;
    }

    private static string TempDir() =>
        Path.Combine(Path.GetTempPath(), "keiflash-stock-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void InstallUnpacksEveryFileAndListsThemForTheirEcm()
    {
        var src = Source();
        string dir = TempDir();
        Assert.Empty(RkStockLibrary.Installed(dir));
        Assert.Equal(4, RkStockLibrary.Install(n => src[n], dir));
        Assert.Equal(4, RkStockLibrary.Installed(dir).Count);

        var auto = RkStockLibrary.For(0x0E, dir);
        // production programs first, newest first; the X one after them
        Assert.Equal(new[] { "37805-RK2-A960", "37805-RK2-A950", "37805-RK2-X950" },
            auto.Select(e => e.Installs).ToArray());
        Assert.Equal(new[] { "37805-RK2-A130" }, RkStockLibrary.For(0x10, dir).Select(e => e.Installs).ToArray());
        Assert.Empty(RkStockLibrary.For(0x11, dir));
        string path = RkStockLibrary.PathOf(auto[0], dir);
        Assert.EndsWith("37805-RK2-A960-M5.rwd", path);
        Assert.StartsWith("rewrite file 37805-RK2-A960", File.ReadAllText(path));
    }

    [Fact]
    public void ADamagedDownloadIsRefusedAndNothingIsListed()
    {
        var src = Source();
        src["37805-RK2-A960-M5.rwd.gz"][20] ^= 1;
        string dir = TempDir();
        var e = Assert.Throws<KeiFlashException>(() => RkStockLibrary.Install(n => src[n], dir));
        Assert.Contains("does not match", e.Message);
        Assert.Empty(RkStockLibrary.Installed(dir));               // the manifest is written last
        Assert.False(File.Exists(Path.Combine(dir, "37805-RK2-A960-M5.rwd")));
    }

    [Fact]
    public void ASecondInstallDownloadsOnlyWhatIsMissing()
    {
        var src = Source();
        string dir = TempDir();
        RkStockLibrary.Install(n => src[n], dir);
        File.Delete(Path.Combine(dir, "37805-RK2-A130-M5.rwd"));
        var asked = new List<string>();
        RkStockLibrary.Install(n => { asked.Add(n); return src[n]; }, dir);
        Assert.Equal(new[] { "manifest.json", "37805-RK2-A130-M5.rwd.gz" }, asked.ToArray());
        Assert.Equal(4, RkStockLibrary.Installed(dir).Count);
    }

    [Fact]
    public void AManifestCannotNameAPathOutsideTheFolder()
    {
        string bad = @"{ ""files"": [ { ""file"": ""../evil.rwd.gz"", ""bytes"": 1, ""sha256"": ""x"",
            ""rwd_bytes"": 1, ""rwd_sha256"": ""x"", ""ecu"": ""0x0E"", ""installs"": ""v"", ""applies_to"": [] } ] }";
        Assert.Throws<KeiFlashException>(() => RkStockLibrary.ParseManifest(bad));
    }

    [Fact]
    public void SetupIsAskedForUntilItIsMarkedDone()
    {
        string dir = TempDir();
        Assert.True(RkSetup.Needed(dir));
        RkSetup.MarkDone(true, dir);
        Assert.False(RkSetup.Needed(dir));
    }
}

public sealed class StockDownloadCheck
{
    /// <summary>Not a unit test: with RK_STOCK_DIR set, installs from the real source into it.</summary>
    [Fact]
    public void TheRealSourceInstalls()
    {
        string dir = Environment.GetEnvironmentVariable("RK_STOCK_DIR");
        if (string.IsNullOrEmpty(dir))
            return;
        int n = RkStockLibrary.Install(RkStockLibrary.HttpFetcher(), dir);
        Assert.Equal(25, n);
        Assert.Equal(25, RkStockLibrary.For(0x0E, dir).Count + RkStockLibrary.For(0x10, dir).Count);
        var first = RkStockLibrary.For(0x0E, dir)[0];
        Assert.Equal("37805-RK2-A960", first.Installs);
        var image = new RkFlashImage(RkStockLibrary.PathOf(first, dir));
        Assert.Equal(0x0E, image.Ecu);
        Assert.Empty(image.Problems());
    }
}

public sealed class DataMigrationTests
{
    [Fact]
    public void TheOldDataFolderIsCarriedOverOnce()
    {
        string root = Path.Combine(Path.GetTempPath(), "keiflash-migrate-" + Guid.NewGuid().ToString("N"));
        string oldDir = Path.Combine(root, "RKFlasher"), newDir = Path.Combine(root, "KeiFlash");
        Directory.CreateDirectory(Path.Combine(oldDir, "backups"));
        File.WriteAllText(Path.Combine(oldDir, "backups", "b.bin"), "backup");
        File.WriteAllText(Path.Combine(oldDir, "setup.json"), "{}");

        Assert.True(RkSetup.MigrateOldData(oldDir, newDir));
        Assert.False(Directory.Exists(oldDir));
        Assert.Equal("backup", File.ReadAllText(Path.Combine(newDir, "backups", "b.bin")));
        Assert.False(RkSetup.Needed(newDir));

        // a second run, or a fresh machine, changes nothing
        Assert.False(RkSetup.MigrateOldData(oldDir, newDir));
        Directory.CreateDirectory(oldDir);                              // both exist: the new one wins
        Assert.False(RkSetup.MigrateOldData(oldDir, newDir));
        Assert.True(Directory.Exists(oldDir));
    }
}
