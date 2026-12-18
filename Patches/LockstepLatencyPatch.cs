using HarmonyLib;
using Il2CppAssets.Scripts.Unity.Bridge;
using MelonLoader;

namespace BTD6CoopP2P.Patches;

/// <summary>
/// Reduces BTD6 Co-op's artificial lockstep input delay when connected over direct P2P.
///
/// Uses `void` Harmony patches on `NetworkedUnityToSimulation.Update()` (both Prefix & Postfix)
/// and `NetworkedUnityToSimulation.LocalPlayerAction()` (Prefix) to clamp the `InputDelay` field
/// directly — 100% safe on both Windows x64 and macOS ARM64 (no struct-returning or tiny getter detours).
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
            return 20.0; // Conservative fallback until first Pong arrives

        return Math.Max(1.0, transport.LastPingMs);
    }

    /// <summary>
    /// Target input delay in seconds: 1.5x RTT + 18ms safety margin, clamped to [25ms, 250ms].
    /// On a 2ms LAN link this is ~25ms (~2 simulation steps) instead of 200-400ms (12-24 steps).
    /// </summary>
    public static double GetTargetInputDelaySeconds()
    {
        double targetMs = Math.Clamp(GetMeasuredPingMs() * 1.5 + 18.0, 25.0, 250.0);
        return targetMs / 1000.0;
    }

    public static void ClampInputDelay(NetworkedUnityToSimulation instance)
    {
        if (!IsActive)
            return;

        double current = instance.InputDelay;
        double target = GetTargetInputDelaySeconds();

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
    [HarmonyPrefix]
    private static void Prefix(NetworkedUnityToSimulation __instance)
    {
        LockstepLatencyHelper.ClampInputDelay(__instance);
    }

    [HarmonyPostfix]
    private static void Postfix(NetworkedUnityToSimulation __instance)
    {
        LockstepLatencyHelper.ClampInputDelay(__instance);
    }
}

[HarmonyPatch(typeof(NetworkedUnityToSimulation), nameof(NetworkedUnityToSimulation.LocalPlayerAction))]
internal static class NetworkedLocalPlayerActionPatch
{
    [HarmonyPrefix]
    private static void Prefix(NetworkedUnityToSimulation __instance)
    {
        LockstepLatencyHelper.ClampInputDelay(__instance);
    }
}
