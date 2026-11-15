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
}
