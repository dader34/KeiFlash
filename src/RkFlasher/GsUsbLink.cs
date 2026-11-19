using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace RkFlasher;

/// <summary>
/// A CANable / candleLight adapter running gs_usb firmware, driven over USB
/// through libusb. Such an adapter has no serial port at all (macOS creates
/// no /dev/cu.* for it), which is why the slcan path cannot see it.
///
/// Protocol (the Linux gs_usb driver's): vendor control requests on
/// interface 0 to set host byte order, bit timing and mode; then 20-byte
/// frames on bulk endpoints 0x02 (out) and 0x81 (in). Frames the adapter
/// echoes back after sending carry our echo id; frames from the bus carry
/// 0xFFFFFFFF.
///
/// Sending is paced by those echoes, as the Linux driver does it: at most
/// MaxInFlight frames are handed to the adapter before it has confirmed one
/// of them as sent. Without that a segmented request (a 2 kB transfer-data
/// block is 293 frames) is written to USB far faster than a 500 kbit/s bus
/// carries it, the adapter's small queue overflows, and frames are dropped
/// silently -- the ECM never sees a complete message and never answers.
///
/// Needs libusb, which ships next to the app (native/osx-arm64).
/// </summary>
public sealed class GsUsbLink : ICanLink, IBitrateLink, ILinkHealth
{
    /// <summary>VID:PID pairs that run gs_usb firmware.</summary>
    public static readonly (ushort Vid, ushort Pid)[] KnownDevices =
    {
        (0x1D50, 0x606F),   // candleLight / CANable (OpenMoko id)
        (0x1209, 0x2323),   // candleLight (pid.codes)
        (0x1CD2, 0x606F),   // CES CANext FD
        (0x16D0, 0x10B8),   // ABE CANdebugger FD
    };

    const byte ReqHostFormat = 0, ReqBitTiming = 1, ReqMode = 2, ReqBtConst = 4;
    const byte TypeOut = 0x41, TypeIn = 0xC1;           // vendor | interface, out / in
    const byte EpOut = 0x02, EpIn = 0x81;
    const uint ModeReset = 0, ModeStart = 1;
    const uint EffFlag = 0x80000000, RtrFlag = 0x40000000, ErrFlag = 0x20000000;
    internal const int FrameSize = 20;                 // echo_id, can_id, dlc, channel, flags, reserved, data[8]
    internal const uint RxEchoId = 0xFFFFFFFF;

    /// <summary>Frames the adapter may hold unsent at once (the Linux driver's GS_MAX_TX_URBS).</summary>
    internal const int MaxInFlight = 10;

    /// <summary>How long a frame may wait for the adapter to confirm earlier ones.</summary>
    const int TxConfirmMs = 1000;

    IntPtr _ctx, _handle;
    Thread _reader;
    volatile bool _closing;
    readonly Queue<CanFrame> _rx = new();
    readonly AutoResetEvent _signal = new(false);
    readonly object _rxLock = new();
    readonly Action<string> _trace;
    uint _echo;
    readonly TxWindow _tx = new(MaxInFlight);
    long _busErrors, _overflows;

    public long BusErrors => Interlocked.Read(ref _busErrors);
    public long AdapterOverflows => Interlocked.Read(ref _overflows);
    public Action<string> HealthTrace { get; set; }

    /// <summary>
    /// Counts and reports what a host frame says went wrong: the overflow
    /// flag (the adapter dropped received frames before this one) and error
    /// frames (the bus itself: bit, stuff, form, ACK errors; error-passive,
    /// bus-off).
    /// </summary>
    void NoteHealth(ReadOnlySpan<byte> f)
    {
        if (f.Length < FrameSize) return;
        if ((f[10] & 1) != 0)
        {
            Interlocked.Increment(ref _overflows);
            HealthTrace?.Invoke("gs_usb ! adapter receive queue overflowed: frames were dropped before this one");
        }
        uint canId = BitConverter.ToUInt32(f[4..8]);
        if (BitConverter.ToUInt32(f[..4]) == RxEchoId && (canId & ErrFlag) != 0)
        {
            Interlocked.Increment(ref _busErrors);
            HealthTrace?.Invoke(string.Format("gs_usb ! bus error frame: class {0:X3}, data {1}",
                canId & 0x7FF, BitConverter.ToString(f.Slice(12, 8).ToArray())));
        }
    }

