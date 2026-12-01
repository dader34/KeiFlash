using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace KeiFlash.Tests;

/// <summary>Live values and trouble codes over the standard OBD services.</summary>
public sealed class ObdTests
{
    /// <summary>A link that answers each request with the frames queued for it.</summary>
    private sealed class Scripted : ICanLink
    {
        public readonly List<byte[]> Sent = new();
        public readonly Queue<byte[]> Replies = new();
        public void Send(uint id, ReadOnlySpan<byte> data) => Sent.Add(data.ToArray());
        public CanFrame? Receive(int timeoutMs) =>
            Replies.Count > 0 ? new CanFrame(RkIdentify.RxId(0x0E), Replies.Dequeue()) : null;
        public void Dispose() { }
    }

    private static (Scripted Link, IsoTp Uds) Channel()
    {
        var link = new Scripted();
        return (link, new IsoTp(link, RkIdentify.TxId(0x0E), RkIdentify.RxId(0x0E)));
    }

    private static byte[] Frame(params byte[] b)
    {
        var f = new byte[8];
        b.CopyTo(f, 0);
        return f;
    }

    [Fact]
    public void Codes_are_named_the_standard_way()
    {
        Assert.Equal("P0137", RkObd.CodeName(0x01, 0x37));
        Assert.Equal("P2270", RkObd.CodeName(0x22, 0x70));
        Assert.Equal("U0100", RkObd.CodeName(0xC1, 0x00));
    }

    [Fact]
    public void A_code_reply_lists_its_codes_with_or_without_a_count_byte()
    {
        Assert.Equal(new[] { "P2270", "P0430", "P0137" },
            RkObd.ParseCodes(new byte[] { 0x47, 0x03, 0x22, 0x70, 0x04, 0x30, 0x01, 0x37 }, 0x07));
        Assert.Equal(new[] { "P0137" }, RkObd.ParseCodes(new byte[] { 0x43, 0x01, 0x37 }, 0x03));
        Assert.Empty(RkObd.ParseCodes(new byte[] { 0x43, 0x00 }, 0x03));
        Assert.Null(RkObd.ParseCodes(new byte[] { 0x7F, 0x03, 0x11 }, 0x03));
        Assert.Null(RkObd.ParseCodes(null, 0x03));
    }

    [Fact]
    public void A_live_value_is_read_and_scaled()
    {
        var (link, uds) = Channel();
        link.Replies.Enqueue(Frame(0x04, 0x41, 0x0C, 0x0A, 0xF0));
        RkObd.Value rpm = RkObd.Values.First(v => v.Key == "rpm");

        Assert.Equal(700, RkObd.Read(uds, rpm));
        Assert.Equal(new byte[] { 0x02, 0x01, 0x0C }, link.Sent[0][..3]);
    }

    [Fact]
    public void A_silent_or_refusing_ecm_gives_no_value()
    {
        var (link, uds) = Channel();
        RkObd.Value rpm = RkObd.Values.First(v => v.Key == "rpm");
        Assert.Null(RkObd.Read(uds, rpm));
        link.Replies.Enqueue(Frame(0x03, 0x7F, 0x01, 0x12));
        Assert.Null(RkObd.Read(uds, rpm));
    }

    [Fact]
    public void Response_pending_is_waited_through()
    {
        var (link, uds) = Channel();
        link.Replies.Enqueue(Frame(0x03, 0x7F, 0x04, 0x78));
        link.Replies.Enqueue(Frame(0x01, 0x44));
        Assert.True(RkObd.ClearCodes(uds));
    }

    [Fact]
    public void Stored_and_pending_codes_are_read_with_modes_03_and_07()
    {
        var (link, uds) = Channel();
        link.Replies.Enqueue(Frame(0x04, 0x43, 0x01, 0x01, 0x37));
        link.Replies.Enqueue(Frame(0x02, 0x47, 0x00));
        var (stored, pending) = RkObd.ReadCodes(uds);
        Assert.Equal(new[] { "P0137" }, stored);
        Assert.Empty(pending);
        Assert.Equal(0x03, link.Sent[0][1]);
        Assert.Equal(0x07, link.Sent[1][1]);
    }

