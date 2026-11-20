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

    /// <summary>The two ends' bit rates. A frame crosses only when they agree.</summary>
    public volatile int TesterRate = 500_000;
    public volatile int EcuRate = 500_000;

    public LoopbackCanBus()
    {
        TesterLink = new End(this, true, _toEcu, _toTester);
        EcuLink = new End(this, false, _toTester, _toEcu);
    }

    private sealed class End : ICanLink, IBitrateLink
    {
        private readonly LoopbackCanBus _bus;
        private readonly bool _tester;
        private readonly BlockingCollection<CanFrame> _send;
        private readonly BlockingCollection<CanFrame> _recv;

        public End(LoopbackCanBus bus, bool tester,
            BlockingCollection<CanFrame> send, BlockingCollection<CanFrame> recv)
        {
            _bus = bus; _tester = tester; _send = send; _recv = recv;
        }

        public int Bitrate => _tester ? _bus.TesterRate : _bus.EcuRate;

        public void SetBitrate(int bitrate)
        {
            if (_tester) _bus.TesterRate = bitrate; else _bus.EcuRate = bitrate;
        }

        public void Send(uint id, ReadOnlySpan<byte> data)
        {
            var frame = new CanFrame(id, data.ToArray());
            if (_tester)
            {
                // nobody acknowledges a frame at the wrong rate: it is lost
                if (_bus.TesterRate == _bus.EcuRate)
                    _send.Add(frame);
                return;
            }
            // the ECM retransmits an unacknowledged frame until someone hears it
            long deadline = Environment.TickCount64 + 3000;
            while (_bus.TesterRate != _bus.EcuRate && Environment.TickCount64 < deadline)
                Thread.Sleep(1);
            if (_bus.TesterRate == _bus.EcuRate)
                _send.Add(frame);
        }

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
/// control. It models the 41-level unlock and read-by-address exactly as
/// the ROM dispatcher behaves (10 03, 27 41/42 with the 0x0D key check,
/// 23 14 gated behind the grant with an upper-bound-only range check), and
/// the write half the way the reflow protocol runs it (10 02 behind the
/// 01-level grant, erase with pending replies, scramble-key handoff, the
/// 34/36/37 transfer with block-counter checking, and a verify that decodes
/// and checksums the received image itself). Requests of any length are
/// reassembled: first frame, flow control, consecutive frames.
///
/// It is a model of what we expect, not of the real boot block; passing
/// here proves the tool's logic, not acceptance.
/// </summary>
public sealed class RkEcuEmulator : IDisposable
{
    private readonly ICanLink _link;
    private readonly byte _ecu;
    private readonly bool _refuseVersion;
    private readonly Thread _thread;
    private volatile bool _stop;
    private int _dropTester;
    public int TesterPresentCount { get; private set; }

    /// <summary>How many of those were the answer-wanted form (3E 00).</summary>
    public int TesterPresentAnswered { get; private set; }

    /// <summary>True once 85 82 (DTC setting off) has been taken.</summary>
    public bool DtcSettingOff { get; private set; }

    /// <summary>True once 28 83 (rx and tx disabled) has been taken; CommsType is its third byte.</summary>
    public bool CommsDisabled { get; private set; }
    public byte CommsType { get; private set; }

    /// <summary>How many 27 01 requests to answer with NRC 37 before handing out a seed.</summary>
    public int DelayNotExpired { get; set; }

    /// <summary>The byte 2E F1 00 01 xx stored, as the boot block keeps it; null if never sent.</summary>
    public byte? F100Value { get; private set; }

    /// <summary>True when that write arrived ahead of the erase, where HDS puts it.</summary>
    public bool F100BeforeErase { get; private set; }

    /// <summary>True: refuse 2E F1 00, as an ECM without that identifier would.</summary>
    public bool RefuseF100 { get; set; }

    /// <summary>Milliseconds between the transfer exit and the verify request.</summary>
    public long? VerifyGapMs { get; private set; }
    private long? _exitAt;

    /// <summary>False: stay silent on 3E 00, as an ECM that ignores it would.</summary>
    public bool AnswerTesterPresent { get; set; } = true;
    private readonly object _send = new();

    /// <summary>Extra identifiers the emulated ECM answers to service 22 (beyond F181).</summary>
    public Dictionary<ushort, byte[]> Dids { get; } = new();

    /// <summary>The seed handed out for 27 41. Default is the known-answer vector.</summary>
    public uint Seed41 { get; set; } = 0x12345678;

    /// <summary>The seed handed out for 27 01, and the keys checked against it.</summary>
    public ushort Seed01 { get; set; } = 0xC1A5;
    public (ushort K0, ushort K1, ushort K2) Keys01 { get; set; } = (0x1234, 0xAA55, 0x1111);

    /// <summary>The block size ceiling named in the 74 reply.</summary>
    public int MaxBlock { get; set; } = 0x402;

    /// <summary>How many 7F 31 78 pending replies the erase sends before finishing.</summary>
    public int PendingOnErase { get; set; } = 3;

    /// <summary>When set, the 36 for this block number (1-based) fails with NRC 72.</summary>
    public int? FailAtBlock { get; set; }

    /// <summary>False once erased: the app's version DID stops answering until a good verify.</summary>
    public bool AppPresent { get; set; } = true;

    /// <summary>A tuner's lock on the read level: the 41 key is the stock one plus this.</summary>
    public uint Key41Adder { get; set; }

    /// <summary>Level 03 no longer takes its stock key.</summary>
    public bool Level03Changed { get; set; }

    /// <summary>The seed levels 03 and 05 hand out.</summary>
    public ushort SeedOther { get; set; } = 0x4C1D;

    private byte _seedLevel;

    /// <summary>
    /// What the boot block answers F181 with while no program runs (the
    /// bench ECM: 37805-RK2-A910). Null: the older model, where an ECM
    /// without a program refuses every identifier.
    /// </summary>
    public string BootVersion { get; set; }

    /// <summary>The version the app reports; a successful verify swaps in the file's target.</summary>
    public string Version { get; set; }

    /// <summary>The decoded, checksum-verified image after a successful flash.</summary>
    public byte[] FlashedMemory { get; private set; }

    /// <summary>What the reflash writes: region, scramble keys and target version.</summary>
    public RkFlashImage FlashImage { get; set; }

    /// <summary>Request SIDs in arrival order (36 logged once per transfer).</summary>
    public List<byte> Services { get; } = new();

    /// <summary>True once a correct 27 42 key was accepted; read-by-address checks it.</summary>
    public bool Unlocked { get; private set; }

    /// <summary>
    /// What the emulated ECM returns for a flash address. The default is a
    /// deterministic pattern so tests can predict and order-check every byte;
    /// the real map runs 0x0-0x1FFFFF with the boot block below 0x20000. The
    /// RAM window (0x40000000-0x4000FFFF) is not modelled.
    /// </summary>
    public Func<uint, byte> Memory { get; set; } = a => (byte)(a + (a >> 8));

    /// <summary>
    /// The app image carries the fast read/write annexes (tl-ecu
    /// tools/annex_read.py, annex_write.py): 23 23 / 23 2C reads and the
    /// 23 5A trigger answer. Needs <see cref="App"/>.
    /// </summary>
    public bool FastAnnex { get; set; }

    /// <summary>The app slice (0x20000-0x1FFFFF) the fast services read and write.</summary>
    public byte[] App { get; set; }

    /// <summary>Engine speed as the trigger's gate sees it; nonzero refuses with NRC 22.</summary>
    public int EngineRpm { get; set; }

    /// <summary>
    /// Test hook: the launcher's hook did not take, so the kernel is stock --
    /// the arming erase is an ordinary full erase and is answered positively.
    /// </summary>
    public bool FastHookBroken { get; set; }

    /// <summary>Flash blocks erased by ranged erases, in order.</summary>
    public List<(uint Start, uint End)> ErasedRanges { get; } = new();

    /// <summary>36 payload bytes received in fast sessions.</summary>
    public long FastPayloadBytes { get; private set; }

    /// <summary>11 01 requests taken in the programming session.</summary>
    public int ResetRequests { get; private set; }

    /// <summary>True while the kernel started by the trigger is running.</summary>
    public bool FastKernel { get; private set; }

    private readonly LoopbackCanBus _bus;

    /// <summary>The bit rate a rate request's four timing bytes ask for (8 MHz CAN clock).</summary>
    private static int RateOf(byte presdiv, byte segs, byte propseg)
    {
        int quanta = 1 + ((propseg & 7) + 1) + (((segs >> 3) & 7) + 1) + ((segs & 7) + 1);
        return 8_000_000 / ((presdiv + 1) * quanta);
    }

    private bool _fastArmed;         // the arming erase has extended the kernel
    private bool _fastPacked;        // 34 named format 0x10 or 0x11
    private bool _fastHistory;       // 34 named format 0x11: matches may reach into flash

    /// <summary>The annex in the image knows download format 0x11 (false: an older one).</summary>
    public bool FastHistory { get; set; } = true;
    private uint _fastAddr;          // next page address of the open range
    private uint _fastLeft;          // bytes left in the open range
    private bool _fastRangeDone;     // a range finished; 37 or another 34 may follow

    private bool _seedSent;          // 27 41 seed outstanding
    private bool _seed01Sent;        // 27 01 seed outstanding
    private bool _writeGrant;        // 27 02 accepted (or the 41 master arm)
    private byte _session = 1;       // 1 default, 2 programming, 3 extended
    private byte[] _fwKeys;          // the 2E F1 01 scramble keys
    private bool _downloading;
    private byte _nextBlock;
    private int _blockCount;
    private readonly List<byte> _raw = new();

    public RkEcuEmulator(LoopbackCanBus bus, byte ecu = 0x10,
                         string version = "37820-RK2-A960", bool refuseVersion = false)
    {
        _link = bus.EcuLink;
        _bus = bus;
        _ecu = ecu;
        Version = version;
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
        List<byte> rx = null;                        // multi-frame request being assembled
        int rxTotal = 0, rxSeq = 0;
        while (!_stop)
        {
            CanFrame? got = _link.Receive(200);
            if (got is null || got.Value.Id != rxId || got.Value.Data.Length < 8)
                continue;
            byte[] f = got.Value.Data;
            int kind = f[0] >> 4;
            if (kind == 3)                          // stray flow control for us
                continue;
            if (kind == 0)                          // single frame
            {
                if (_dropTester > 0) { _dropTester--; continue; }   // test hook: simulate a dropped request
                int n = f[0] & 15;
                if (n < 1 || n > 7)
                    continue;
                if (f[1] == 0x3E)                   // tester present: 3E 80 is silent, 3E 00 answers 7E 00
                {
                    TesterPresentCount++;
                    if (n >= 2 && (f[2] & 0x80) == 0)
                    {
                        TesterPresentAnswered++;
                        if (AnswerTesterPresent)
                            SendSingle(new byte[] { 0x7E, 0x00 });
                    }
                    continue;
                }
                HandleRequest(f[1..(1 + n)]);
            }
            else if (kind == 1)                     // first frame: assembly starts, flow control goes out
            {
                if (_dropTester > 0) { _dropTester--; continue; }
                rxTotal = ((f[0] & 15) << 8) | f[1];
                rx = new List<byte>(rxTotal + 7);
                rx.AddRange(f[2..8]);
                rxSeq = 1;
                // Flow control is a raw PCI frame (first byte 0x30), not a payload.
                Tx(new byte[] { 0x30, 0x00, 0x00, 0, 0, 0, 0, 0 });    // clear-to-send, no block limit, no delay
                if (rx.Count >= rxTotal)
                {
                    byte[] request = rx.ToArray()[0..rxTotal];
                    rx = null;
                    HandleRequest(request);
                }
            }
            else if (kind == 2 && rx is not null)   // consecutive frame
            {
                if ((f[0] & 15) != rxSeq) { rx = null; continue; }   // broken assembly: drop it, let the tester time out
                rx.AddRange(f[1..8]);
                rxSeq = (rxSeq + 1) & 15;
                if (rx.Count >= rxTotal)
                {
                    byte[] request = rx.ToArray()[0..rxTotal];
                    rx = null;
                    HandleRequest(request);
                }
            }
        }
    }

    private void HandleRequest(byte[] request)
    {
        byte sid = request[0];
        if (sid != 0x36 || Services.Count == 0 || Services[Services.Count - 1] != 0x36)
            Services.Add(sid);

        if (request.Length >= 3 && request[0] == 0x22
            && request[1] == 0xF1 && request[2] == 0x81)
        {
            if (!AppPresent && BootVersion is not null && !_refuseVersion)
            {
                // the boot block answers with its own version
                byte[] text = System.Text.Encoding.ASCII.GetBytes(BootVersion);
                byte[] body = new byte[3 + 16];
                body[0] = 0x62; body[1] = 0xF1; body[2] = 0x81;
                Array.Copy(text, 0, body, 3, Math.Min(text.Length, 16));
                SendBody(body);
            }
            else if (_refuseVersion || !AppPresent)
                SendSingle(new byte[] { 0x7F, 0x22, 0x31 });
            else
                SendVersion();
        }
        else if (request.Length >= 3 && request[0] == 0x22 && !AppPresent && BootVersion is not null)
        {
            SendSingle(new byte[] { 0x7F, 0x22, 0x31 });        // the boot block has no other identifiers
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
        else if (request.Length == 2 && request[0] == 0x11 && request[1] == 0x01 && _session == 2)
        {
            // The boot block's kernel: 51 01, then a reset. The app comes
            // back only if the boot-mode word says so (a verified image).
            ResetRequests++;
            SendSingle(new byte[] { 0x51, 0x01 });
            _bus.EcuRate = 500_000;                             // the restarted ECM is back at its own rate
            _session = 1;
            FastKernel = false;
            _fastArmed = false;
            _downloading = false;
            Unlocked = false;
            _writeGrant = false;
        }
        else if (request.Length >= 2 && request[0] == 0x10)
        {
            HandleSessionControl(request);
        }
        else if (request.Length >= 2 && request[0] == 0x27)
        {
            HandleSecurityAccess(request);
        }
        else if (request.Length >= 7 && request[0] == 0x23)
        {
            HandleReadByAddress(request);
        }
        else if (request[0] == 0x85 || request[0] == 0x28)
        {
            HandleQuietingService(request);
        }
        else if (_session == 2 && (request[0] == 0x31 || request[0] == 0x2E
             || request[0] == 0x34 || request[0] == 0x36 || request[0] == 0x37))
        {
            HandleWriteService(request);
        }
        else
        {
            SendSingle(new byte[] { 0x7F, request[0], 0x11 });
        }
    }

    /// <summary>
    /// 85 (DTC setting) and 28 (communication control), the two requests
    /// HDS sends reply-suppressed between the security handshake and 10 02.
    /// As in the A960 boot block's dispatcher, both are refused with NRC 11
    /// once the programming session is open.
    /// </summary>
    private void HandleQuietingService(byte[] request)
    {
        byte sid = request[0];
        if (_session == 2)
        {
            SendSingle(new byte[] { 0x7F, sid, 0x11 });
            return;
        }
        bool quiet = request.Length >= 2 && (request[1] & 0x80) != 0;
        byte sub = request.Length >= 2 ? (byte)(request[1] & 0x7F) : (byte)0xFF;
        if (sid == 0x85 && request.Length == 2 && (sub == 1 || sub == 2))
        {
            DtcSettingOff = sub == 2;
            if (!quiet) SendSingle(new byte[] { 0xC5, sub });
        }
        else if (sid == 0x28 && request.Length == 3 && sub <= 3)
        {
            CommsDisabled = sub == 3;
            CommsType = request[2];
            if (!quiet) SendSingle(new byte[] { 0x68, sub });
        }
        else
        {
            SendSingle(new byte[] { 0x7F, sid, 0x13 });
        }
    }

    /// <summary>
    /// Session control. The programming session (10 02) sits behind the
    /// reflash-level grant. Every accepted session change re-locks security
    /// -- that is the NRC 33 the bench taught us about when a dump re-entered
    /// 10 03 after unlocking -- so the grant is checked first and cleared
    /// after. The grant itself survives from 10 03 (where 27 01 ran) into
    /// the acceptance of 10 02, which is the order Honda's own tool relies on.
    /// </summary>
    private void HandleSessionControl(byte[] request)
    {
        bool quiet = (request[1] & 0x80) != 0;                 // 10 83: positive reply suppressed
        byte session = (byte)(request[1] & 0x7F);
        if (session == 0x02 && !_writeGrant && !Unlocked)
        {
            SendSingle(new byte[] { 0x7F, 0x10, 0x33 });        // security access denied
            return;
        }
        if (session >= 0x01 && session <= 0x03)
        {
            _session = session;
            _seedSent = false;
            _seed01Sent = false;
            Unlocked = false;                                   // a session change re-locks the 41 grant
            if (session != 0x02)
                _writeGrant = false;                            // into programming, the grant carries over
            if (!quiet)
                SendSingle(new byte[] { 0x50, session, 0x00, 0x32, 0x01, 0xF4 });
        }
        else
        {
            SendSingle(new byte[] { 0x7F, 0x10, 0x12 });
        }
    }

    /// <summary>
    /// 27 41/42 the way the ROM dispatcher runs it: the seed response names
    /// the algorithm, the key request must repeat it, a wrong key clears the
    /// seed (a fresh 27 41 is needed before trying again). 27 01/02 is the
    /// 16-bit reflash pair, with the file's constants; the 42 arm of the
    /// master level sets the 01 grant too -- in the ROM it sets every
    /// level's grant byte, which is what makes read-by-address and the
    /// programming session reachable with one handshake.
    /// </summary>
    private void HandleSecurityAccess(byte[] request)
    {
        if (!AppPresent && BootVersion is not null && (request[1] == 0x41 || request[1] == 0x42))
        {
            // the boot block has no 41 level: NRC 12 in the extended session,
            // NRC 7F (not supported in this session) outside it
            SendSingle(new byte[] { 0x7F, 0x27, (byte)(_session == 3 ? 0x12 : 0x7F) });
            return;
        }
        if (request[1] == 0x41 && request.Length == 2)
        {
            // Already granted: a real ECM answers 27 41 with a zero seed and
            // algorithm 0 (observed on the bench), not a fresh seed to re-key.
            if (Unlocked)
            {
                SendSingle(new byte[] { 0x67, 0x41, 0, 0, 0, 0, 0 });
                return;
            }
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
            if (request[6] != RkSecurity.Alg41 || key != RkSecurity.Key41(Seed41) + Key41Adder)
            {
                _seedSent = false;
                SendSingle(new byte[] { 0x7F, 0x27, 0x35 });    // invalid key
            }
            else
            {
                Unlocked = true;
                _writeGrant = true;                             // the master arm opens every level
                SendSingle(new byte[] { 0x67, 0x42 });
            }
        }
        else if ((request[1] == 0x03 || request[1] == 0x05) && request.Length == 2 && AppPresent)
        {
            // the two other 16-bit levels: seed, plus the algorithm byte on 05
            _seedLevel = request[1];
            SendSingle(new byte[] { 0x67, request[1], (byte)(SeedOther >> 8), (byte)SeedOther,
                (byte)(request[1] == 0x05 ? 0x0B : 0x00) });
        }
        else if (request[1] == 0x06 && request.Length == 4 && AppPresent)
        {
            SendSingle(new byte[] { 0x7F, 0x27, 0x13 });        // 05's key must carry the algorithm byte
        }
        else if (((request[1] == 0x04 && request.Length == 4) || (request[1] == 0x06 && request.Length == 5))
                 && AppPresent)
        {
            if (request[1] == 0x06 && request[4] != 0x0B)
            {
                SendSingle(new byte[] { 0x7F, 0x27, 0x35 });
                return;
            }
            if (_seedLevel != request[1] - 1)
            {
                SendSingle(new byte[] { 0x7F, 0x27, 0x24 });    // request sequence error
                return;
            }
            _seedLevel = 0;
            ushort key = (ushort)((request[2] << 8) | request[3]);
            ushort want = request[1] == 0x04 ? RkSecurity.Key03(SeedOther) : RkSecurity.Key05(SeedOther);
            if (request[1] == 0x04 && Level03Changed)
                want ^= 0x5A5A;
            SendSingle(key == want ? new byte[] { 0x67, request[1] } : new byte[] { 0x7F, 0x27, 0x35 });
        }
        else if (request[1] == 0x01 && request.Length == 2)
        {
            if (DelayNotExpired > 0)
            {
                DelayNotExpired--;
                SendSingle(new byte[] { 0x7F, 0x27, 0x37 });    // required time delay not expired
                return;
            }
            _seed01Sent = true;
            if (Seed01 == 0)
            {
                _writeGrant = true;                             // zero seed = already granted
                SendSingle(new byte[] { 0x67, 0x01, 0, 0 });
                return;
            }
            SendSingle(new byte[] { 0x67, 0x01, (byte)(Seed01 >> 8), (byte)Seed01 });
        }
        else if (request[1] == 0x02 && request.Length == 4)
        {
            if (!_seed01Sent)
            {
                SendSingle(new byte[] { 0x7F, 0x27, 0x24 });    // request sequence error
                return;
            }
            ushort key = (ushort)((request[2] << 8) | request[3]);
            if (Seed01 != 0 && key != RkSecurity.Key01(Seed01, Keys01.K0, Keys01.K1, Keys01.K2))
            {
                _seed01Sent = false;
                SendSingle(new byte[] { 0x7F, 0x27, 0x35 });    // invalid key
            }
            else
            {
                _writeGrant = true;
                SendSingle(new byte[] { 0x67, 0x02 });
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
        if (FastAnnex && request.Length == 7 && request[1] == 0x42)
        {
            // 23 42: the app retimes its CAN controller and answers at the new rate
            _bus.EcuRate = RateOf(request[2], request[3], request[5]);
            SendSingle(new byte[] { 0x63, 0x42 });
            return;
        }
        if (FastAnnex && request.Length == 7
            && (request[1] == 0x23 || request[1] == 0x2C || request[1] == 0x5A))
        {
            HandleFastAnnex(request);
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

    private byte FlashByte(uint a) =>
        App is not null && a >= RkRomChecksum.Base ? App[a - RkRomChecksum.Base] : Memory(a);

    /// <summary>
    /// The annex's three requests inside service 23 (the security gate has
    /// already been checked): 23 wide read, 2C packed read, 5A trigger.
    /// </summary>
    private void HandleFastAnnex(byte[] request)
    {
        uint addr = ((uint)request[2] << 16) | ((uint)request[3] << 8) | request[4];
        int n = (request[5] << 8) | request[6];
        if (request[1] == 0x5A)
        {
            if (request[2] != 0xA5)
                SendSingle(new byte[] { 0x7F, 0x23, 0x31 });
            else if (EngineRpm != 0)
                SendSingle(new byte[] { 0x7F, 0x23, 0x22 });    // conditions not correct
            else
            {
                // No reply from the app: it resets, the launcher starts the
                // boot block's kernel, and the kernel announces its session.
                _session = 2;
                Unlocked = false;
                FastKernel = true;
                _fastArmed = false;
                _fastRangeDone = false;
                _downloading = false;
                SendSingle(new byte[] { 0x50, 0x02 });
            }
            return;
        }
        if (request[1] == 0x23)
        {
            if (n < 1 || n > 0x800 || addr + (uint)n > RkRead.FlashEnd)
            {
                SendSingle(new byte[] { 0x7F, 0x23, 0x31 });
                return;
            }
            byte[] body = new byte[1 + n];
            body[0] = 0x63;
            for (int i = 0; i < n; i++)
                body[1 + i] = FlashByte(addr + (uint)i);
            SendBody(body);
            return;
        }
        if (n < 1 || addr >= RkRead.FlashEnd)
        {
            SendSingle(new byte[] { 0x7F, 0x23, 0x31 });
            return;
        }
        int span = (int)Math.Min((uint)n, RkRead.FlashEnd - addr);
        byte[] src = new byte[span];
        for (int i = 0; i < span; i++)
            src[i] = FlashByte(addr + (uint)i);
        var (stream, used) = RkPack.Encode(src, 0x802 - 3);
        byte[] reply = new byte[3 + stream.Length];
        reply[0] = 0x63;
        reply[1] = (byte)(used >> 8);
        reply[2] = (byte)used;
        stream.CopyTo(reply, 3);
        SendBody(reply);
    }

    /// <summary>
    /// The kernel as the annex extends it. Returns false for requests the
    /// extension leaves to the stock handlers.
    /// </summary>
    private bool HandleFastKernel(byte[] request)
    {
        byte sid = request[0];
        bool erase = sid == 0x31 && request.Length >= 4 && request[1] == 0x01
            && request[2] == 0xFF && request[3] == 0x00;
        if (erase && !_fastArmed)
        {
            if (FastHookBroken)
                return false;                                   // stock kernel: a real full erase
            if (request.Length != 4)
            {
                SendSingle(new byte[] { 0x7F, 0x31, 0x13 });    // the stock handler wants 4 bytes
                return true;
            }
            _fastArmed = true;                                  // the hook ran in place of SetLock
            AppPresent = false;                                 // erase entry clears the "start the app" word
            SendSingle(new byte[] { 0x7F, 0x31, 0x78 });
            SendSingle(new byte[] { 0x7F, 0x31, 0x72 });
            return true;
        }
        if (!_fastArmed)
            return false;

        if (sid == 0x31 && request.Length == 8 && request[1] == 0x01
            && request[2] == 0xFF && request[3] == 0x02)
        {
            // the kernel extension's rate switch: answered at the new rate
            _bus.EcuRate = RateOf(request[4], request[5], request[7]);
            SendSingle(new byte[] { 0x71, 0x01, 0xFF, 0x02 });
            return true;
        }

        if (erase)
        {
            uint lo = RkRomChecksum.Base, hi = RkRead.FlashEnd;
            if (request.Length == 10)
            {
                lo = ((uint)request[4] << 16) | ((uint)request[5] << 8) | request[6];
                hi = ((uint)request[7] << 16) | ((uint)request[8] << 8) | request[9];
            }
            else if (request.Length != 4)
            {
                SendSingle(new byte[] { 0x7F, 0x31, 0x13 });
                return true;
            }
            bool starts = Array.Exists(RkFastWrite.Blocks, b => b.Start == lo);
            bool ends = hi == RkRead.FlashEnd || Array.Exists(RkFastWrite.Blocks, b => b.Start == hi);
            if (lo < RkRomChecksum.Base || hi > RkRead.FlashEnd || lo >= hi || !starts || !ends)
            {
                SendSingle(new byte[] { 0x7F, 0x31, 0x31 });
                return true;
            }
            SendSingle(new byte[] { 0x7F, 0x31, 0x78 });
            Array.Fill(App, (byte)0xFF, (int)(lo - RkRomChecksum.Base), (int)(hi - lo));
            ErasedRanges.Add((lo, hi));
            AppPresent = false;                                 // boot-mode word 0 from here
            _downloading = false;
            _fastRangeDone = false;
            SendSingle(new byte[] { 0x71, 0x01, 0xFF, 0x00 });
            return true;
        }
        if (sid == 0x2E && request.Length == 6 && request[1] == 0xF1 && request[2] == 0x01)
        {
            _fwKeys = request[3..6];
            SendSingle(new byte[] { 0x6E, 0xF1, 0x01 });
            return true;
        }
        if (sid == 0x34 && request.Length == 11)
        {
            uint addr = Be.U32(request, 3), size = Be.U32(request, 7);
            if ((request[1] != 0x00 && request[1] != 0x10 && !(request[1] == 0x11 && FastHistory))
                || request[2] != 0x44
                || addr < RkRomChecksum.Base || (addr & 0x7FF) != 0 || (size & 0x7FF) != 0 || size == 0
                || (ulong)addr + size > RkRead.FlashEnd)
            {
                SendSingle(new byte[] { 0x7F, 0x34, 0x31 });
                return true;
            }
            if (AppPresent || _fwKeys is null || (_downloading && !_fastRangeDone))
            {
                SendSingle(new byte[] { 0x7F, 0x34, 0x22 });
                return true;
            }
            _fastPacked = request[1] != 0x00;
            _fastHistory = request[1] == 0x11;
            _fastAddr = addr;
            _fastLeft = size;
            _fastRangeDone = false;
            _downloading = true;
            _nextBlock = 1;
            SendSingle(new byte[] { 0x74, 0x20, 0x08, 0x02 });
            return true;
        }
        if (sid == 0x36 && request.Length >= 2)
        {
            if (!_downloading || _fastRangeDone)
            {
                SendSingle(new byte[] { 0x7F, 0x36, 0x24 });
                return true;
            }
            int len = request.Length;
            if (len > 0x802 || (_fastPacked ? len < 3 : len != 0x802))
            {
                SendSingle(new byte[] { 0x7F, 0x36, 0x13 });
                return true;
            }
            if (request[1] != _nextBlock)
            {
                SendSingle(new byte[] { 0x7F, 0x36, 0x73 });
                return true;
            }
            byte[] page = new byte[RkFastWrite.Page];
            Array.Fill(page, (byte)0xFF);
            byte[] body = request[2..];
            FastPayloadBytes += body.Length;
            if (!_fastPacked)
                Scramble.Translate(body, FlashImage.DecodeTable).CopyTo(page, 0);
            else if (body.Length == RkFastWrite.Page)
                body.CopyTo(page, 0);
            else if (_fastHistory)
                page = RkPack.DecodeWithHistory(body, App, (int)(_fastAddr - RkRomChecksum.Base));
            else
            {
                // The kernel's decoder pads what a damaged stream leaves open.
                try
                {
                    byte[] plain = RkPack.Decode(body);
                    Array.Copy(plain, page, Math.Min(plain.Length, page.Length));
                }
                catch (RkFlasherException)
                {
                }
            }
            int at = (int)(_fastAddr - RkRomChecksum.Base);
            for (int i = 0; i < page.Length; i++)
                App[at + i] &= page[i];                         // programming only clears bits
            _fastAddr += RkFastWrite.Page;
            _fastLeft -= RkFastWrite.Page;
            _nextBlock = (byte)(_nextBlock + 1);
            if (_fastLeft == 0)
                _fastRangeDone = true;
            SendSingle(new byte[] { 0x7F, 0x36, 0x78 });
            SendSingle(new byte[] { 0x76, request[1] });
            return true;
        }
        if (sid == 0x37 && request.Length == 1)
        {
            if (!_downloading || !_fastRangeDone)
            {
                SendSingle(new byte[] { 0x7F, 0x37, 0x24 });
                return true;
            }
            _downloading = false;
            SendSingle(new byte[] { 0x77 });
            return true;
        }
        if (sid == 0x31 && request.Length == 4 && request[1] == 0x01
            && request[2] == 0xFF && request[3] == 0x01)
        {
            if (_downloading || !_fastRangeDone || !RkRomChecksum.IsValid(App))
            {
                SendSingle(new byte[] { 0x7F, 0x31, 0x72 });
                return true;
            }
            FlashedMemory = (byte[])App.Clone();
            AppPresent = true;                                  // boot-mode word back to "start the app"
            if (FlashImage is not null)
                Version = FlashImage.Versions[FlashImage.Versions.Count - 1];
            // The kernel stays up after its verify for as long as it is being
            // talked to (seen on the bench): 11 01 or a power cycle ends it.
            SendSingle(new byte[] { 0x71, 0x01, 0xFF, 0x01 });
            return true;
        }
        return false;
    }

    /// <summary>
    /// The programming-session services. Modelled on the write half of the
    /// protocol: the erase answers pending a few times then wipes the app
    /// (its version DID stops answering), the scramble keys from 2E F1 01
    /// arm the transfer, 34 checks region and state and names the block
    /// size, 36 checks the block counter (and can be made to fail at a
    /// chosen block), and the final verify decodes the received bytes with
    /// the handed keys and runs the word checksum -- only a clean decode
    /// makes the app "come back", now reporting the file's target version.
    /// </summary>
    private void HandleWriteService(byte[] request)
    {
        byte sid = request[0];
        if (FastKernel && HandleFastKernel(request))
            return;

        if (sid == 0x31 && request.Length >= 4 && request[1] == 0x01
            && request[2] == 0xFF && request[3] == 0x00)        // erase
        {
            for (int i = 0; i < PendingOnErase; i++)
                SendSingle(new byte[] { 0x7F, 0x31, 0x78 });    // pending
            AppPresent = false;
            FlashedMemory = null;
            _raw.Clear();
            _fwKeys = null;
            _downloading = false;
            SendSingle(new byte[] { 0x71, 0x01, 0xFF, 0x00 });
        }
        else if (sid == 0x2E && request.Length >= 3
            && request[1] == 0xF1 && request[2] == 0x00)        // HDS bookkeeping write
        {
            if (RefuseF100)
                SendSingle(new byte[] { 0x7F, 0x2E, 0x31 });    // request out of range
            else if (request.Length != 5)
                SendSingle(new byte[] { 0x7F, 0x2E, 0x13 });    // the boot block wants exactly 5 bytes
            else
            {
                F100Value = request[3] == 0x01 ? request[4] : (byte)0xFF;
                F100BeforeErase = AppPresent || FlashedMemory is null;
                SendSingle(new byte[] { 0x6E, 0xF1, 0x00 });
            }
        }
        else if (sid == 0x2E && request.Length == 6
            && request[1] == 0xF1 && request[2] == 0x01)        // scramble keys
        {
            if (AppPresent)
            {
                SendSingle(new byte[] { 0x7F, 0x2E, 0x22 });    // not erased: conditions not correct
                return;
            }
            _fwKeys = request[3..6];
            SendSingle(new byte[] { 0x6E, 0xF1, 0x01 });
        }
        else if (sid == 0x34 && request.Length == 11)           // request download
        {
            if (FlashImage is null)
            {
                SendSingle(new byte[] { 0x7F, 0x34, 0x31 });    // request out of range
                return;
            }
            if (AppPresent || _fwKeys is null)
            {
                SendSingle(new byte[] { 0x7F, 0x34, 0x22 });    // conditions not correct
                return;
            }
            if (request[1] != 0x00 || request[2] != 0x44
                || Be.U32(request, 3) != FlashImage.Start
                || Be.U32(request, 7) != FlashImage.Size)
            {
                SendSingle(new byte[] { 0x7F, 0x34, 0x31 });    // request out of range
                return;
            }
            _downloading = true;
            _nextBlock = 1;
            _blockCount = 0;
            _raw.Clear();
            SendSingle(new byte[] { 0x74, 0x20, (byte)(MaxBlock >> 8), (byte)MaxBlock });
        }
        else if (sid == 0x36 && request.Length >= 2)            // transfer data
        {
            if (!_downloading)
            {
                SendSingle(new byte[] { 0x7F, 0x36, 0x24 });    // request sequence error
                return;
            }
            if (request.Length > MaxBlock)
            {
                SendSingle(new byte[] { 0x7F, 0x36, 0x13 });    // wrong message length
                return;
            }
            if (request[1] != _nextBlock)
            {
                SendSingle(new byte[] { 0x7F, 0x36, 0x73 });    // wrong block sequence counter
                return;
            }
            _blockCount++;
            if (FailAtBlock == _blockCount)
            {
                SendSingle(new byte[] { 0x7F, 0x36, 0x72 });    // general programming failure
                return;
            }
            _raw.AddRange(request[2..]);
            _nextBlock = (byte)(_nextBlock + 1);
            SendSingle(new byte[] { 0x76, request[1] });
        }
        else if (sid == 0x37 && request.Length == 1)            // transfer exit
        {
            if (!_downloading)
            {
                SendSingle(new byte[] { 0x7F, 0x37, 0x24 });
                return;
            }
            _downloading = false;
            _exitAt = Environment.TickCount64;
            SendSingle(new byte[] { 0x77 });
        }
        else if (sid == 0x31 && request.Length >= 4 && request[1] == 0x01
            && request[2] == 0xFF && request[3] == 0x01)        // verify
        {
            if (_exitAt is long exitAt)
                VerifyGapMs = Environment.TickCount64 - exitAt;
            if (_downloading || FlashImage is null || _fwKeys is null
                || _raw.Count != FlashImage.Size)
            {
                SendSingle(new byte[] { 0x7F, 0x31, 0x72 });    // general programming failure
                return;
            }
            bool keysOk = _fwKeys[0] == FlashImage.FirmwareKeys[0]
                && _fwKeys[1] == FlashImage.FirmwareKeys[1]
                && _fwKeys[2] == FlashImage.FirmwareKeys[2];
            byte[] plain = keysOk ? Scramble.Translate(_raw.ToArray(), FlashImage.DecodeTable) : null;
            if (plain is null || !RkRomChecksum.IsValid(plain))
            {
                SendSingle(new byte[] { 0x7F, 0x31, 0x72 });
                return;
            }
            FlashedMemory = plain;
            AppPresent = true;
            Version = FlashImage.Versions[FlashImage.Versions.Count - 1];
            SendSingle(new byte[] { 0x71, 0x01, 0xFF, 0x01 });
        }
        else
        {
            SendSingle(new byte[] { 0x7F, sid, 0x11 });
        }
    }

    private void SendVersion()
    {
        byte[] body = new byte[3 + 16];
        body[0] = 0x62; body[1] = 0xF1; body[2] = 0x81;
        byte[] ascii = System.Text.Encoding.ASCII.GetBytes(Version);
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

    /// <summary>Test hook: silently drop the next N tester frames (dropped-frame simulation).</summary>
    public void DropNextRequests(int n) => _dropTester = n;

    public void Dispose()
    {
        _stop = true;
        _thread.Join(500);
    }
}
