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

/// <summary>Anything the protocol layer refuses on its own terms.</summary>
public class RkFlasherException : Exception
{
    public RkFlasherException(string message) : base(message) { }
}
