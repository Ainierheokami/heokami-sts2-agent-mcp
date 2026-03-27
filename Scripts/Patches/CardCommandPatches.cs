using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace Heokami.Scripts.Patches;

[HarmonyPatch(typeof(CardCmd), nameof(CardCmd.Upgrade), new[] { typeof(IEnumerable<CardModel>), typeof(CardPreviewStyle) })]
public static class CardCmd_Upgrade_Patch
{
    public static void Prefix(IEnumerable<CardModel> cards, ref List<(CardModel Card, string Before, string Preview)> __state)
    {
        __state = cards?
            .Where(card => card != null && card.IsUpgradable)
            .Select(card => (
                Card: card,
                Before: AgentActionExecutor.DescribeCardForLog(card),
                Preview: AgentActionExecutor.DescribeUpgradePreviewForLog(card)))
            .ToList()
            ?? new List<(CardModel Card, string Before, string Preview)>();
    }

    public static void Postfix(List<(CardModel Card, string Before, string Preview)> __state)
    {
        foreach (var item in __state)
        {
            try
            {
                var after = AgentActionExecutor.DescribeCardForLog(item.Card);
                var result = string.IsNullOrWhiteSpace(item.Preview) ? after : item.Preview;
                AgentActionExecutor.BroadcastInfoLog("event", $"升级结果: {item.Before} => {result}");
            }
            catch (Exception ex)
            {
                Log.Error($"Upgrade result log error: {ex.Message}");
            }
        }
    }
}

[HarmonyPatch(typeof(CardCmd), nameof(CardCmd.Transform), new[] { typeof(IEnumerable<CardTransformation>), typeof(MegaCrit.Sts2.Core.Random.Rng), typeof(CardPreviewStyle) })]
public static class CardCmd_Transform_Patch
{
    public static async void Postfix(IEnumerable<CardTransformation> transformations, Task<IEnumerable<CardPileAddResult>> __result)
    {
        try
        {
            var originalList = transformations.ToList();
            var results = (await __result).ToList();
            var count = Math.Min(originalList.Count, results.Count);
            for (var i = 0; i < count; i++)
            {
                var original = originalList[i].Original;
                var result = results[i];
                if (!result.success || result.cardAdded == null)
                {
                    continue;
                }

                AgentActionExecutor.BroadcastInfoLog(
                    "event",
                    $"变化结果: {AgentActionExecutor.DescribeCardForLog(original)} => {AgentActionExecutor.DescribeCardForLog(result.cardAdded)}");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Transform result log error: {ex.Message}");
        }
    }
}
