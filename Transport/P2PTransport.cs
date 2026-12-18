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
/// Null-avhengighets Reliable-Ordered UDP-transportlag for BTD6 Co-op med:
/// - Automatisk STUN-oppdagelse av offentlig IP:Port + UDP hole punching
/// - Garantert rekkefølge og levering (sekvensnummer, ACK, retransmisjon)
/// - Automatisk fragmentering og sammensetting for store sync-pakker (> 1100 bytes)
/// - Host fungerer som stjerne-relay for 2-4 spillere
/// </summary>
public sealed class P2PTransport : IDisposable
{
    private const uint MagicHeader = 0x42544436; // "BTD6"
    private const int MaxFragmentPayloadBytes = 1100;
    private const long RetransmitIntervalMs = 45;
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

    public P2PRole ActiveRole { get; private set; } = P2PRole.Disabled;
    public bool IsRunning => _udp != null;
    public bool IsConnected => ActiveRole == P2PRole.Host ? _peers.Count > 0 : _clientConnected;
    public int LocalPort { get; private set; }
    public IPEndPoint? PublicEndPoint { get; private set; }
    public double LastPingMs { get; private set; } = -1;
    public int ConnectedPeerCount => _peers.Count;
    public long PacketsSent { get; private set; }
    public long PacketsReceived { get; private set; }
    public long Retransmissions { get; private set; }

    public void StartHost(int preferredPort)
    {
        Stop();

        try
        {
            _udp = new UdpClient(preferredPort);
        }
        catch (SocketException)
        {
            // Hvis porten er opptatt (f.eks. to instanser på samme PC), velg en ledig port
            _udp = new UdpClient(0);
        }

        ConfigureSocket(_udp);
        LocalPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        ActiveRole = P2PRole.Host;
        StartReceiveLoop();
        QueryStunServersAsync();

        MelonLogger.Msg($"[P2P] Host startet på UDP port {LocalPort}.");
    }

    public void StartClient(string? hostIp = null, int port = 0)
    {
        Stop();

        _udp = new UdpClient(0);
        ConfigureSocket(_udp);
        LocalPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        ActiveRole = P2PRole.Client;
        _clientConnected = false;
        StartReceiveLoop();
        QueryStunServersAsync();

        if (!string.IsNullOrWhiteSpace(hostIp) && port > 0)
        {
            if (!IPAddress.TryParse(hostIp, out var ip))
            {
                var addresses = Dns.GetHostAddresses(hostIp);
                ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                     ?? throw new ArgumentException($"Kunne ikke finne IPv4-adresse for '{hostIp}'.");
            }

            var ep = new IPEndPoint(ip, port);
            _hostEndPoint = ep;
            AddRemoteCandidates(new[] { ep });
            MelonLogger.Msg($"[P2P] Client kobler til {ep}...");
        }
        else
        {
            MelonLogger.Msg($"[P2P] Auto-Client klar på lokal UDP port {LocalPort}. Venter på Host-kandidater fra lobbyen...");
        }
    }

    /// <summary>
    /// Legger til kandidat-adresser (LAN, Tailscale, STUN offentlig IP:Port) mottatt via NK-lobbyen
    /// og sender umiddelbart UDP hole-punch / handshake-pakker.
    /// </summary>
    public void AddRemoteCandidates(IEnumerable<IPEndPoint> candidates)
    {
        if (!IsRunning) return;

        bool addedAny = false;
        foreach (var ep in candidates)
        {
            if (ep.Port <= 0 || IPAddress.IsLoopback(ep.Address))
            {
                // Tillat loopback kun hvis det er eksplisitt 127.0.0.1 for lokal testing
                if (!ep.Address.Equals(IPAddress.Loopback))
                    continue;
            }

            if (_punchCandidates.Add(ep))
            {
                addedAny = true;
                if (Settings.VerbosePacketLogging)
                {
                    MelonLogger.Msg($"[P2P] La til kandidat: {ep}");
                }
            }
        }

        if (addedAny)
        {
            SendPunchToCandidates();
        }
    }

