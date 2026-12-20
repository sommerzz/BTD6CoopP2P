using System.Diagnostics;
using HarmonyLib;
using Il2CppAssets.Scripts.Unity.Bridge;
using MelonLoader;

namespace BTD6CoopP2P.Patches;

/// <summary>
/// Lockstep optimization engine for BTD6 Co-op (100% Windows x64 + macOS ARM64 safe —
/// only patches `NetworkedUnityToSimulation.Update()` and writes plain IL2CPP fields).
///
/// In LAN Turbo Mode (when connected to a local LAN peer):
/// 1. Forces high-frequency step signoffs (~50 Hz) by advancing `timeSinceLastSignoff`
///    on a wall-clock timer so peers NEVER run out of signed-off steps.
/// 2. Safely lowers `InputDelay` down to ~38ms (~2-3 ticks) instead of 200-400ms!
/// 3. Raises `syncCheckStepInterval` to reduce full-state checksum overhead in late rounds.
/// 4. Raises `bluePopupTimeInGame` so brief 1-frame hitches don't flash the blue syncing popup.
/// </summary>
internal static class LockstepLatencyHelper
{
    private static NetworkedUnityToSimulation? _lastLoggedInstance;
    private static readonly Stopwatch _signoffClock = Stopwatch.StartNew();
    private static long _lastForcedSignoffMs;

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
            return IsLanTurboActive ? 3.0 : 30.0;

        return Math.Max(0.5, transport.LastPingMs);
    }

    public static double GetTargetInputDelaySeconds()
    {
        double ping = GetMeasuredPingMs();
        double jitter = NKMultiBridge.Transport?.JitterMs ?? 0.0;

        if (IsLanTurboActive)
        {
            double floorMs = Math.Clamp((int)Settings.LanTargetInputDelayMs, 25, 120);
            double targetMs = Math.Clamp(ping * 2.0 + jitter * 2.0 + 24.0, floorMs, 300.0);
            return targetMs / 1000.0;
        }

        // Internet P2P: wider safety margin so bloons stay completely smooth
        double inetMs = Math.Clamp(ping * 2.2 + jitter * 2.0 + 55.0, 80.0, 800.0);
        return inetMs / 1000.0;
    }

    public static void OnUpdatePrefix(NetworkedUnityToSimulation instance)
    {
        if (!IsActive)
        {
            CurrentInputDelayMs = instance.InputDelay * 1000.0;
            CurrentInputDelaySteps = instance.InputDelayInSteps;
            EffectiveSignoffHz = instance.SignoffPeriod > 0 ? 1.0 / instance.SignoffPeriod : 0;
            return;
        }

        if (IsLanTurboActive)
        {
            // 1. Force high-frequency step signoffs so peers always have steps signed off in advance!
            int targetHz = Math.Clamp((int)Settings.LanSignoffRateHz, 20, 60);
            long intervalMs = Math.Max(16, 1000 / targetHz);
            long now = _signoffClock.ElapsedMilliseconds;

            if (now - _lastForcedSignoffMs >= intervalMs)
            {
                _lastForcedSignoffMs = now;
                double required = Math.Max(0.05, instance.SignoffPeriod + 0.01);
                if (instance.timeSinceLastSignoff < required)
                {
                    instance.timeSinceLastSignoff = required;
                }
            }

            EffectiveSignoffHz = targetHz;

            // 2. Reduce late-game desync checksum frequency (less CPU spike on fast LAN)
            if (instance.syncCheckStepInterval > 0 && instance.syncCheckStepInterval < 300)
            {
                instance.syncCheckStepInterval = 300;
            }

            // 3. Avoid flashing the blue "Syncing" popup on brief 1-frame hitches
            try
            {
                if (NetworkedUnityToSimulation.bluePopupTimeInGame.TotalSeconds < 5.0)
                {
                    NetworkedUnityToSimulation.bluePopupTimeInGame = Il2CppSystem.TimeSpan.FromSeconds(5.0);
                }
            }
            catch { }
        }
        else
        {
            EffectiveSignoffHz = instance.SignoffPeriod > 0 ? 1.0 / instance.SignoffPeriod : 0;
        }

        ClampInputDelay(instance);
    }

    public static void OnUpdatePostfix(NetworkedUnityToSimulation instance)
    {
        if (IsActive)
        {
            ClampInputDelay(instance);
        }

        CurrentInputDelayMs = instance.InputDelay * 1000.0;
        CurrentInputDelaySteps = instance.InputDelayInSteps;
    }

    private static void ClampInputDelay(NetworkedUnityToSimulation instance)
    {
        double current = instance.InputDelay;
        double target = GetTargetInputDelaySeconds();

        if (current > target)
        {
            instance.InputDelay = target;

            if (!ReferenceEquals(_lastLoggedInstance, instance))
            {
                _lastLoggedInstance = instance;
                string mode = IsLanTurboActive ? "LAN TURBO" : "P2P";
                MelonLogger.Msg($"[P2P {mode}] Clamped InputDelay: {current * 1000.0:F0} ms -> {target * 1000.0:F0} ms (Ping: {GetMeasuredPingMs():F1} ms, Signoff: {EffectiveSignoffHz:F0} Hz)");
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
        LockstepLatencyHelper.OnUpdatePrefix(__instance);
    }

    [HarmonyPostfix]
    private static void Postfix(NetworkedUnityToSimulation __instance)
    {
        LockstepLatencyHelper.OnUpdatePostfix(__instance);
    }
}
