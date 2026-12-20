using System.Diagnostics;
using System.Net;
using BTD6CoopP2P.Transport;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppNinjaKiwi.NKMulti;
using MelonLoader;

namespace BTD6CoopP2P.Patches;

/// <summary>
/// Harmony bridge hooking BTD6's `NKMultiGameInterface` on Unity's main thread.
///
/// v0.2.0 LAN Turbo optimizations:
/// - Drains incoming P2P UDP packets directly inside `NKMultiGameInterface.Update()` Prefix
///   so incoming packets are processed on the exact same frame (eliminates up to 16.7ms latency).
/// - Suppresses unnecessary NK relay latency probes (`NextLatencyCheckAtElapsedTime`) while
///   connected in LAN Turbo Mode so NK relay spikes never degrade local Co-op.
/// </summary>
public static class NKMultiBridge
{
    private const string SignalCode = "P2PS";
    private const uint SignalMagic = 0x53503250; // "P2PS" little-endian

    public static P2PTransport? Transport { get; set; }
    public static string HookStatus { get; private set; } = "Waiting for Co-op lobby";
    public static long InterceptedOutCount { get; private set; }
    public static long InjectedInCount { get; private set; }
    public static int ActivePeerId { get; private set; }

    private static NKMultiGameInterface? _activeInterface;
    private static readonly Stopwatch _signalClock = Stopwatch.StartNew();
    private static long _lastSignalSentMs = -10_000;

    internal static void OnGameInterfaceUpdatePrefix(NKMultiGameInterface gameInterface)
    {
        EnsureInterfaceBound(gameInterface);

        // 1. Drain incoming P2P UDP packets RIGHT NOW on the exact frame NKMultiGameInterface consumes them!
        if (Transport != null && Transport.IsRunning)
        {
            Transport.PollMainThread(HandleIncomingP2PPayload);
        }

        // 2. In LAN Turbo Mode, bypass unnecessary NK relay latency measurement probes so
        //    slow NK relay spikes never trigger lag warnings or inflate lockstep InputDelay.
        if (Settings.LanTurboMode && Transport is { IsConnected: true, IsLanConnection: true })
        {
            try
            {
                double elapsed = NKMultiGameInterface.ElapsedTime.TotalSeconds;
                var farFuture = Il2CppSystem.TimeSpan.FromSeconds(elapsed + 60.0);
                if (gameInterface.NextLatencyCheckAtElapsedTime.TotalSeconds < elapsed + 30.0)
                {
                    gameInterface.NextLatencyCheckAtElapsedTime = farFuture;
                }
            }
            catch { }
        }

        var conn = gameInterface.relayConnection;
        if (conn == null)
            return;

        // 3. Strip any incoming "P2PS" signaling messages from ReceiveQueue BEFORE BTD6 processes them
        FilterIncomingSignalsFromQueue(conn);

        // 4. Periodically advertise our candidate endpoints over the NK lobby while in Auto mode
        if ((P2PRole)Settings.Role == P2PRole.Auto && Transport != null && Transport.IsRunning)
        {
            MaybeSendSignaling(conn);
        }
    }

    internal static void OnGameInterfaceUpdatePostfix(NKMultiGameInterface gameInterface)
    {
        var received = gameInterface.Received;
        if (received == null || received.Count == 0)
            return;

        var conn = gameInterface.relayConnection;
        int count = received.Count;
        var kept = new List<Il2CppSystem.IO.BinaryReader>(count);
        bool strippedAny = false;

        for (int i = 0; i < count; i++)
        {
            var reader = received.Dequeue();
            if (reader == null) continue;

            if (TryConsumeSignalFromBinaryReader(reader, conn))
            {
                strippedAny = true;
            }
            else
            {
                kept.Add(reader);
            }
        }

        foreach (var r in kept)
        {
            received.Enqueue(r);
        }

        if (strippedAny && Settings.VerbosePacketLogging)
        {
            MelonLogger.Msg("[P2P] Caught and filtered P2PS signal in Update Postfix safety net.");
        }
    }

    internal static bool OnGameInterfaceSendPrefix(NKMultiGameInterface gameInterface, Writable content)
    {
        EnsureInterfaceBound(gameInterface);

        if (!Settings.InterceptNKTraffic || Transport == null || !Transport.IsConnected || content == null)
            return true;

        Il2CppSystem.IO.MemoryStream? ms = null;
        Il2CppSystem.IO.BinaryWriter? writer = null;
        try
        {
            ms = new Il2CppSystem.IO.MemoryStream();
            writer = new Il2CppSystem.IO.BinaryWriter(ms);
            content.WriteTo(writer);
            writer.Flush();

            Il2CppStructArray<byte> il2cppBytes = ms.ToArray();
            if (il2cppBytes == null || il2cppBytes.Length == 0)
                return true;

            byte[] managed = il2cppBytes;
            Transport.SendGamePayload(managed);
            InterceptedOutCount++;

            if (Settings.VerbosePacketLogging)
            {
                MelonLogger.Msg($"[P2P -> OUT] {managed.Length} bytes");
            }

            HookStatus = $"P2P active (OUT:{InterceptedOutCount} IN:{InjectedInCount})";
            return false; // Skip NK relay!
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[P2P -> OUT] Serialization error, falling back to NK relay: {ex.Message}");
            return true;
        }
        finally
        {
            writer?.Close();
            ms?.Close();
        }
    }

