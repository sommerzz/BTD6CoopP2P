using System.Diagnostics;
using System.Net;
using System.Text;
using BTD6CoopP2P.Transport;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppNinjaKiwi.NKMulti;
using MelonLoader;

namespace BTD6CoopP2P.Patches;

/// <summary>
/// Automatisk Harmony-bro mot BTD6 sin `NKMultiConnection`.
///
/// Slik fungerer Auto-modus (null konfigurasjon):
/// 1. Når en Co-op-lobby starter, ser vi `connection.PlayerNumber`:
///    - PlayerNumber == 1 (den som opprettet lobbyen og trykker Start) -> blir automatisk P2P Host.
///    - PlayerNumber > 1  (de som joiner med lobbykoden) -> blir automatisk P2P Client.
/// 2. Begge parter utveksler automatisk sine IP:Port-kandidater (LAN + Tailscale + STUN offentlig IP)
///    over NK-lobbyen ved hjelp av en egen signalkode ("P2PS") som fjernes før BTD6 ser den.
/// 3. Host og Client gjør samtidig UDP hole-punching mot hverandre og kobler seg sammen automatisk.
/// 4. Når P2P er tilkoblet, rutes alle spillpakker direkte over P2P UDP; kontrollmeldinger ("NKM")
///    blir værende på NK-serveren så lobbyen holder seg stabil.
/// 5. Når kampen avsluttes (`Dispose`), ryddes P2P-tilkoblingen opp automatisk.
/// </summary>
public static class NKMultiBridge
{
    private const string SignalCode = "P2PS";

    public static P2PTransport? Transport { get; set; }
    public static string HookStatus { get; private set; } = "Venter på Co-op lobby";
    public static long InterceptedOutCount { get; private set; }
    public static long InjectedInCount { get; private set; }
    public static int ActivePlayerNumber { get; private set; }

    private static NKMultiConnection? _activeConnection;
    private static string? _nkControlCode;
    private static readonly Stopwatch _signalClock = Stopwatch.StartNew();
    private static long _lastSignalSentMs = -10_000;

    private static string GetControlCode()
    {
        if (_nkControlCode != null)
            return _nkControlCode;

        try
        {
            _nkControlCode = NKMultiMessage.CODE ?? "NKM";
        }
        catch
        {
            _nkControlCode = "NKM";
        }

        return _nkControlCode;
    }

    internal static void OnConnectionSendPrefix(NKMultiConnection connection)
    {
        EnsureConnectionBound(connection);

        if (Transport == null || !Transport.IsRunning)
            return;

        // Send automatisk P2P-signalering (våre IP:Port-kandidater) over NK-lobbyen
        if ((P2PRole)Settings.Role == P2PRole.Auto)
        {
            MaybeSendSignaling(connection);
        }

        if (!Settings.InterceptNKTraffic || !Transport.IsConnected)
            return;

        var sendQueue = connection.SendQueue;
        if (sendQueue == null || sendQueue.Count == 0)
            return;

        var controlCode = GetControlCode();
        var keepForRelay = new List<Message>();

        while (sendQueue.Count > 0)
        {
            var msg = sendQueue.Dequeue();
            if (msg == null) continue;

            var code = msg.code ?? "";
            if (string.Equals(code, controlCode, StringComparison.Ordinal) ||
                string.Equals(code, SignalCode, StringComparison.Ordinal))
            {
                // Behold NK-kontrollmeldinger og våre egne P2P-signalmeldinger på NK-serveren
                keepForRelay.Add(msg);
                continue;
            }

            // Send spillpakken direkte over P2P!
            var serialized = SerializeMessage(code, msg.bytes);
            Transport.SendGamePayload(serialized);
            InterceptedOutCount++;

            if (Settings.VerbosePacketLogging)
            {
                MelonLogger.Msg($"[P2P -> OUT] code='{code}', bytes={msg.bytes?.Length ?? 0}");
            }
        }

        foreach (var relayMsg in keepForRelay)
        {
            sendQueue.Enqueue(relayMsg);
        }

        HookStatus = $"P2P aktiv (OUT:{InterceptedOutCount} IN:{InjectedInCount})";
    }

    internal static void OnConnectionReceivePostfix(NKMultiConnection connection)
    {
        EnsureConnectionBound(connection);

        var recvQueue = connection.ReceiveQueue;
        if (recvQueue == null || recvQueue.Count == 0)
            return;

        // Plukk ut eventuelle "P2PS" signalmeldinger før BTD6 leser ReceiveQueue
        int count = recvQueue.Count;
        bool foundSignal = false;
        var filtered = new List<Message>(count);

        for (int i = 0; i < count; i++)
        {
            var msg = recvQueue.Dequeue();
            if (msg == null) continue;

            if (string.Equals(msg.code, SignalCode, StringComparison.Ordinal))
            {
                foundSignal = true;
                HandleIncomingSignal(connection, msg.bytes);
            }
            else
            {
                filtered.Add(msg);
            }
        }

        foreach (var keep in filtered)
        {
            recvQueue.Enqueue(keep);
        }

        if (foundSignal && Settings.VerbosePacketLogging)
        {
            MelonLogger.Msg("[P2P] Behandlet og filtrerte P2PS-signalmelding fra lobbyen.");
        }
    }

