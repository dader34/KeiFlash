using System.Collections.Generic;
using System.Linq;
using System.Text;
using RkFlasher;
using Xunit;

namespace RkFlasher.Tests;

/// <summary>The identifier read against the in-process ECM emulation.</summary>
public class DataReadTests
{
    [Fact]
    public void ReadAll_ReturnsSupportedIdentifiersAndMarksTheRest()
    {
        using var bus = new LoopbackCanBus();
        using var emu = new RkEcuEmulator(bus, ecu: 0x0E, version: "37805-RK2-A960");
        emu.Dids[0xF190] = Encoding.ASCII.GetBytes("19UUA9F50CA000000");   // 17 bytes: multi-frame reply
        // F110 is probed but not provided here -> reported as missing, not logged.

        var lines = new List<string>();
        var items = RkDataRead.ReadAll(bus.TesterLink, 0x0E, lines.Add, timeoutMs: 1000);

        Assert.Equal(RkDataRead.Identifiers.Length, items.Count);          // only F181, F190, F110 are probed
        Assert.Equal("37805-RK2-A960", items.Single(i => i.Did == 0xF181).Text);
        Assert.Equal("19UUA9F50CA000000", items.Single(i => i.Did == 0xF190).Text);

        var missing = items.Single(i => i.Did == 0xF110);
        Assert.Null(missing.Value);
        Assert.Contains("NRC 31", missing.Note);

        Assert.Equal(2, lines.Count);                                      // only answered identifiers are logged
        Assert.Contains("F190 VIN: 19UUA9F50CA000000", lines);
        Assert.DoesNotContain(items, i => i.Did == 0xF187);               // part/serial no longer probed
    }

    [Fact]
    public void ReadAll_OnASilentBus_ReportsNoAnswerAndLogsNothing()
    {
        using var bus = new LoopbackCanBus();
        var lines = new List<string>();
        var items = RkDataRead.ReadAll(bus.TesterLink, 0x0E, lines.Add, timeoutMs: 100);
        Assert.All(items, i => Assert.Equal("no answer", i.Note));
        Assert.Empty(lines);
    }

    [Fact]
    public void OnlyService22IsEverSent()
    {
        using var bus = new LoopbackCanBus();
        var sent = new List<byte[]>();
        var spy = new SpyLink(bus.TesterLink, sent);
        RkDataRead.ReadAll(spy, 0x0E, null, timeoutMs: 50);
        Assert.NotEmpty(sent);
        // every frame is a single-frame request whose service byte is 0x22
        Assert.All(sent, f => { Assert.Equal(0x03, f[0]); Assert.Equal(0x22, f[1]); });
    }

    [Fact]
    public void Format_TextWhenPrintableHexOtherwise()
    {
        Assert.Equal("ABC", RkDataRead.Format(new byte[] { 0x41, 0x42, 0x43, 0x00, 0x00 }));
        Assert.Equal("00 01", RkDataRead.Format(new byte[] { 0x00, 0x01 }));
    }

    [Fact]
    public void Format_LengthPrefixedText_AsSeenOnTheBenchEcm()
    {
        // F110 as the ECM sent it: 0x0E, 14 characters, two zero bytes.
        byte[] f110 = { 0x0E, 0x33, 0x37, 0x38, 0x32, 0x30, 0x52, 0x4B, 0x32, 0x41, 0x39, 0x35, 0x30, 0x4D, 0x35, 0x00, 0x00 };
        Assert.Equal("37820RK2A950M5", RkDataRead.Format(f110));
        // a length byte that does not match the text stays hex
        Assert.Equal("05 41 42", RkDataRead.Format(new byte[] { 0x05, 0x41, 0x42 }));
        // plain text whose first character happens to be a small value is unaffected
        Assert.Equal("ABC", RkDataRead.Format(new byte[] { 0x41, 0x42, 0x43 }));
    }

    sealed class SpyLink : ICanLink
    {
        readonly ICanLink _inner;
        readonly List<byte[]> _sent;
        public SpyLink(ICanLink inner, List<byte[]> sent) { _inner = inner; _sent = sent; }
        public void Send(uint id, System.ReadOnlySpan<byte> data) { _sent.Add(data.ToArray()); _inner.Send(id, data); }
        public CanFrame? Receive(int timeoutMs) => _inner.Receive(timeoutMs);
        public void Dispose() { }
    }
}
