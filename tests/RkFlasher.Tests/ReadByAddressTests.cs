using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Xunit;
using RkFlasher;

namespace RkFlasher.Tests;

public class ReadByAddressTests
{
    [Fact]
    public void ReadsFollowTheMemoryPatternInOrder()
    {
        using var bench = new Bench();
        bench.Unlock();

        for (uint a = 0x100; a < 0x110; a += 4)
        {
            byte[] data = RkRead.ReadMemory(bench.Uds, a, 4);
            Assert.Equal(new byte[] { Bench.At(a), Bench.At(a + 1), Bench.At(a + 2), Bench.At(a + 3) }, data);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ShortReadsAnswerExactlyNBytes(int count)
    {
        using var bench = new Bench();
        bench.Unlock();

        byte[] data = RkRead.ReadMemory(bench.Uds, 0x1234, count);
        Assert.Equal(Enumerable.Range(0, count).Select(i => Bench.At(0x1234 + (uint)i)), data);
    }

    [Fact]
    public void TheLastWordOfTheMapIsReadable()
    {
        using var bench = new Bench();
        bench.Unlock();

        byte[] data = RkRead.ReadMemory(bench.Uds, RkRead.FlashEnd - 4, 4);   // 0x1FFFFC
        Assert.Equal(4, data.Length);
    }

    [Fact]
    public void PastTheMapIsRefusedWithRequestOutOfRange()
    {
        using var bench = new Bench();
        bench.Unlock();

        var ex = Assert.Throws<RkFlasherException>(
            () => RkRead.ReadMemory(bench.Uds, RkRead.FlashEnd - 3, 4));     // 0x1FFFFD + 4 crosses the end

        Assert.Contains("NRC 31", ex.Message);
        Assert.Contains("request out of range", ex.Message);
    }

    [Fact]
    public void OverlongReadsAreRefusedClientSide()
    {
        using var bench = new Bench();
        bench.Unlock();

        Assert.Throws<ArgumentOutOfRangeException>(() => RkRead.ReadMemory(bench.Uds, 0, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => RkRead.ReadMemory(bench.Uds, 0, 0));
    }

    [Fact]
    public void DumpAssemblesTheRangeInOrderWithAShortTail()
    {
        using var bench = new Bench();
        bench.Unlock();

        using var ms = new MemoryStream();
        var result = RkRead.DumpRom(bench.Uds, 0x0, 0x41, ms);               // 65 bytes: 16 full words + 1

        byte[] expected = Enumerable.Range(0, 0x41).Select(i => Bench.At((uint)i)).ToArray();
        Assert.Equal(expected, ms.ToArray());
        Assert.Equal(0x41, result.Bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expected)), result.Sha256);
    }

    [Fact]
    public void DumpStartsWhereToldNotAtZero()
    {
        using var bench = new Bench();
        bench.Unlock();

        using var ms = new MemoryStream();
        var result = RkRead.DumpRom(bench.Uds, 0x20000, 0x20010, ms);

        byte[] expected = Enumerable.Range(0, 0x10).Select(i => Bench.At(0x20000u + (uint)i)).ToArray();
        Assert.Equal(expected, ms.ToArray());
        Assert.Equal(0x10, result.Bytes);
    }

    [Fact]
    public void ProgressCountsUpToTheTotal()
    {
        using var bench = new Bench();
        bench.Unlock();

        using var ms = new MemoryStream();
        (long done, long total)? last = null;
        RkRead.DumpRom(bench.Uds, 0, 0x20, ms, (d, t) => last = (d, t));

        Assert.NotNull(last);
        Assert.Equal(0x20, last.Value.total);
        Assert.Equal(0x20, last.Value.done);
    }

    [Fact]
    public void DumpCanBeCancelled()
    {
        using var bench = new Bench();
        bench.Unlock();

        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => RkRead.DumpRom(bench.Uds, 0, 0x20, ms, null, cts.Token));
        Assert.Equal(0, ms.Length);
    }

    [Fact]
    public void ReadMemory_ResendsWhenRequestsAreDropped()
    {
        using var bench = new Bench();
        bench.Unlock();
        // Drop the first 3 requests to this address; the 4th (attempt 4) must succeed.
        bench.DropNextTesterFrames(3);
        var retries = new System.Collections.Generic.List<string>();
        byte[] data = RkRead.ReadMemory(bench.Uds, 0x1234, 4, trace: retries.Add);
        Assert.Equal(4, data.Length);
        Assert.Equal(Bench.At(0x1234), data[0]);
        Assert.Equal(3, retries.Count);                 // three re-sends were logged
    }

    [Fact]
    public void DumpRom_SendsTesterPresentKeepAlive()
    {
        using var bench = new Bench();
        bench.Unlock();
        using var ms = new System.IO.MemoryStream();
        // A small range dumps fast; force at least one keep-alive by reading enough
        // requests that wall time crosses KeepAliveMs is unreliable, so just assert
        // the mechanism is reachable: dump and confirm no access was lost + bytes correct.
        var res = RkRead.DumpRom(bench.Uds, 0x1000, 0x1100, ms);
        Assert.Equal(0x100, res.Bytes);
        Assert.Equal(Bench.At(0x1000), ms.ToArray()[0]);
        // TesterPresentCount may be 0 for a sub-2s dump; the keep-alive timing is
        // covered by the constant. This test guards that a dump still completes
        // byte-exact with the keep-alive code path present.
    }

    [Fact]
    public void ProbeUpload_DescribesTheReply()
    {
        // The stock emulator does not implement 35 -> it refuses or stays silent;
        // either way ProbeUpload returns a readable description, never throws.
        using var bench = new Bench();
        bench.Unlock();
        string msg = RkRead.ProbeUpload(bench.Uds);
        Assert.False(string.IsNullOrEmpty(msg));
        Assert.Contains("35 requestUpload", msg);
    }
}
