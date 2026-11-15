using System;
using System.Collections.Generic;
using System.Text;

namespace RkFlasher;

/// <summary>
/// The identify half of Honda's reflash protocol, on the wire exactly as it
/// was when the car's ECM answered: 29-bit 0x18DAxxF1 addressing, UDS
/// ReadDataByIdentifier for the version string. No session, no unlock --
/// identify is a pure read and the ECM answers it in the default session.
///
/// The address bytes follow the RWD headers: the automatic TL's engine ECM
/// is 0x0E (confirmed on the bench: 37805-RK2-A960 answers at 18DA0EF1);
/// manual-transmission ECMs use 0x10, and 0x11 is asked for completeness.
/// Every candidate costs one request, and no answer is itself an answer:
/// on a car or bench with one ECM, two "no answer" lines are expected.
/// </summary>
public static class RkIdentify
{
    public const byte Tester = 0xF1;
    public const int Bitrate = 500_000;
    public static readonly byte[] EcuCandidates = { 0x0E, 0x10, 0x11 };

    /// <summary>The DID the reflash tool reads before anything else.</summary>
    public static readonly byte[] VersionDid = { 0x22, 0xF1, 0x81 };

    public static uint TxId(byte ecu) => 0x18DA0000u | ((uint)ecu << 8) | Tester;
    public static uint RxId(byte ecu) => 0x18DA0000u | ((uint)Tester << 8) | ecu;

    public static readonly IReadOnlyDictionary<byte, string> Nrc = new Dictionary<byte, string>
    {
        [0x10] = "general reject",
        [0x11] = "service not supported",
        [0x12] = "sub-function not supported",
        [0x13] = "wrong message length",
        [0x22] = "conditions not correct",
        [0x24] = "request sequence error",
        [0x31] = "request out of range",
        [0x33] = "security access denied",
        [0x35] = "invalid key",
        [0x36] = "exceeded number of attempts",
        [0x37] = "required time delay not expired",
        [0x70] = "upload/download not accepted",
        [0x71] = "transfer data suspended",
        [0x72] = "general programming failure",
        [0x73] = "wrong block sequence counter",
        [0x78] = "response pending",
        [0x7E] = "sub-function not supported in this session",
        [0x7F] = "service not supported in this session",
    };

    public sealed record ProbeResult(byte Ecu, string Version, string Error);

    /// <summary>
    /// Reads and parses the version string. Returns null when the ECM
    /// stays silent; throws when it refuses (negative response).
    /// </summary>
    public static string ReadVersion(IsoTp uds, int timeoutMs = 1500)
    {
        uds.Send(VersionDid);
        byte[] resp = uds.Receive(timeoutMs);
        if (resp == null)
            return null;
        if (resp.Length >= 3 && resp[0] == 0x7F)
        {
            byte code = resp.Length >= 3 ? resp[2] : (byte)0;
            throw new RkFlasherException(string.Format(
                "ECU refused {0:X2}: NRC {1:X2} ({2})",
                resp[1], code, Nrc.TryGetValue(code, out string text) ? text : "?"));
        }
        if (resp.Length >= 3 && resp[0] == 0x62 && resp[1] == 0xF1 && resp[2] == 0x81)
        {
            int take = Math.Min(16, resp.Length - 3);
            return Encoding.ASCII.GetString(resp, 3, take).TrimEnd('\0').TrimEnd();
        }
        throw new RkFlasherException(
            "unexpected reply: " + BitConverter.ToString(resp));
    }

    /// <summary>Asks every candidate in turn. Logs only the ones that answer; silence is not reported.</summary>
    public static List<ProbeResult> Probe(ICanLink link, IEnumerable<byte> candidates,
                                          Action<string> log, int timeoutMs = 1500)
    {
        var results = new List<ProbeResult>();
        foreach (byte ecu in candidates)
        {
            string line = string.Format("18DA{0:X2}F1", ecu);
            var uds = new IsoTp(link, TxId(ecu), RxId(ecu));
            try
            {
                string version = ReadVersion(uds, timeoutMs);
                if (version == null)
                {
                    results.Add(new ProbeResult(ecu, null, "no answer"));   // silent: an empty address is normal
                }
                else
                {
                    results.Add(new ProbeResult(ecu, version, null));
                    log?.Invoke("identified " + line + ": " + version);
                }
            }
            catch (RkFlasherException e)
            {
                results.Add(new ProbeResult(ecu, null, e.Message));
                log?.Invoke(line + ": answers, but " + e.Message);
            }
        }
        return results;
    }
}