    [Fact]
    public void Scaling_matches_the_standard()
    {
        RkObd.Value V(string key) => RkObd.Values.First(v => v.Key == key);
        Assert.Equal(10.0, V("timing_deg").Decode(new byte[] { 148 }));
        Assert.Equal(91, V("coolant_c").Decode(new byte[] { 131 }));
        Assert.Equal(0, V("ltft1_pct").Decode(new byte[] { 128 }));
        Assert.Equal(14.7, V("afr1").Decode(new byte[] { 0x80, 0x00, 0, 0 }), 3);
        Assert.Equal(30.5, V("cat1_c").Decode(new byte[] { 0x02, 0xC1 }), 3);
        Assert.Equal(0.45, V("o2_rear1_v").Decode(new byte[] { 90, 0x80 }), 3);
        Assert.Equal(13.82, V("battery_v").Decode(new byte[] { 0x35, 0xFC }), 2);
    }

    [Fact]
    public void A_misfire_count_is_the_monitor_test_value()
    {
        byte[] reply =
        {
            0x46, 0xA2, 0x0B, 0x24, 0x00, 0x02, 0x00, 0x00, 0xFF, 0xFF,
                  0xA2, 0x0C, 0x24, 0x00, 0x05, 0x00, 0x00, 0xFF, 0xFF,
        };
        Assert.Equal(5, RkObd.TestValue(reply, 0xA2, 0x0C));
        Assert.Equal(2, RkObd.TestValue(reply, 0xA2, 0x0B));
        Assert.Null(RkObd.TestValue(reply, 0xA3, 0x0C));
        Assert.Null(RkObd.TestValue(new byte[] { 0x7F, 0x06, 0x31 }, 0xA2, 0x0C));
    }

    [Fact]
    public void Misfires_are_read_through_the_monitor_service_over_several_frames()
    {
        var (link, uds) = Channel();
        link.Replies.Enqueue(Frame(0x10, 0x13, 0x46, 0xA2, 0x0B, 0x24, 0x00, 0x00));
        link.Replies.Enqueue(Frame(0x21, 0x00, 0x00, 0x00, 0x00, 0xA2, 0x0C, 0x24));
        link.Replies.Enqueue(Frame(0x22, 0x00, 0x07, 0x00, 0x00, 0x00, 0x00));
        RkObd.Value cyl1 = RkObd.Values.First(v => v.Key == "misfire1");

        Assert.Equal(7, RkObd.Read(uds, cyl1));
        Assert.Equal(new byte[] { 0x02, 0x06, 0xA2 }, link.Sent[0][..3]);
    }

    [Fact]
    public void A_recording_has_a_header_and_one_row_per_round()
    {
        string dir = Path.Combine(Path.GetTempPath(), "keiflash-live-" + Guid.NewGuid().ToString("N")[..8]);
        var values = RkObd.Values.Where(v => v.Key is "rpm" or "timing_deg").ToArray();
        string path;
        using (var log = new RkLiveLog(values, dir, new DateTime(2026, 11, 19, 20, 0, 0)))
        {
            path = log.FilePath;
            log.Write(0.5, new Dictionary<string, double> { ["rpm"] = 700, ["timing_deg"] = 10 });
            log.Write(1.0, new Dictionary<string, double> { ["rpm"] = 702 });
        }
        Assert.EndsWith("live-20261119-200000.csv", path);
        Assert.Equal(new[] { "t,rpm,timing_deg", "0.500,700,10.0", "1.000,702," }, File.ReadAllLines(path));
    }

    [Fact]
    public void A_chosen_set_of_monitors_can_be_switched_off()
    {
        byte[] app = new byte[RkRomChecksum.AppSize];
        int at = 0xF0000 - (int)RkRomChecksum.Base;
        foreach (ushort code in RkDtcOff.Codes)
        {
            uint[] words = { 0x38C00002, 0x38A00000u | code, 0x38800000, 0x3860007D, 0x48000101 };
            for (int i = 0; i < words.Length; i++)
                for (int b = 0; b < 4; b++)
                    app[at + 4 * i + b] = (byte)(words[i] >> (24 - 8 * b));
            at += 0x400;
        }
        app = RkRomChecksum.FixBoth(app);

        byte[] two = RkDtcOff.Apply(app, new ushort[] { 0x0137, 0x0430 });

        Assert.Equal(new ushort[] { 0x0137, 0x0430 }, RkDtcOff.OffIn(two));
        Assert.True(RkRomChecksum.IsValid(two));
        Assert.False(RkDtcOff.IsApplied(two));
        Assert.True(RkDtcOff.IsApplied(two, new ushort[] { 0x0137, 0x0430 }));
    }
}