    public string Description { get; private set; } = "gs_usb";
    public bool IsOpen => _handle != IntPtr.Zero;

    public GsUsbLink(Action<string> trace = null)
    {
        _trace = trace;
    }

    /// <summary>Opens the first gs_usb device found (or the given VID:PID) at the CAN bitrate.</summary>
    public void Open(int bitrate = 500_000, (ushort Vid, ushort Pid)? device = null)
    {
        Check(Native.libusb_init(out _ctx), "libusb init");
        foreach (var (vid, pid) in device is { } d ? new[] { d } : KnownDevices)
        {
            _handle = Native.libusb_open_device_with_vid_pid(_ctx, vid, pid);
            if (_handle != IntPtr.Zero)
            {
                Description = $"gs_usb {vid:X4}:{pid:X4}";
                break;
            }
        }
        if (_handle == IntPtr.Zero)
        {
            Dispose();
            throw new RkFlasherException("no gs_usb adapter found (or another program has it open)");
        }

        int rc = Native.libusb_claim_interface(_handle, 0);
        if (rc != 0)
        {
            Dispose();
            throw new RkFlasherException($"cannot claim the adapter (libusb {rc}): close any other program using it, e.g. a python-can session");
        }

        // Host byte order: the device answers in little-endian once it has seen 0x0000BEEF.
        Control(ReqHostFormat, 1, BitConverter.GetBytes(0x0000BEEFu));

        var bt = new byte[40];
        ControlIn(ReqBtConst, 0, bt);
        var c = BtConst.Parse(bt);
        _btConst = c;
        Bitrate = bitrate;
        var t = BitTiming.For(bitrate, c);
        _trace?.Invoke($"gs_usb > clock {c.FclkCan} Hz, {bitrate} bit/s: brp {t.Brp}, tseg1 {t.PropSeg + t.PhaseSeg1}, tseg2 {t.PhaseSeg2}, sjw {t.Sjw}");

        Control(ReqMode, 0, Mode(ModeReset));
        Control(ReqBitTiming, 0, t.ToBytes());
        Control(ReqMode, 0, Mode(ModeStart));
        _tx.Reset();                                    // the reset dropped anything still queued

        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "gs_usb-rx" };
        _reader.Start();
    }

    BtConst _btConst;

    /// <summary>The bit rate the adapter is running at.</summary>
    public int Bitrate { get; private set; } = 500_000;

    /// <summary>
    /// Retimes the open adapter. Frames already handed over are given a
    /// moment to reach the bus first (their echoes come back); then the
    /// channel is reset, retimed and started again.
    /// </summary>
    public void SetBitrate(int bitrate)
    {
        if (!IsOpen) throw new RkFlasherException("gs_usb link is not open");
        if (bitrate == Bitrate) return;
        var t = BitTiming.For(bitrate, _btConst);
        long deadline = Environment.TickCount64 + 300;
        while (_tx.InFlight > 0 && Environment.TickCount64 < deadline)
            Thread.Sleep(1);
        Control(ReqMode, 0, Mode(ModeReset));
        Control(ReqBitTiming, 0, t.ToBytes());
        Control(ReqMode, 0, Mode(ModeStart));
        _tx.Reset();
        Bitrate = bitrate;
        _trace?.Invoke($"gs_usb > {bitrate} bit/s: brp {t.Brp}, tseg1 {t.PropSeg + t.PhaseSeg1}, tseg2 {t.PhaseSeg2}, sjw {t.Sjw}");
    }

    static byte[] Mode(uint mode)
    {
        var b = new byte[8];
        BitConverter.GetBytes(mode).CopyTo(b, 0);       // flags = 0: normal mode
        return b;
    }

    void Control(byte request, ushort value, byte[] data)
    {
        int n = Native.libusb_control_transfer(_handle, TypeOut, request, value, 0, data, (ushort)data.Length, 1000);
        if (n < 0) throw new RkFlasherException($"gs_usb request {request} failed (libusb {n})");
    }

    void ControlIn(byte request, ushort value, byte[] data)
    {
        int n = Native.libusb_control_transfer(_handle, TypeIn, request, value, 0, data, (ushort)data.Length, 1000);
        if (n < 0) throw new RkFlasherException($"gs_usb request {request} failed (libusb {n})");
    }

    public void Send(uint id, ReadOnlySpan<byte> data)
    {
        if (!IsOpen) throw new RkFlasherException("gs_usb link is not open");
        if (data.Length > 8) throw new RkFlasherException("CAN frame longer than 8 bytes");
        if (!_tx.Acquire(TxConfirmMs))
            throw new RkFlasherException(
                "gs_usb: the adapter has not confirmed the last frames as sent -- nothing on the bus is acknowledging them (ECM powered? wiring, termination?)");
        var f = Encode(_echo++ & 0x3F, id, data);
        int rc = Native.libusb_bulk_transfer(_handle, EpOut, f, f.Length, out int sent, 1000);
        if (rc != 0 || sent != f.Length)
        {
            _tx.Release();
            throw new RkFlasherException($"gs_usb send failed (libusb {rc})");
        }
    }

    public CanFrame? Receive(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            lock (_rxLock)
            {
                if (_rx.Count > 0) return _rx.Dequeue();
            }
            long left = deadline - Environment.TickCount64;
            if (left <= 0 || _closing) return null;
            _signal.WaitOne((int)Math.Min(left, 250));
        }
    }

    void ReadLoop()
    {
        var buf = new byte[64];
        while (!_closing)
        {
            int rc = Native.libusb_bulk_transfer(_handle, EpIn, buf, buf.Length, out int n, 100);
            if (rc == Native.LIBUSB_ERROR_TIMEOUT) continue;
            if (rc != 0) { if (!_closing) _trace?.Invoke($"gs_usb < read stopped (libusb {rc})"); break; }
            NoteHealth(buf.AsSpan(0, n));
            if (IsEcho(buf.AsSpan(0, n)))
            {
                _tx.Release();                          // one of ours is on the bus
                continue;
            }
            if (Decode(buf.AsSpan(0, n)) is { } f)
            {
                lock (_rxLock) _rx.Enqueue(f);
                _signal.Set();
            }
        }
    }

    /// <summary>A host frame for sending: extended id, classic CAN, channel 0.</summary>
    internal static byte[] Encode(uint echoId, uint id, ReadOnlySpan<byte> data)
    {
        var f = new byte[FrameSize];
        BitConverter.GetBytes(echoId).CopyTo(f, 0);
        BitConverter.GetBytes((id & 0x1FFFFFFF) | EffFlag).CopyTo(f, 4);
        f[8] = (byte)data.Length;
        data.CopyTo(f.AsSpan(12));
        return f;
    }

    /// <summary>The adapter confirming that one of our frames went out on the bus.</summary>
    internal static bool IsEcho(ReadOnlySpan<byte> f) =>
        f.Length >= FrameSize && BitConverter.ToUInt32(f[..4]) != RxEchoId;

    /// <summary>
    /// Counts frames handed to the adapter and not yet confirmed. Acquire
    /// blocks while the window is full; Release (one per echo) never lets
    /// the count go below zero, so a stray echo cannot widen the window.
    /// </summary>
    internal sealed class TxWindow
    {
        readonly int _size;
        readonly object _lock = new();
        int _inFlight;

        public TxWindow(int size) { _size = size; }

        public int InFlight { get { lock (_lock) return _inFlight; } }

        public bool Acquire(int timeoutMs)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            lock (_lock)
            {
                while (_inFlight >= _size)
                {
                    long left = deadline - Environment.TickCount64;
                    if (left <= 0 || !Monitor.Wait(_lock, (int)left))
                        if (_inFlight >= _size) return false;
                }
                _inFlight++;
                return true;
            }
        }

        public void Release()
        {
            lock (_lock)
            {
                if (_inFlight > 0) _inFlight--;
                Monitor.Pulse(_lock);
            }
        }

        public void Reset()
        {
            lock (_lock) { _inFlight = 0; Monitor.PulseAll(_lock); }
        }
    }

    /// <summary>Bus frames only (not our own echoes), extended data frames only.</summary>
    internal static CanFrame? Decode(ReadOnlySpan<byte> f)
    {
        if (f.Length < FrameSize) return null;
        uint echo = BitConverter.ToUInt32(f[..4]);
        if (echo != RxEchoId) return null;              // the adapter confirming one of ours
        uint canId = BitConverter.ToUInt32(f[4..8]);
        if ((canId & EffFlag) == 0 || (canId & (RtrFlag | ErrFlag)) != 0) return null;
        int dlc = Math.Min((int)f[8], 8);
        return new CanFrame(canId & 0x1FFFFFFF, f.Slice(12, dlc).ToArray());
    }

    /// <summary>Whether libusb can be loaded at all (first-run setup reports it).</summary>
    public static bool LibraryAvailable()
    {
        try
        {
            if (Native.libusb_init(out IntPtr ctx) != 0)
                return false;
            Native.libusb_exit(ctx);
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    /// <summary>gs_usb devices present right now, without opening them.</summary>
    public static IReadOnlyList<string> List()
    {
        var o = new List<string>();
        try
        {
            if (Native.libusb_init(out var ctx) != 0) return o;
            try
            {
                foreach (var (vid, pid) in KnownDevices)
                {
                    var h = Native.libusb_open_device_with_vid_pid(ctx, vid, pid);
                    if (h == IntPtr.Zero) continue;
                    Native.libusb_close(h);
                    o.Add($"gs_usb {vid:X4}:{pid:X4}");
                }
            }
            finally { Native.libusb_exit(ctx); }
        }
        catch (DllNotFoundException) { }
        return o;
    }

    public void Dispose()
    {
        _closing = true;
        if (_handle != IntPtr.Zero)
        {
            try { Control(ReqMode, 0, Mode(ModeReset)); } catch (Exception) { }
            _reader?.Join(500);
            Native.libusb_release_interface(_handle, 0);
            Native.libusb_close(_handle);
            _handle = IntPtr.Zero;
        }
        if (_ctx != IntPtr.Zero)
        {
            Native.libusb_exit(_ctx);
            _ctx = IntPtr.Zero;
        }
        _signal.Set();
    }

    static void Check(int rc, string what)
    {
        if (rc != 0) throw new RkFlasherException($"{what} failed (libusb {rc})");
    }

    // ------------------------------------------------------------------ timing
    internal readonly record struct BtConst(uint FclkCan, uint Tseg1Min, uint Tseg1Max, uint Tseg2Min,
        uint Tseg2Max, uint SjwMax, uint BrpMin, uint BrpMax, uint BrpInc)
    {
        public static BtConst Parse(byte[] b) => new(
            U(b, 4), U(b, 8), U(b, 12), U(b, 16), U(b, 20), U(b, 24), U(b, 28), U(b, 32), U(b, 36));

        static uint U(byte[] b, int i) => BitConverter.ToUInt32(b, i);
    }

    internal readonly record struct BitTiming(uint PropSeg, uint PhaseSeg1, uint PhaseSeg2, uint Sjw, uint Brp)
    {
        /// <summary>
        /// Exact bitrate with the sample point nearest 87.5 % (the CiA
        /// recommendation): pick time quanta per bit and a prescaler that
        /// divide the CAN clock exactly, within the device's limits.
        /// </summary>
        public static BitTiming For(int bitrate, BtConst c)
        {
            BitTiming? best = null;
            double bestErr = double.MaxValue;
            for (uint tq = 25; tq >= 8; tq--)
            {
                if (c.FclkCan % (uint)(bitrate * tq) != 0) continue;
                uint brp = c.FclkCan / (uint)(bitrate * tq);
                if (brp < c.BrpMin || brp > c.BrpMax || (c.BrpInc > 1 && brp % c.BrpInc != 0)) continue;
                uint tseg2 = Math.Max(c.Tseg2Min, (uint)Math.Round(tq * 0.125));
                uint tseg1 = tq - 1 - tseg2;
                if (tseg1 < c.Tseg1Min || tseg1 > c.Tseg1Max || tseg2 > c.Tseg2Max) continue;
                double err = Math.Abs((1.0 + tseg1) / tq - 0.875);
                if (err < bestErr)
                {
                    bestErr = err;
                    best = new BitTiming(1, tseg1 - 1, tseg2, Math.Min(1u, Math.Max(1u, c.SjwMax)), brp);
                }
            }
            return best ?? throw new RkFlasherException($"no exact bit timing for {bitrate} bit/s on a {c.FclkCan} Hz CAN clock");
        }

        public byte[] ToBytes()
        {
            var b = new byte[20];
            BitConverter.GetBytes(PropSeg).CopyTo(b, 0);
            BitConverter.GetBytes(PhaseSeg1).CopyTo(b, 4);
            BitConverter.GetBytes(PhaseSeg2).CopyTo(b, 8);
            BitConverter.GetBytes(Sjw).CopyTo(b, 12);
            BitConverter.GetBytes(Brp).CopyTo(b, 16);
            return b;
        }
    }

    // ------------------------------------------------------------------ libusb
    static class Native
    {
        public const int LIBUSB_ERROR_TIMEOUT = -7;
        const string Lib = "libusb-1.0";

        static Native()
        {
            // Homebrew's prefix is not on the default dyld search path.
            NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (name, asm, path) =>
            {
                if (name != Lib) return IntPtr.Zero;
                // the copy shipped next to the app first, then a system one
                foreach (var p in new[] { System.IO.Path.Combine(AppContext.BaseDirectory, "libusb-1.0.dylib"),
                                          "/opt/homebrew/lib/libusb-1.0.dylib", "/usr/local/lib/libusb-1.0.dylib",
                                          "libusb-1.0.so.0", "libusb-1.0.dll" })
                    if (NativeLibrary.TryLoad(p, out var h)) return h;
                return IntPtr.Zero;
            });
        }

        [DllImport(Lib)] public static extern int libusb_init(out IntPtr ctx);
        [DllImport(Lib)] public static extern void libusb_exit(IntPtr ctx);
        [DllImport(Lib)] public static extern IntPtr libusb_open_device_with_vid_pid(IntPtr ctx, ushort vid, ushort pid);
        [DllImport(Lib)] public static extern void libusb_close(IntPtr handle);
        [DllImport(Lib)] public static extern int libusb_claim_interface(IntPtr handle, int iface);
        [DllImport(Lib)] public static extern int libusb_release_interface(IntPtr handle, int iface);
        [DllImport(Lib)] public static extern int libusb_control_transfer(IntPtr handle, byte requestType, byte request,
            ushort value, ushort index, byte[] data, ushort length, uint timeout);
        [DllImport(Lib)] public static extern int libusb_bulk_transfer(IntPtr handle, byte endpoint, byte[] data,
            int length, out int transferred, uint timeout);
    }
}
