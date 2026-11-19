using System.Linq;
using Xunit;
using RkFlasher;

namespace RkFlasher.Tests;

public class IdentifyTests
{
    [Fact]
    public void ProbeFindsTheEcmAndItsVersion()
    {
        using var bus = new LoopbackCanBus();
        using var emu = new RkEcuEmulator(bus, ecu: 0x10, version: "37820-RK2-A960");

        var lines = new System.Collections.Generic.List<string>();
        var results = RkIdentify.Probe(bus.TesterLink, RkIdentify.EcuCandidates,
                                       line => lines.Add(line), timeoutMs: 2000);

        // Early-stop: 0x0E is silent, 0x10 answers and probing stops there (0x11 never asked).
        Assert.Equal(2, results.Count);
        Assert.Equal(0x0E, results[0].Ecu);
        Assert.Equal("no answer", results[0].Error);

        var hit = results.Single(r => r.Ecu == 0x10);
        Assert.Null(hit.Error);
        Assert.Equal("37820-RK2-A960", hit.Version);
        Assert.Equal(new[] { "identified 18DA10F1: 37820-RK2-A960" }, lines);   // silent addresses log nothing
        Assert.DoesNotContain(results, r => r.Ecu == 0x11);                     // never reached
    }


    [Fact]
    public void ProbeStopsAt0x0E_WithoutAskingTheOthers()
    {
        using var bus = new LoopbackCanBus();
        using var emu = new RkEcuEmulator(bus, ecu: 0x0E, version: "37805-RK2-A960");
        var results = RkIdentify.Probe(bus.TesterLink, RkIdentify.EcuCandidates, null, timeoutMs: 2000);
        Assert.Single(results);                         // 0x0E answered first, nothing else probed
        Assert.Equal(0x0E, results[0].Ecu);
        Assert.Equal("37805-RK2-A960", results[0].Version);
    }

    [Fact]
    public void ProbeOnAnEmptyBusReportsNoAnswer()
    {
        using var bus = new LoopbackCanBus();
        var results = RkIdentify.Probe(bus.TesterLink, RkIdentify.EcuCandidates,
                                       null, timeoutMs: 200);
        Assert.Equal(3, results.Count);
        Assert.All(results, r => Assert.Equal("no answer", r.Error));
    }

    [Fact]
    public void RefusedRequestSurfacesTheNrc()
    {
        using var bus = new LoopbackCanBus();
        using var emu = new RkEcuEmulator(bus, ecu: 0x10, refuseVersion: true);

        var tp = new IsoTp(bus.TesterLink, RkIdentify.TxId(0x10), RkIdentify.RxId(0x10));
        var ex = Assert.Throws<RkFlasherException>(
            () => RkIdentify.ReadVersion(tp, 2000));
        Assert.Contains("NRC 31", ex.Message);
        Assert.Contains("request out of range", ex.Message);
    }

    [Fact]
    public void AddressingFollowsTheHondaTable()
    {
        Assert.Equal(0x18DA10F1u, RkIdentify.TxId(0x10));
        Assert.Equal(0x18DAF110u, RkIdentify.RxId(0x10));
        Assert.Equal(0x18DA0EF1u, RkIdentify.TxId(0x0E));
        Assert.Equal(0x18DAF10Eu, RkIdentify.RxId(0x0E));
    }
}
