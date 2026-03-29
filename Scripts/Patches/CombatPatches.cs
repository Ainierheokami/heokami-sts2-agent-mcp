using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using System.Text.Json;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Godot;

namespace Heokami.Scripts.Patches;

// ====== 通用工具 ======

public static class PatchUtils
{
    public static string StripBBCode(string text)
    {
        return Regex.Replace(text, @"\[.*?\]", "").Trim();
    }

    public static string NormalizeGameText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var stripped = StripBBCode(text).Replace("**", "");
        stripped = Regex.Replace(stripped, @"res://\S+", "");
        stripped = Regex.Replace(stripped, @"\{([^}:]+)(:[^}]*)?\}", "$1");
        stripped = Regex.Replace(stripped, @"\s{2,}", " ").Trim();
        return stripped;
    }

    private static readonly System.Reflection.FieldInfo? _relicField = typeof(RelicReward).GetField("_relic", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    /// <summary>
    /// 构建奖励列表JSON并推送到客户端
    /// </summary>
    public static void PushRewardsState(IEnumerable<Reward> rewards)
    {
        try
        {
            var rewardList = rewards.ToList();
            var rewardItems = new List<object>();

            for (int i = 0; i < rewardList.Count; i++)
            {
                var reward = rewardList[i];
                var item = new Dictionary<string, object>
                {
                    ["index"] = i,
                    ["type"] = reward switch
                    {
                        GoldReward => "Gold",
                        CardReward => "Card",
                        PotionReward => "Potion",
                        RelicReward => "Relic",
                        _ => "Other"
                    },
                    ["description"] = StripBBCode(reward.Description.GetFormattedText())
                };

                if (reward is GoldReward goldReward)
                {
                    item["amount"] = goldReward.Amount;
                }
                else if (reward is RelicReward relicReward)
                {
                    var relic = _relicField?.GetValue(relicReward) as RelicModel;
                    if (relic != null)
                    {
                        item["effect"] = StripBBCode(relic.DynamicDescription.GetFormattedText());
                    }
                }
                else if (reward is PotionReward potionReward && potionReward.Potion != null)
                {
                    item["effect"] = StripBBCode(potionReward.Potion.DynamicDescription.GetFormattedText());
                }

                rewardItems.Add(item);
            }

            var data = new
            {
                type = "REWARDS_SCREEN",
                rewards = rewardItems.ToArray(),
                available_options = rewardItems.Select((r, i) => $"reward_select {i}").Append("reward_proceed").ToArray()
            };

            WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(data));
            Log.Info($"Rewards screen pushed: {rewardItems.Count} rewards");
        }
        catch (System.Exception ex)
        {
            Log.Error($"Rewards push error: {ex.Message}");
        }
    }

    public static void ScheduleRewardsState(IEnumerable<Reward> rewards)
    {
        var snapshot = rewards.ToList();
        AgentActionExecutor.ScheduleUiUpdateSequence(
            "rewards_screen",
            () => PushRewardsState(snapshot),
            includeDeferredCallback: true,
            processFrames: 2,
            timerDelaySeconds: 0.15);
    }
}

// ====== 战斗事件钩子 ======

[HarmonyPatch(typeof(CombatManager), nameof(CombatManager.SetUpCombat))]
public static class CombatManager_SetUpCombat_Patch
{
    private static bool _eventsHooked = false;

    public static void Postfix(CombatState state)
    {
        Log.Info("Combat setup! Hooking CombatManager events...");
        AgentActionExecutor.ResetCombatLogSnapshot();
        AgentActionExecutor.BroadcastInfoLog("combat", $"进入战斗: 第 {state.RoundNumber} 回合开始");

        if (!_eventsHooked)
        {
            CombatManager.Instance.TurnStarted += OnTurnStarted;
            _eventsHooked = true;
        }

        SendCombatState(state, "COMBAT_STARTED");
    }

    private static void OnTurnStarted(CombatState state)
    {
        AgentActionExecutor.BroadcastInfoLog("combat", $"你的回合开始: 第 {state.RoundNumber} 回合");
        SendCombatState(state, "TURN_STARTED");
    }

    private static void SendCombatState(CombatState state, string eventName)
    {
        var player = state.Players.FirstOrDefault();
        if (player == null || player.PlayerCombatState == null) return;

        AgentActionExecutor.EmitCombatDiffLogs(state, player, eventName);
        var data = AgentActionExecutor.BuildCombatStateJson(state, player, eventName);
        WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(data));
    }
}

// ====== 奖励界面 - 初始显示 ======

[HarmonyPatch(typeof(NRewardsScreen), nameof(NRewardsScreen.SetRewards))]
public static class NRewardsScreen_SetRewards_Patch
{
    public static void Postfix(NRewardsScreen __instance, IEnumerable<Reward> rewards)
    {
        PatchUtils.ScheduleRewardsState(rewards);
    }
}

// ====== 奖励界面 - 领取后刷新 ======

[HarmonyPatch(typeof(NRewardsScreen), nameof(NRewardsScreen.RewardCollectedFrom))]
public static class NRewardsScreen_RewardCollected_Patch
{
    public static void Postfix(NRewardsScreen __instance)
    {
        try
        {
            // 领取后读取剩余的奖励按钮
            var container = __instance.GetNodeOrNull<Control>("%RewardsContainer");
            if (container == null) return;

            var remaining = new List<Reward>();
            foreach (var child in container.GetChildren())
            {
                if (child is NRewardButton btn && btn.Reward != null)
                {
                    remaining.Add(btn.Reward);
                }
            }

            // 如果还有剩余奖励，推送更新后的列表
            if (remaining.Count > 0)
            {
                PatchUtils.ScheduleRewardsState(remaining);
            }
            else
            {
                AgentActionExecutor.ScheduleUiUpdateSequence(
                    "rewards_screen",
                    () =>
                    {
                        var data = new
                        {
                            type = "REWARDS_SCREEN",
                            rewards = System.Array.Empty<object>(),
                            available_options = new[] { "reward_proceed" }
                        };
                        WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(data));
                    },
                    includeDeferredCallback: true,
                    processFrames: 2,
                    timerDelaySeconds: 0.15);
            }
        }
        catch (System.Exception ex)
        {
            Log.Error($"Reward collected push error: {ex.Message}");
        }
    }
}

// ====== 选牌界面钩子 ======

[HarmonyPatch(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.RefreshOptions))]
public static class NCardRewardSelectionScreen_Refresh_Patch
{
    public static void Postfix(NCardRewardSelectionScreen __instance, IReadOnlyList<CardCreationResult> options)
    {
        try
        {
            AgentActionExecutor.ScheduleUiUpdateSequence(
                "card_reward_selection",
                () =>
                {
                    var data = AgentActionExecutor.BuildCardSelectionState(__instance, options);
                    WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(data));
                    Log.Info($"Card selection pushed: {options.Count} cards");
                },
                includeDeferredCallback: true,
                processFrames: 2,
                timerDelaySeconds: 0.15);
        }
        catch (System.Exception ex)
        {
            Log.Error($"Card selection push error: {ex.Message}");
        }
    }
}

// ====== 升级/变化界面钩子 ======
// 注意: NDeckUpgradeSelectScreen 和 NDeckTransformSelectScreen 没有 RefreshOptions 方法，
// 状态推送已由通用的 TryBuildCardSelectionStateFromUi 逻辑处理，无需额外 Patch。
