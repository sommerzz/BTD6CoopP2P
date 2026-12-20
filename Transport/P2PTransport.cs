using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MelonLoader;

namespace BTD6CoopP2P.Transport;

public enum P2PPacketType : byte
{
    Handshake = 1,
    HandshakeAck = 2,
    Ping = 3,
    Pong = 4,
    ReliableFragment = 5,
    Ack = 6,
    Disconnect = 7,
    Punch = 8
}

public readonly record struct IncomingPayload(
    IPEndPoint Sender,
    byte[] Payload
);

/// <summary>
/// Zero-dependency Reliable-Ordered UDP transport layer for BTD6 Co-op featuring:
/// - Instant background-thread Ping/Pong and ACK replies (immune to Unity frame hitches)
/// - Automatic LAN detection, LAN broadcast discovery, and optional STUN bypass
/// - Guaranteed in-order delivery (sequence numbers, ACKs, automatic retransmission)
/// - Automatic fragmentation and reassembly for large sync packets (> 1100 bytes)
/// - Detailed RTT/jitter telemetry for the toggleable stats HUD
/// </summary>
public sealed class P2PTransport : IDisposable
{
    private const uint MagicHeader = 0x42544436; // "BTD6"
    private const int MaxFragmentPayloadBytes = 1100;
    private const long RetransmitIntervalMs = 60;
    private const long PeerTimeoutMs = 15_000;

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private readonly ConcurrentQueue<(IPEndPoint Sender, byte[] Raw)> _rawInbox = new();
    private readonly Dictionary<string, PeerState> _peers = new();
    private readonly HashSet<IPEndPoint> _punchCandidates = new();

    private IPEndPoint? _hostEndPoint;
    private bool _clientConnected;
    private long _lastPunchAttemptMs;
    private int _preferredBroadcastPort = 27066;
    private uint _sessionId;

    public P2PRole ActiveRole { get; private set; } = P2PRole.Disabled;
    public bool IsRunning => _udp != null;
    public bool IsConnected => ActiveRole == P2PRole.Host ? _peers.Count > 0 : _clientConnected;
    public int LocalPort { get; private set; }
    public IPEndPoint? PublicEndPoint { get; private set; }

    // Live Ping / Jitter telemetry
    public double LastPingMs { get; private set; } = -1;       // EMA smoothed RTT
    public double LatestPingSampleMs { get; private set; } = -1;
    public double MinPingMs { get; private set; } = -1;
    public double MaxPingMs { get; private set; } = -1;
    public double JitterMs { get; private set; }

    public int ConnectedPeerCount => _peers.Count;
    public long PacketsSent { get; private set; }
    public long PacketsReceived { get; private set; }
    public long Retransmissions { get; private set; }

    public IPEndPoint? PrimaryPeerEndPoint
    {
        get
        {
            if (ActiveRole == P2PRole.Client)
                return _hostEndPoint;

            foreach (var p in _peers.Values)
                return p.EndPoint;
            return null;
        }
    }

    public bool IsLanConnection
    {
        get
        {
            if (!IsConnected) return false;
            if (ActiveRole == P2PRole.Client)
                return _hostEndPoint != null && IsPrivateLanAddress(_hostEndPoint.Address);

            if (_peers.Count == 0) return false;
            foreach (var p in _peers.Values)
            {
                if (!IsPrivateLanAddress(p.EndPoint.Address))
                    return false;
            }
            return true;
        }
    }