    internal static void OnConnectionDisposed(NKMultiConnection connection)
    {
        if (!ReferenceEquals(_activeConnection, connection))
            return;

        _activeConnection = null;
        ActivePlayerNumber = 0;
        InterceptedOutCount = 0;
        InjectedInCount = 0;
        HookStatus = "Venter på Co-op lobby";

        if ((P2PRole)Settings.Role == P2PRole.Auto && Transport != null && Transport.IsRunning)
        {
            MelonLogger.Msg("[P2P] Co-op avsluttet — stopper automatisk P2P-økt.");
            Transport.Stop();
        }
    }

    private static void EnsureConnectionBound(NKMultiConnection connection)
    {
        if (ReferenceEquals(_activeConnection, connection))
            return;

        _activeConnection = connection;
        ActivePlayerNumber = connection.PlayerNumber;
        InterceptedOutCount = 0;
        InjectedInCount = 0;
        _lastSignalSentMs = -10_000;

        if ((P2PRole)Settings.Role != P2PRole.Auto || Transport == null)
            return;

        try
        {
            if (ActivePlayerNumber == 1)
            {
                MelonLogger.Msg("[P2P Auto] Du er Spiller 1 (Host) -> starter automatisk P2P Host!");
                Transport.StartHost(Settings.Port);
                HookStatus = "Auto-Host klar (venter på spillere)";
            }
            else
            {
                MelonLogger.Msg($"[P2P Auto] Du er Spiller {ActivePlayerNumber} (Client) -> kobler automatisk til Host via lobbyen!");
                Transport.StartClient();
                HookStatus = "Auto-Client (søker etter Host...)";
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[P2P Auto] Kunne ikke starte automatisk P2P: {ex.Message}");
            HookStatus = $"Feil: {ex.Message}";
        }
    }

    private static void MaybeSendSignaling(NKMultiConnection connection)
    {
        if (Transport == null || !Transport.IsRunning) return;

        var now = _signalClock.ElapsedMilliseconds;
        // Host annonserer hvert 2.5s (så nye spillere som joiner lobbyen alltid får adressen).
        // Client annonserer hvert 2s frem til den er tilkoblet Host.
        long intervalMs = Transport.ActiveRole == P2PRole.Host
            ? (Transport.ConnectedPeerCount > 0 ? 5000 : 2000)
            : (Transport.IsConnected ? 15_000 : 2000);

        if (now - _lastSignalSentMs < intervalMs)
            return;

        SendSignalingNow(connection);
    }

    private static void SendSignalingNow(NKMultiConnection connection)
    {
        if (Transport == null || !Transport.IsRunning) return;

        var candidates = Transport.GetAdvertiseCandidates();
        if (candidates.Count == 0) return;

        _lastSignalSentMs = _signalClock.ElapsedMilliseconds;
        var payload = SerializeSignal(ActivePlayerNumber, Transport.ActiveRole == P2PRole.Host, candidates);
        var msg = new Message(SignalCode, new Il2CppStructArray<byte>(payload));
        connection.SendQueue.Enqueue(msg);

        if (Settings.VerbosePacketLogging)
        {
            MelonLogger.Msg($"[P2P Signal ->] Sendte {candidates.Count} kandidat(er) som Spiller {ActivePlayerNumber}.");
        }
    }

    private static void HandleIncomingSignal(NKMultiConnection connection, Il2CppStructArray<byte>? rawBytes)
    {
        if (Transport == null || !Transport.IsRunning || rawBytes == null || rawBytes.Length == 0)
            return;

        byte[] managed = rawBytes;
        if (!TryDeserializeSignal(managed, out int senderPlayerNum, out bool senderIsHost, out var candidates))
            return;

        // Ignorer egne signaler hvis relayet ekkoer dem tilbake
        if (senderPlayerNum == ActivePlayerNumber)
            return;

        if (Settings.VerbosePacketLogging)
        {
            MelonLogger.Msg($"[P2P Signal <-] Mottok {candidates.Count} kandidat(er) fra Spiller {senderPlayerNum} (Host={senderIsHost}).");
        }

        if (Transport.ActiveRole == P2PRole.Client && senderIsHost)
        {
            Transport.AddRemoteCandidates(candidates);
            // Send våre egne kandidater tilbake umiddelbart slik at Host kan gjøre samtidig UDP hole-punch!
            SendSignalingNow(connection);
        }
        else if (Transport.ActiveRole == P2PRole.Host && !senderIsHost)
        {
            Transport.AddRemoteCandidates(candidates);
            // Svar umiddelbart med våre kandidater til den nye klienten
            SendSignalingNow(connection);
        }
    }

    public static void HandleIncomingP2PPayload(IncomingPayload packet)
    {
        if (_activeConnection == null)
            return;

        if (!TryDeserializeMessage(packet.Payload, out var code, out var body))
        {
            MelonLogger.Warning($"[P2P <- IN] Ugyldig pakkeformat ({packet.Payload.Length} bytes).");
            return;
        }

        try
        {
            var il2cppBytes = new Il2CppStructArray<byte>(body);
            var msg = new Message(code, il2cppBytes);
            _activeConnection.ReceiveQueue.Enqueue(msg);
            InjectedInCount++;

            if (Settings.VerbosePacketLogging)
            {
                MelonLogger.Msg($"[P2P <- IN] Injisert code='{code}', bytes={body.Length} fra {packet.Sender}");
            }

            HookStatus = $"P2P aktiv (OUT:{InterceptedOutCount} IN:{InjectedInCount})";
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[P2P <- IN] Feil ved injeksjon i ReceiveQueue: {ex.Message}");
        }
    }

    /// <summary>
    /// Signalformat: [1 byte playerNum] [1 byte isHost] [1 byte count] + count * ([4 bytes IPv4] [2 bytes port])
    /// </summary>
    private static byte[] SerializeSignal(int playerNum, bool isHost, List<IPEndPoint> candidates)
    {
        int count = Math.Min(candidates.Count, 12);
        var buf = new byte[3 + count * 6];
        buf[0] = (byte)Math.Clamp(playerNum, 0, 255);
        buf[1] = (byte)(isHost ? 1 : 0);
        buf[2] = (byte)count;

        for (int i = 0; i < count; i++)
        {
            var ipBytes = candidates[i].Address.GetAddressBytes();
            int off = 3 + i * 6;
            Buffer.BlockCopy(ipBytes, 0, buf, off, 4);
            BitConverter.TryWriteBytes(buf.AsSpan(off + 4, 2), (ushort)candidates[i].Port);
        }

        return buf;
    }

    private static bool TryDeserializeSignal(byte[] data, out int playerNum, out bool isHost, out List<IPEndPoint> candidates)
    {
        playerNum = 0;
        isHost = false;
        candidates = new List<IPEndPoint>();

        if (data.Length < 3) return false;
        playerNum = data[0];
        isHost = data[1] != 0;
        int count = data[2];

        if (data.Length < 3 + count * 6) return false;

        for (int i = 0; i < count; i++)
        {
            int off = 3 + i * 6;
            var ip = new IPAddress(data.AsSpan(off, 4));
            int port = BitConverter.ToUInt16(data, off + 4);
            if (port > 0)
            {
                candidates.Add(new IPEndPoint(ip, port));
            }
        }

        return candidates.Count > 0;
    }

    private static byte[] SerializeMessage(string code, Il2CppStructArray<byte>? il2cppBytes)
    {
        var codeBytes = Encoding.UTF8.GetBytes(code);
        var bodyLen = il2cppBytes?.Length ?? 0;
        var result = new byte[2 + codeBytes.Length + bodyLen];

        BitConverter.TryWriteBytes(result.AsSpan(0, 2), (ushort)codeBytes.Length);
        Buffer.BlockCopy(codeBytes, 0, result, 2, codeBytes.Length);

        if (il2cppBytes != null && bodyLen > 0)
        {
            byte[] managed = il2cppBytes;
            Buffer.BlockCopy(managed, 0, result, 2 + codeBytes.Length, bodyLen);
        }

        return result;
    }

    private static bool TryDeserializeMessage(byte[] data, out string code, out byte[] body)
    {
        code = string.Empty;
        body = Array.Empty<byte>();

        if (data.Length < 2) return false;
        var codeLen = BitConverter.ToUInt16(data, 0);
        if (data.Length < 2 + codeLen) return false;

        code = Encoding.UTF8.GetString(data, 2, codeLen);
        var bodyLen = data.Length - 2 - codeLen;
        if (bodyLen > 0)
        {
            body = new byte[bodyLen];
            Buffer.BlockCopy(data, 2 + codeLen, body, 0, bodyLen);
        }

        return true;
    }
}

[HarmonyPatch(typeof(NKMultiConnection), nameof(NKMultiConnection.Send))]
internal static class NKMultiConnectionSendPatch
{
    [HarmonyPrefix]
    private static void Prefix(NKMultiConnection __instance)
    {
        NKMultiBridge.OnConnectionSendPrefix(__instance);
    }
}

[HarmonyPatch(typeof(NKMultiConnection), nameof(NKMultiConnection.Receive))]
internal static class NKMultiConnectionReceivePatch
{
    [HarmonyPostfix]
    private static void Postfix(NKMultiConnection __instance)
    {
        NKMultiBridge.OnConnectionReceivePostfix(__instance);
    }
}

[HarmonyPatch(typeof(NKMultiConnection), nameof(NKMultiConnection.Dispose))]
internal static class NKMultiConnectionDisposePatch
{
    [HarmonyPrefix]
    private static void Prefix(NKMultiConnection __instance)
    {
        NKMultiBridge.OnConnectionDisposed(__instance);
    }
}