    /// <summary>
    /// Returnerer alle våre nåbare IPv4-endepunkter (STUN offentlig IP:Port + LAN/Tailscale/ZeroTier).
    /// </summary>
    public List<IPEndPoint> GetAdvertiseCandidates()
    {
        var list = new List<IPEndPoint>();
        if (!IsRunning || LocalPort <= 0) return list;

        if (PublicEndPoint != null)
        {
            list.Add(PublicEndPoint);
        }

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
                    if (!list.Contains(ep))
                    {
                        list.Add(ep);
                    }
                }
            }
        }
        catch
        {
            // Ignorer nettverksgrensesnitt-feil
        }

        return list;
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
        catch
        {
            // Ignorer feil under nedstenging
        }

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
        LastPingMs = -1;
        PacketsSent = 0;
        PacketsReceived = 0;
        Retransmissions = 0;
        MelonLogger.Msg("[P2P] Transport stoppet.");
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

        // Send periodiske punch/handshake-pakker til kandidater så lenge vi ikke er ferdig tilkoblet
        if (_punchCandidates.Count > 0 && now - _lastPunchAttemptMs >= 500)
        {
            if (ActiveRole == P2PRole.Client && !_clientConnected)
            {
                SendPunchToCandidates();
            }
            else if (ActiveRole == P2PRole.Host && _peers.Count == 0)
            {
                SendPunchToCandidates();
            }
        }

        // 1. Prosesser alle innkommende UDP-pakker
        while (_rawInbox.TryDequeue(out var item))
        {
            ProcessRawPacket(item.Sender, item.Raw, now, onGamePayload);
        }

        // 2. Retransmitter ubesvarte reliable-pakker og sjekk timeout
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
                if (now - pending.LastSentMs >= RetransmitIntervalMs)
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
                MelonLogger.Warning($"[P2P] Peer fikk timeout og ble koblet fra: {key}");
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
        // Sjekk om det er et STUN-svar (offentlig NAT-adresse)
        if (StunClient.IsStunPacket(buffer))
        {
            if (StunClient.TryParseBindingResponse(buffer, out var mapped) && mapped != null)
            {
                if (PublicEndPoint == null || !PublicEndPoint.Equals(mapped))
                {
                    PublicEndPoint = mapped;
                    MelonLogger.Msg($"[P2P] STUN fant offentlig endepunkt: {PublicEndPoint}");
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
                // Hvis vi får en Punch fra en klient som Host, svar med HandshakeAck for å åpne forbindelsen
                if (ActiveRole == P2PRole.Host)
                {
                    var peer = GetOrCreatePeer(sender, now);
                    peer.LastSeenMs = now;
                    SendControl(sender, P2PPacketType.HandshakeAck, Array.Empty<byte>());
                }
                else if (ActiveRole == P2PRole.Client && !_clientConnected)
                {
                    SendControl(sender, P2PPacketType.Handshake, Array.Empty<byte>());
                }
                break;
            }

            case P2PPacketType.Handshake when ActiveRole == P2PRole.Host:
            {
                bool isNew = !_peers.ContainsKey(key);
                var peer = GetOrCreatePeer(sender, now);
                peer.LastSeenMs = now;
                SendControl(sender, P2PPacketType.HandshakeAck, Array.Empty<byte>());
                if (isNew)
                {
                    MelonLogger.Msg($"[P2P] Peer koblet til: {sender} (totalt: {_peers.Count})");
                }
                break;
            }

            case P2PPacketType.HandshakeAck when ActiveRole == P2PRole.Client:
            {
                if (!_clientConnected)
                {
                    _hostEndPoint = sender;
                    _clientConnected = true;
                    var hostPeer = GetOrCreatePeer(sender, now);
                    hostPeer.LastSeenMs = now;
                    MelonLogger.Msg($"[P2P] Tilkoblet Host automatisk via {sender}!");
                    SendPing();
                }
                break;
            }

            case P2PPacketType.Ping:
            {
                if (buffer.Length >= 13)
                {
                    var ts = new byte[8];
                    Buffer.BlockCopy(buffer, 5, ts, 0, 8);
                    SendControl(sender, P2PPacketType.Pong, ts);
                }
                break;
            }

            case P2PPacketType.Pong:
            {
                if (buffer.Length >= 13)
                {
                    var sentTime = BitConverter.ToInt64(buffer, 5);
                    LastPingMs = Math.Max(0, now - sentTime);
                    if (Settings.VerbosePacketLogging)
                    {
                        MelonLogger.Msg($"[P2P] RTT til {sender}: {LastPingMs:F0} ms");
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

                SendControl(sender, P2PPacketType.Ack, BitConverter.GetBytes(seq));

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
                    MelonLogger.Msg($"[P2P] Peer koblet fra: {sender}");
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

        foreach (var candidate in _punchCandidates)
        {
            SendControl(candidate, packetType, Array.Empty<byte>());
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
                catch
                {
                    // Prøv neste STUN-server
                }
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
                MelonLogger.Warning($"[P2P] Sendefeil til {target}: {ex.Message}");
            }
        }
    }

    private PeerState GetOrCreatePeer(IPEndPoint endPoint, long now)
    {
        var key = endPoint.ToString();
        if (!_peers.TryGetValue(key, out var peer))
        {
            peer = new PeerState(endPoint, now);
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
                    _rawInbox.Enqueue((result.RemoteEndPoint, result.Buffer));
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
                    // Ignorer Windows ICMP Port Unreachable på UDP
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[P2P] Mottaksfeil: {ex.Message}");
                }
            }
        }, token);
    }

    private static void ConfigureSocket(UdpClient udp)
    {
        try
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch
        {
            // Ignorer
        }
    }

    public void Dispose() => Stop();

    private sealed class PeerState
    {
        public IPEndPoint EndPoint { get; }
        public long LastSeenMs { get; set; }
        public uint NextSendSeq { get; set; } = 1;
        public uint NextExpectedSeq { get; set; } = 1;
        public uint NextMessageId { get; set; } = 1;
        public Dictionary<uint, PendingPacket> InFlight { get; } = new();
        public SortedDictionary<uint, FragmentEntry> ReceiveBuffer { get; } = new();
        public Dictionary<uint, FragmentAssembly> PendingAssemblies { get; } = new();

        public PeerState(IPEndPoint endPoint, long now)
        {
            EndPoint = endPoint;
            LastSeenMs = now;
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