    public static bool IsPrivateLanAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        // 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 169.254.0.0/16
        return b[0] == 10 ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
               (b[0] == 192 && b[1] == 168) ||
               (b[0] == 169 && b[1] == 254);
    }

    public void StartHost(int preferredPort)
    {
        Stop();
        _preferredBroadcastPort = preferredPort;

        try
        {
            _udp = new UdpClient(preferredPort);
        }
        catch (SocketException)
        {
            _udp = new UdpClient(0);
        }

        ConfigureSocket(_udp);
        _sessionId = (uint)Random.Shared.Next(1, int.MaxValue);
        LocalPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        ActiveRole = P2PRole.Host;
        StartReceiveLoop();

        if (!Settings.LanOnlyBypassStun)
        {
            QueryStunServersAsync();
        }

        MelonLogger.Msg($"[P2P] Host started on UDP port {LocalPort}{(Settings.LanOnlyBypassStun ? " (LAN-Only, STUN bypassed)" : "")}.");
    }

    public void StartClient(string? hostIp = null, int port = 0)
    {
        Stop();
        _preferredBroadcastPort = port > 0 ? port : (int)Settings.Port;

        _udp = new UdpClient(0);
        ConfigureSocket(_udp);
        _sessionId = (uint)Random.Shared.Next(1, int.MaxValue);
        LocalPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        ActiveRole = P2PRole.Client;
        _clientConnected = false;
        StartReceiveLoop();

        if (!Settings.LanOnlyBypassStun)
        {
            QueryStunServersAsync();
        }

        if (!string.IsNullOrWhiteSpace(hostIp) && port > 0)
        {
            if (!IPAddress.TryParse(hostIp, out var ip))
            {
                var addresses = Dns.GetHostAddresses(hostIp);
                ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                     ?? throw new ArgumentException($"Could not resolve IPv4 address for '{hostIp}'.");
            }

            var ep = new IPEndPoint(ip, port);
            _hostEndPoint = ep;
            AddRemoteCandidates(new[] { ep });
            MelonLogger.Msg($"[P2P] Client connecting to {ep}...");
        }
        else
        {
            // Also send an immediate local subnet broadcast handshake for ultra-fast LAN discovery!
            try
            {
                SendControl(new IPEndPoint(IPAddress.Broadcast, _preferredBroadcastPort), P2PPacketType.Handshake, BitConverter.GetBytes(_sessionId));
            }
            catch { }

            MelonLogger.Msg($"[P2P] Auto-Client ready on local UDP port {LocalPort}. Searching on LAN + lobby...");
        }
    }

    public void AddRemoteCandidates(IEnumerable<IPEndPoint> candidates)
    {
        if (!IsRunning) return;

        bool addedAny = false;
        foreach (var ep in candidates)
        {
            if (ep.Port <= 0) continue;
            if (IPAddress.IsLoopback(ep.Address) && !ep.Address.Equals(IPAddress.Loopback))
                continue;
            if (Settings.LanOnlyBypassStun && !IsPrivateLanAddress(ep.Address))
                continue;

            if (_punchCandidates.Add(ep))
            {
                addedAny = true;
                if (Settings.VerbosePacketLogging)
                {
                    MelonLogger.Msg($"[P2P] Added remote candidate: {ep}");
                }
            }
        }

        if (addedAny)
        {
            SendPunchToCandidates();
        }
    }

    /// <summary>
    /// Returns reachable IPv4 endpoints with private LAN addresses prioritized FIRST
    /// so LAN peers always connect over local Ethernet/Wi-Fi instead of NAT hairpinning.
    /// </summary>
    public List<IPEndPoint> GetAdvertiseCandidates()
    {
        var lanList = new List<IPEndPoint>();
        var otherList = new List<IPEndPoint>();
        if (!IsRunning || LocalPort <= 0) return lanList;

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;

                    var ep = new IPEndPoint(ua.Address, LocalPort);
                    if (IsPrivateLanAddress(ua.Address))
                    {
                        if (!lanList.Contains(ep)) lanList.Add(ep);
                    }
                    else if (!Settings.LanOnlyBypassStun)
                    {
                        if (!otherList.Contains(ep)) otherList.Add(ep);
                    }
                }
            }
        }
        catch { }

        if (!Settings.LanOnlyBypassStun && PublicEndPoint != null && !otherList.Contains(PublicEndPoint))
        {
            otherList.Add(PublicEndPoint);
        }

        lanList.AddRange(otherList);
        return lanList;
    }

    public void Stop()
    {
        if (_udp == null) return;

        try
        {
            foreach (var peer in _peers.Values)
            {
                SendControl(peer.EndPoint, P2PPacketType.Disconnect, Array.Empty<byte>());
            }
        }
        catch { }

        _cts?.Cancel();
        _udp.Close();
        _udp.Dispose();
        _udp = null;
        _cts = null;
        _hostEndPoint = null;
        _clientConnected = false;
        PublicEndPoint = null;
        LocalPort = 0;
        _peers.Clear();
        _punchCandidates.Clear();
        while (_rawInbox.TryDequeue(out _)) { }

        ActiveRole = P2PRole.Disabled;
        ResetTelemetry();
        MelonLogger.Msg("[P2P] Transport stopped.");
    }

    private void ResetTelemetry()
    {
        LastPingMs = -1;
        LatestPingSampleMs = -1;
        MinPingMs = -1;
        MaxPingMs = -1;
        JitterMs = 0;
        PacketsSent = 0;
        PacketsReceived = 0;
        Retransmissions = 0;
    }

    public void SendGamePayload(byte[] payload)
    {
        if (!IsRunning || payload.Length == 0) return;

        if (ActiveRole == P2PRole.Client)
        {
            if (_hostEndPoint != null && _peers.TryGetValue(_hostEndPoint.ToString(), out var hostPeer))
            {
                EnqueueReliableMessage(hostPeer, payload);
            }
        }
        else if (ActiveRole == P2PRole.Host)
        {
            foreach (var peer in _peers.Values)
            {
                EnqueueReliableMessage(peer, payload);
            }
        }
    }

    public void SendPing()
    {
        if (!IsRunning) return;

        var timestampBytes = BitConverter.GetBytes(_clock.ElapsedMilliseconds);
        foreach (var peer in _peers.Values)
        {
            SendControl(peer.EndPoint, P2PPacketType.Ping, timestampBytes);
        }
    }

    public void PollMainThread(Action<IncomingPayload> onGamePayload)
    {
        if (!IsRunning) return;

        var now = _clock.ElapsedMilliseconds;

        // Periodically send punch/handshake probes while connecting
        if (now - _lastPunchAttemptMs >= 400)
        {
            if (ActiveRole == P2PRole.Client && !_clientConnected)
            {
                SendPunchToCandidates();
                // Also try LAN broadcast discovery if no host yet
                if (_punchCandidates.Count == 0 || Settings.LanOnlyBypassStun)
                {
                    try { SendControl(new IPEndPoint(IPAddress.Broadcast, _preferredBroadcastPort), P2PPacketType.Handshake, BitConverter.GetBytes(_sessionId)); } catch { }
                }
            }
            else if (ActiveRole == P2PRole.Host && _peers.Count == 0 && _punchCandidates.Count > 0)
            {
                SendPunchToCandidates();
            }
        }

        // 1. Process incoming UDP packets
        while (_rawInbox.TryDequeue(out var item))
        {
            ProcessRawPacket(item.Sender, item.Raw, now, onGamePayload);
        }

        // 2. Retransmit unacked reliable packets and check peer timeouts
        long retransmitMs = IsLanConnection ? 35 : RetransmitIntervalMs;
        List<string>? timedOutPeers = null;

        foreach (var (key, peer) in _peers)
        {
            if (now - peer.LastSeenMs > PeerTimeoutMs)
            {
                timedOutPeers ??= new List<string>();
                timedOutPeers.Add(key);
                continue;
            }

            foreach (var pending in peer.InFlight.Values)
            {
                if (now - pending.LastSentMs >= retransmitMs)
                {
                    SendRawBytes(peer.EndPoint, pending.WirePacket);
                    pending.LastSentMs = now;
                    Retransmissions++;
                }
            }
        }

        if (timedOutPeers != null)
        {
            foreach (var key in timedOutPeers)
            {
                _peers.Remove(key);
                MelonLogger.Warning($"[P2P] Peer timed out and disconnected: {key}");
                if (ActiveRole == P2PRole.Client && _hostEndPoint?.ToString() == key)
                {
                    _clientConnected = false;
                    _hostEndPoint = null;
                }
            }
        }
    }

    private void ProcessRawPacket(IPEndPoint sender, byte[] buffer, long now, Action<IncomingPayload> onGamePayload)
    {
        if (StunClient.IsStunPacket(buffer))
        {
            if (StunClient.TryParseBindingResponse(buffer, out var mapped) && mapped != null)
            {
                if (PublicEndPoint == null || !PublicEndPoint.Equals(mapped))
                {
                    PublicEndPoint = mapped;
                    MelonLogger.Msg($"[P2P] STUN discovered public endpoint: {PublicEndPoint}");
                }
            }
            return;
        }

        if (buffer.Length < 5) return;
        if (BitConverter.ToUInt32(buffer, 0) != MagicHeader) return;

        var type = (P2PPacketType)buffer[4];
        var key = sender.ToString();

        if (_peers.TryGetValue(key, out var existingPeer))
        {
            existingPeer.LastSeenMs = now;
        }

        switch (type)
        {
            case P2PPacketType.Punch:
            {
                if (ActiveRole == P2PRole.Host)
                {
                    uint remoteSession = buffer.Length >= 9 ? BitConverter.ToUInt32(buffer, 5) : 0;
                    var peer = GetOrResetPeer(sender, now, remoteSession);
                    peer.LastSeenMs = now;
                    SendControl(sender, P2PPacketType.HandshakeAck, BitConverter.GetBytes(_sessionId));
                }
                else if (ActiveRole == P2PRole.Client && !_clientConnected)
                {
                    SendControl(sender, P2PPacketType.Handshake, BitConverter.GetBytes(_sessionId));
                }
                break;
            }

            case P2PPacketType.Handshake when ActiveRole == P2PRole.Host:
            {
                uint remoteSession = buffer.Length >= 9 ? BitConverter.ToUInt32(buffer, 5) : 0;
                bool isNew = !_peers.TryGetValue(key, out var prev) || (remoteSession != 0 && prev.RemoteSessionId != remoteSession);
                var peer = GetOrResetPeer(sender, now, remoteSession);
                peer.LastSeenMs = now;
                SendControl(sender, P2PPacketType.HandshakeAck, BitConverter.GetBytes(_sessionId));
                if (isNew)
                {
                    string lanTag = IsPrivateLanAddress(sender.Address) ? " [LAN]" : "";
                    MelonLogger.Msg($"[P2P] Peer connected: {sender}{lanTag} (total: {_peers.Count})");
                    SendPing();
                }
                break;
            }

            case P2PPacketType.HandshakeAck when ActiveRole == P2PRole.Client:
            {
                uint remoteSession = buffer.Length >= 9 ? BitConverter.ToUInt32(buffer, 5) : 0;
                bool sessionChanged = _peers.TryGetValue(key, out var existingHost) &&
                                      remoteSession != 0 && existingHost.RemoteSessionId != remoteSession;
                bool shouldSwitchToLan = _clientConnected && _hostEndPoint != null &&
                                         !IsPrivateLanAddress(_hostEndPoint.Address) &&
                                         IsPrivateLanAddress(sender.Address);

                if (!_clientConnected || shouldSwitchToLan || sessionChanged)
                {
                    if (shouldSwitchToLan && _hostEndPoint != null)
                    {
                        _peers.Remove(_hostEndPoint.ToString());
                    }

                    _hostEndPoint = sender;
                    _clientConnected = true;
                    var hostPeer = GetOrResetPeer(sender, now, remoteSession);
                    hostPeer.LastSeenMs = now;
                    string lanTag = IsPrivateLanAddress(sender.Address) ? " [LAN]" : "";
                    MelonLogger.Msg($"[P2P] Connected to Host automatically via {sender}{lanTag}!");
                    SendPing();
                }
                break;
            }

            case P2PPacketType.Ping:
            {
                // Already answered immediately on the background UDP receive thread
                break;
            }

            case P2PPacketType.Pong:
            {
                if (buffer.Length >= 13)
                {
                    var sentTime = BitConverter.ToInt64(buffer, 5);
                    double sample = Math.Max(0.5, now - sentTime);
                    LatestPingSampleMs = sample;

                    if (LastPingMs < 0)
                    {
                        LastPingMs = sample;
                        MinPingMs = sample;
                        MaxPingMs = sample;
                        JitterMs = 0;
                    }
                    else
                    {
                        double diff = Math.Abs(sample - LastPingMs);
                        JitterMs = JitterMs * 0.8 + diff * 0.2;
                        LastPingMs = LastPingMs * 0.7 + sample * 0.3;
                        if (sample < MinPingMs) MinPingMs = sample;
                        if (sample > MaxPingMs) MaxPingMs = sample;
                    }

                    if (Settings.VerbosePacketLogging)
                    {
                        MelonLogger.Msg($"[P2P] RTT to {sender}: {sample:F1} ms (avg: {LastPingMs:F1} ms, jitter: {JitterMs:F1} ms)");
                    }
                }
                break;
            }

            case P2PPacketType.Ack:
            {
                if (buffer.Length >= 9 && _peers.TryGetValue(key, out var peer))
                {
                    var ackSeq = BitConverter.ToUInt32(buffer, 5);
                    peer.InFlight.Remove(ackSeq);
                }
                break;
            }

            case P2PPacketType.ReliableFragment:
            {
                if (buffer.Length < 17) return;
                if (!_peers.TryGetValue(key, out var peer))
                {
                    peer = GetOrCreatePeer(sender, now);
                    if (ActiveRole == P2PRole.Client && !_clientConnected)
                    {
                        _hostEndPoint = sender;
                        _clientConnected = true;
                    }
                }

                var seq = BitConverter.ToUInt32(buffer, 5);
                var msgId = BitConverter.ToUInt32(buffer, 9);
                var fragIndex = BitConverter.ToUInt16(buffer, 13);
                var fragCount = BitConverter.ToUInt16(buffer, 15);

                if (seq < peer.NextExpectedSeq || peer.ReceiveBuffer.ContainsKey(seq))
                    return;

                var fragPayload = new byte[buffer.Length - 17];
                if (fragPayload.Length > 0)
                {
                    Buffer.BlockCopy(buffer, 17, fragPayload, 0, fragPayload.Length);
                }

                peer.ReceiveBuffer[seq] = new FragmentEntry(msgId, fragIndex, fragCount, fragPayload);

                while (peer.ReceiveBuffer.TryGetValue(peer.NextExpectedSeq, out var entry))
                {
                    peer.ReceiveBuffer.Remove(peer.NextExpectedSeq);
                    peer.NextExpectedSeq++;

                    byte[]? completeMessage = AssembleMessage(peer, entry);
                    if (completeMessage != null)
                    {
                        PacketsReceived++;

                        if (ActiveRole == P2PRole.Host)
                        {
                            foreach (var other in _peers.Values)
                            {
                                if (!other.EndPoint.Equals(sender))
                                {
                                    EnqueueReliableMessage(other, completeMessage);
                                }
                            }
                        }

                        onGamePayload(new IncomingPayload(sender, completeMessage));
                    }
                }
                break;
            }

            case P2PPacketType.Disconnect:
            {
                if (_peers.Remove(key))
                {
                    MelonLogger.Msg($"[P2P] Peer disconnected: {sender}");
                }
                if (ActiveRole == P2PRole.Client && _hostEndPoint?.ToString() == key)
                {
                    _clientConnected = false;
                    _hostEndPoint = null;
                }
                break;
            }
        }
    }

    private void SendPunchToCandidates()
    {
        _lastPunchAttemptMs = _clock.ElapsedMilliseconds;
        var packetType = ActiveRole == P2PRole.Client ? P2PPacketType.Handshake : P2PPacketType.Punch;
        var sessionBytes = BitConverter.GetBytes(_sessionId);

        foreach (var candidate in _punchCandidates)
        {
            SendControl(candidate, packetType, sessionBytes);
        }
    }

    private void QueryStunServersAsync()
    {
        var udp = _udp;
        if (udp == null) return;

        Task.Run(async () =>
        {
            foreach (var (host, port) in StunClient.DefaultServers)
            {
                try
                {
                    var ips = await Dns.GetHostAddressesAsync(host);
                    var ipv4 = ips.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (ipv4 != null && _udp == udp)
                    {
                        var req = StunClient.CreateBindingRequest();
                        udp.Send(req, req.Length, new IPEndPoint(ipv4, port));
                    }
                }
                catch { }
            }
        });
    }

    private static byte[]? AssembleMessage(PeerState peer, FragmentEntry entry)
    {
        if (entry.FragCount <= 1)
            return entry.Data;

        if (!peer.PendingAssemblies.TryGetValue(entry.MessageId, out var assembly))
        {
            assembly = new FragmentAssembly(entry.FragCount);
            peer.PendingAssemblies[entry.MessageId] = assembly;
        }

        if (entry.FragIndex < assembly.Parts.Length && assembly.Parts[entry.FragIndex] == null)
        {
            assembly.Parts[entry.FragIndex] = entry.Data;
            assembly.ReceivedCount++;
        }

        if (assembly.ReceivedCount < assembly.Parts.Length)
            return null;

        peer.PendingAssemblies.Remove(entry.MessageId);

        var totalLen = 0;
        foreach (var part in assembly.Parts)
            totalLen += part!.Length;

        var combined = new byte[totalLen];
        var offset = 0;
        foreach (var part in assembly.Parts)
        {
            Buffer.BlockCopy(part!, 0, combined, offset, part!.Length);
            offset += part.Length;
        }

        return combined;
    }

    private void EnqueueReliableMessage(PeerState peer, byte[] payload)
    {
        var now = _clock.ElapsedMilliseconds;
        var msgId = peer.NextMessageId++;
        var fragCount = (ushort)Math.Max(1, (payload.Length + MaxFragmentPayloadBytes - 1) / MaxFragmentPayloadBytes);

        for (ushort i = 0; i < fragCount; i++)
        {
            var offset = i * MaxFragmentPayloadBytes;
            var len = Math.Min(MaxFragmentPayloadBytes, payload.Length - offset);
            var seq = peer.NextSendSeq++;

            var wire = new byte[17 + len];
            BitConverter.TryWriteBytes(wire.AsSpan(0, 4), MagicHeader);
            wire[4] = (byte)P2PPacketType.ReliableFragment;
            BitConverter.TryWriteBytes(wire.AsSpan(5, 4), seq);
            BitConverter.TryWriteBytes(wire.AsSpan(9, 4), msgId);
            BitConverter.TryWriteBytes(wire.AsSpan(13, 2), i);
            BitConverter.TryWriteBytes(wire.AsSpan(15, 2), fragCount);
            Buffer.BlockCopy(payload, offset, wire, 17, len);

            peer.InFlight[seq] = new PendingPacket(wire, now);
            SendRawBytes(peer.EndPoint, wire);
        }

        PacketsSent++;
    }

    private void SendControl(IPEndPoint target, P2PPacketType type, byte[] data)
    {
        var wire = new byte[5 + data.Length];
        BitConverter.TryWriteBytes(wire.AsSpan(0, 4), MagicHeader);
        wire[4] = (byte)type;
        if (data.Length > 0)
        {
            Buffer.BlockCopy(data, 0, wire, 5, data.Length);
        }
        SendRawBytes(target, wire);
    }

    private void SendRawBytes(IPEndPoint target, byte[] wire)
    {
        if (_udp == null) return;
        try
        {
            _udp.Send(wire, wire.Length, target);
        }
        catch (Exception ex)
        {
            if (Settings.VerbosePacketLogging)
            {
                MelonLogger.Warning($"[P2P] Send error to {target}: {ex.Message}");
            }
        }
    }

    private PeerState GetOrCreatePeer(IPEndPoint endPoint, long now)
    {
        var key = endPoint.ToString();
        if (!_peers.TryGetValue(key, out var peer))
        {
            peer = new PeerState(endPoint, now, 0);
            _peers[key] = peer;
        }
        return peer;
    }

    private PeerState GetOrResetPeer(IPEndPoint endPoint, long now, uint remoteSessionId)
    {
        var key = endPoint.ToString();
        if (!_peers.TryGetValue(key, out var peer) || (remoteSessionId != 0 && peer.RemoteSessionId != remoteSessionId))
        {
            peer = new PeerState(endPoint, now, remoteSessionId);
            _peers[key] = peer;
        }
        return peer;
    }

    private void StartReceiveLoop()
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var udp = _udp!;

        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var result = await udp.ReceiveAsync(token);
                    var buf = result.Buffer;
                    var remote = result.RemoteEndPoint;

                    // Reply to Ping and ACK ReliableFragment immediately on the background thread
                    if (buf.Length >= 5 && BitConverter.ToUInt32(buf, 0) == MagicHeader)
                    {
                        var pktType = (P2PPacketType)buf[4];
                        if (pktType == P2PPacketType.Ping && buf.Length >= 13)
                        {
                            var pong = new byte[13];
                            BitConverter.TryWriteBytes(pong.AsSpan(0, 4), MagicHeader);
                            pong[4] = (byte)P2PPacketType.Pong;
                            Buffer.BlockCopy(buf, 5, pong, 5, 8);
                            try { udp.Send(pong, pong.Length, remote); } catch { }
                        }
                        else if (pktType == P2PPacketType.ReliableFragment && buf.Length >= 9)
                        {
                            var ack = new byte[9];
                            BitConverter.TryWriteBytes(ack.AsSpan(0, 4), MagicHeader);
                            ack[4] = (byte)P2PPacketType.Ack;
                            Buffer.BlockCopy(buf, 5, ack, 5, 4);
                            try { udp.Send(ack, ack.Length, remote); } catch { }
                        }
                    }

                    _rawInbox.Enqueue((remote, buf));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    // Ignore Windows ICMP Port Unreachable on UDP sockets
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[P2P] Receive error: {ex.Message}");
                }
            }
        }, token);
    }

    private static void ConfigureSocket(UdpClient udp)
    {
        try
        {
            udp.EnableBroadcast = true;
            udp.Client.SendBufferSize = 256 * 1024;
            udp.Client.ReceiveBufferSize = 256 * 1024;
        }
        catch { }

        try
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch { }
    }

    public void Dispose() => Stop();

    private sealed class PeerState
    {
        public IPEndPoint EndPoint { get; }
        public long LastSeenMs { get; set; }
        public uint RemoteSessionId { get; }
        public uint NextSendSeq { get; set; } = 1;
        public uint NextExpectedSeq { get; set; } = 1;
        public uint NextMessageId { get; set; } = 1;
        public Dictionary<uint, PendingPacket> InFlight { get; } = new();
        public SortedDictionary<uint, FragmentEntry> ReceiveBuffer { get; } = new();
        public Dictionary<uint, FragmentAssembly> PendingAssemblies { get; } = new();

        public PeerState(IPEndPoint endPoint, long now, uint remoteSessionId)
        {
            EndPoint = endPoint;
            LastSeenMs = now;
            RemoteSessionId = remoteSessionId;
        }
    }

    private sealed class PendingPacket
    {
        public byte[] WirePacket { get; }
        public long LastSentMs { get; set; }

        public PendingPacket(byte[] wirePacket, long lastSentMs)
        {
            WirePacket = wirePacket;
            LastSentMs = lastSentMs;
        }
    }

    private readonly record struct FragmentEntry(uint MessageId, ushort FragIndex, ushort FragCount, byte[] Data);

    private sealed class FragmentAssembly
    {
        public byte[]?[] Parts { get; }
        public int ReceivedCount { get; set; }

        public FragmentAssembly(int count)
        {
            Parts = new byte[count][];
        }
    }
}
