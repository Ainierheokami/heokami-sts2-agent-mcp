using System.Linq;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Context;

namespace Heokami.Scripts.Patches;

[HarmonyPatch(typeof(NMapScreen))]
public static class MapPatches
{
    [HarmonyPatch(nameof(NMapScreen.SetMap))]
    [HarmonyPostfix]
    public static void SetMapPostfix(NMapScreen __instance, ActMap map)
    {
        AgentActionExecutor.ScheduleUiUpdateSequence(
            "map_state",
            () => PushMapState(__instance, map),
            includeDeferredCallback: true,
            processFrames: 2,
            timerDelaySeconds: 0.15);
    }

    [HarmonyPatch("OnVisibilityChanged")]
    [HarmonyPostfix]
    public static void OnVisibilityChangedPostfix(NMapScreen __instance)
    {
        if (__instance.Visible)
        {
            var map = AccessTools.Field(typeof(NMapScreen), "_map").GetValue(__instance) as ActMap;
            if (map != null)
            {
                AgentActionExecutor.ScheduleUiUpdateSequence(
                    "map_state",
                    () => PushMapState(__instance, map),
                    includeDeferredCallback: true,
                    processFrames: 2,
                    timerDelaySeconds: 0.15);
            }
        }
    }

    public static void PushMapState(NMapScreen screen, ActMap map)
    {
        Log.Info("Pushing map structure to Agent...");

        // 构建地图节点数据
        var nodes = map.GetAllMapPoints().Select(p => new
        {
            col = p.coord.col,
            row = p.coord.row,
            type = p.PointType.ToString(),
            children = p.Children.Select(c => new { col = c.coord.col, row = c.coord.row }).ToArray()
        }).ToList();

        // 包含起始点和Boss点
        nodes.Add(new
        {
            col = map.StartingMapPoint.coord.col,
            row = map.StartingMapPoint.coord.row,
            type = map.StartingMapPoint.PointType.ToString(),
            children = map.StartingMapPoint.Children.Select(c => new { col = c.coord.col, row = c.coord.row }).ToArray()
        });

        nodes.Add(new
        {
            col = map.BossMapPoint.coord.col,
            row = map.BossMapPoint.coord.row,
            type = map.BossMapPoint.PointType.ToString(),
            children = map.BossMapPoint.Children.Select(c => new { col = c.coord.col, row = c.coord.row }).ToArray()
        });

        if (map.SecondBossMapPoint != null)
        {
            nodes.Add(new
            {
                col = map.SecondBossMapPoint.coord.col,
                row = map.SecondBossMapPoint.coord.row,
                type = map.SecondBossMapPoint.PointType.ToString(),
                children = map.SecondBossMapPoint.Children.Select(c => new { col = c.coord.col, row = c.coord.row }).ToArray()
            });
        }

        var run = RunManager.Instance.DebugOnlyGetState();
        var currentLocation = run?.CurrentLocation.coord;
        var genericActions = AgentActionExecutor.BuildMapGenericActions(map, currentLocation);

        var data = new
        {
            type = "MAP_UPDATED",
            current_location = currentLocation.HasValue ? (object)new { col = currentLocation.Value.col, row = currentLocation.Value.row } : null,
            nodes = nodes,
            available_options = AgentActionExecutor.GetClickableMapPoints(map, currentLocation)
                .Distinct()
                .Select(point => $"map_select_node {point.coord.col} {point.coord.row}")
                .ToArray(),
            generic_actions = genericActions
        };

        WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(data));
    }

    [HarmonyPatch(nameof(NMapScreen.RefreshAllMapPointVotes))]
    [HarmonyPostfix]
    public static void RefreshAllMapPointVotesPostfix(NMapScreen __instance)
    {
        // 当玩家在地图上移动或投票时，发送其他玩家路径/投票信息
        var votes = __instance.PlayerVoteDictionary.Select(kv => new
        {
            player_id = kv.Key.NetId,
            col = kv.Value?.col,
            row = kv.Value?.row
        }).ToArray();

        var data = new
        {
            type = "MAP_VOTES_UPDATED",
            votes = votes
        };

        WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(data));
    }
}
