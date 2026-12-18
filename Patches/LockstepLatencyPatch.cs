using HarmonyLib;
using Il2CppAssets.Scripts.Unity.Bridge;

namespace BTD6CoopP2P.Patches;

/// <summary>
/// Reduces BTD6 Co-op's artificial lockstep input delay when connected over direct P2P.
///
/// Uses a single `void` Prefix patch on `NetworkedUnityToSimulation.Update()` to clamp
/// the `InputDelay` field directly — completely safe on both Windows x64 and macOS ARM64
/// (avoids patching tiny getters, field accessors, or struct-returning `TimeSpan` methods).
/// </summary>
internal static class LockstepLatencyHelper
{
    public static bool IsActive =>
        Settings.LowLatencyLockstep &&
        NKMultiBridge.Transport is { IsConnected: true };

    public static double GetMeasuredPingMs()
    {
        var transport = NKMultiBridge.Transport;
        if (transport == null || transport.LastPingMs < 0)
            return 25.0; // Conservative fallback until first Pong arrives

        return Math.Max(1.0, transport.LastPingMs);
    }

    /// <summary>
    /// Target input delay in seconds: 1.5x RTT + 25ms safety margin, clamped to [35ms, 250ms].
    /// On a 2ms LAN link this is ~35ms (~2 steps) instead of 200-400ms (12-24 steps).
    /// </summary>
    public static double GetTargetInputDelaySeconds()
    {
        double targetMs = Math.Clamp(GetMeasuredPingMs() * 1.5 + 25.0, 35.0, 250.0);
        return targetMs / 1000.0;
    }
}

[HarmonyPatch(typeof(NetworkedUnityToSimulation), nameof(NetworkedUnityToSimulation.Update))]
internal static class NetworkedUpdateLatencyPatch
{
    [HarmonyPrefix]
    private static void Prefix(NetworkedUnityToSimulation __instance)
    {
        if (!LockstepLatencyHelper.IsActive)
            return;

        double target = LockstepLatencyHelper.GetTargetInputDelaySeconds();
        if (__instance.InputDelay > target)
        {
            __instance.InputDelay = target;
        }
    }
}
