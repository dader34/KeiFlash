using System;

namespace RkFlasher.Tests;

/// <summary>
/// A loopback bench with an ECM and an ISO-TP tester on it. The emulated ECM
/// sits at 0x10 (the manual-transmission address); on the car the automatic's
/// engine ECM answers at 0x0E -- only the addressing differs, and that is
/// covered by IdentifyTests.
/// </summary>
public sealed class Bench : IDisposable
{
    public readonly LoopbackCanBus Bus;
    public readonly RkEcuEmulator Emu;
    public readonly IsoTp Uds;

    public Bench(byte ecu = 0x10, uint seed41 = 0x12345678)
    {
        Bus = new LoopbackCanBus();
        Emu = new RkEcuEmulator(Bus, ecu) { Seed41 = seed41 };
        Uds = new IsoTp(Bus.TesterLink, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
    }

    /// <summary>Extended session plus the full 27 41 / 27 42 handshake.</summary>
    public void Unlock()
    {
        RkSecurity.EnterSession(Uds);
        var (seed, alg) = RkSecurity.RequestSeed41(Uds);
        RkSecurity.SendKey42(Uds, RkSecurity.Key41(seed), alg);
    }

    /// <summary>The emulator's default memory pattern, so tests can predict bytes.</summary>
    public static byte At(uint address) => (byte)(address + (address >> 8));

    public void DropNextTesterFrames(int n) => Emu.DropNextRequests(n);

    public void Dispose()
    {
        Emu.Dispose();
        Bus.Dispose();
    }
}
