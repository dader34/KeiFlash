using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Xunit;
using RkFlasher;

namespace RkFlasher.Tests;

public class IsoTpTests
{
    private const uint Tx = 0x18DA10F1;
    private const uint Rx = 0x18DAF110;

    [Fact]
    public void SingleFrameIsPaddedToEightBytes()
    {
        var bus = new LoopbackCanBus();
        var tp = new IsoTp(bus.TesterLink, Tx, Rx);
        tp.Send(new byte[] { 0x22, 0xF1, 0x81 });

        CanFrame wire = bus.EcuLink.Receive(500).Value;
        Assert.Equal(Tx, wire.Id);
        Assert.Equal(8, wire.Data.Length);
        Assert.Equal(new byte[] { 0x03, 0x22, 0xF1, 0x81, 0, 0, 0, 0 }, wire.Data);
    }

    [Fact]
    public void ReceiveReassemblesMultiFrameResponse()
    {
        var bus = new LoopbackCanBus();
        var ecu = bus.EcuLink;
        var tp = new IsoTp(bus.TesterLink, Tx, Rx);

        // A 19-byte identify answer: FF + two CFs, sent after our FC.
        byte[] body = new byte[19];
        body[0] = 0x62; body[1] = 0xF1; body[2] = 0x81;
        byte[] ascii = System.Text.Encoding.ASCII.GetBytes("37820-RK2-A960");
        Array.Copy(ascii, 0, body, 3, ascii.Length);

        ecu.Send(Rx, new byte[] { 0x10, 0x13, body[0], body[1], body[2], body[3], body[4], body[5] });

        var collector = new Thread(() =>
        {
            // Answer the tester's flow control with the consecutive frames.
            CanFrame? fc = ecu.Receive(1000);
            if (fc is null || fc.Value.Data[0] >> 4 != 3)
                return;                                   // not a flow-control frame
            ecu.Send(Rx, new byte[] { 0x21, body[6], body[7], body[8], body[9], body[10], body[11], body[12] });
            ecu.Send(Rx, new byte[] { 0x22, body[13], body[14], body[15], body[16], body[17], body[18], 0 });
        });
        collector.Start();

        byte[] payload = tp.Receive(2000);
        collector.Join(3000);

        Assert.NotNull(payload);
        Assert.Equal(19, payload.Length);
        Assert.Equal(body, payload);
    }

    [Fact]
    public void ReceiveRejectsWrongConsecutiveSequence()
    {
        var bus = new LoopbackCanBus();
        var ecu = bus.EcuLink;
        var tp = new IsoTp(bus.TesterLink, Tx, Rx);

        ecu.Send(Rx, new byte[] { 0x10, 0x0A, 1, 2, 3, 4, 5, 6 });

        var collector = new Thread(() =>
        {
            ecu.Receive(1000);                           // eat the FC
            ecu.Send(Rx, new byte[] { 0x25, 7, 8, 9, 10, 0, 0, 0 });   // wrong seq
        });
        collector.Start();

        var ex = Assert.Throws<RkFlasherException>(() => tp.Receive(2000));
        collector.Join(3000);
        Assert.Contains("expected 1", ex.Message);
    }

    [Fact]
    public void SegmentedSendHonoursBlockSize()
    {
        var bus = new LoopbackCanBus();
        var ecu = bus.EcuLink;
        var tp = new IsoTp(bus.TesterLink, Tx, Rx);

        var seen = new List<byte[]>();
        var responder = new Thread(() =>
        {
            // Flow control with block size 1: one CF per FC, forever.
            while (seen.Count < 3)
            {
                CanFrame? f = ecu.Receive(2000);
                if (f is null)
                    return;
                seen.Add(f.Value.Data);
                if (f.Value.Data[0] >> 4 == 1)           // first frame -> allow one
                    ecu.Send(Rx, new byte[] { 0x30, 0x01, 0x00, 0, 0, 0, 0, 0 });
                else if (f.Value.Data[0] >> 4 == 2)      // after each CF -> allow one more
                    ecu.Send(Rx, new byte[] { 0x30, 0x01, 0x00, 0, 0, 0, 0, 0 });
            }
        });
        responder.Start();

        // 20 bytes: six in the first frame, seven per consecutive frame.
        byte[] payload = new byte[20];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)i;
        tp.Send(payload, 3000);
        responder.Join(3000);

        // FF + two CFs crossed the wire, each only after a flow-control frame.
        Assert.Equal(3, seen.Count);
        Assert.Equal(1, seen[0][0] >> 4);                // first-frame PCI
        Assert.Equal(0x21, seen[1][0]);
        Assert.Equal(0x22, seen[2][0]);
    }

    [Fact]
    public void SegmentedSendTimesOutWithoutFlowControl()
    {
        var bus = new LoopbackCanBus();
        var tp = new IsoTp(bus.TesterLink, Tx, Rx);

        var ex = Assert.Throws<RkFlasherException>(
            () => tp.Send(new byte[13], 400));
        Assert.Contains("no flow control", ex.Message);
    }

    [Fact]
    public void SlcanParseLineDecodesExtendedFrames()
    {
        CanFrame? f = SlcanLink.ParseLine("T18DA10F1322F181");
        Assert.NotNull(f);
        Assert.Equal(0x18DA10F1u, f.Value.Id);
        Assert.Equal(new byte[] { 0x22, 0xF1, 0x81 }, f.Value.Data);

        Assert.Null(SlcanLink.ParseLine("t7E8222F1"));    // standard frame: not ours
        Assert.Null(SlcanLink.ParseLine(""));             // firmware chatter
    }
}