    internal static void OnGameInterfaceDisconnect(NKMultiGameInterface gameInterface)
    {
        if (!ReferenceEquals(_activeInterface, gameInterface))
            return;

        _activeInterface = null;
        ActivePeerId = 0;
        InterceptedOutCount = 0;
        InjectedInCount = 0;
        HookStatus = "Waiting for Co-op lobby";

        if ((P2PRole)Settings.Role == P2PRole.Auto && Transport != null && Transport.IsRunning)
        {
            MelonLogger.Msg("[P2P] Co-op disconnected — stopping automatic P2P session.");
            Transport.Stop();
        }
    }

    public static void HandleIncomingP2PPayload(IncomingPayload packet)
    {
        if (_activeInterface == null || packet.Payload.Length == 0)
            return;

        try
        {
            var il2cppBytes = new Il2CppStructArray<byte>(packet.Payload);
            var ms = new Il2CppSystem.IO.MemoryStream(il2cppBytes);
            var reader = new Il2CppSystem.IO.BinaryReader(ms);
            _activeInterface.Received.Enqueue(reader);
            InjectedInCount++;

            if (Settings.VerbosePacketLogging)
            {
                MelonLogger.Msg($"[P2P <- IN] Injected {packet.Payload.Length} bytes from {packet.Sender}");
            }

            HookStatus = $"P2P active (OUT:{InterceptedOutCount} IN:{InjectedInCount})";
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[P2P <- IN] Failed to inject payload into Received queue: {ex.Message}");
        }
    }

