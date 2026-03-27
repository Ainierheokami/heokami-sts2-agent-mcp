using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Heokami.Scripts.Patches;

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
public static class NMainMenu_Ready_Patch
{
    public static void Postfix(NMainMenu __instance)
    {
        Log.Info("MainMenu _Ready hooked! Informing Agent...");
        AgentActionExecutor.CurrentMainMenu = __instance;
        AgentActionExecutor.PushCurrentState();
        AgentActionExecutor.ScheduleStatePushSequence(includeDeferredPush: false, processFrames: 2, timerDelaySeconds: 0.15);
    }
}

[HarmonyPatch(typeof(NMainMenu), "OnSubmenuStackChanged")]
public static class NMainMenu_OnSubmenuStackChanged_Patch
{
    public static void Postfix(NMainMenu __instance)
    {
        AgentActionExecutor.CurrentMainMenu = __instance;
        AgentActionExecutor.ScheduleStatePushSequence(includeDeferredPush: true, processFrames: 2, timerDelaySeconds: 0.15);
    }
}
