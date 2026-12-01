using System;
using System.Linq;
using Xunit;

namespace KeiFlash.Tests;

/// <summary>Honda's data list: three identifiers in one request, 54 bytes each.</summary>
public sealed class DataListTests
{
    /// <summary>A reply recorded from a car at a 900 rpm fast idle (identifiers 2610, 2611, 2612).</summary>
    private static readonly byte[] Recorded = Convert.FromHexString(
        "622610ffffff7de0000e0c260c5d57aa362a19ce63003682948c8a027539000080000f0042024600c42d002d000000000000000000000000002611000ffffffc007fdf7d6a808081a5020000727fdf7d6a80807dab020000728002800b7e8081a50225006d3c3c000000000000000000002612ffffc003f000321700002651036803621d4b036203020100000000000002600000000000000f00032d00030200000000000000000000");

    [Fact]
    public void The_request_names_the_three_identifiers()
    {
        Assert.Equal(new byte[] { 0x22, 0x26, 0x10, 0x26, 0x11, 0x26, 0x12 }, RkDataList.Request(RkDataList.Fast));
    }

    [Fact]
    public void A_recorded_reply_decodes_to_the_values_the_engine_had()
    {
        var blocks = RkDataList.Parse(Recorded, RkDataList.Fast);
        Assert.NotNull(blocks);
        Assert.All(blocks.Values, b => Assert.Equal(RkDataList.BlockLength, b.Length));
        double V(string key)
        {
            RkDataList.Field f = RkDataList.Fields.First(x => x.Key == key);
            return RkDataList.Value(f, blocks[f.Id]).Value;
        }
        Assert.Equal(2, V("fuel_status1"));                 // closed loop, both banks
        Assert.Equal(2, V("fuel_status2"));
        Assert.Equal(0, V("ltft1_pct"));
        Assert.Equal(899.0, V("rpm"));
        Assert.Equal(47, V("coolant_c"));
        Assert.Equal(25, V("map_kpa"));
        Assert.Equal(10.0, V("timing_deg"));
        Assert.Equal(14.0, V("battery_v"), 3);
        Assert.Equal(14.403, V("afr1"), 3);
        Assert.Equal(0.0, V("stft1_pct"), 3);
        Assert.Equal(0, V("speed_kmh"));
    }

    [Fact]
    public void A_reply_for_other_identifiers_or_of_the_wrong_length_is_refused()
    {
        Assert.Null(RkDataList.Parse(Recorded, new ushort[] { 0x2610, 0x2611, 0x2613 }));
        Assert.Null(RkDataList.Parse(Recorded[..100], RkDataList.Fast));
        Assert.Null(RkDataList.Parse(new byte[] { 0x7F, 0x22, 0x31 }, RkDataList.Fast));
        Assert.Null(RkDataList.Parse(null, RkDataList.Fast));
    }

    [Fact]
    public void A_field_with_nothing_to_report_is_left_out()
    {
        var blocks = RkDataList.Parse(Recorded, RkDataList.Fast);
        byte[] fuel = (byte[])blocks[0x2611].Clone();
        fuel[6 + 16] = 0;                                   // short-term trim, bank 1: the open-loop zero
        fuel[6 + 18] = 0;                                   // target, both bytes
        fuel[6 + 19] = 0;
        blocks[0x2611] = fuel;

        var values = RkDataList.Decode(blocks);

        Assert.False(values.ContainsKey("stft1_pct"));
        Assert.False(values.ContainsKey("afr_target"));
        Assert.True(values.ContainsKey("stft2_pct"));
        Assert.True(values.ContainsKey("rpm"));
    }

    [Fact]
    public void The_support_flags_are_one_bit_per_data_byte()
    {
        byte[] block = RkDataList.Parse(Recorded, RkDataList.Fast)[0x2611];
        Assert.False(RkDataList.Flagged(block, 4));         // the first bank 1 copy is not flagged
        Assert.True(RkDataList.Flagged(block, 16));         // the second one is
        Assert.True(RkDataList.Flagged(block, 28));
    }

    [Fact]
    public void The_raw_blocks_are_written_beside_the_recording()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "keiflash-blocks-" + Guid.NewGuid().ToString("N")[..8]);
        var blocks = RkDataList.Parse(Recorded, RkDataList.Fast);
        string path;
        using (var log = new RkLiveLog(new[] { ("rpm", "0") }, dir, new DateTime(2026, 11, 22, 14, 0, 0)))
        {
            path = log.FilePath;
            log.WriteBlocks(1.5, RkDataList.Fast, blocks);
        }
        string[] lines = System.IO.File.ReadAllLines(path.Replace(".csv", "-blocks.csv"));
        Assert.Equal("t,2610,2611,2612", lines[0]);
        Assert.StartsWith("1.500," + Convert.ToHexString(blocks[0x2610]) + ",", lines[1]);
    }

    [Fact]
    public void Every_field_lies_inside_its_block_and_has_a_unique_key()
    {
        Assert.All(RkDataList.Fields, f => Assert.InRange(f.Offset + f.Size, 1, 48));
        Assert.Equal(RkDataList.Fields.Length, RkDataList.Fields.Select(f => f.Key).Distinct().Count());
        Assert.All(RkDataList.Fields, f => Assert.Contains(f.Id, RkDataList.Fast));
    }
}
