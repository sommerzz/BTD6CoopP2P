using BTD_Mod_Helper;
using BTD6CoopP2P;
using BTD6CoopP2P.Patches;
using BTD6CoopP2P.Transport;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(BTD6CoopP2PMod), ModHelperData.Name, ModHelperData.Version, ModHelperData.Author)]
[assembly: MelonGame("Ninja Kiwi", "BloonsTD6")]

namespace BTD6CoopP2P;

public class BTD6CoopP2PMod : BloonsTD6Mod
{
    private readonly P2PTransport _transport = new();
    private float _pingTimer;
    private P2PRole _lastAppliedRole = P2PRole.Auto;
    private bool _showStatsHud;

    public override void OnApplicationStart()
    {
        NKMultiBridge.Transport = _transport;
        MelonLogger.Msg($"{ModHelperData.Name} v{ModHelperData.Version} loaded! Mode: {(P2PRole)Settings.Role} (Press F8 to toggle Ping Stats)");
        ApplyManualRoleSettings();
    }

    public override void OnUpdate()
    {
        if (Settings.ToggleStatsKey.JustPressed())
        {
            _showStatsHud = !_showStatsHud;
        }

        if ((P2PRole)Settings.Role != _lastAppliedRole)
        {
            ApplyManualRoleSettings();
        }

        if (!_transport.IsRunning)
            return;

        _transport.PollMainThread(NKMultiBridge.HandleIncomingP2PPayload);

        // Ping every 0.5s for responsive live RTT/jitter stats (tiny 13-byte UDP packet)
        _pingTimer += Time.unscaledDeltaTime;
        if (_pingTimer >= 0.5f)
        {
            _pingTimer = 0f;
            _transport.SendPing();
        }
    }

    public override void OnGUI()
    {
        if (!_showStatsHud)
            return;

        if (!_transport.IsRunning)
        {
            GUI.Box(new Rect(14, 14, 340, 48),
                $"BTD6 Co-op P2P v{ModHelperData.Version}  [F8 to hide]\nStatus: Idle (waiting for Co-op lobby)");
            return;
        }

        string modeBadge = LockstepLatencyHelper.IsLanTurboActive
            ? "LAN TURBO"
            : (_transport.IsLanConnection ? "LAN P2P" : "INTERNET P2P");
        string connState = _transport.IsConnected ? "CONNECTED" : "CONNECTING...";
        string peerInfo = _transport.PrimaryPeerEndPoint != null
            ? _transport.PrimaryPeerEndPoint.ToString()
            : "searching...";

        string pingLine = _transport.LastPingMs >= 0
            ? $"Ping: {_transport.LatestPingSampleMs:F1} ms (avg {_transport.LastPingMs:F1} | min {_transport.MinPingMs:F1} | max {_transport.MaxPingMs:F1} | jitter {_transport.JitterMs:F1} ms)"
            : "Ping: measuring...";

        string lockstepLine = LockstepLatencyHelper.CurrentInputDelayMs > 0
            ? $"Lockstep: InputDelay {LockstepLatencyHelper.CurrentInputDelayMs:F0} ms ({LockstepLatencyHelper.CurrentInputDelaySteps} steps) | Signoff: {LockstepLatencyHelper.EffectiveSignoffHz:F0} Hz"
            : "Lockstep: in lobby (match not started)";

        string trafficLine = $"Packets: TX {_transport.PacketsSent} | RX {_transport.PacketsReceived} | Retransmits: {_transport.Retransmissions} | Bypassed NK: {NKMultiBridge.InterceptedOutCount + NKMultiBridge.InjectedInCount}";

        string roleHeader = _transport.ActiveRole == P2PRole.Host
            ? $"HOST :{_transport.LocalPort} ({_transport.ConnectedPeerCount} peer) -> {peerInfo}"
            : $"CLIENT -> {peerInfo}";

        string text =
            $"BTD6 Co-op P2P v{ModHelperData.Version} [{modeBadge}] [{connState}]  (F8 to hide)\n" +
            $"{roleHeader}\n" +
            $"{pingLine}\n" +
            $"{lockstepLine}\n" +
            $"{trafficLine}";

        GUI.Box(new Rect(14, 14, 560, 96), text);
    }

    public override void OnApplicationQuit()
    {
        _transport.Dispose();
    }

    private void ApplyManualRoleSettings()
    {
        _lastAppliedRole = Settings.Role;

        try
        {
            switch ((P2PRole)Settings.Role)
            {
                case P2PRole.Auto:
                    _transport.Stop();
                    break;
                case P2PRole.Host:
                    _transport.StartHost(Settings.Port);
                    break;
                case P2PRole.Client:
                    _transport.StartClient(Settings.HostAddress, Settings.Port);
                    break;
                case P2PRole.Disabled:
                default:
                    _transport.Stop();
                    break;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[P2P] Failed to start mode {_lastAppliedRole}: {ex.Message}");
            _transport.Stop();
        }
    }
}
