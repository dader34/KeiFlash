using System.Collections.Generic;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace RkFlasher.Tests;

/// <summary>
/// The file every write leaves behind: the narrative and the wire, for a
/// write that works and for one that does not.
/// </summary>
public sealed class FlashLogTests
{
    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rkflasher-logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string[] Flash(Action<Bench> arrange, out Exception failure)
    {
        RkFlashImage image = new(RwdFixture.Write());
        using var bench = new Bench();
        bench.Emu.FlashImage = image;
        arrange?.Invoke(bench);

        string path;
        failure = null;
        using (var log = new RkFlashLog(TempDir()))
        {
            path = log.FilePath;
            bench.Uds.Trace = log.Wire;
            try
            {
                RkFlash.Flash(bench.Uds, image, log: log.Line, verifyDelayMs: 0);
            }
            catch (RkFlasherException e)
            {
                failure = e;
                log.Line("flash failed: " + e.Message);
            }
        }
        return File.ReadAllLines(path);
    }

    [Fact]
    public void AWriteLeavesEveryStepAndTheWireOnDisk()
    {
        string[] lines = Flash(null, out Exception failure);
        Assert.Null(failure);

        // every request of the sequence, in order, as it went out
        string[] wire = { "> 22-F1-81", "> 10-83", "> 27-01", "> 27-02", "> 85-82", "> 28-83-03", "> 10-02",
            "> 2E-F1-00-01-00", "> 31-01-FF-00", "> 2E-F1-01", "> 34-00-44", "> 36-01", "> 37", "> 31-01-FF-01" };
        int at = 0;
        foreach (string want in wire)
        {
            int found = Array.FindIndex(lines, at, l => l.Contains(want));
            Assert.True(found >= 0, "the log has no '" + want + "' after line " + at);
            at = found + 1;
        }

        // the replies too, pending ones included
        Assert.Contains(lines, l => l.Contains("< 7F-31-78"));
        Assert.Contains(lines, l => l.Contains("< 71-01-FF-01"));

        // and the narrative: one line per step
        foreach (string want in new[] { "10 83 sent", "security 01", "85 82 sent", "28 83 03 sent",
            "programming session open", "2E F1 00 01 00 accepted", "erased", "scramble keys accepted",
            "download accepted", "transferred", "transfer exit accepted", "verify accepted" })
            Assert.Contains(lines, l => l.Contains(want));

        // stamped to the millisecond, and a data block is cut short, not dumped
        Assert.All(lines, l => Assert.Matches(@"^\d\d:\d\d:\d\d\.\d\d\d  ", l));
        Assert.All(lines, l => Assert.True(l.Length < 120, "line too long: " + l.Length));
        Assert.Contains(lines, l => l.Contains("> 36-01") && l.Contains("bytes)"));
    }

    [Fact]
    public void AFailedWriteLeavesTheRefusalOnDisk()
    {
        string[] lines = Flash(b => b.Emu.FailAtBlock = 5, out Exception failure);
        Assert.NotNull(failure);

        Assert.Contains(lines, l => l.Contains("> 36-05"));
        Assert.Contains(lines, l => l.Contains("< 7F-36-72"));        // what the ECM said
        Assert.Contains(lines, l => l.Contains("flash failed") && l.Contains("NRC 72"));
        Assert.Contains(lines, l => l.Contains("run the same file again"));   // the multi-line note is kept
        Assert.DoesNotContain(lines, l => l.Contains("> 36-06"));     // and it stopped there
    }

    [Fact]
    public void TwoLogsInOneSecondDoNotCollide()
    {
        string dir = TempDir();
        using var a = new RkFlashLog(dir);
        using var b = new RkFlashLog(dir);
        Assert.NotEqual(a.FilePath, b.FilePath);
        a.Line("one");
        b.Line("two");
        Assert.Equal(2, Directory.GetFiles(dir, "flash-*.log").Length);
    }
}

public sealed class DumpLogTests
{
    [Fact]
    public void ADumpLogIsNamedForWhatItIs()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rkflasher-dumplog-" + Guid.NewGuid().ToString("N"));
        using var log = new RkFlashLog(dir, "dump");
        Assert.StartsWith("dump-", Path.GetFileName(log.FilePath));
    }

    /// <summary>A link that plays back fixed frames, to break a reply on purpose.</summary>
    private sealed class Script : ICanLink
    {
        private readonly Queue<CanFrame> _frames = new();
        public Script(params byte[][] frames)
        {
            foreach (byte[] f in frames) _frames.Enqueue(new CanFrame(0x18DAF10E, f));
        }
        public void Send(uint id, ReadOnlySpan<byte> data) { }
        public CanFrame? Receive(int timeoutMs) => _frames.Count > 0 ? _frames.Dequeue() : null;
        public void Dispose() { }
    }

    [Fact]
    public void ABrokenReplyIsShownFrameByFrame()
    {
        var link = new Script(
            new byte[] { 0x10, 0x14, 0x63, 1, 2, 3, 4, 5 },
            new byte[] { 0x21, 6, 7, 8, 9, 10, 11, 12 },
            new byte[] { 0x23, 20, 21, 22, 23, 24, 25, 26 });      // frame 2 never arrived
        var uds = new IsoTp(link, 0x18DA0EF1, 0x18DAF10E);
        var lines = new List<string>();
        uds.Trace = lines.Add;
        Assert.Throws<RkFlasherException>(() => uds.Receive(200));
        Assert.Contains(lines, l => l.StartsWith("! ISO-TP: consecutive frame 3, expected 2"));
        Assert.Contains(lines, l => l.Contains("< ") && l.Contains("21-06-07"));
        Assert.Contains(lines, l => l.Contains("< ") && l.Contains("23-14-15"));
        Assert.Contains(lines, l => l.Contains("> ") && l.Contains("30-00-00"));  // our flow control
    }
}
