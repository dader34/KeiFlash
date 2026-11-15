using System;
using System.Collections.Generic;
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
/// control. It also models the 41-level unlock and read-by-address exactly
/// as the ROM dispatcher behaves (10 03, 27 41/42 with the 0x0D key check,
/// 23 14 gated behind the grant with an upper-bound-only range check);
/// anything else gets a clean service-not-supported refusal. It is a model
/// of what we expect, not of the real boot block; passing here proves the
/// tool's logic, not acceptance.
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

    /// <summary>Extra identifiers the emulated ECM answers to service 22 (beyond F181).</summary>
    public Dictionary<ushort, byte[]> Dids { get; } = new();

    /// <summary>The seed handed out for 27 41. Default is the known-answer vector.</summary>
    public uint Seed41 { get; set; } = 0x12345678;

    /// <summary>True once a correct 27 42 key was accepted; read-by-address checks it.</summary>
    public bool Unlocked { get; private set; }

    /// <summary>
    /// What the emulated ECM returns for a flash address. The default is a
    /// deterministic pattern so tests can predict and order-check every byte;
    /// the real map runs 0x0-0x1FFFFF with the boot block below 0x20000. The
    /// RAM window (0x40000000-0x4000FFFF) is not modelled.
    /// </summary>
    public Func<uint, byte> Memory { get; set; } = a => (byte)(a + (a >> 8));

    private bool _seedSent;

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
            else if (request.Length >= 3 && request[0] == 0x22)
            {
                ushort did = (ushort)(request[1] << 8 | request[2]);
                if (Dids.TryGetValue(did, out byte[] value))
                {
                    byte[] body = new byte[3 + value.Length];
                    body[0] = 0x62; body[1] = request[1]; body[2] = request[2];
                    Array.Copy(value, 0, body, 3, value.Length);
                    SendBody(body);
                }
                else
                {
                    SendSingle(new byte[] { 0x7F, 0x22, 0x31 });    // request out of range
                }
            }
            else if (request.Length >= 2 && request[0] == 0x10)
            {
                if (request[1] == 0x03)
                    SendSingle(new byte[] { 0x50, 0x03, 0x00, 0x32, 0x01, 0xF4 });
                else
                    SendSingle(new byte[] { 0x7F, 0x10, 0x12 });
            }
            else if (request.Length >= 2 && request[0] == 0x27)
            {
                HandleSecurityAccess(request);
            }
            else if (request.Length >= 7 && request[0] == 0x23)
            {
                HandleReadByAddress(request);
            }
            else
            {
                SendSingle(new byte[] { 0x7F, request[0], 0x11 });
            }
        }
    }

    /// <summary>
    /// 27 41/42 the way the ROM dispatcher runs it: the seed response names
    /// the algorithm, the key request must repeat it, a wrong key clears the
    /// seed (a fresh 27 41 is needed before trying again).
    /// </summary>
    private void HandleSecurityAccess(byte[] request)
    {
        if (request[1] == 0x41 && request.Length == 2)
        {
            _seedSent = true;
            SendSingle(new byte[] { 0x67, 0x41,
                (byte)(Seed41 >> 24), (byte)(Seed41 >> 16), (byte)(Seed41 >> 8), (byte)Seed41,
                RkSecurity.Alg41 });
        }
        else if (request[1] == 0x42 && request.Length == 7)
        {
            if (!_seedSent)
            {
                SendSingle(new byte[] { 0x7F, 0x27, 0x24 });    // request sequence error
                return;
            }
            uint key = ((uint)request[2] << 24) | ((uint)request[3] << 16)
                     | ((uint)request[4] << 8) | request[5];
            if (request[6] != RkSecurity.Alg41 || key != RkSecurity.Key41(Seed41))
            {
                _seedSent = false;
                SendSingle(new byte[] { 0x7F, 0x27, 0x35 });    // invalid key
            }
            else
            {
                Unlocked = true;
                SendSingle(new byte[] { 0x67, 0x42 });
            }
        }
        else
        {
            SendSingle(new byte[] { 0x7F, 0x27, 0x12 });
        }
    }

    /// <summary>
    /// 23 14 behind the security grant, with the ROM's upper-bound-only
    /// range check: 1..4 bytes, address + count within the flash map. The
    /// lack of a lower bound is real -- boot-block addresses answer.
    /// </summary>
    private void HandleReadByAddress(byte[] request)
    {
        if (!Unlocked)
        {
            SendSingle(new byte[] { 0x7F, 0x23, 0x33 });        // security access denied
            return;
        }
        uint addr = ((uint)request[2] << 24) | ((uint)request[3] << 16)
                  | ((uint)request[4] << 8) | request[5];
        int count = request[6];
        if (request[1] != 0x14 || count < 1 || count > 4
            || addr > RkRead.FlashEnd - count)
        {
            SendSingle(new byte[] { 0x7F, 0x23, 0x31 });        // request out of range
            return;
        }
        byte[] body = new byte[1 + count];
        body[0] = 0x63;
        for (int i = 0; i < count; i++)
            body[1 + i] = Memory(addr + (uint)i);
        SendSingle(body);                                       // at most 5 bytes: single frame
    }

    private void SendVersion()
    {
        byte[] body = new byte[3 + 16];
        body[0] = 0x62; body[1] = 0xF1; body[2] = 0x81;
        byte[] ascii = System.Text.Encoding.ASCII.GetBytes(_version);
        Array.Copy(ascii, 0, body, 3, Math.Min(ascii.Length, 16));
        SendBody(body);                                   // 19 bytes: FF + 2 CFs
    }

    /// <summary>A positive response of any length: single frame, or first frame + consecutive frames.</summary>
    private void SendBody(byte[] body)
    {
        if (body.Length <= 7)
        {
            SendSingle(body);
            return;
        }
        int total = body.Length;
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
