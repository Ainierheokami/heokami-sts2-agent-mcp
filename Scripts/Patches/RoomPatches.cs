using System.Linq;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Logging;
using Godot;
using Heokami.Scripts;

namespace Heokami.Scripts.Patches;

[HarmonyPatch]
public static class RoomPatches
{
    // ====== 宝箱房自动交互 ======

    [HarmonyPatch(typeof(NTreasureRoom), "_Ready")]
    [HarmonyPostfix]
    public static void TreasureRoomReadyPostfix(NTreasureRoom __instance)
    {
        Log.Info("Entered TreasureRoom, auto-opening chest...");
        AgentActionExecutor.BroadcastInfoLog("reward", "进入宝箱房");
        
        // 推送自动交互事件给 Python
        var eventData = new { type = "AUTO_INTERACT", target = "chest" };
        WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(eventData));

        // 延迟执行点击，确保初始化完成
        __instance.CallDeferred("OnChestButtonReleased", (NButton)null!);
    }

    [HarmonyPatch(typeof(NTreasureRoom), "OnChestButtonReleased")]
    [HarmonyPostfix]
    public static void TreasureRoomOpenedPostfix()
    {
        AgentActionExecutor.ScheduleStatePushSequence(includeDeferredPush: true, processFrames: 2, timerDelaySeconds: 0.15);
    }

    // ====== 商店房自动交互 ======

    [HarmonyPatch(typeof(NMerchantRoom), "_Ready")]
    [HarmonyPostfix]
    public static void MerchantRoomReadyPostfix(NMerchantRoom __instance)
    {
        Log.Info("Entered MerchantRoom, auto-opening inventory...");
        AgentActionExecutor.BroadcastInfoLog("reward", "进入商店房");

        // 推送自动交互事件给 Python
        var eventData = new { type = "AUTO_INTERACT", target = "merchant" };
        WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(eventData));

        // 延迟执行打开商店
        __instance.CallDeferred("OpenInventory");
        AgentActionExecutor.ScheduleStatePushSequence(includeDeferredPush: false, processFrames: 2, timerDelaySeconds: 0.15);
    }
}