    private static void EnsureInterfaceBound(NKMultiGameInterface gameInterface)
    {
        if (ReferenceEquals(_activeInterface, gameInterface))
            return;

        _activeInterface = gameInterface;
        ActivePeerId = gameInterface.PeerID;
        InterceptedOutCount = 0;
        InjectedInCount = 0;
        _lastSignalSentMs = -10_000;

        if ((P2PRole)Settings.Role != P2PRole.Auto || Transport == null)
            return;

        try
        {
            if (ActivePeerId == 1)
            {
                MelonLogger.Msg("[P2P Auto] You are Player 1 (Host) -> starting P2P Host automatically!");
                Transport.StartHost(Settings.Port);
                HookStatus = "Auto-Host ready (waiting for peers)";
            }
            else
            {
                MelonLogger.Msg($"[P2P Auto] You are Player {ActivePeerId} (Client) -> connecting to Host via LAN/lobby!");
                Transport.StartClient();
                HookStatus = "Auto-Client (searching for Host...)";
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[P2P Auto] Failed to start automatic P2P: {ex.Message}");
            HookStatus = $"Error: {ex.Message}";
        }
    }

    private static void FilterIncomingSignalsFromQueue(NKMultiConnection conn)
    {
        var recvQueue = conn.ReceiveQueue;
        if (recvQueue == null || recvQueue.Count == 0)
            return;

        int count = recvQueue.Count;
        var filtered = new List<Message>(count);

        for (int i = 0; i < count; i++)
        {
            var msg = recvQueue.Dequeue();
            if (msg == null) continue;

            if (string.Equals(msg.code, SignalCode, StringComparison.Ordinal))
            {
                if (msg.bytes != null && msg.bytes.Length > 0)
                {
                    byte[] managed = msg.bytes;
                    HandleIncomingSignalBytes(conn, managed);
                }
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
    }

    private static bool TryConsumeSignalFromBinaryReader(Il2CppSystem.IO.BinaryReader reader, NKMultiConnection? conn)
    {
        var stream = reader.BaseStream;
        if (stream == null || !stream.CanSeek)
            return false;

        long startPos = stream.Position;
        if (stream.Length - startPos < 7)
            return false;

        uint magic = reader.ReadUInt32();
        if (magic != SignalMagic)
        {
            stream.Position = startPos;
            return false;
        }

        stream.Position = startPos;
        int len = (int)(stream.Length - startPos);
        Il2CppStructArray<byte> il2cppBytes = reader.ReadBytes(len);
        if (conn != null && il2cppBytes != null && il2cppBytes.Length > 0)
        {
            byte[] managed = il2cppBytes;
            HandleIncomingSignalBytes(conn, managed);
        }

        return true;
    }

    private static void MaybeSendSignaling(NKMultiConnection conn)
    {
        if (Transport == null || !Transport.IsRunning) return;

        var now = _signalClock.ElapsedMilliseconds;
        long intervalMs = Transport.ActiveRole == P2PRole.Host
            ? (Transport.ConnectedPeerCount > 0 ? 5000 : 1500)
            : (Transport.IsConnected ? 15_000 : 1500);

        if (now - _lastSignalSentMs < intervalMs)
            return;

        SendSignalingNow(conn);
    }

    private static void SendSignalingNow(NKMultiConnection conn)
    {
        if (Transport == null || !Transport.IsRunning) return;

        var candidates = Transport.GetAdvertiseCandidates();
        if (candidates.Count == 0) return;

        _lastSignalSentMs = _signalClock.ElapsedMilliseconds;
        var payload = SerializeSignal(ActivePeerId, Transport.ActiveRole == P2PRole.Host, candidates);
        var msg = new Message(SignalCode, new Il2CppStructArray<byte>(payload));
        conn.SendQueue.Enqueue(msg);

        if (Settings.VerbosePacketLogging)
        {
            MelonLogger.Msg($"[P2P Signal ->] Advertised {candidates.Count} candidate(s) as Player {ActivePeerId}.");
        }
    }

    private static void HandleIncomingSignalBytes(NKMultiConnection conn, byte[] managed)
    {
        if (Transport == null || !Transport.IsRunning)
            return;

        if (!TryDeserializeSignal(managed, out int senderPeerId, out bool senderIsHost, out var candidates))
            return;

        if (senderPeerId == ActivePeerId)
            return;

        if (Settings.VerbosePacketLogging)
        {
            MelonLogger.Msg($"[P2P Signal <-] Received {candidates.Count} candidate(s) from Player {senderPeerId} (Host={senderIsHost}).");
        }

        if (Transport.ActiveRole == P2PRole.Client && senderIsHost)
        {
            Transport.AddRemoteCandidates(candidates);
            SendSignalingNow(conn);
        }
        else if (Transport.ActiveRole == P2PRole.Host && !senderIsHost)
        {
            Transport.AddRemoteCandidates(candidates);
            SendSignalingNow(conn);
        }
    }

    private static byte[] SerializeSignal(int peerId, bool isHost, List<IPEndPoint> candidates)
    {
        int count = Math.Min(candidates.Count, 12);
        var buf = new byte[7 + count * 6];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), SignalMagic);
        buf[4] = (byte)Math.Clamp(peerId, 0, 255);
        buf[5] = (byte)(isHost ? 1 : 0);
        buf[6] = (byte)count;

        for (int i = 0; i < count; i++)
        {
            var ipBytes = candidates[i].Address.GetAddressBytes();
            int off = 7 + i * 6;
            Buffer.BlockCopy(ipBytes, 0, buf, off, 4);
            BitConverter.TryWriteBytes(buf.AsSpan(off + 4, 2), (ushort)candidates[i].Port);
        }

        return buf;
    }

    private static bool TryDeserializeSignal(byte[] data, out int peerId, out bool isHost, out List<IPEndPoint> candidates)
    {
        peerId = 0;
        isHost = false;
        candidates = new List<IPEndPoint>();

        if (data.Length < 7) return false;
        if (BitConverter.ToUInt32(data, 0) != SignalMagic) return false;

        peerId = data[4];
        isHost = data[5] != 0;
        int count = data[6];

        if (data.Length < 7 + count * 6) return false;

        for (int i = 0; i < count; i++)
        {
            int off = 7 + i * 6;
            var ip = new IPAddress(data.AsSpan(off, 4));
            int port = BitConverter.ToUInt16(data, off + 4);
            if (port > 0)
            {
                candidates.Add(new IPEndPoint(ip, port));
            }
        }

        return candidates.Count > 0;
    }
}

[HarmonyPatch(typeof(NKMultiGameInterface), nameof(NKMultiGameInterface.Update))]
internal static class NKMultiGameInterfaceUpdatePatch
{
    [HarmonyPrefix]
    private static void Prefix(NKMultiGameInterface __instance)
    {
        NKMultiBridge.OnGameInterfaceUpdatePrefix(__instance);
    }

    [HarmonyPostfix]
    private static void Postfix(NKMultiGameInterface __instance)
    {
        NKMultiBridge.OnGameInterfaceUpdatePostfix(__instance);
    }
}

[HarmonyPatch(typeof(NKMultiGameInterface), nameof(NKMultiGameInterface.Send))]
internal static class NKMultiGameInterfaceSendPatch
{
    [HarmonyPrefix]
    private static bool Prefix(NKMultiGameInterface __instance, Writable content)
    {
        return NKMultiBridge.OnGameInterfaceSendPrefix(__instance, content);
    }
}

[HarmonyPatch(typeof(NKMultiGameInterface), nameof(NKMultiGameInterface.Disconnect))]
internal static class NKMultiGameInterfaceDisconnectPatch
{
    [HarmonyPrefix]
    private static void Prefix(NKMultiGameInterface __instance)
    {
        NKMultiBridge.OnGameInterfaceDisconnect(__instance);
    }
}
