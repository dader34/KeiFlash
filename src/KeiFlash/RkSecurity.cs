using System;
using System.Collections.Generic;

namespace KeiFlash;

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
    public static uint Key41(uint seed) => Key41(seed, Rk2Level41);

    /// <summary>The per-family constants of the level-41 verifier.</summary>
    public sealed record Level41(uint K1, uint K2, int Rot1, int Rot2, uint Adder, byte Alg);

    /// <summary>TL 3.7 / 3.5 (37805-RK2, -RK1).</summary>
    public static readonly Level41 Rk2Level41 = new(K1, K2, Rot1, Rot2, FinalAdder, Alg41);

    /// <summary>Civic 1.8 (37805-RNA, A650-A680): table at 0xE45E in A680, bench-proven.</summary>
    public static readonly Level41 RnaLevel41 = new(0xAE0D23FF, 0x406558B3, 2, 0, 0, 0x01);

    /// <summary>key = (rol32(s + K1, n1) ^ ror32(s + K2, n2) ^ (s.hi * s.lo)) + adder.</summary>
    public static uint Key41(uint seed, Level41 p)
    {
        uint a = Rol(seed + p.K1, p.Rot1);
        uint b = Ror(seed + p.K2, p.Rot2);
        uint c = (seed >> 16) * (seed & 0xFFFF);
        return (a ^ b ^ c) + p.Adder;
    }

    private static uint Rol(uint x, int n) => n == 0 ? x : (x << n) | (x >> (32 - n));
    private static uint Ror(uint x, int n) => n == 0 ? x : (x >> n) | (x << (32 - n));

    /// <summary>Extended diagnostic session (10 03) -- the 27/23 services live there.</summary>
    public static void EnterSession(IsoTp uds, byte session = 0x03, int timeoutMs = 1500)
    {
        uds.Send(new byte[] { 0x10, session });
        byte[] resp = uds.Receive(timeoutMs);
        CheckNegative(resp, 0x10);
        if (resp is null || resp.Length < 2 || resp[0] != 0x50 || (resp[1] & 0x7F) != session)
            throw new KeiFlashException("unexpected reply to 10 " + session.ToString("X2")
                + (resp is null ? " (none)" : ": " + BitConverter.ToString(resp)));
    }

    /// <summary>27 41: the four-byte seed and the algorithm id it names.</summary>
    public static (uint Seed, byte Alg) RequestSeed41(IsoTp uds, int timeoutMs = 1500)
    {
        uds.Send(new byte[] { 0x27, 0x41 });
        byte[] resp = uds.Receive(timeoutMs);
        CheckNegative(resp, 0x27);
        if (resp is null || resp.Length != 7 || resp[0] != 0x67 || resp[1] != 0x41)
            throw new KeiFlashException("unexpected reply to 27 41"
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
            throw new KeiFlashException("unexpected reply to 27 42"
                + (resp is null ? " (none)" : ": " + BitConverter.ToString(resp)));
    }

    /// <summary>The whole handshake: seed, key, done. Returns the seed for the log.</summary>
    public static uint Unlock41(IsoTp uds, int timeoutMs = 1500) => Unlock41(uds, Rk2Level41, timeoutMs);

    /// <summary>The handshake with one family's constants.</summary>
    public static uint Unlock41(IsoTp uds, Level41 p, int timeoutMs = 1500)
    {
        var (seed, alg) = RequestSeed41(uds, timeoutMs);
        // An already-unlocked ECM answers 27 41 with a zero seed (and alg 0):
        // security access is granted, there is no new seed to key. Not an error.
        if (seed == 0)
            return 0;
        if (alg != p.Alg)
            throw new KeiFlashException(string.Format(
                "the ECM named algorithm {0:X2}, expected {1:X2} -- a new key family; stop and decode it",
                alg, p.Alg));
        SendKey42(uds, Key41(seed, p), alg, timeoutMs);
        return seed;
    }

    /// <summary>
    /// Security access, level 01/02 -- the reflash level. This is the pair
    /// Honda's own reflash tool runs before the programming session, and its
    /// constants ship inside every rewrite file (group 4, one set per source
    /// version; on RK2 they are 1234 AA55 1111, also sitting at the RWD
    /// header 0x1C2D62 in the ROM). The key is 16-bit:
    ///
    ///     key = ((seed + k0) & 0xFFFF) ^ ((seed*k1) mod k2)
    ///
    /// unsigned throughout, matching the ROM verifier at 0x18DE94 (proven
    /// against it across 168 seeds in tl-ecu; the reference tool's signed
    /// variant differs and is wrong). The wire:
    ///
    ///     27 01            -> 67 01 s1 s0
    ///     27 02 k1 k0      -> 67 02          (bad key: 7F 27 35)
    /// </summary>
    public static ushort Key01(ushort seed, ushort k0, ushort k1, ushort k2)
    {
        uint left = (uint)((seed + k0) & 0xFFFF);
        uint right = k2 != 0 ? (uint)((seed * (uint)k1) % k2) : (uint)((seed * (uint)k1) & 0xFFFF);
        return (ushort)(left ^ right);
    }

    /// <summary>27 01: the two-byte seed of the reflash level.</summary>
    public static ushort RequestSeed01(IsoTp uds, int timeoutMs = 1500)
    {
        uds.Send(new byte[] { 0x27, 0x01 });
        byte[] resp = uds.Receive(timeoutMs);
        CheckNegative(resp, 0x27);
        if (resp is null || resp.Length != 4 || resp[0] != 0x67 || resp[1] != 0x01)
            throw new KeiFlashException("unexpected reply to 27 01"
                + (resp is null ? " (none)" : ": " + BitConverter.ToString(resp)));
        return (ushort)((resp[2] << 8) | resp[3]);
    }

    /// <summary>27 02: the key, big-endian.</summary>
    public static void SendKey02(IsoTp uds, ushort key, int timeoutMs = 1500)
    {
        uds.Send(new byte[] { 0x27, 0x02, (byte)(key >> 8), (byte)key });
        byte[] resp = uds.Receive(timeoutMs);
        CheckNegative(resp, 0x27);
        if (resp is null || resp.Length < 2 || resp[0] != 0x67 || resp[1] != 0x02)
            throw new KeiFlashException("unexpected reply to 27 02"
                + (resp is null ? " (none)" : ": " + BitConverter.ToString(resp)));
    }

    /// <summary>
    /// The reflash-level handshake with the keys the file lists for this ECM.
    /// Returns the seed for the log. A zero seed means already granted. A
    /// wrong key earns NRC 35, and the ECM then wants a power cycle before
    /// it will talk 27 again -- the message says so instead of letting the
    /// user retry into the same wall.
    /// </summary>
    public static ushort Unlock01(IsoTp uds, (ushort K0, ushort K1, ushort K2) keys,
                                  Action<string> log = null, int timeoutMs = 1500)
    {
        ushort seed = RequestSeed01(uds, timeoutMs);
        if (seed == 0)
        {
            log?.Invoke("security 01 already granted (zero seed)");
            return 0;
        }
        try
        {
            SendKey02(uds, Key01(seed, keys.K0, keys.K1, keys.K2), timeoutMs);
        }
        catch (KeiFlashException e)
        {
            if (e.Message.Contains("NRC 35"))
                throw new KeiFlashException(e.Message
                    + " -- nothing was written; cycle ECM power before retrying");
            throw;
        }
        log?.Invoke(string.Format("security 01: seed {0:X4}, key {1:X4}",
            seed, Key01(seed, keys.K0, keys.K1, keys.K2)));
        return seed;
    }

    /// <summary>
    /// 3E 80 tester-present with the "no response required" bit, sent to keep a
    /// long operation's session (and its security grant) from timing out. The
    /// 0x80 suppress-reply bit means the ECM stays silent, so nothing to read back.
    /// </summary>
    public static void TesterPresent(IsoTp uds)
    {
        uds.Send(new byte[] { 0x3E, 0x80 });
    }

    /// <summary>Shared negative-response handling: NRC text or throw.</summary>
    internal static void CheckNegative(byte[] resp, byte sid)
    {
        if (resp is not null && resp.Length >= 3 && resp[0] == 0x7F)
        {
            byte code = resp[2];
            throw new KeiFlashException(string.Format(
                "ECU refused {0:X2}: NRC {1:X2} ({2})",
                sid, code, RkIdentify.Nrc.TryGetValue(code, out string text) ? text : "?"));
        }
    }

    // ---- the two other 16-bit levels, and a check of all four ---------------
    //
    // Levels 03/04 and 05/06 sit beside 01/02 and 41/42 in the same table
    // (tl-ecu docs/boot-block-plan.md; keys proven against the ROM's own
    // verifiers). Only 41 opens the memory read; the others are here so an
    // ECM that refuses one key can be asked which levels still take the
    // stock ones.

    private static ushort Rol16(int x, int n) => (ushort)(((x & 0xFFFF) << n) | ((x & 0xFFFF) >> (16 - n)));
    private static ushort Ror16(int x, int n) => (ushort)(((x & 0xFFFF) >> n) | ((x & 0xFFFF) << (16 - n)));

    /// <summary>Level 03: rol16(s + 0x2D33, 2) + (s + 0xC266) + 0xF293.</summary>
    public static ushort Key03(ushort seed) =>
        (ushort)(Rol16(seed + 0x2D33, 2) + ((seed + 0xC266) & 0xFFFF) + 0xF293);

    /// <summary>Level 05: rol16(s + 0xB147, 3) * ror16(s + 0x25DA, 2).</summary>
    public static ushort Key05(ushort seed) =>
        (ushort)(Rol16(seed + 0xB147, 3) * Ror16(seed + 0x25DA, 2));

    /// <summary>What one level said to its stock key.</summary>
    public sealed record LevelResult(byte Level, bool Accepted, string Outcome);

    /// <summary>
    /// Asks each level for a seed and answers with the stock key, once.
    /// 41 goes last: when it is accepted it grants every other level, and
    /// they would then report "already granted" instead of being tested.
    /// One wrong key per level is all this ever sends.
    /// </summary>
    public static List<LevelResult> CheckLevels(IsoTp uds, (ushort K0, ushort K1, ushort K2) keys01,
        Action<string> log = null, int timeoutMs = 1500)
    {
        var results = new List<LevelResult>();
        EnterSession(uds, 0x03, timeoutMs);
        foreach (byte level in new byte[] { 0x03, 0x05, 0x01, 0x41 })
        {
            LevelResult r = CheckLevel(uds, level, keys01, timeoutMs);
            results.Add(r);
            log?.Invoke(string.Format("level {0:X2}: {1}", level, r.Outcome));
        }
        return results;
    }

    private static string NrcText(byte[] resp)
    {
        if (resp is null)
            return "no answer";
        if (resp.Length >= 3 && resp[0] == 0x7F)
            return string.Format("NRC {0:X2} ({1})", resp[2],
                RkIdentify.Nrc.TryGetValue(resp[2], out string t) ? t : "?");
        return "unexpected reply " + BitConverter.ToString(resp);
    }

    private static LevelResult CheckLevel(IsoTp uds, byte level, (ushort K0, ushort K1, ushort K2) keys01,
        int timeoutMs)
    {
        uds.Send(new byte[] { 0x27, level });
        byte[] resp = uds.Receive(timeoutMs);
        if (resp is null || resp.Length < 2 || resp[0] != 0x67 || resp[1] != level)
            return new LevelResult(level, false, "no seed offered -- " + NrcText(resp));

        byte[] key;
        if (level == 0x41)
        {
            if (resp.Length != 7)
                return new LevelResult(level, false, "odd seed reply " + BitConverter.ToString(resp));
            uint seed = ((uint)resp[2] << 24) | ((uint)resp[3] << 16) | ((uint)resp[4] << 8) | resp[5];
            if (seed == 0)
                return new LevelResult(level, true, "already granted (zero seed)");
            if (resp[6] != Alg41)
                return new LevelResult(level, false, string.Format(
                    "seed {0:X8} names algorithm {1:X2}, not the stock {2:X2}: a different key routine; no key sent",
                    seed, resp[6], Alg41));
            uint k = Key41(seed);
            key = new byte[] { 0x27, 0x42, (byte)(k >> 24), (byte)(k >> 16), (byte)(k >> 8), (byte)k, resp[6] };
        }
        else
        {
            if (resp.Length < 4)
                return new LevelResult(level, false, "odd seed reply " + BitConverter.ToString(resp));
            ushort seed = (ushort)((resp[2] << 8) | resp[3]);
            if (seed == 0)
                return new LevelResult(level, true, "already granted (zero seed)");
            ushort k = level == 0x03 ? Key03(seed)
                     : level == 0x05 ? Key05(seed)
                     : Key01(seed, keys01.K0, keys01.K1, keys01.K2);
            // Level 05 names an algorithm in its seed reply (0x0B) and, like 41,
            // wants it repeated after the key; without it the ECM answers
            // "wrong message length" (seen on a real ECM). 01 and 03 take the
            // bare key.
            key = level == 0x05 && resp.Length >= 5
                ? new byte[] { 0x27, (byte)(level + 1), (byte)(k >> 8), (byte)k, resp[4] }
                : new byte[] { 0x27, (byte)(level + 1), (byte)(k >> 8), (byte)k };
        }
        uds.Send(key);
        resp = uds.Receive(timeoutMs);
        if (resp is not null && resp.Length >= 2 && resp[0] == 0x67 && resp[1] == level + 1)
            return new LevelResult(level, true, "stock key accepted");
        if (resp is not null && resp.Length >= 3 && resp[0] == 0x7F && resp[2] == 0x35)
            return new LevelResult(level, false, "stock key REFUSED (NRC 35): this level's key has been changed");
        return new LevelResult(level, false, "key not accepted -- " + NrcText(resp));
    }
}
