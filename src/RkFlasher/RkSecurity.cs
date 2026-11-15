using System;

namespace RkFlasher;

/// <summary>
/// Security access, level 41/42 -- the 32-bit master level.
///
/// Decoded in full from the RK2 (A960) ROM and proven against the ROM's own
/// verifier routine in the tl-ecu emulator, then confirmed byte-identical on
/// RK1 (H550): four sibling verifiers live in the app image, and 41/42 is the
/// one that matters -- its key arm sets every other level's grant flag plus
/// its own, which is what opens read-by-address (23 14) for the whole map.
///
/// The wire protocol, exactly as the dispatcher expects it:
///
///     27 41                     -> 67 41 s3 s2 s1 s0 0D
///     27 42 k3 k2 k1 k0 0D      -> 67 42        (bad key: 7F 27 35)
///
/// The seed response names the algorithm (0x0D on both families) and the key
/// request must repeat it -- req[6] is compared against the stored id. The
/// constants below are the ROM's own (verifier at 0x18DBC0, constant table
/// at 0x1C2718; RK1's copy at 0x177B18 with the same values).
/// </summary>
public static class RkSecurity
{
    /// <summary>The algorithm id both RK1 and RK2 name in the 67 41 response.</summary>
    public const byte Alg41 = 0x0D;

    public const uint K1 = 0x693CF077;              // rol32(s + K1, 3)
    public const uint K2 = 0x68B758F9;              // ror32(s + K2, 3)
    public const int Rot1 = 3, Rot2 = 3;            // loop counts from the param table
    public const uint FinalAdder = 0;               // 0x1C2720 on RK2, 0x177B20 on RK1

    /// <summary>
    /// The key the ECM's own routine computes for a seed -- the same math the
    /// ROM verifier applies (and the reference tool's GetKey41 shape, with
    /// constants that come from our ROM rather than its table).
    /// Known answer, run against the A960 and H550 routines: seed
    /// 0x12345678 -> key 0xF2F142F5.
    /// </summary>
    public static uint Key41(uint seed)
    {
        uint a = Rol(seed + K1, Rot1);
        uint b = Ror(seed + K2, Rot2);
        uint c = (seed >> 16) * (seed & 0xFFFF);
        return (a ^ b ^ c) + FinalAdder;
    }

    private static uint Rol(uint x, int n) => (x << n) | (x >> (32 - n));
    private static uint Ror(uint x, int n) => (x >> n) | (x << (32 - n));

    /// <summary>Extended diagnostic session (10 03) -- the 27/23 services live there.</summary>
    public static void EnterSession(IsoTp uds, byte session = 0x03, int timeoutMs = 1500)
    {
        uds.Send(new byte[] { 0x10, session });
        byte[] resp = uds.Receive(timeoutMs);
        CheckNegative(resp, 0x10);
        if (resp is null || resp.Length < 2 || resp[0] != 0x50 || (resp[1] & 0x7F) != session)
            throw new RkFlasherException("unexpected reply to 10 " + session.ToString("X2")
                + (resp is null ? " (none)" : ": " + BitConverter.ToString(resp)));
    }

    /// <summary>27 41: the four-byte seed and the algorithm id it names.</summary>
    public static (uint Seed, byte Alg) RequestSeed41(IsoTp uds, int timeoutMs = 1500)
    {
        uds.Send(new byte[] { 0x27, 0x41 });
        byte[] resp = uds.Receive(timeoutMs);
        CheckNegative(resp, 0x27);
        if (resp is null || resp.Length != 7 || resp[0] != 0x67 || resp[1] != 0x41)
            throw new RkFlasherException("unexpected reply to 27 41"
                + (resp is null ? " (none)" : ": " + BitConverter.ToString(resp)));
        return (((uint)resp[2] << 24) | ((uint)resp[3] << 16) | ((uint)resp[4] << 8) | resp[5], resp[6]);
    }

    /// <summary>27 42: the key (big-endian) plus the algorithm id echoed back.</summary>
    public static void SendKey42(IsoTp uds, uint key, byte alg, int timeoutMs = 1500)
    {
        uds.Send(new byte[] { 0x27, 0x42,
            (byte)(key >> 24), (byte)(key >> 16), (byte)(key >> 8), (byte)key, alg });
        byte[] resp = uds.Receive(timeoutMs);
        CheckNegative(resp, 0x27);
        if (resp is null || resp.Length < 2 || resp[0] != 0x67 || resp[1] != 0x42)
            throw new RkFlasherException("unexpected reply to 27 42"
                + (resp is null ? " (none)" : ": " + BitConverter.ToString(resp)));
    }

    /// <summary>The whole handshake: seed, key, done. Returns the seed for the log.</summary>
    public static uint Unlock41(IsoTp uds, int timeoutMs = 1500)
    {
        var (seed, alg) = RequestSeed41(uds, timeoutMs);
        if (alg != Alg41)
            throw new RkFlasherException(string.Format(
                "the ECM named algorithm {0:X2}, expected {1:X2} -- a new key family; stop and decode it",
                alg, Alg41));
        SendKey42(uds, Key41(seed), alg, timeoutMs);
        return seed;
    }

    /// <summary>Shared negative-response handling: NRC text or throw.</summary>
    internal static void CheckNegative(byte[] resp, byte sid)
    {
        if (resp is not null && resp.Length >= 3 && resp[0] == 0x7F)
        {
            byte code = resp[2];
            throw new RkFlasherException(string.Format(
                "ECU refused {0:X2}: NRC {1:X2} ({2})",
                sid, code, RkIdentify.Nrc.TryGetValue(code, out string text) ? text : "?"));
        }
    }
}
