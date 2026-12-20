using BTD_Mod_Helper.Api.Data;
using BTD_Mod_Helper.Api.ModOptions;
using UnityEngine;

namespace BTD6CoopP2P;

public enum P2PRole
{
    Auto,
    Host,
    Client,
    Disabled
}

public class Settings : ModSettings
{
    public static readonly ModSettingEnum<P2PRole> Role = new(P2PRole.Auto)
    {
        displayName = "P2P Mode",
        description = "Auto (recommended): Lobby creator automatically becomes Host and joiners connect automatically via the lobby."
    };

    public static readonly ModSettingHotkey ToggleStatsKey = new(KeyCode.F8)
    {
        displayName = "Toggle Ping & Stats HUD",
        description = "Press this hotkey anytime in-game to show or hide live P2P ping, jitter, lockstep input delay, and packet stats."
    };

    public static readonly ModSettingBool LanTurboMode = new(true)
    {
        displayName = "LAN Turbo Mode",
        description = "Automatically enables ultra-low latency optimizations when connected to a local LAN peer: 50Hz step signoffs, ~38ms input buffer, same-frame UDP drain, reduced desync checksum spam, and bypassed NK relay latency probes."
    };

    public static readonly ModSettingBool LanOnlyBypassStun = new(false)
    {
        displayName = "LAN-Only (Bypass External STUN)",
        description = "Enable when playing strictly on the same local network to completely skip external STUN servers and use local LAN IPs + UDP broadcast discovery only."
    };

    public static readonly ModSettingInt LanTargetInputDelayMs = new(38)
    {
        displayName = "LAN Input Buffer Floor (ms)",
        description = "Minimum lockstep input delay in milliseconds during LAN Turbo Mode. Lower = snappier Play/upgrades; raise slightly (e.g. 50-65) if bloons ever stutter.",
        min = 25,
        max = 120
    };

    public static readonly ModSettingInt LanSignoffRateHz = new(50)
    {
        displayName = "LAN Signoff Rate (Hz)",
        description = "How often lockstep step signoffs are sent per second in LAN Turbo Mode (higher keeps bloons smooth at low input delay).",
        min = 20,
        max = 60
    };

    public static readonly ModSettingBool InterceptNKTraffic = new(true)
    {
        displayName = "Route Co-op Traffic Over P2P",
        description = "When enabled, gameplay packets are routed directly over P2P UDP instead of Ninja Kiwi's relay while connected."
    };

    public static readonly ModSettingBool LowLatencyLockstep = new(true)
    {
        displayName = "Low-Latency Input Buffer",
        description = "Lowers BTD6's Co-op input delay to match your real direct P2P ping."
    };

    public static readonly ModSettingString HostAddress = new("127.0.0.1")
    {
        displayName = "Manual Host IP (Client mode only)",
        description = "Only used when P2P Mode is manually set to Client. In Auto mode, endpoints are discovered automatically."
    };

    public static readonly ModSettingInt Port = new(27066)
    {
        displayName = "UDP Port",
        description = "Preferred UDP port for Host (falls back to an ephemeral port if already in use).",
        min = 1024,
        max = 65535
    };

    public static readonly ModSettingBool VerbosePacketLogging = new(false)
    {
        displayName = "Verbose Packet Logging",
        description = "Logs sent/received P2P packets and signaling events to the MelonLoader console."
    };
}
