using System;
using System.IO;
using Xunit;

namespace RkFlasher.Tests;

public sealed class BackupTests
{
    private static string TempDir() =>
        Path.Combine(Path.GetTempPath(), "rkflasher-backup-" + Guid.NewGuid().ToString("N"));

    private static byte[] FullDump()
    {
        byte[] full = new byte[0x200000];
        RwdFixture.PlainImage().CopyTo(full, 0x20000);
        return full;
    }

    [Fact]
    public void ABackupIsFoundAgainByVinAndFlashesBackAsABin()
    {
        string dir = TempDir();
        Assert.Null(RkBackup.For(0x0E, "19UUA0TESTVIN0001", dir));
        var when = new DateTime(2026, 11, 17, 20, 50, 36);
        RkBackup.Entry saved = RkBackup.Save(FullDump(), 0, 0x0E, "19UUA0TESTVIN0001", "37805-RK2-A960", when, dir);

        RkBackup.Entry found = RkBackup.For(0x0E, "19UUA0TESTVIN0001", dir);
        Assert.NotNull(found);
        Assert.Equal(saved.Path, found.Path);
        Assert.Equal(when, found.Taken);
        Assert.Equal("37805-RK2-A960", found.Version);
        Assert.Contains("2026", found.When);
        Assert.Contains("20:50", found.When);

        // another car's ECM, or another address, has no backup yet
        Assert.Null(RkBackup.For(0x0E, "19UUA0TESTVIN0002", dir));
        Assert.Null(RkBackup.For(0x10, "19UUA0TESTVIN0001", dir));
        // recovery mode cannot read the VIN: the newest at the address
        Assert.Equal(saved.Path, RkBackup.For(0x0E, null, dir).Path);
        Assert.Equal(0x200000, new FileInfo(found.Path).Length);
    }

    [Fact]
    public void TheNewestBackupIsTheOneOffered()
    {
        string dir = TempDir();
        RkBackup.Save(FullDump(), 0, 0x0E, "", "old", new DateTime(2026, 1, 1, 8, 0, 0), dir);
        RkBackup.Entry newer = RkBackup.Save(FullDump(), 0, 0x0E, "", "new", new DateTime(2026, 6, 1, 8, 0, 0), dir);
        Assert.Equal(newer.Path, RkBackup.For(0x0E, null, dir).Path);
        Assert.Equal(2, RkBackup.List(dir).Count);
    }

    [Fact]
    public void APartialReadIsNotABackup()
    {
        string dir = TempDir();
        Assert.False(RkBackup.Covers(0, 0x20000));                 // boot block only
        Assert.False(RkBackup.Covers(0x180000, 0x200000));         // calibration only
        Assert.True(RkBackup.Covers(0x20000, 0x200000));           // the program area
        Assert.True(RkBackup.Covers(0, 0x200000));
        Assert.Throws<RkFlasherException>(() => RkBackup.Save(new byte[0x20000], 0, 0x0E, "", "", null, dir));
        Assert.Empty(RkBackup.List(dir));
    }

    [Fact]
    public void ABinWithoutItsRecordOrOfTheWrongSizeIsNotOffered()
    {
        string dir = TempDir();
        RkBackup.Entry e = RkBackup.Save(FullDump(), 0, 0x0E, "", "v", null, dir);
        File.WriteAllBytes(e.Path, new byte[100]);                 // truncated
        Assert.Null(RkBackup.For(0x0E, null, dir));
        File.WriteAllBytes(Path.Combine(dir, "backup-stray-20260101-000000.bin"), FullDump());
        Assert.Empty(RkBackup.List(dir));
    }
}

public sealed class BackupRecoveryTests
{
    private static byte[] FullDump()
    {
        byte[] full = new byte[0x200000];
        RwdFixture.PlainImage().CopyTo(full, 0x20000);
        return full;
    }

    [Fact]
    public void RecoveryOffersTheBackupOfTheEcmLastSeenNotJustTheNewest()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rkflasher-backup-" + Guid.NewGuid().ToString("N"));
        RkBackup.Entry mine = RkBackup.Save(FullDump(), 0, 0x0E, "VINAAAAAAAAAAAAA1", "a", new DateTime(2026, 1, 1), dir);
        RkBackup.Entry other = RkBackup.Save(FullDump(), 0, 0x0E, "VINBBBBBBBBBBBBB2", "b", new DateTime(2026, 6, 1), dir);

        // nothing remembered: the newest, flagged as unknown
        var (backup, known) = RkBackup.ForRecovery(0x0E, dir);
        Assert.Equal(other.Path, backup.Path);
        Assert.False(known);

        RkBackup.RememberSeen(0x0E, "VINAAAAAAAAAAAAA1", dir);
        (backup, known) = RkBackup.ForRecovery(0x0E, dir);
        Assert.Equal(mine.Path, backup.Path);
        Assert.True(known);
        Assert.Equal("VINAAAAAAAAAAAAA1", RkBackup.LastSeenVin(0x0E, dir));
        Assert.Null(RkBackup.LastSeenVin(0x10, dir));

        // the remembered ECM has no backup: back to the newest, unknown
        RkBackup.RememberSeen(0x0E, "VINCCCCCCCCCCCCC3", dir);
        (backup, known) = RkBackup.ForRecovery(0x0E, dir);
        Assert.Equal(other.Path, backup.Path);
        Assert.False(known);

        // an unreadable VIN does not overwrite what is remembered
        RkBackup.RememberSeen(0x0E, null, dir);
        Assert.Equal("VINCCCCCCCCCCCCC3", RkBackup.LastSeenVin(0x0E, dir));
        // the note file is not mistaken for a backup
        Assert.Equal(2, RkBackup.List(dir).Count);
    }

    [Fact]
    public void WithNoBackupsRecoveryOffersNone()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rkflasher-backup-" + Guid.NewGuid().ToString("N"));
        var (backup, known) = RkBackup.ForRecovery(0x0E, dir);
        Assert.Null(backup);
        Assert.False(known);
    }
}
