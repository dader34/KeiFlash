using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Threading;

namespace RkFlasher;

/// <summary>
/// A CANable (or any slcan-law firmware) on a serial port.
///
/// The adapter is opened at the firmware's serial rate and then told the
/// CAN rate: `S6` is 500 kbps, the speed of the TL's F-CAN. Everything is
/// ASCII line discipline -- `T` frames carry 29-bit identifiers. Frames
/// other than extended data frames are dropped on the floor; the slcan
/// dialects differ in what they emit for those and none of it is ours.
/// </summary>
public sealed class SlcanLink : ICanLink
{
    /// <summary>slcan serial default; the CAN rate is a separate S-command.</summary>
    public const int DefaultSerialBaud = 115200;

    /// <summary>The S-command for 500 kbps (S0=10k S1=20k S2=50k S3=100k S4=125k S5=250k S6=500k S7=800k S8=1M).</summary>
    public const string Can500k = "S6";

    private SerialPort _port;
    private Thread _reader;
    private volatile bool _closing;
    private readonly Queue<CanFrame> _rx = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly object _rxLock = new();
    private readonly Action<string> _trace;

    public SlcanLink(string portName, Action<string> trace = null, int serialBaud = DefaultSerialBaud)
    {
        _trace = trace;
        _port = new SerialPort(portName, serialBaud, Parity.None, 8, StopBits.One)
        {
            ReadTimeout = 250,
            WriteTimeout = 1000,
            DtrEnable = false,
            RtsEnable = false,
        };
    }

    public bool IsOpen => _port is { IsOpen: true };

    public void Open(string canRate = Can500k)
    {
        _port.Open();
        _port.DiscardInBuffer();
        Command(canRate);                                // CAN bitrate
        Command("O");                                    // channel on
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "slcan-rx" };
        _reader.Start();
    }

    private void Command(string s)
    {
        _trace?.Invoke("slcan > " + s);
        _port.Write(s + "\r");
        Thread.Sleep(30);                                // firmware needs a beat between commands
        try { _port.DiscardInBuffer(); } catch (IOException) { }
    }

    public void Send(uint id, ReadOnlySpan<byte> data)
    {
        if (!IsOpen)
            throw new RkFlasherException("slcan link is not open");
        if (data.Length > 8)
            throw new RkFlasherException("CAN frame longer than 8 bytes");
        StringBuilder sb = new(2 + 8 + 16);
        sb.Append('T').Append(id.ToString("X8")).Append(data.Length);
        foreach (byte b in data)
            sb.Append(b.ToString("X2"));
        sb.Append('\r');
        _port.Write(sb.ToString());
    }

    public CanFrame? Receive(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            lock (_rxLock)
            {
                if (_rx.Count > 0)
                    return _rx.Dequeue();
            }
            long left = deadline - Environment.TickCount64;
            if (left <= 0 || _closing)
                return null;
            _signal.WaitOne((int)Math.Min(left, 250));
        }
    }

    private void ReadLoop()
    {
        StringBuilder line = new();
        while (!_closing)
        {
            int c;
            try { c = _port.ReadByte(); }
            catch (TimeoutException) { continue; }
            catch (Exception) { break; }                 // port closed under us

            if (c == '\r' || c == '\n')
            {
                if (line.Length > 0)
                {
                    CanFrame? f = ParseLine(line.ToString());
                    if (f is not null)
                    {
                        lock (_rxLock) _rx.Enqueue(f.Value);
                        _signal.Set();
                    }
                }
                line.Clear();
            }
            else
            {
                line.Append((char)c);
            }
        }
    }

    /// <summary>T-frames only: extended data frames. Returns null for anything else.</summary>
    internal static CanFrame? ParseLine(string s)
    {
        if (s.Length < 10 || (s[0] != 'T' && s[0] != 't'))
            return null;
        bool extended = s[0] == 'T';
        int idDigits = extended ? 8 : 3;
        int idLen = idDigits + 1;
        if (s.Length < idLen + 1)
            return null;
        if (!uint.TryParse(s.Substring(1, idDigits),
                System.Globalization.NumberStyles.HexNumber, null, out uint id))
            return null;
        if (!int.TryParse(s.Substring(idLen, 1), out int len) || len > 8)
            return null;
        if (s.Length < idLen + 1 + len * 2)
            return null;
        byte[] data = new byte[len];
        for (int i = 0; i < len; i++)
            data[i] = Convert.ToByte(s.Substring(idLen + 1 + i * 2, 2), 16);
        return new CanFrame(id, data);
    }

    public void Dispose()
    {
        _closing = true;
        try
        {
            if (IsOpen)
            {
                _port.Write("C\r");                      // channel off
                Thread.Sleep(30);
            }
            _port.Close();
        }
        catch (Exception) { }
        _signal.Set();
    }

    /// <summary>
    /// Candidate serial ports, most-likely-first. On macOS the CANable (slcan
    /// firmware) shows up as a usbmodem (CDC) or usbserial (FTDI) device;
    /// /dev/cu.* is the non-blocking name to open. SerialPort.GetPortNames is
    /// incomplete on macOS, so /dev is scanned directly there.
    /// </summary>
    public static IReadOnlyList<string> ListPorts()
    {
        try
        {
            IEnumerable<string> names = OperatingSystem.IsMacOS() && Directory.Exists("/dev")
                ? Directory.GetFiles("/dev", "cu.usb*")
                : SerialPort.GetPortNames().Where(p => p.Contains("usb", StringComparison.OrdinalIgnoreCase) || p.StartsWith("COM"));
            return names
                .OrderBy(p => p.Contains("modem") ? 0 : 1)
                .ThenBy(p => p, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }
}
