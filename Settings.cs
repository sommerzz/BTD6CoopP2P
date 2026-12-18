using BTD_Mod_Helper.Api.Data;
using BTD_Mod_Helper.Api.ModOptions;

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
        description = "Auto (recommended): The lobby creator automatically becomes Host and joiners connect automatically via the lobby. Can also be overridden manually."
    };

    public static readonly ModSettingString HostAddress = new("127.0.0.1")
    {
        displayName = "Manual Host IP (Client mode only)",
        description = "Only used when P2P Mode is manually set to Client. In Auto mode, endpoints are exchanged automatically over the lobby."
    };

    public static readonly ModSettingInt Port = new(27066)
    {
        displayName = "UDP Port",
        description = "Preferred UDP port for Host (falls back to an ephemeral port if already in use).",
        min = 1024,
        max = 65535
    };

    public static readonly ModSettingBool InterceptNKTraffic = new(true)
    {
        displayName = "Route Co-op Traffic Over P2P",
        description = "When enabled, gameplay packets are routed directly over P2P UDP instead of Ninja Kiwi's relay while connected."
    };

    public static readonly ModSettingBool ShowOverlay = new(true)
    {
        displayName = "Show Status Overlay",
        description = "Displays P2P connection status, direct ping (RTT), and packet counters in the top-left corner during Co-op."
    };

    public static readonly ModSettingBool VerbosePacketLogging = new(false)
    {
        displayName = "Verbose Packet Logging",
        description = "Logs sent/received P2P packets and signaling events to the MelonLoader console."
    };
}
