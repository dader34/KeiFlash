using System;

namespace RkFlasher;

/// <summary>
/// One CAN frame as it crosses the link. Extended (29-bit) identifiers are
/// the norm here: the ECM diagnostics use 0x18DAxxF1 addressing.
/// </summary>
public readonly record struct CanFrame(uint Id, byte[] Data);

/// <summary>
/// The one thing both the real cable and the emulator implement: send a
/// frame, receive a frame with a timeout. Frames are exchanged already
/// formed -- padding to 8 bytes is the ISO-TP layer's job, not the link's.
/// </summary>
public interface ICanLink : IDisposable
{
    void Send(uint id, ReadOnlySpan<byte> data);
    /// <summary>Returns null when nothing arrived inside the timeout.</summary>
    CanFrame? Receive(int timeoutMs);
}

/// <summary>
/// A link whose bit rate can be changed while it is open. The change waits
/// for frames already handed over to be on the bus, then takes the adapter
/// off the bus, retimes it and puts it back.
/// </summary>
public interface IBitrateLink
{
    int Bitrate { get; }
    void SetBitrate(int bitrate);
}

/// <summary>
/// What an adapter can say about frames that never reached us: error
/// frames it reported from the bus, and frames it says it dropped itself
/// because its own receive queue was full.
/// </summary>
public interface ILinkHealth
{
    long BusErrors { get; }
    long AdapterOverflows { get; }
    /// <summary>Called (from the receive thread) with a line for each such event.</summary>
    Action<string> HealthTrace { get; set; }
}

/// <summary>Anything the protocol layer refuses on its own terms.</summary>
public class RkFlasherException : Exception
{
    public RkFlasherException(string message) : base(message) { }
}
