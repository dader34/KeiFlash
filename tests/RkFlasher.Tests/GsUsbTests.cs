using System;
using RkFlasher;
using Xunit;

namespace RkFlasher.Tests;

/// <summary>gs_usb framing and bit timing; no hardware needed.</summary>
public class GsUsbTests
{
    [Fact]
    public void Encode_ExtendedIdLittleEndianDlcAndData()
    {
        var f = GsUsbLink.Encode(5, 0x18DA0EF1, new byte[] { 0x03, 0x22, 0xF1, 0x81 });
        Assert.Equal(GsUsbLink.FrameSize, f.Length);
        Assert.Equal(5u, BitConverter.ToUInt32(f, 0));
        Assert.Equal(0x18DA0EF1u | 0x80000000u, BitConverter.ToUInt32(f, 4));
        Assert.Equal(4, f[8]);
        Assert.Equal(new byte[] { 0x03, 0x22, 0xF1, 0x81, 0, 0, 0, 0 }, f[12..20]);
    }

    [Fact]
    public void Decode_KeepsBusFramesDropsEchoesAndStandardIds()
    {
        var bus = GsUsbLink.Encode(GsUsbLink.RxEchoId, 0x18DAF10E, new byte[] { 0x10, 0x13, 0x62 });
        var got = GsUsbLink.Decode(bus);
        Assert.NotNull(got);
        Assert.Equal(0x18DAF10Eu, got.Value.Id);
        Assert.Equal(new byte[] { 0x10, 0x13, 0x62 }, got.Value.Data);

        Assert.Null(GsUsbLink.Decode(GsUsbLink.Encode(3, 0x18DA0EF1, new byte[] { 1 })));   // our own echo
        var std = GsUsbLink.Encode(GsUsbLink.RxEchoId, 0x7E8, new byte[] { 1 });
        BitConverter.GetBytes(0x7E8u).CopyTo(std, 4);                                          // no EFF flag
        Assert.Null(GsUsbLink.Decode(std));
        Assert.Null(GsUsbLink.Decode(new byte[10]));
    }

    [Fact]
    public void IsEcho_OnlyFramesCarryingOurEchoId()
    {
        Assert.True(GsUsbLink.IsEcho(GsUsbLink.Encode(3, 0x18DA0EF1, new byte[] { 1 })));
        Assert.False(GsUsbLink.IsEcho(GsUsbLink.Encode(GsUsbLink.RxEchoId, 0x18DAF10E, new byte[] { 1 })));
        Assert.False(GsUsbLink.IsEcho(new byte[10]));
    }

    [Fact]
    public void TxWindow_BlocksWhenFull_UntilAnEchoFreesASlot()
    {
        var w = new GsUsbLink.TxWindow(GsUsbLink.MaxInFlight);
        for (int i = 0; i < GsUsbLink.MaxInFlight; i++)
            Assert.True(w.Acquire(0));
        Assert.False(w.Acquire(50));                    // full: the 293-frame burst stops here

        var echo = new System.Threading.Thread(() => { System.Threading.Thread.Sleep(50); w.Release(); });
        echo.Start();
        Assert.True(w.Acquire(2000));                   // ...and resumes on the adapter's echo
        echo.Join();
        Assert.Equal(GsUsbLink.MaxInFlight, w.InFlight);
    }

    [Fact]
    public void TxWindow_StrayEchoesDoNotWidenIt()
    {
        var w = new GsUsbLink.TxWindow(2);
        w.Release(); w.Release(); w.Release();
        Assert.True(w.Acquire(0));
        Assert.True(w.Acquire(0));
        Assert.False(w.Acquire(0));
        w.Reset();
        Assert.Equal(0, w.InFlight);
    }

    [Fact]
    public void BitTiming_500k_On48MHzCandleLight_Is875PercentSamplePoint()
    {
        // STM32F042 candleLight limits (as reported by its BT_CONST request).
        var c = new GsUsbLink.BtConst(48_000_000, 1, 16, 1, 8, 4, 1, 1024, 1);
        var t = GsUsbLink.BitTiming.For(500_000, c);
        uint tq = 1 + t.PropSeg + t.PhaseSeg1 + t.PhaseSeg2;
        Assert.Equal(48_000_000u, 500_000u * tq * t.Brp);                  // exact bitrate
        Assert.Equal(0.875, (1.0 + t.PropSeg + t.PhaseSeg1) / tq, 3);
    }

    [Fact]
    public void BitTiming_ImpossibleRate_Throws()
    {
        var c = new GsUsbLink.BtConst(48_000_000, 1, 16, 1, 8, 4, 1, 1024, 1);
        Assert.Throws<RkFlasherException>(() => GsUsbLink.BitTiming.For(333_333, c));
    }

    [Fact]
    public void Slcan_500k_IsS6()
    {
        Assert.Equal("S6", SlcanLink.Can500k);
    }
}
