using BTD_Mod_Helper;
using BTD6CoopP2P;
using BTD6CoopP2P.Patches;
using BTD6CoopP2P.Transport;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(BTD6CoopP2PMod), ModHelperData.Name, ModHelperData.Version, ModHelperData.RepoOwner)]
[assembly: MelonGame("Ninja Kiwi", "BloonsTD6")]

namespace BTD6CoopP2P;

public class BTD6CoopP2PMod : BloonsTD6Mod
{
    private readonly P2PTransport _transport = new();
    private float _pingTimer;
    private P2PRole _lastAppliedRole = P2PRole.Auto;

    public override void OnApplicationStart()
    {
        NKMultiBridge.Transport = _transport;
        MelonLogger.Msg($"{ModHelperData.Name} v{ModHelperData.Version} loaded! Mode: {(P2PRole)Settings.Role}");
        ApplyManualRoleSettings();
    }

    public override void OnUpdate()
    {
        if ((P2PRole)Settings.Role != _lastAppliedRole)
        {
            ApplyManualRoleSettings();
        }

        if (!_transport.IsRunning)
            return;

        _transport.PollMainThread(NKMultiBridge.HandleIncomingP2PPayload);

        _pingTimer += Time.unscaledDeltaTime;
        if (_pingTimer >= 2.0f)
        {
            _pingTimer = 0f;
            _transport.SendPing();
        }
    }

    public override void OnGUI()
    {
        if (!Settings.ShowOverlay || !_transport.IsRunning)
            return;

        var pingText = _transport.LastPingMs >= 0 ? $"{_transport.LastPingMs:F0} ms" : "...";
        var connText = _transport.IsConnected ? "CONNECTED" : "CONNECTING...";
        var modeTag = (P2PRole)Settings.Role == P2PRole.Auto ? "AUTO " : "";
        var line1 = _transport.ActiveRole == P2PRole.Host
            ? $"{modeTag}P2P HOST :{_transport.LocalPort} [{connText}] | Peers: {_transport.ConnectedPeerCount} | Ping: {pingText}"
            : $"{modeTag}P2P CLIENT [{connText}] | Ping: {pingText}";
        var line2 = $"{NKMultiBridge.HookStatus} | TX:{_transport.PacketsSent} RX:{_transport.PacketsReceived} RT:{_transport.Retransmissions}";

        GUI.Box(new Rect(12, 12, 480, 44), $"{line1}\n{line2}");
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
                    // In Auto mode, P2P is started and stopped automatically by NKMultiBridge when a Co-op lobby opens/closes.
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
