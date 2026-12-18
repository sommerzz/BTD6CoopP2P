using BTD6CoopP2P.Transport;
using HarmonyLib;
using Il2CppAssets.Scripts.Unity.Bridge;

namespace BTD6CoopP2P.Patches;

/// <summary>
/// Reduces BTD6 Co-op's artificial lockstep input delay when connected over direct P2P.
///
/// Even with a 1-15ms P2P link, BTD6 normally computes `InputDelay`, `InputDelayInSteps`,
/// and `SignoffPeriod` from Ninja Kiwi's relay latency (often 100-300ms+) plus large safety
/// margins. These patches feed our real P2P RTT into `NetworkedUnityToSimulation` so
/// tower placements, upgrades, and Play button presses feel nearly instant.
/// </summary>
internal static class LockstepLatencyHelper
{
    private const double SimulationStepsPerSecond = 60.0;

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

    public static int GetTargetInputDelaySteps()
    {
        int steps = (int)Math.Ceiling(GetTargetInputDelaySeconds() * SimulationStepsPerSecond);
        return Math.Clamp(steps, 2, 15);
    }
}

[HarmonyPatch(typeof(NetworkedUnityToSimulation), nameof(NetworkedUnityToSimulation.GetMaxLatency))]
internal static class NetworkedGetMaxLatencyPatch
{
    [HarmonyPrefix]
    private static bool Prefix(ref Il2CppSystem.TimeSpan __result)
    {
        if (!LockstepLatencyHelper.IsActive)
            return true;

        __result = Il2CppSystem.TimeSpan.FromMilliseconds(Math.Max(8.0, LockstepLatencyHelper.GetMeasuredPingMs()));
        return false;
    }
}

[HarmonyPatch(typeof(NetworkedUnityToSimulation), nameof(NetworkedUnityToSimulation.GetMaxLatencyVariance))]
internal static class NetworkedGetMaxLatencyVariancePatch
{
    [HarmonyPrefix]
    private static bool Prefix(ref Il2CppSystem.TimeSpan __result)
    {
        if (!LockstepLatencyHelper.IsActive)
            return true;

        __result = Il2CppSystem.TimeSpan.FromMilliseconds(5.0);
        return false;
    }
}

[HarmonyPatch(typeof(NetworkedUnityToSimulation), nameof(NetworkedUnityToSimulation.InputDelay), MethodType.Getter)]
internal static class NetworkedInputDelayGetterPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref double __result)
    {
        if (!LockstepLatencyHelper.IsActive)
            return;

        double target = LockstepLatencyHelper.GetTargetInputDelaySeconds();
        if (__result > target)
        {
            __result = target;
        }
    }
}

[HarmonyPatch(typeof(NetworkedUnityToSimulation), nameof(NetworkedUnityToSimulation.InputDelayInSteps), MethodType.Getter)]
internal static class NetworkedInputDelayInStepsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref int __result)
    {
        if (!LockstepLatencyHelper.IsActive)
            return;

        int targetSteps = LockstepLatencyHelper.GetTargetInputDelaySteps();
        if (__result > targetSteps)
        {
            __result = targetSteps;
        }
    }
}

[HarmonyPatch(typeof(NetworkedUnityToSimulation), nameof(NetworkedUnityToSimulation.SignoffPeriod), MethodType.Getter)]
internal static class NetworkedSignoffPeriodPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref double __result)
    {
        if (!LockstepLatencyHelper.IsActive)
            return;

        double targetSignoff = Math.Clamp(LockstepLatencyHelper.GetTargetInputDelaySeconds() * 0.5, 0.025, 0.08);
        if (__result > targetSignoff)
        {
            __result = targetSignoff;
        }
    }
}
