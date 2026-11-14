using System;
using System.Collections.Concurrent;
using System.Threading;

namespace RkFlasher;

/// <summary>
/// An in-memory CAN bus with two ends. The tester holds one link; the
/// emulator thread holds the other. Frames are delivered in order with the
/// same queueing a real adapter has, and Receive times out empty the same
/// way -- which is what the protocol code's timeouts are tested against.
/// </summary>
public sealed class LoopbackCanBus : IDisposable
{
    private readonly BlockingCollection<CanFrame> _toEcu = new();
    private readonly BlockingCollection<CanFrame> _toTester = new();

    public ICanLink TesterLink { get; }
    public ICanLink EcuLink { get; }

    public LoopbackCanBus()
    {
        TesterLink = new End(_toEcu, _toTester);
        EcuLink = new End(_toTester, _toEcu);
    }

    private sealed class End : ICanLink
    {
        private readonly BlockingCollection<CanFrame> _send;
        private readonly BlockingCollection<CanFrame> _recv;

        public End(BlockingCollection<CanFrame> send, BlockingCollection<CanFrame> recv)
        {
            _send = send; _recv = recv;
        }

        public void Send(uint id, ReadOnlySpan<byte> data) =>
            _send.Add(new CanFrame(id, data.ToArray()));

        public CanFrame? Receive(int timeoutMs) =>
            _recv.TryTake(out CanFrame f, timeoutMs) ? f : null;

        public void Dispose() { }
    }

    public void Dispose()
    {
        _toEcu.CompleteAdding();
        _toTester.CompleteAdding();
    }
}

/// <summary>
/// A stand-in ECM for tests: answers the version DID the way the real one
/// does -- 62 F1 81 followed by a 16-byte, NUL-padded ASCII string, split
/// over an ISO-TP first frame and two consecutive frames after our flow
/// control. Anything else it is asked gets a clean service-not-supported
/// refusal. It is a model of what we expect, not of the real boot block;
/// passing here proves the tool's logic, not acceptance.
/// </summary>
public sealed class RkEcuEmulator : IDisposable
{
    private readonly ICanLink _link;
    private readonly byte _ecu;
    private readonly string _version;
    private readonly bool _refuseVersion;
    private readonly Thread _thread;
    private volatile bool _stop;
    private readonly object _send = new();

    public RkEcuEmulator(LoopbackCanBus bus, byte ecu = 0x10,
                         string version = "37820-RK2-A960", bool refuseVersion = false)
    {
        _link = bus.EcuLink;
        _ecu = ecu;
        _version = version;
        _refuseVersion = refuseVersion;
        _thread = new Thread(Run) { IsBackground = true, Name = "rk-ecm-emu" };
        _thread.Start();
    }

    private void Tx(byte[] frame)
    {
        lock (_send) _link.Send(RkIdentify.RxId(_ecu), frame);
    }

    private void Run()
    {
        uint rxId = RkIdentify.TxId(_ecu);
        while (!_stop)
        {
            CanFrame? got = _link.Receive(200);
            if (got is null || got.Value.Id != rxId || got.Value.Data.Length < 8)
                continue;
            byte[] f = got.Value.Data;
            if (f[0] >> 4 == 3)                          // stray flow control
                continue;
            int n = f[0] >> 4 == 0 ? f[0] & 15 : 0;       // single-frame requests only
            if (n < 1)
                continue;
            byte[] request = new byte[n];
            Array.Copy(f, 1, request, 0, n);

            if (request.Length >= 3 && request[0] == 0x22
                && request[1] == 0xF1 && request[2] == 0x81)
            {
                if (_refuseVersion)
                    SendSingle(new byte[] { 0x7F, 0x22, 0x31 });
                else
                    SendVersion();
            }
            else
            {
                SendSingle(new byte[] { 0x7F, request[0], 0x11 });
            }
        }
    }

    private void SendVersion()
    {
        byte[] body = new byte[3 + 16];
        body[0] = 0x62; body[1] = 0xF1; body[2] = 0x81;
        byte[] ascii = System.Text.Encoding.ASCII.GetBytes(_version);
        Array.Copy(ascii, 0, body, 3, Math.Min(ascii.Length, 16));

        int total = body.Length;                          // 19 bytes: FF + 2 CFs
        byte[] ff = new byte[8];
        ff[0] = (byte)(0x10 | (total >> 8));
        ff[1] = (byte)(total & 0xFF);
        Array.Copy(body, 0, ff, 2, 6);
        Tx(ff);

        // Wait for the tester's flow control before the consecutive frames,
        // exactly as the wire demands.
        long deadline = Environment.TickCount64 + 1000;
        while (Environment.TickCount64 < deadline)
        {
            CanFrame? fc = _link.Receive(100);
            if (fc is not null && fc.Value.Id == RkIdentify.TxId(_ecu)
                && fc.Value.Data.Length >= 1 && fc.Value.Data[0] >> 4 == 3)
                break;
        }

        int pos = 6, seq = 1;
        while (pos < total)
        {
            int len = Math.Min(7, total - pos);
            byte[] cf = new byte[8];
            cf[0] = (byte)(0x20 | seq);
            Array.Copy(body, pos, cf, 1, len);
            Tx(Pad(cf));
            pos += 7;
            seq = (seq + 1) & 15;
        }
    }

    /// <summary>A short reply as an ISO-TP single frame, padded to 8.</summary>
    private void SendSingle(byte[] payload)
    {
        byte[] sf = new byte[8];
        sf[0] = (byte)payload.Length;
        Array.Copy(payload, 0, sf, 1, payload.Length);
        Tx(sf);
    }

    private static byte[] Pad(byte[] frame)
    {
        byte[] d = new byte[8];
        Array.Copy(frame, d, frame.Length);
        return d;
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(500);
    }
}
