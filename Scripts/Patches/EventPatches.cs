using System;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Logging;
using Heokami.Scripts;

namespace Heokami.Scripts.Patches;

[HarmonyPatch(typeof(NEventLayout))]
public static class EventPatches
{
    [HarmonyPatch(nameof(NEventLayout.AddOptions))]
    [HarmonyPostfix]
    public static void AddOptionsPostfix(NEventLayout __instance, System.Collections.Generic.IEnumerable<EventOption> options)
    {
        Log.Info("Event options loaded! Sending to Agent...");
        var optionTitles = options
            .Select(option => AgentActionExecutor.SafeGetFormattedText(option.Title))
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .ToArray();
        if (optionTitles.Length > 0)
        {
            AgentActionExecutor.BroadcastInfoLog("event", $"事件选项刷新: {string.Join(" / ", optionTitles)}");
        }
        AgentActionExecutor.ScheduleUiUpdateSequence(
            "event_options",
            () =>
            {
                var eventData = AgentActionExecutor.BuildEventOptionsState(__instance);
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(eventData));
            },
            includeDeferredCallback: true,
            processFrames: 2,
            timerDelaySeconds: 0.15);
    }
}

[HarmonyPatch(typeof(NEventRoom), "OptionButtonClicked")]
public static class EventRoomOptionClickedPatch
{
    [HarmonyPostfix]
    public static void Postfix(EventOption option)
    {
        var title = AgentActionExecutor.SafeGetFormattedText(option.Title);
        if (!string.IsNullOrWhiteSpace(title))
        {
            AgentActionExecutor.BroadcastInfoLog("event", $"事件选项被选择: {title}");
        }
    }
}
