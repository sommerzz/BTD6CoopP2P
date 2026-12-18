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
        displayName = "P2P Modus",
        description = "Auto (anbefalt): Lobby-skaperen blir automatisk Host og de som joiner koden kobler seg til automatisk. Kan også overstyres manuelt."
    };

    public static readonly ModSettingString HostAddress = new("127.0.0.1")
    {
        displayName = "Manuell Host IP (kun ved Client-modus)",
        description = "Brukes kun hvis P2P Modus er satt manuelt til Client. I Auto-modus hentes IP automatisk via lobbyen."
    };

    public static readonly ModSettingInt Port = new(27066)
    {
        displayName = "UDP Port",
        description = "Foretrukket UDP-port for Host (faller tilbake til ledig port hvis opptatt).",
        min = 1024,
        max = 65535
    };

    public static readonly ModSettingBool InterceptNKTraffic = new(true)
    {
        displayName = "Rute Co-op trafikk over P2P",
        description = "Når på: spillpakker sendes direkte over P2P i stedet for NK-relay så lenge P2P er tilkoblet."
    };

    public static readonly ModSettingBool ShowOverlay = new(true)
    {
        displayName = "Vis status-overlay",
        description = "Viser P2P-status, ping (RTT) og pakketellere øverst til venstre når du er i Co-op."
    };

    public static readonly ModSettingBool VerbosePacketLogging = new(false)
    {
        displayName = "Detaljert pakkelogging",
        description = "Logger sendte/mottatte P2P-pakker og signalering i MelonLoader-konsollen."
    };
}
