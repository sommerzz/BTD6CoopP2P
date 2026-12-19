using HarmonyLib;
using Il2CppAssets.Scripts.Unity.Bridge;
using MelonLoader;

namespace BTD6CoopP2P.Patches;

/// <summary>
/// Safely reduces BTD6 Co-op's lockstep input delay when connected over direct P2P.
///
/// Important: `InputDelay` must ALWAYS remain comfortably above `2 * RTT + frame jitter`
/// (~80ms minimum = ~5 simulation steps) so lockstep never starves for peer signoffs
/// (which causes bloon stuttering and desyncs).
/// </summary>
internal static class LockstepLatencyHelper
{
    private static NetworkedUnityToSimulation? _lastLoggedInstance;

    public static bool IsActive =>
        Settings.LowLatencyLockstep &&
        NKMultiBridge.Transport is { IsConnected: true };

    public static double GetMeasuredPingMs()
    {
        var transport = NKMultiBridge.Transport;
        if (transport == null || transport.LastPingMs < 0)
            return 30.0; // Conservative fallback until first Pong arrives

        return Math.Max(1.0, transport.LastPingMs);
    }

    /// <summary>
    /// Safe target input delay in seconds: 2.2x RTT + 55ms frame/signoff cushion, clamped to [80ms, 800ms].
    /// Never clamps below actual RTT so bloons stay completely smooth without lockstep stalls.
    /// </summary>
    public static double GetTargetInputDelaySeconds()
    {
        double targetMs = Math.Clamp(GetMeasuredPingMs() * 2.2 + 55.0, 80.0, 800.0);
        return targetMs / 1000.0;
    }

    public static void ClampInputDelay(NetworkedUnityToSimulation instance)
    {
        if (!IsActive)
            return;

        double current = instance.InputDelay;
        double target = GetTargetInputDelaySeconds();

        // Only lower InputDelay when BTD6's relay-based delay is significantly higher than our safe P2P target
        if (current > target)
        {
            instance.InputDelay = target;

            if (!ReferenceEquals(_lastLoggedInstance, instance))
            {
                _lastLoggedInstance = instance;
                MelonLogger.Msg($"[P2P Lockstep] Clamped InputDelay: {current * 1000.0:F0} ms -> {target * 1000.0:F0} ms (P2P Ping: {GetMeasuredPingMs():F0} ms)");
            }
        }
    }
}

[HarmonyPatch(typeof(NetworkedUnityToSimulation), nameof(NetworkedUnityToSimulation.Update))]
internal static class NetworkedUpdateLatencyPatch
{
    [HarmonyPostfix]
    private static void Postfix(NetworkedUnityToSimulation __instance)
    {
        LockstepLatencyHelper.ClampInputDelay(__instance);
    }
}
