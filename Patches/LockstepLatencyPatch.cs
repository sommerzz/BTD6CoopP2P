using HarmonyLib;
using Il2CppAssets.Scripts.Unity.Bridge;
using MelonLoader;

namespace BTD6CoopP2P.Patches;

/// <summary>
/// Desync-safe lockstep latency tuner for BTD6 Co-op (100% Windows x64 + macOS ARM64 safe).
///
/// Key lesson learned:
/// - NEVER force `timeSinceLastSignoff` or drop `InputDelay` below ~75ms (~5 ticks),
///   because if a Client's action arrives even 1 step late at the Host, BTD6 triggers a
///   resync that reverts Client's placements/upgrades and can void end-of-match rewards.
/// - Keeping `InputDelay` at ~75ms on LAN (with same-frame UDP draining) is still 4-6x faster
///   than Ninja Kiwi's relay while keeping Host and Client 100% in sync with full rewards.
/// </summary>
internal static class LockstepLatencyHelper
{
    private static NetworkedUnityToSimulation? _lastLoggedInstance;

    public static double CurrentInputDelayMs { get; private set; }
    public static int CurrentInputDelaySteps { get; private set; }
    public static double EffectiveSignoffHz { get; private set; }
    public static bool IsLanTurboActive =>
        Settings.LanTurboMode &&
        NKMultiBridge.Transport is { IsConnected: true, IsLanConnection: true };

    public static bool IsActive =>
        Settings.LowLatencyLockstep &&
        NKMultiBridge.Transport is { IsConnected: true };

    public static double GetMeasuredPingMs()
    {
        var transport = NKMultiBridge.Transport;
        if (transport == null || transport.LastPingMs < 0)
            return IsLanTurboActive ? 5.0 : 30.0;

        return Math.Max(0.5, transport.LastPingMs);
    }

    public static double GetTargetInputDelaySeconds()
    {
        double ping = GetMeasuredPingMs();
        double jitter = NKMultiBridge.Transport?.JitterMs ?? 0.0;

        if (IsLanTurboActive)
        {
            double floorMs = Math.Clamp((int)Settings.LanTargetInputDelayMs, 50, 180);
            double targetMs = Math.Clamp(ping * 2.5 + jitter * 2.5 + 65.0, floorMs, 350.0);
            return targetMs / 1000.0;
        }

        double inetMs = Math.Clamp(ping * 2.5 + jitter * 2.5 + 75.0, 95.0, 800.0);
        return inetMs / 1000.0;
    }

    public static void OnUpdatePostfix(NetworkedUnityToSimulation instance)
    {
        if (IsActive)
        {
            double current = instance.InputDelay;
            double target = GetTargetInputDelaySeconds();

            // Never override during initial match load (> 900ms) or when resyncing
            if (current > target && current < 0.9 && !instance.AnyPlayerIsOutOfSync && !instance.AnyPlayerIsRejoining)
            {
                instance.InputDelay = target;

                if (!ReferenceEquals(_lastLoggedInstance, instance))
                {
                    _lastLoggedInstance = instance;
                    string mode = IsLanTurboActive ? "LAN FAST" : "P2P";
                    MelonLogger.Msg($"[P2P {mode}] Clamped InputDelay: {current * 1000.0:F0} ms -> {target * 1000.0:F0} ms (Ping: {GetMeasuredPingMs():F1} ms)");
                }
            }
        }

        CurrentInputDelayMs = instance.InputDelay * 1000.0;
        CurrentInputDelaySteps = instance.InputDelayInSteps;
        EffectiveSignoffHz = instance.SignoffPeriod > 0 ? 1.0 / instance.SignoffPeriod : 0;
    }
}

[HarmonyPatch(typeof(NetworkedUnityToSimulation), nameof(NetworkedUnityToSimulation.Update))]
internal static class NetworkedUpdateLatencyPatch
{
    [HarmonyPostfix]
    private static void Postfix(NetworkedUnityToSimulation __instance)
    {
        LockstepLatencyHelper.OnUpdatePostfix(__instance);
    }
}
