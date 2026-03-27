using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Linq;
using System.Collections.Generic;
using System.Collections;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Events;
using Heokami.Scripts.Patches;

namespace Heokami.Scripts;

public static class AgentActionExecutor
{
    private sealed class CombatLogSnapshot
    {
        public int DrawPileCount { get; init; }
        public int DiscardPileCount { get; init; }
        public int CardsPlayedThisTurn { get; init; }
        public int CardsPlayedThisCombat { get; init; }
        public Dictionary<string, int> HandCounts { get; init; } = new();
        public Dictionary<uint, int> MonsterHp { get; init; } = new();
        public Dictionary<uint, int> MonsterBlock { get; init; } = new();
    }

    private sealed class GenericUiActionBinding
    {
        public WeakReference<Node>? NodeRef { get; init; }
        public Func<bool>? Callback { get; init; }
    }

    private sealed class GenericUiActionEntry
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("label")]
        public required string Label { get; init; }
    }

    public static NMainMenu? CurrentMainMenu { get; set; }
    private static object? _lastCardSelectionState;
    private static readonly Dictionary<string, GenericUiActionBinding> _genericUiActions = new();
    private static int _nextGenericUiActionId = 1;
    private static CombatLogSnapshot? _lastCombatLogSnapshot;
    private static int _scheduledStatePushSequence;
    private static readonly Dictionary<string, int> _scheduledUiUpdateSequences = new();

    public static void Init()
    {
        Log.Info("AgentActionExecutor initialized.");
    }

    public static void EnqueueCommand(string json)
    {
        Godot.Callable.From((Action)(() => ProcessCommand(json))).CallDeferred();
    }

    public static void ScheduleStatePushSequence(bool includeDeferredPush = true, int processFrames = 0, double? timerDelaySeconds = null)
    {
        int sequenceId = ++_scheduledStatePushSequence;

        if (includeDeferredPush)
        {
            Godot.Callable.From((Action)(() =>
            {
                if (sequenceId == _scheduledStatePushSequence)
                {
                    PushCurrentState();
                }
            })).CallDeferred();
        }

        if (processFrames > 0 || timerDelaySeconds.HasValue)
        {
            _ = RunScheduledStatePushSequenceAsync(sequenceId, processFrames, timerDelaySeconds);
        }
    }

    public static void ScheduleUiUpdateSequence(string key, Action callback, bool includeDeferredCallback = true, int processFrames = 0, double? timerDelaySeconds = null)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            key = "default";
        }

        int sequenceId = _scheduledUiUpdateSequences.TryGetValue(key, out var current) ? current + 1 : 1;
        _scheduledUiUpdateSequences[key] = sequenceId;

        if (includeDeferredCallback)
        {
            Godot.Callable.From((Action)(() =>
            {
                if (IsUiUpdateSequenceCurrent(key, sequenceId))
                {
                    callback();
                }
            })).CallDeferred();
        }

        if (processFrames > 0 || timerDelaySeconds.HasValue)
        {
            _ = RunScheduledUiUpdateSequenceAsync(key, sequenceId, callback, processFrames, timerDelaySeconds);
        }
    }

    private static async Task RunScheduledUiUpdateSequenceAsync(string key, int sequenceId, Action callback, int processFrames, double? timerDelaySeconds)
    {
        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null)
        {
            return;
        }

        for (int i = 0; i < processFrames; i++)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (!IsUiUpdateSequenceCurrent(key, sequenceId))
            {
                return;
            }
            callback();
        }

        if (timerDelaySeconds.HasValue)
        {
            await tree.ToSignal(tree.CreateTimer(timerDelaySeconds.Value), SceneTreeTimer.SignalName.Timeout);
            if (!IsUiUpdateSequenceCurrent(key, sequenceId))
            {
                return;
            }
            callback();
        }
    }

    private static bool IsUiUpdateSequenceCurrent(string key, int sequenceId)
    {
        return _scheduledUiUpdateSequences.TryGetValue(key, out var current) && current == sequenceId;
    }

    private static async Task RunScheduledStatePushSequenceAsync(int sequenceId, int processFrames, double? timerDelaySeconds)
    {
        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null)
        {
            return;
        }

        for (int i = 0; i < processFrames; i++)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (sequenceId != _scheduledStatePushSequence)
            {
                return;
            }
            PushCurrentState();
        }

        if (timerDelaySeconds.HasValue)
        {
            await tree.ToSignal(tree.CreateTimer(timerDelaySeconds.Value), SceneTreeTimer.SignalName.Timeout);
            if (sequenceId != _scheduledStatePushSequence)
            {
                return;
            }
            PushCurrentState();
        }
    }

    public static void BroadcastInfoLog(string category, string text, object? extra = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "INFO_LOG",
            ["category"] = category,
            ["text"] = text
        };
        if (extra != null)
        {
            payload["extra"] = extra;
        }
        WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(payload));
    }

    public static void ResetCombatLogSnapshot()
    {
        _lastCombatLogSnapshot = null;
    }

    private static CombatLogSnapshot CaptureCombatLogSnapshot(CombatState state, MegaCrit.Sts2.Core.Entities.Players.Player player)
    {
        var pcs = player.PlayerCombatState!;
        return new CombatLogSnapshot
        {
            DrawPileCount = pcs.DrawPile.Cards.Count,
            DiscardPileCount = pcs.DiscardPile.Cards.Count,
            CardsPlayedThisTurn = ParseInt(GetMemberValue(pcs, "CardsPlayedThisTurn", "CardsPlayedThisTurnCount", "NumCardsPlayedThisTurn")),
            CardsPlayedThisCombat = ParseInt(GetMemberValue(pcs, "CardsPlayedThisCombat", "CardsPlayedThisCombatCount", "NumCardsPlayedThisCombat")),
            HandCounts = pcs.Hand.Cards
                .GroupBy(card => card.Title)
                .ToDictionary(group => group.Key, group => group.Count()),
            MonsterHp = state.Enemies.Where(e => e.IsAlive && e.CombatId.HasValue).ToDictionary(e => e.CombatId!.Value, e => e.CurrentHp),
            MonsterBlock = state.Enemies.Where(e => e.IsAlive && e.CombatId.HasValue).ToDictionary(e => e.CombatId!.Value, e => e.Block)
        };
    }

    public static void EmitCombatDiffLogs(CombatState state, MegaCrit.Sts2.Core.Entities.Players.Player player, string eventType)
    {
        var current = CaptureCombatLogSnapshot(state, player);
        if (eventType == "COMBAT_STARTED" || _lastCombatLogSnapshot == null)
        {
            _lastCombatLogSnapshot = current;
            return;
        }

        var previous = _lastCombatLogSnapshot;
        if (current.CardsPlayedThisTurn > previous.CardsPlayedThisTurn)
        {
            BroadcastInfoLog("combat", $"本回合已出牌数: {current.CardsPlayedThisTurn}");
        }

        if (current.DrawPileCount < previous.DrawPileCount)
        {
            BroadcastInfoLog("combat", $"抽牌堆减少: {previous.DrawPileCount} -> {current.DrawPileCount}");
        }

        if (current.DiscardPileCount > previous.DiscardPileCount)
        {
            BroadcastInfoLog("combat", $"弃牌堆增加: {previous.DiscardPileCount} -> {current.DiscardPileCount}");
        }

        foreach (var handEntry in current.HandCounts)
        {
            var previousCount = previous.HandCounts.GetValueOrDefault(handEntry.Key, 0);
            if (handEntry.Value > previousCount)
            {
                BroadcastInfoLog("combat", $"进入手牌: {handEntry.Key} x{handEntry.Value - previousCount}");
            }
        }

        foreach (var previousEntry in previous.HandCounts)
        {
            var currentCount = current.HandCounts.GetValueOrDefault(previousEntry.Key, 0);
            if (currentCount < previousEntry.Value)
            {
                BroadcastInfoLog("combat", $"离开手牌: {previousEntry.Key} x{previousEntry.Value - currentCount}");
            }
        }

        foreach (var enemy in state.Enemies.Where(e => e.IsAlive))
        {
            if (enemy.CombatId.HasValue && previous.MonsterHp.TryGetValue(enemy.CombatId.Value, out var oldHp) && enemy.CurrentHp < oldHp)
            {
                BroadcastInfoLog("combat", $"{enemy.Monster?.Id.Entry ?? enemy.CombatId.ToString()} 受到伤害: {oldHp} -> {enemy.CurrentHp}");
            }

            if (enemy.CombatId.HasValue && previous.MonsterBlock.TryGetValue(enemy.CombatId.Value, out var oldBlock) && enemy.Block != oldBlock)
            {
                BroadcastInfoLog("combat", $"{enemy.Monster?.Id.Entry ?? enemy.CombatId.ToString()} 格挡变化: {oldBlock} -> {enemy.Block}");
            }
        }

        _lastCombatLogSnapshot = current;
    }

    public static void PushCurrentState()
    {
        _genericUiActions.Clear();

        if (NModalContainer.Instance != null && GodotObject.IsInstanceValid(NModalContainer.Instance) && NModalContainer.Instance.IsInsideTree())
        {
            bool hasAnyModal = false;
            foreach (var childNode in NModalContainer.Instance.GetChildren())
            {
                if (childNode.Name == "Backstop") continue;
                hasAnyModal = true;
            }
            if (hasAnyModal)
            {
                var modalState = BuildModalPopupState();
                if (modalState != null)
                {
                    WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(modalState));
                }
                else
                {
                    var modalOptionsList = new List<string>();
                    foreach (var childNode in NModalContainer.Instance.GetChildren())
                    {
                        if (childNode.Name == "Backstop") continue;
                        var vPopup = childNode.GetNodeOrNull<NVerticalPopup>("VerticalPopup")
                                         ?? childNode as NVerticalPopup
                                         ?? childNode.GetNodeOrNull<NVerticalPopup>("Popup/VerticalPopup");
                        if (vPopup != null)
                        {
                            if (vPopup.YesButton?.Visible == true && vPopup.YesButton.IsEnabled) modalOptionsList.Add("menu_confirm_yes");
                            if (vPopup.NoButton?.Visible == true && vPopup.NoButton.IsEnabled) modalOptionsList.Add("menu_confirm_no");
                        }
                    }

                    var modalStateJson = new { type = "SCREEN_STATE", screen = "ModalPopup", available_options = modalOptionsList.ToArray() };
                    WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(modalStateJson));
                }
                return;
            }
        }

        if (TryPushCardSelectionStateFromVisibleUi())
        {
            return;
        }

        if (CurrentMainMenu != null && GodotObject.IsInstanceValid(CurrentMainMenu) && CurrentMainMenu.IsInsideTree())
        {
            var activeMenu = CurrentMainMenu.SubmenuStack?.Peek();
            if (activeMenu == null)
            {
                var mainButtonsRoot = CurrentMainMenu.GetNodeOrNull<Control>("MainMenuTextButtons") ?? (Node)CurrentMainMenu;
                var genericActions = CollectGenericUiActions(mainButtonsRoot);
                var mainState = new { type = "SCREEN_STATE", screen = "MainMenu", available_options = Array.Empty<string>(), generic_actions = genericActions };
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(mainState));
            }
            else if (activeMenu is NSingleplayerSubmenu sSub)
            {
                var genericActions = CollectGenericUiActions(sSub);
                var sState = new { type = "SCREEN_STATE", screen = "SingleplayerSubmenu", available_options = Array.Empty<string>(), generic_actions = genericActions };
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(sState));
            }
            else if (activeMenu is NMultiplayerSubmenu mSub)
            {
                var genericActions = CollectGenericUiActions(mSub);
                var mState = new { type = "SCREEN_STATE", screen = "MultiplayerSubmenu", available_options = Array.Empty<string>(), generic_actions = genericActions };
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(mState));
            }
            else if (activeMenu is MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectScreen cSelect)
            {
                var cOptions = new List<string>();
                var charList = new List<object>();
                var genericActions = CollectGenericUiActions(cSelect);

                // 遍历实际的角色选择按钮，只添加已解锁的角色
                var btnContainer = cSelect.GetNodeOrNull<Control>("CharSelectButtons/ButtonContainer");
                if (btnContainer != null)
                {
                    foreach (var child in btnContainer.GetChildren())
                    {
                        if (child is MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectButton charBtn)
                        {
                            var charId = charBtn.Character?.Id.Entry ?? "";
                            bool locked = charBtn.IsLocked;
                            charList.Add(new { id = charId, locked = locked });
                            if (!locked && !charBtn.IsRandom)
                            {
                                cOptions.Add($"menu_select_character {charId}");
                            }
                        }
                    }
                }

                var cState = new
                {
                    type = "SCREEN_STATE",
                    screen = "CharacterSelectScreen",
                    characters = charList.ToArray(),
                    available_options = cOptions.ToArray(),
                    generic_actions = genericActions,
                    ready = TryFindEnabledButton(cSelect, "UnreadyButton", "CancelReadyButton"),
                    waiting = TryFindEnabledButton(cSelect, "UnreadyButton", "CancelReadyButton") && !HasCharacterSelectPrimaryAction(cSelect)
                };
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(cState));
            }
            else
            {
                var genericActions = CollectGenericUiActions(activeMenu);
                var genericState = BuildGenericUiState(activeMenu.GetType().Name, activeMenu);
                if (genericState != null)
                {
                    WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(genericState));
                }
                else
                {
                    var otherState = new { type = "SCREEN_STATE", screen = activeMenu.GetType().Name, available_options = Array.Empty<string>(), generic_actions = genericActions };
                    WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(otherState));
                }
            }
        }
        else if (NRun.Instance != null)
        {
            if (TryPushMapState())
            {
                return;
            }

            var eventRoom = NEventRoom.Instance;
            if (eventRoom?.Layout != null && GodotObject.IsInstanceValid(eventRoom.Layout) && eventRoom.Layout.IsInsideTree() && eventRoom.Layout.Visible)
            {
                var eventState = BuildEventOptionsState(eventRoom.Layout);
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(eventState));
                return;
            }

            // 在战斗/地图/房间流程中的状态推送
            var tRoom = NRun.Instance.TreasureRoom;
            if (tRoom != null && GodotObject.IsInstanceValid(tRoom) && tRoom.Visible)
            {
                // 检查宝箱开启后的详情界面 (NTreasureRoomRelicCollection)
                var relicScreen = tRoom.GetNodeOrNull<NTreasureRoomRelicCollection>("%RelicCollection");
                if (relicScreen != null && relicScreen.Visible)
                {
                    var rState = BuildTreasureRelicScreenState(tRoom);
                    WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(rState));
                    return; // 优先推送此状态
                }

                var tOptions = new List<string>();
                if (tRoom.ProceedButton?.IsEnabled == true) tOptions.Add("reward_proceed");
                var tState = new { type = "SCREEN_STATE", screen = "TreasureRoom", available_options = tOptions.ToArray() };
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(tState));
            }

            var mRoom = NRun.Instance.MerchantRoom;
            if (mRoom != null && GodotObject.IsInstanceValid(mRoom) && mRoom.Visible)
            {
                var mOptions = new List<string>();
                if (mRoom.ProceedButton?.IsEnabled == true) mOptions.Add("reward_proceed");
                var mState = new { type = "SCREEN_STATE", screen = "MerchantRoom", available_options = mOptions.ToArray() };
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(mState));
            }
        }

        // 战斗状态同步：每次执行完指令后推送最新战斗信息
        if (CombatManager.Instance != null && CombatManager.Instance.IsInProgress)
        {
            var combatState = CombatManager.Instance.DebugOnlyGetState();
            if (combatState != null)
            {
                var player = combatState.Players.FirstOrDefault();
                if (player?.PlayerCombatState != null)
                {
                    var combatData = BuildCombatStateJson(combatState, player, "COMBAT_STATE_UPDATED");
                    WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(combatData));
                }
            }
        }

        TryPushFallbackGenericUiState();
    }

    public static object BuildEventOptionsState(Node layout)
    {
        _genericUiActions.Clear();
        var optionButtons = EnumerateObjects(GetMemberValue(layout, "OptionButtons"))
            .Where(button => button != null)
            .ToArray();

        var options = new List<object>();
        var genericActions = new List<GenericUiActionEntry>();
        for (int index = 0; index < optionButtons.Length; index++)
        {
            var optionButton = optionButtons[index];
            var option = GetMemberValue(optionButton, "Option") as EventOption;
            if (option == null)
            {
                continue;
            }

            var title = SafeGetFormattedText(option.Title) ?? "";
            var description = SafeGetFormattedText(option.Description) ?? "";
            var locked = option.IsLocked;
            options.Add(new
            {
                index,
                title,
                description,
                locked
            });

            if (!locked)
            {
                var actionLabel = string.IsNullOrWhiteSpace(title) ? $"事件选项 {index + 1}" : title;
                if (optionButton is Node optionNode)
                {
                    genericActions.Add(RegisterGenericUiNode(optionNode, actionLabel));
                }
                else
                {
                    var capturedIndex = index;
                    genericActions.Add(RegisterGenericUiCallback(actionLabel, () =>
                    {
                        ExecuteEventChooseOption(capturedIndex);
                        return true;
                    }));
                }
            }
        }

        return new
        {
            type = "EVENT_OPTIONS",
            options = options.ToArray(),
            generic_actions = genericActions.ToArray()
        };
    }

    public static object BuildTreasureRelicScreenState(NTreasureRoom treasureRoom)
    {
        var availableOptions = new List<string>();
        if (treasureRoom.ProceedButton?.IsEnabled == true)
        {
            availableOptions.Add("reward_proceed");
        }

        var relicList = new List<object>();
        var currentRelics = RunManager.Instance.TreasureRoomRelicSynchronizer?.CurrentRelics;
        if (currentRelics != null)
        {
            for (int i = 0; i < currentRelics.Count; i++)
            {
                var relic = currentRelics[i];
                relicList.Add(new
                {
                    index = i,
                    name = relic.Title.GetFormattedText(),
                    effect = PatchUtils.StripBBCode(relic.DynamicDescription.GetFormattedText())
                });
                availableOptions.Add($"treasure_relic_select {i}");
            }
        }

        return new
        {
            type = "TREASURE_RELIC_SCREEN",
            relics = relicList.ToArray(),
            available_options = availableOptions.ToArray()
        };
    }

    public static object BuildCardSelectionState(NCardRewardSelectionScreen screen, IReadOnlyList<CardCreationResult> options)
    {
        var cardItems = new List<object>();
        for (int i = 0; i < options.Count; i++)
        {
            var card = options[i].Card;
            cardItems.Add(new
                {
                    index = i,
                    id = card.Id.Entry,
                    name = card.Title,
                    type = card.Type.ToString(),
                    cost = card.EnergyCost?.GetAmountToSpend() ?? 0,
                    description = PatchUtils.NormalizeGameText(card.GetDescriptionForPile(PileType.None))
                });
            }

        _genericUiActions.Clear();
        var genericActions = new List<GenericUiActionEntry>();
        foreach (var holder in FindCardHolders(screen))
        {
            var idx = genericActions.Count;
            if (idx >= cardItems.Count) break;
            var label = cardItems[idx] is not null ? $"选择 {GetAnonymousPropertyString(cardItems[idx], "name")}" : $"选择卡牌 {idx + 1}";
            genericActions.Add(RegisterGenericUiNode(holder, label));
        }

        if (TryFindEnabledButton(screen, "SkipButton", "UI/SkipButton", "%SkipButton"))
        {
            if (FindFirstInteractiveNodeByName(screen, "SkipButton") is { } skipNode)
            {
                genericActions.Add(RegisterGenericUiNode(skipNode, "跳过"));
            }
        }
        else if (FindCardSelectionSideControl(screen, FindCardHolders(screen).ToArray(), preferRight: false) is { } leftmostBackNode)
        {
            genericActions.Add(RegisterGenericUiNode(leftmostBackNode, "返回"));
        }

        if (TryFindEnabledButton(screen, "ConfirmButton", "UI/ConfirmButton", "%ConfirmButton", "ProceedButton", "UI/ProceedButton"))
        {
            var confirmNode = FindFirstInteractiveNodeByName(screen, "ConfirmButton", "ProceedButton");
            if (confirmNode != null)
            {
                genericActions.Add(RegisterGenericUiNode(confirmNode, "确认"));
            }
        }
        else if (FindCardSelectionSideControl(screen, FindCardHolders(screen).ToArray(), preferRight: true) is { } rightmostConfirmNode)
        {
            genericActions.Add(RegisterGenericUiNode(rightmostConfirmNode, "确认"));
        }

        var data = new
        {
            type = "CARD_SELECTION",
            cards = cardItems.ToArray(),
            available_options = Array.Empty<string>(),
            generic_actions = genericActions.ToArray()
        };

        _lastCardSelectionState = data;
        return data;
    }

    private static bool TryPushCardSelectionStateFromVisibleUi()
    {
        foreach (var root in new Node?[] { NOverlayStack.Instance, NEventRoom.Instance, NRun.Instance?.GlobalUi, NRun.Instance })
        {
            if (root == null || !GodotObject.IsInstanceValid(root) || !root.IsInsideTree()) continue;
            if (TryBuildCardSelectionStateFromUi(root, out var state))
            {
                _lastCardSelectionState = state;
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(state));
                return true;
            }
        }

        _lastCardSelectionState = null;
        return false;
    }

    private static bool TryPushMapState()
    {
        foreach (var root in new Node?[] { NRun.Instance?.GlobalUi, NRun.Instance })
        {
            if (root == null || !GodotObject.IsInstanceValid(root) || !root.IsInsideTree()) continue;

            var mapScreen = EnumerateNodeTree(root)
                .OfType<NMapScreen>()
                .FirstOrDefault(screen => screen.Visible && screen.IsVisibleInTree());
            if (mapScreen == null) continue;

            var map = AccessTools.Field(typeof(NMapScreen), "_map").GetValue(mapScreen) as MegaCrit.Sts2.Core.Map.ActMap;
            if (map == null) continue;

            MapPatches.PushMapState(mapScreen, map);
            return true;
        }

        return false;
    }

    private static IEnumerable<Node> GetCombatUiRoots()
    {
        if (NRun.Instance?.GlobalUi != null && GodotObject.IsInstanceValid(NRun.Instance.GlobalUi) && NRun.Instance.GlobalUi.IsInsideTree())
        {
            yield return NRun.Instance.GlobalUi;
        }

        if (NOverlayStack.Instance != null && GodotObject.IsInstanceValid(NOverlayStack.Instance) && NOverlayStack.Instance.IsInsideTree())
        {
            yield return NOverlayStack.Instance;
        }

        if (NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) && NRun.Instance.IsInsideTree())
        {
            yield return NRun.Instance;
        }
    }

    private static Node? FindCombatButtonNode(params string[] namesOrLabels)
    {
        foreach (var root in GetCombatUiRoots())
        {
            var byName = FindFirstInteractiveNodeByName(root, namesOrLabels);
            if (byName != null)
            {
                return byName;
            }

            var byLabel = EnumerateNodeTree(root)
                .OfType<Control>()
                .Where(control => control.Visible && control.IsVisibleInTree())
                .Where(IsGenericUiCandidate)
                .Select(control => new
                {
                    Control = control,
                    Label = ExtractNodeLabel(control)
                })
                .FirstOrDefault(x => namesOrLabels.Any(name =>
                    string.Equals(x.Label, name, StringComparison.OrdinalIgnoreCase) ||
                    x.Label.Contains(name, StringComparison.OrdinalIgnoreCase)));
            if (byLabel != null)
            {
                return byLabel.Control;
            }
        }

        return null;
    }

    public static object[] BuildMapGenericActions(MegaCrit.Sts2.Core.Map.ActMap map, MegaCrit.Sts2.Core.Map.MapCoord? currentLocation)
    {
        _genericUiActions.Clear();
        return GetClickableMapPoints(map, currentLocation)
            .Distinct()
            .Select(point =>
            {
                var col = point.coord.col;
                var row = point.coord.row;
                var label = $"地图 {point.PointType} ({col},{row})";
                return (object)RegisterGenericUiCallback(label, () => ExecuteMapSelectNode(col, row));
            })
            .ToArray();
    }

    public static MegaCrit.Sts2.Core.Map.MapPoint[] GetClickableMapPoints(MegaCrit.Sts2.Core.Map.ActMap map, MegaCrit.Sts2.Core.Map.MapCoord? currentLocation)
    {
        var clickablePoints = new List<MegaCrit.Sts2.Core.Map.MapPoint>();
        if (currentLocation == null)
        {
            clickablePoints.Add(map.StartingMapPoint);
        }
        else
        {
            var currentPoint = map.GetAllMapPoints().FirstOrDefault(p => p.coord.col == currentLocation.Value.col && p.coord.row == currentLocation.Value.row)
                ?? (map.StartingMapPoint.coord.col == currentLocation.Value.col && map.StartingMapPoint.coord.row == currentLocation.Value.row ? map.StartingMapPoint : null)
                ?? (map.BossMapPoint.coord.col == currentLocation.Value.col && map.BossMapPoint.coord.row == currentLocation.Value.row ? map.BossMapPoint : null)
                ?? (map.SecondBossMapPoint != null && map.SecondBossMapPoint.coord.col == currentLocation.Value.col && map.SecondBossMapPoint.coord.row == currentLocation.Value.row ? map.SecondBossMapPoint : null);
            if (currentPoint != null)
            {
                clickablePoints.AddRange(currentPoint.Children);
            }
        }

        return clickablePoints.ToArray();
    }

    private static bool TryBuildCardSelectionStateFromUi(Node root, out object state)
    {
        foreach (var node in EnumerateNodeTree(root))
        {
            if (node is not Control control || !control.Visible) continue;

            var cardHolders = FindCardHolders(node).ToArray();
            if (cardHolders.Length == 0) continue;

            var cardItems = new List<object>();
            for (int i = 0; i < cardHolders.Length; i++)
            {
                var cardData = GetCardDataFromHolder(cardHolders[i], i);
                if (cardData != null)
                {
                    cardItems.Add(cardData);
                }
            }

            if (cardItems.Count == 0) continue;

            _genericUiActions.Clear();
            var genericActions = new List<GenericUiActionEntry>();
            var selectionContext = GetCardSelectionContextText(root);
            for (int i = 0; i < cardItems.Count && i < cardHolders.Length; i++)
            {
                var cardName = GetAnonymousPropertyString(cardItems[i], "name");
                var label = string.IsNullOrWhiteSpace(cardName) ? $"选择卡牌 {i + 1}" : $"选择 {cardName}";
                var holder = cardHolders[i];
                var cardData = cardItems[i];
                genericActions.Add(RegisterGenericUiCallback(label, () =>
                {
                    BroadcastCardSelectionLog(selectionContext, cardData);
                    return TryActivateCardHolder(holder);
                }));
            }
            if (FindFirstInteractiveNodeByName(node, "SkipButton") is { } skipNode)
            {
                genericActions.Add(RegisterGenericUiNode(skipNode, "跳过"));
            }

            if (!TryAddKnownCardSelectionControls(node, root, cardHolders, genericActions, selectionContext))
            {
                if (FindCardSelectionSideControl(root, cardHolders, preferRight: false) is { } leftmostBackNode)
                {
                    genericActions.Add(RegisterGenericUiCallback("返回", () =>
                    {
                        BroadcastInfoLog("event", $"取消{selectionContext}");
                        return TryActivateRegisteredNode(leftmostBackNode);
                    }));
                }

                if (FindFirstInteractiveNodeByName(node, "ConfirmButton", "ProceedButton") is { } confirmNode)
                {
                    genericActions.Add(RegisterGenericUiCallback("确认", () =>
                    {
                        BroadcastInfoLog("event", $"确认{selectionContext}");
                        return TryActivateRegisteredNode(confirmNode);
                    }));
                }
                else if (FindCardSelectionSideControl(root, cardHolders, preferRight: true) is { } rightmostConfirmNode)
                {
                    genericActions.Add(RegisterGenericUiCallback("确认", () =>
                    {
                        BroadcastInfoLog("event", $"确认{selectionContext}");
                        return TryActivateRegisteredNode(rightmostConfirmNode);
                    }));
                }
            }

            var cardSelectionOptions = new List<string>();
            for (int i = 0; i < cardItems.Count; i++)
            {
                cardSelectionOptions.Add($"card_select {i}");
            }
            if (FindFirstInteractiveNodeByName(node, "SkipButton") != null)
            {
                cardSelectionOptions.Add("card_skip");
            }
            if (FindFirstInteractiveNodeByName(node, "ConfirmButton", "ProceedButton") != null
                || FindCardSelectionSideControl(root, cardHolders, preferRight: true) != null)
            {
                cardSelectionOptions.Add("card_confirm");
            }

            state = new
            {
                type = "CARD_SELECTION",
                cards = cardItems.ToArray(),
                available_options = cardSelectionOptions.ToArray(),
                generic_actions = genericActions.ToArray()
            };
            return true;
        }

        state = null!;
        return false;
    }

    private static bool TryAddKnownCardSelectionControls(Node node, Node root, Node[] cardHolders, List<GenericUiActionEntry> genericActions, string selectionContext)
    {
        var addedAny = false;

        if (node is NDeckUpgradeSelectScreen upgradeScreen)
        {
            var singlePreview = upgradeScreen.GetNodeOrNull<Control>("%UpgradeSinglePreviewContainer");
            var multiPreview = upgradeScreen.GetNodeOrNull<Control>("%UpgradeMultiPreviewContainer");
            if (singlePreview?.Visible == true)
            {
                addedAny |= TryRegisterCardSelectionControl(singlePreview.GetNodeOrNull<Node>("Cancel"), "返回", $"取消{selectionContext}", genericActions);
                addedAny |= TryRegisterCardSelectionControl(singlePreview.GetNodeOrNull<Node>("Confirm"), "确认", $"确认{selectionContext}", genericActions);
                return addedAny;
            }

            if (multiPreview?.Visible == true)
            {
                addedAny |= TryRegisterCardSelectionControl(multiPreview.GetNodeOrNull<Node>("Cancel"), "返回", $"取消{selectionContext}", genericActions);
                addedAny |= TryRegisterCardSelectionControl(multiPreview.GetNodeOrNull<Node>("Confirm"), "确认", $"确认{selectionContext}", genericActions);
                return addedAny;
            }

            addedAny |= TryRegisterCardSelectionControl(upgradeScreen.GetNodeOrNull<Node>("%Close"), "返回", $"取消{selectionContext}", genericActions);
            return addedAny;
        }

        if (node is NDeckTransformSelectScreen transformScreen)
        {
            var preview = transformScreen.GetNodeOrNull<Control>("%PreviewContainer");
            if (preview?.Visible == true)
            {
                addedAny |= TryRegisterCardSelectionControl(preview.GetNodeOrNull<Node>("Cancel"), "返回", $"取消{selectionContext}", genericActions);
                addedAny |= TryRegisterCardSelectionControl(preview.GetNodeOrNull<Node>("Confirm"), "确认", $"确认{selectionContext}", genericActions);
                return addedAny;
            }

            addedAny |= TryRegisterCardSelectionControl(transformScreen.GetNodeOrNull<Node>("%Close"), "返回", $"取消{selectionContext}", genericActions);
            addedAny |= TryRegisterCardSelectionControl(transformScreen.GetNodeOrNull<Node>("Confirm"), "确认", $"确认{selectionContext}", genericActions);
            return addedAny;
        }

        var addedBack = false;
        var addedConfirm = false;

        if (FindFirstInteractiveNodeByName(node, "ConfirmButton", "ProceedButton") is { } directConfirmNode)
        {
            addedConfirm = TryRegisterCardSelectionControl(directConfirmNode, "确认", $"确认{selectionContext}", genericActions);
        }

        if (FindCardSelectionSideControl(root, cardHolders, preferRight: false) is { } leftmostBackNode)
        {
            addedBack = TryRegisterCardSelectionControl(leftmostBackNode, "返回", $"取消{selectionContext}", genericActions);
        }

        if (!addedConfirm && FindCardSelectionSideControl(root, cardHolders, preferRight: true) is { } rightmostConfirmNode)
        {
            addedConfirm = TryRegisterCardSelectionControl(rightmostConfirmNode, "确认", $"确认{selectionContext}", genericActions);
        }

        return addedBack || addedConfirm;
    }

    private static bool TryRegisterCardSelectionControl(Node? node, string label, string logText, List<GenericUiActionEntry> genericActions)
    {
        if (node == null || !GodotObject.IsInstanceValid(node))
        {
            return false;
        }

        if (node is Control control && (!control.Visible || !control.IsVisibleInTree()))
        {
            return false;
        }

        if (node is NClickableControl clickable && !clickable.IsEnabled)
        {
            return false;
        }

        if (node is NButton button && !button.IsEnabled)
        {
            return false;
        }

        genericActions.Add(RegisterGenericUiCallback(label, () =>
        {
            BroadcastInfoLog("event", logText);
            return TryActivateRegisteredNode(node);
        }));
        return true;
    }

    private static IEnumerable<Node> EnumerateNodeTree(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;

            foreach (var child in node.GetChildren())
            {
                if (child is Node childNode)
                {
                    stack.Push(childNode);
                }
            }
        }
    }

    private static IEnumerable<Node> FindCardHolders(Node root)
    {
        foreach (var child in EnumerateNodeTree(root))
        {
            if (child is NGridCardHolder holder && holder.IsVisibleInTree())
            {
                yield return holder;
            }
        }
    }

    private static Node? GetRenderedCardNode(Node holder)
    {
        return GetMemberValue(holder, "CardNode", "_cardNode", "Card") as Node;
    }

    private static string? TryGetRenderedCardDescription(Node holder, string titleText)
    {
        var cardNode = GetRenderedCardNode(holder);
        var descriptionSource = GetMemberValue(cardNode, "_descriptionLabel", "DescriptionLabel");
        var text = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(descriptionSource, "Text", "text")));
        if (string.IsNullOrWhiteSpace(text) || text == titleText)
        {
            return null;
        }

        return text;
    }

    private static string? TryGetVisibleCardDescription(Node holder, string titleText)
    {
        string? best = null;
        foreach (var node in EnumerateNodeTree(holder))
        {
            if (node is Label label && label.Visible)
            {
                var text = PatchUtils.NormalizeGameText(label.Text);
                if (string.IsNullOrWhiteSpace(text) || text == titleText) continue;
                if (text.Contains("res://", StringComparison.OrdinalIgnoreCase)) continue;
                if (best == null || text.Length > best.Length) best = text;
            }
            else if (node is RichTextLabel richText && richText.Visible)
            {
                var text = PatchUtils.NormalizeGameText(richText.Text);
                if (string.IsNullOrWhiteSpace(text) || text == titleText) continue;
                if (text.Contains("res://", StringComparison.OrdinalIgnoreCase)) continue;
                if (best == null || text.Length > best.Length) best = text;
            }
        }

        if (!string.IsNullOrWhiteSpace(best))
        {
            var lines = best
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => !line.Contains("res://", StringComparison.OrdinalIgnoreCase))
                .Where(line => line != titleText)
                .ToArray();
            if (lines.Length > 0)
            {
                best = string.Join("\n", lines);
            }
        }

        return best;
    }

    private static object? GetCardCostFromModel(object? card)
    {
        if (card is CardModel cardModel)
        {
            return cardModel.EnergyCost.CostsX ? "X" : cardModel.EnergyCost.GetAmountToSpend();
        }

        var energyCost = GetMemberValue(card, "EnergyCost");
        if (energyCost == null)
        {
            return null;
        }

        try
        {
            var getAmountMethod = energyCost.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "GetAmountToSpend" && m.GetParameters().Length == 0);
            if (getAmountMethod?.Invoke(energyCost, Array.Empty<object>()) is { } amount)
            {
                return amount;
            }
        }
        catch
        {
        }

        return GetMemberValue(energyCost, "Canonical", "_base", "BaseAmount", "_baseAmount");
    }

    private static string? TryGetRenderedCardCost(Node holder)
    {
        var cardNode = GetRenderedCardNode(holder);
        var energyLabel = GetMemberValue(cardNode, "_energyLabel", "EnergyLabel");
        var text = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(energyLabel, "Text", "text")));
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text;
    }

    private static object BuildUpgradePreviewData(object previewCard)
    {
        var title = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(previewCard, "Title", "Name")));
        var type = GetMemberValue(previewCard, "Type")?.ToString() ?? "";
        var cost = GetCardCostFromModel(previewCard) ?? "?";
        var description = previewCard is CardModel previewCardModel
            ? PatchUtils.NormalizeGameText(previewCardModel.GetDescriptionForUpgradePreview())
            : PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(previewCard, "DynamicDescription", "Description")));

        return new
        {
            name = title,
            type,
            cost,
            description
        };
    }

    private static object TryGetVisibleCardCost(Node holder)
    {
        string? best = null;
        foreach (var node in EnumerateNodeTree(holder))
        {
            string? text = null;
            if (node is Label label && label.Visible)
            {
                text = label.Text;
            }
            else if (node is RichTextLabel richText && richText.Visible)
            {
                text = richText.Text;
            }

            if (string.IsNullOrWhiteSpace(text)) continue;
            var normalized = PatchUtils.NormalizeGameText(text);
            if (normalized == "X") return "X";
            if (normalized == "-") return "-";

            if (int.TryParse(normalized, out var numericCost))
            {
                if (best == null || normalized.Length < best.Length)
                {
                    best = normalized;
                }
            }
        }

        return best != null && int.TryParse(best, out var cost) ? cost : "?";
    }

    private static object? GetCardDataFromHolder(Node holder, int index)
    {
        var cardSource = GetMemberValue(holder, "Card", "CreationResult", "DisplayedCard", "CardModel");
        var card = GetMemberValue(cardSource, "Card") ?? cardSource;
        if (card == null) return null;

        var idObj = GetMemberValue(card, "Id");
        var idEntry = GetMemberValue(idObj, "Entry")?.ToString() ?? idObj?.ToString() ?? "";
        var titleValue = GetMemberValue(card, "Title", "Name");
        var title = PatchUtils.NormalizeGameText(SafeGetFormattedText(titleValue));
        var type = GetMemberValue(card, "Type")?.ToString() ?? "";
        var targetType = GetMemberValue(card, "TargetType")?.ToString() ?? "";
        var renderedCost = TryGetRenderedCardCost(holder);
        object cost;
        if (!string.IsNullOrWhiteSpace(renderedCost) && (renderedCost == "X" || renderedCost == "-" || int.TryParse(renderedCost, out _)))
        {
            cost = renderedCost == "X" || renderedCost == "-" ? renderedCost : int.Parse(renderedCost);
        }
        else if (GetCardCostFromModel(card) is { } modelCost)
        {
            cost = modelCost;
        }
        else
        {
            cost = TryGetVisibleCardCost(holder);
        }

        var description = GetMemberValue(card, "DynamicDescription", "Description");
        var descriptionText = TryGetRenderedCardDescription(holder, title)
            ?? TryGetVisibleCardDescription(holder, title)
            ?? PatchUtils.NormalizeGameText(SafeGetFormattedText(description));
        var upgradePreview = BuildCardUpgradePreview(card, holder);

        return new
        {
            index,
            id = idEntry,
            name = title,
            type,
            cost,
            target_type = targetType,
            description = PatchUtils.NormalizeGameText(descriptionText),
            upgrade_preview = upgradePreview
        };
    }

    public static object? BuildCardUpgradePreview(object? card, Node? holder = null)
    {
        try
        {
            if (card == null)
            {
                return null;
            }

            var canUpgradeValue = GetMemberValue(card, "CanUpgrade", "IsUpgradable");
            if (canUpgradeValue is bool canUpgrade && !canUpgrade)
            {
                return null;
            }

            if (holder != null && GetMemberValue(holder, "_upgradedCard", "UpgradedCard") is { } holderPreviewCard)
            {
                return BuildUpgradePreviewData(holderPreviewCard);
            }

            var clone = CloneCardForPreview(card);
            if (clone == null)
            {
                return null;
            }

            var upgraded = InvokeAnyMethod(clone, new[] { "UpgradeInternal", "Upgrade", "ApplyUpgrade", "UpgradeCard", "PreviewUpgrade" });
            if (!upgraded)
            {
                return null;
            }

            var previewType = GetMemberValue(card, "Pile") is { } pile && GetMemberValue(pile, "Type")?.ToString()?.Contains("Hand", StringComparison.OrdinalIgnoreCase) == true
                ? Enum.Parse(typeof(CardUpgradePreviewType), "Combat")
                : Enum.Parse(typeof(CardUpgradePreviewType), "Deck");
            var previewTypeProperty = clone.GetType().GetProperty("UpgradePreviewType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (previewTypeProperty != null && previewTypeProperty.CanWrite)
            {
                previewTypeProperty.SetValue(clone, previewType);
            }

            var preview = BuildUpgradePreviewData(clone);
            var title = GetAnonymousPropertyString(preview, "name");
            var description = GetAnonymousPropertyString(preview, "description");
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(description))
            {
                return null;
            }

            return preview;
        }
        catch
        {
            return null;
        }
    }

    public static string DescribeCardForLog(object? card)
    {
        if (card == null)
        {
            return "未知卡牌";
        }

        if (card is CardModel cardModel)
        {
            var name = PatchUtils.NormalizeGameText(SafeGetFormattedText(cardModel.Title));
            var type = cardModel.Type.ToString();
            var cost = cardModel.EnergyCost?.GetAmountToSpend();
            var description = PatchUtils.NormalizeGameText(cardModel.GetDescriptionForPile(PileType.None));

            var parts = new List<string>();
            if (cost.HasValue)
            {
                parts.Add($"[⚡{cost.Value}]");
            }
            if (!string.IsNullOrWhiteSpace(name))
            {
                parts.Add(name);
            }
            if (!string.IsNullOrWhiteSpace(type))
            {
                parts.Add($"({type})");
            }

            var header = string.Join(" ", parts);
            if (string.IsNullOrWhiteSpace(description))
            {
                return string.IsNullOrWhiteSpace(header) ? "未知卡牌" : header;
            }

            return string.IsNullOrWhiteSpace(header) ? description : $"{header} - {description}";
        }

        var fallbackName = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(card, "Title", "Name")));
        return string.IsNullOrWhiteSpace(fallbackName) ? card.ToString() ?? "未知卡牌" : fallbackName;
    }

    public static string DescribeUpgradePreviewForLog(object? card)
    {
        var preview = BuildCardUpgradePreview(card);
        if (preview == null)
        {
            return "";
        }

        var cost = GetAnonymousPropertyValue(preview, "cost")?.ToString();
        var name = GetAnonymousPropertyString(preview, "name");
        var type = GetAnonymousPropertyString(preview, "type");
        var description = PatchUtils.NormalizeGameText(GetAnonymousPropertyString(preview, "description"));

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(cost))
        {
            parts.Add($"[⚡{cost}]");
        }
        if (!string.IsNullOrWhiteSpace(name))
        {
            parts.Add(name);
        }
        if (!string.IsNullOrWhiteSpace(type))
        {
            parts.Add($"({type})");
        }

        var header = string.Join(" ", parts);
        if (string.IsNullOrWhiteSpace(description))
        {
            return header;
        }

        return string.IsNullOrWhiteSpace(header) ? description : $"{header} - {description}";
    }

    private static object? CloneCardForPreview(object card)
    {
        try
        {
            var cardScope = GetMemberValue(card, "CardScope");
            var cloneFromScope = cardScope?.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "CloneCard" && m.GetParameters().Length == 1)?
                .Invoke(cardScope, new[] { card });
            if (cloneFromScope != null)
            {
                return cloneFromScope;
            }
        }
        catch
        {
        }

        foreach (var methodName in new[] { "Clone", "Copy", "Duplicate", "DeepCopy", "CreateCopy" })
        {
            try
            {
                var method = card.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == 0);
                if (method == null) continue;

                var clone = method.Invoke(card, Array.Empty<object>());
                if (clone != null)
                {
                    return clone;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static NClickableControl? FindClickableControl(Node root, params string[] paths)
    {
        foreach (var path in paths)
        {
            var control = root.GetNodeOrNull<NClickableControl>(path);
            if (control != null)
            {
                return control;
            }
        }

        return null;
    }

    private static bool TryFindEnabledButton(Node root, params string[] paths)
    {
        var clickable = FindClickableControl(root, paths);
        if (clickable?.Visible == true && clickable.IsEnabled)
        {
            return true;
        }

        foreach (var path in paths)
        {
            var button = root.GetNodeOrNull<NButton>(path);
            if (button?.Visible == true && button.IsEnabled)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryClickButton(Node root, params string[] paths)
    {
        var clickable = FindClickableControl(root, paths);
        if (clickable?.Visible == true && clickable.IsEnabled)
        {
            clickable.ForceClick();
            return true;
        }

        foreach (var path in paths)
        {
            var button = root.GetNodeOrNull<NButton>(path);
            if (button?.Visible == true && button.IsEnabled)
            {
                if (InvokeAnyMethod(button, new[] { "ForceClick", "Pressed", "OnPressed", "ButtonUp", "EmitPressed" }))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void AddOptionIfInteractive(Node root, List<string> options, string action, params string[] paths)
    {
        if (TryFindEnabledButton(root, paths) && !options.Contains(action))
        {
            options.Add(action);
        }
    }

    private static bool HasCharacterSelectPrimaryAction(Node root)
    {
        return FindCharacterSelectPrimaryAction(root) != null;
    }

    private static Node? FindCharacterSelectPrimaryAction(Node root)
    {
        var candidates = EnumerateNodeTree(root)
            .Select(node => new
            {
                Node = node,
                Name = node.Name.ToString()
            })
            .Where(x => x.Node is NClickableControl || x.Node is NButton)
            .Where(x => x.Node is Control control && control.Visible && control.IsVisibleInTree())
            .Where(x => x.Node is NClickableControl clickable ? clickable.IsEnabled : x.Node is NButton button && button.IsEnabled)
            .Where(x => !string.Equals(x.Name, "BackButton", StringComparison.OrdinalIgnoreCase))
            .Where(x => !string.Equals(x.Name, "UnreadyButton", StringComparison.OrdinalIgnoreCase))
            .Where(x => !string.Equals(x.Name, "CancelReadyButton", StringComparison.OrdinalIgnoreCase))
            .Where(x => !x.Name.Contains("CharSelect", StringComparison.OrdinalIgnoreCase))
            .Where(x => !x.Name.Contains("Character", StringComparison.OrdinalIgnoreCase))
            .Where(x => !x.Name.Contains("buttoncontainer", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Node as Control)
            .Where(control => control != null)
            .OrderByDescending(control => control!.GlobalPosition.X)
            .ThenByDescending(control => control!.Size.X)
            .Cast<Control>()
            .ToArray();

        return candidates.FirstOrDefault();
    }

    private static List<string> BuildMenuOptionsFromNode(Node root)
    {
        var options = new List<string>();
        var mappings = new (string action, string[] names)[]
        {
            ("menu_choose_standard", new[] { "StandardButton", "StandardModeButton", "Standard", "StandardMode" }),
            ("menu_choose_daily", new[] { "DailyButton", "DailyModeButton", "Daily", "DailyMode" }),
            ("menu_choose_custom", new[] { "CustomRunButton", "CustomButton", "CustomModeButton", "Custom", "CustomMode" }),
            ("menu_host", new[] { "HostButton", "Host" }),
            ("menu_join", new[] { "JoinButton", "Join" }),
            ("menu_load", new[] { "LoadButton", "Load" }),
            ("menu_abandon", new[] { "AbandonButton", "Abandon" }),
            ("menu_embark", new[] { "ConfirmButton", "EmbarkButton", "ReadyButton" }),
        };

        foreach (var (action, names) in mappings)
        {
            if (FindFirstInteractiveNodeByName(root, names) != null && !options.Contains(action))
            {
                options.Add(action);
            }
        }

        if (HasCharacterSelectPrimaryAction(root) && !options.Contains("menu_embark"))
        {
            options.Add("menu_embark");
        }

        return options;
    }

    private static Node? FindFirstInteractiveNodeByName(Node root, params string[] names)
    {
        foreach (var node in EnumerateNodeTree(root))
        {
            if (node.Name.IsEmpty) continue;
            var nodeName = node.Name.ToString();
            if (!names.Any(name => string.Equals(nodeName, name, StringComparison.OrdinalIgnoreCase))) continue;

            if (node is NClickableControl clickable && clickable.Visible && clickable.IsEnabled)
            {
                return clickable;
            }

            if (node is NButton button && button.Visible && button.IsEnabled)
            {
                return button;
            }

            if (node is Control control && control.Visible && control.IsVisibleInTree() && HasAnyInvokeMethod(node, "ForceClick", "Pressed", "OnPressed", "Select", "Choose"))
            {
                return control;
            }
        }

        return null;
    }

    private static object? BuildModalPopupState()
    {
        if (NModalContainer.Instance == null || !GodotObject.IsInstanceValid(NModalContainer.Instance) || !NModalContainer.Instance.IsInsideTree())
        {
            return null;
        }

        var genericActions = CollectGenericUiActions(NModalContainer.Instance);
        var textCandidates = new List<(string Text, float Y, int Length)>();

        foreach (var child in EnumerateNodeTree(NModalContainer.Instance))
        {
            if (child.Name == "Backstop") continue;

            if (child is Label label && label.Visible && label.IsVisibleInTree())
            {
                var text = PatchUtils.NormalizeGameText(label.Text);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    textCandidates.Add((text, label.GlobalPosition.Y, text.Length));
                }
            }
            else if (child is RichTextLabel richText && richText.Visible && richText.IsVisibleInTree())
            {
                var text = PatchUtils.NormalizeGameText(richText.Text);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    textCandidates.Add((text, richText.GlobalPosition.Y, text.Length));
                }
            }
        }

        var buttonLabels = genericActions
            .Select(action => action.Label)
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var modalTexts = textCandidates
            .Select(x => x.Text.Trim())
            .Where(text => !buttonLabels.Contains(text))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string title = modalTexts
            .Where(text => text.Length <= 24)
            .FirstOrDefault()
            ?? string.Empty;

        string message = string.Join("\n", modalTexts.Where(text => !string.Equals(text, title, StringComparison.OrdinalIgnoreCase)));

        return new
        {
            type = "SCREEN_STATE",
            screen = "ModalPopup",
            title,
            message,
            available_options = Array.Empty<string>(),
            generic_actions = genericActions
        };
    }

    private static string ExtractNodeLabel(Node node)
    {
        if (node is NButton button)
        {
            var text = PatchUtils.NormalizeGameText(ReadTextLikeProperty(button));
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        var textCandidates = new List<(string Text, float Y, int Length)>();
        foreach (var child in EnumerateNodeTree(node))
        {
            if (child == node) continue;
            if (child is Label label && label.Visible)
            {
                var text = PatchUtils.NormalizeGameText(label.Text);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var y = label.GetParent() is Control ? label.GlobalPosition.Y : 0f;
                    textCandidates.Add((text, y, text.Length));
                }
            }
            else if (child is RichTextLabel richText && richText.Visible)
            {
                var text = PatchUtils.NormalizeGameText(richText.Text);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var y = richText.GetParent() is Control ? richText.GlobalPosition.Y : 0f;
                    textCandidates.Add((text, y, text.Length));
                }
            }
        }

        var preferredText = textCandidates
            .Where(x => x.Length <= 24)
            .OrderBy(x => x.Y)
            .ThenBy(x => x.Length)
            .Select(x => x.Text)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(preferredText))
        {
            return preferredText;
        }

        var fallbackText = textCandidates
            .OrderBy(x => x.Y)
            .ThenBy(x => x.Length)
            .Select(x => x.Text)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(fallbackText))
        {
            return fallbackText;
        }

        var fallback = PatchUtils.NormalizeGameText(node.Name.ToString());
        fallback = MapNodeNameToUiLabel(fallback);
        if (fallback.Contains("Button", StringComparison.OrdinalIgnoreCase))
        {
            fallback = fallback.Replace("Button", "", StringComparison.OrdinalIgnoreCase).Trim();
        }
        return fallback;
    }

    private static string ReadTextLikeProperty(object target)
    {
        foreach (var propertyName in new[] { "Text", "Label", "ButtonText", "DisplayText", "Title" })
        {
            try
            {
                var property = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (property?.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                if (property?.GetValue(target) is string text && !string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
            catch
            {
                // Ignore text property lookup failures and continue to other sources.
            }
        }

        return string.Empty;
    }

    private static string MapNodeNameToUiLabel(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        if (name.Contains("Back", StringComparison.OrdinalIgnoreCase))
        {
            return "返回";
        }

        if (name.Contains("Unready", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("CancelReady", StringComparison.OrdinalIgnoreCase))
        {
            return "取消准备";
        }

        if (name.Contains("Embark", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Confirm", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Ready", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Check", StringComparison.OrdinalIgnoreCase))
        {
            return "确定/出发";
        }

        if (name.Contains("Yes", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Ok", StringComparison.OrdinalIgnoreCase))
        {
            return "是";
        }

        if (name.Contains("No", StringComparison.OrdinalIgnoreCase))
        {
            return "否";
        }

        return name;
    }

    private static string GetAnonymousPropertyString(object source, string name)
    {
        try
        {
            var property = source.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            return property?.GetValue(source)?.ToString() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static object? GetAnonymousPropertyValue(object source, string name)
    {
        try
        {
            var property = source.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            return property?.GetValue(source);
        }
        catch
        {
            return null;
        }
    }

    private static string GetCardSelectionContextText(Node root)
    {
        foreach (var node in EnumerateNodeTree(root))
        {
            string? text = null;
            if (node is Label label && label.Visible)
            {
                text = PatchUtils.NormalizeGameText(label.Text);
            }
            else if (node is RichTextLabel richText && richText.Visible)
            {
                text = PatchUtils.NormalizeGameText(richText.Text);
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (text.Contains("选择") && (text.Contains("升级") || text.Contains("变化") || text.Contains("变换") || text.Contains("移除")))
            {
                return text;
            }
        }

        return "选牌";
    }

    private static void BroadcastCardSelectionLog(string contextText, object cardData)
    {
        var cardName = GetAnonymousPropertyString(cardData, "name");
        if (string.IsNullOrWhiteSpace(cardName))
        {
            return;
        }

        if (contextText.Contains("升级"))
        {
            var upgradePreview = GetAnonymousPropertyValue(cardData, "upgrade_preview");
            var upgradeDescription = upgradePreview != null ? GetAnonymousPropertyValue(upgradePreview, "description")?.ToString() ?? "" : "";
            var suffix = string.IsNullOrWhiteSpace(upgradeDescription) ? "" : $" => {PatchUtils.NormalizeGameText(upgradeDescription)}";
            BroadcastInfoLog("event", $"已选择升级牌: {cardName}{suffix}");
        }
        else if (contextText.Contains("变化") || contextText.Contains("变换"))
        {
            BroadcastInfoLog("event", $"已选择变化牌: {cardName}");
        }
        else
        {
            BroadcastInfoLog("event", $"已选择卡牌: {cardName}");
        }
    }

    private static bool IsGenericUiCandidate(Node node)
    {
        if (node is not Control control || !control.Visible || !control.IsVisibleInTree())
        {
            return false;
        }

        var nodeName = node.Name.ToString();
        if (nodeName.Contains("CharSelect", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Character", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Portrait", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Backstop", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Background", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Container", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (node is NClickableControl clickable)
        {
            return clickable.IsEnabled;
        }

        if (node is NButton button)
        {
            return button.IsEnabled;
        }

        return HasAnyInvokeMethod(node, "ForceClick", "Pressed", "OnPressed", "Select", "Choose");
    }

    private static bool HasInteractiveDescendant(Control control)
    {
        foreach (var child in control.GetChildren())
        {
            if (child is not Control childControl || !childControl.Visible || !childControl.IsVisibleInTree())
            {
                continue;
            }

            if (IsGenericUiCandidate(childControl))
            {
                return true;
            }

            if (HasInteractiveDescendant(childControl))
            {
                return true;
            }
        }

        return false;
    }

    private static GenericUiActionEntry[] CollectGenericUiActions(Node root)
    {
        _genericUiActions.Clear();

        var actionEntries = EnumerateNodeTree(root)
            .Where(IsGenericUiCandidate)
            .OfType<Control>()
            .Select(control => new
            {
                Control = control,
                Label = ExtractNodeLabel(control)
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Label))
            .Where(x => x.Label.Length <= 24)
            .Where(x => x.Label.Length >= 1)
            .Where(x => x.Label.Any(ch => !char.IsPunctuation(ch)))
            .Where(x => x.Control.Size.X <= 640f || x.Control.Size.Y <= 220f)
            .OrderBy(x => x.Control.GlobalPosition.Y)
            .ThenBy(x => x.Control.GlobalPosition.X)
            .GroupBy(x => new
            {
                X = MathF.Round(x.Control.GlobalPosition.X / 48f),
                Y = MathF.Round(x.Control.GlobalPosition.Y / 48f)
            })
            .Select(g => g
                .OrderBy(x => x.Label.Length)
                .ThenBy(x => x.Control.GlobalPosition.Y)
                .First())
            .ToArray();

        var actions = new List<GenericUiActionEntry>();
        foreach (var entry in actionEntries)
        {
            actions.Add(RegisterGenericUiNode(entry.Control, entry.Label));
        }

        return actions.ToArray();
    }

    private static GenericUiActionEntry RegisterGenericUiNode(Node node, string label)
    {
        var actionId = (_nextGenericUiActionId++).ToString();
        _genericUiActions[actionId] = new GenericUiActionBinding
        {
            NodeRef = new WeakReference<Node>(node)
        };
        return new GenericUiActionEntry
        {
            Id = actionId,
            Label = label
        };
    }

    private static GenericUiActionEntry RegisterGenericUiCallback(string label, Func<bool> callback)
    {
        var actionId = (_nextGenericUiActionId++).ToString();
        _genericUiActions[actionId] = new GenericUiActionBinding
        {
            Callback = callback
        };
        return new GenericUiActionEntry
        {
            Id = actionId,
            Label = label
        };
    }

    private static object? BuildGenericUiState(string screenName, Node root)
    {
        var actions = CollectGenericUiActions(root);
        if (actions.Length == 0)
        {
            return null;
        }

        return new
        {
            type = "GENERIC_UI",
            screen = screenName,
            actions
        };
    }

    private static bool TryPushFallbackGenericUiState()
    {
        foreach (var root in new Node?[] { NOverlayStack.Instance, NRun.Instance?.GlobalUi, NRun.Instance })
        {
            if (root == null || !GodotObject.IsInstanceValid(root) || !root.IsInsideTree())
            {
                continue;
            }

            foreach (var candidate in GetFallbackGenericUiCandidates(root))
            {
                var genericState = BuildGenericUiState(candidate.GetType().Name, candidate);
                if (genericState == null)
                {
                    continue;
                }

                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(genericState));
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<Node> GetFallbackGenericUiCandidates(Node root)
    {
        var seen = new HashSet<Node>();

        foreach (var child in root.GetChildren())
        {
            if (child is Node node && seen.Add(node) && IsFallbackGenericUiCandidate(node))
            {
                yield return node;
            }
        }

        foreach (var node in EnumerateNodeTree(root))
        {
            if (node == root || !seen.Add(node) || !IsFallbackGenericUiCandidate(node))
            {
                continue;
            }

            yield return node;
        }
    }

    private static bool IsFallbackGenericUiCandidate(Node node)
    {
        if (node is not Control control || !control.Visible || !control.IsVisibleInTree())
        {
            return false;
        }

        var nodeName = node.Name.ToString();
        if (string.IsNullOrWhiteSpace(nodeName) ||
            nodeName.Contains("Backstop", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Map", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Merchant", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Treasure", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Event", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Reward", StringComparison.OrdinalIgnoreCase) ||
            nodeName.Contains("Card", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var interactiveCount = EnumerateNodeTree(node)
            .OfType<Control>()
            .Count(IsGenericUiCandidate);
        if (interactiveCount == 0)
        {
            return false;
        }

        var textCount = EnumerateNodeTree(node)
            .Count(child =>
                child is Label label && label.Visible && label.IsVisibleInTree() && !string.IsNullOrWhiteSpace(PatchUtils.NormalizeGameText(label.Text)) ||
                child is RichTextLabel richText && richText.Visible && richText.IsVisibleInTree() && !string.IsNullOrWhiteSpace(PatchUtils.NormalizeGameText(richText.Text)));

        return textCount > 0 || interactiveCount <= 3;
    }

    private static bool ExecuteGenericUiClick(string actionId)
    {
        if (!_genericUiActions.TryGetValue(actionId, out var binding))
        {
            return false;
        }

        if (binding.Callback != null)
        {
            return binding.Callback();
        }

        if (binding.NodeRef == null || !binding.NodeRef.TryGetTarget(out var node) || !GodotObject.IsInstanceValid(node))
        {
            _genericUiActions.Remove(actionId);
            return false;
        }

        return TryActivateRegisteredNode(node);
    }

    private static bool TryActivateRegisteredNode(Node node)
    {
        if (TryActivateMenuNode(node))
        {
            return true;
        }

        if (TryActivateCardHolder(node))
        {
            return true;
        }

        return false;
    }

    private static bool HasAnyInvokeMethod(object target, params string[] methodNames)
    {
        var type = target.GetType();
        return methodNames.Any(name =>
            type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Any(method => method.Name == name && method.GetParameters().Length == 0));
    }

    private static bool TryActivateMenuNode(Node node)
    {
        if (node is NClickableControl clickable && clickable.Visible && clickable.IsEnabled)
        {
            clickable.ForceClick();
            return true;
        }

        if (node is NButton button && button.Visible && button.IsEnabled)
        {
            if (InvokeAnyMethod(button, new[] { "ForceClick", "Pressed", "OnPressed", "ButtonUp", "EmitPressed" }))
            {
                return true;
            }
        }

        return InvokeAnyMethod(node, new[] { "ForceClick", "Pressed", "OnPressed", "Select", "Choose" });
    }

    // 用反射获取 Creature 的 private _powers 列表
    private static readonly FieldInfo? _powersField = typeof(Creature).GetField("_powers", BindingFlags.NonPublic | BindingFlags.Instance);

    private static object[] GetCreaturePowers(Creature creature)
    {
        var powers = _powersField?.GetValue(creature) as List<PowerModel>;
        if (powers == null || powers.Count == 0) return Array.Empty<object>();
        return powers.Where(p => p.IsVisible).Select(p => new
        {
            id = p.Id.Entry,
            name = p.Title.GetFormattedText(),
            amount = p.DisplayAmount,
            type = p.Type.ToString(),  // Buff 或 Debuff
            description = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(p, "DynamicDescription", "Description")))
        }).ToArray<object>();
    }

    private static object? GetMemberValue(object? source, params string[] memberNames)
    {
        if (source == null) return null;

        var sourceType = source.GetType();
        foreach (var memberName in memberNames)
        {
            var property = sourceType.GetProperty(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (property != null)
            {
                return property.GetValue(source);
            }

            var field = sourceType.GetField(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null)
            {
                return field.GetValue(source);
            }
        }

        return null;
    }

    private static int ParseInt(object? value)
    {
        if (value == null) return 0;
        return int.TryParse(value.ToString(), out var parsed) ? parsed : 0;
    }

    private static string GetCreatureLabel(object? creature)
    {
        if (creature == null)
        {
            return "无目标";
        }

        var monsterId = GetMemberValue(GetMemberValue(creature, "Monster"), "Id");
        var monsterEntry = GetMemberValue(monsterId, "Entry")?.ToString();
        if (!string.IsNullOrWhiteSpace(monsterEntry))
        {
            return monsterEntry;
        }

        var directId = GetMemberValue(creature, "Id");
        var directEntry = GetMemberValue(directId, "Entry")?.ToString() ?? directId?.ToString();
        if (!string.IsNullOrWhiteSpace(directEntry))
        {
            return directEntry;
        }

        var combatId = GetMemberValue(creature, "CombatId");
        return combatId?.ToString() ?? creature.ToString() ?? "无目标";
    }

    private static string[] GetCardTitlesFromContainer(object? container, int take = 8)
    {
        if (container == null)
        {
            return Array.Empty<string>();
        }

        var cardsObj = GetMemberValue(container, "Cards", "_cards") ?? container;
        return EnumerateObjects(cardsObj)
            .Select(cardObj => PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(cardObj, "Title", "Name"))))
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .Take(take)
            .ToArray();
    }

    public static string SafeGetFormattedText(object? value)
    {
        if (value == null) return "";

        var rawText = GetMemberValue(value, "Text", "Value", "_text", "_value", "RawText", "rawText", "Template", "template");
        if (rawText is string rawString && !string.IsNullOrWhiteSpace(rawString))
        {
            return PatchUtils.NormalizeGameText(rawString);
        }

        try
        {
            var method = value.GetType().GetMethod("GetFormattedText", Type.EmptyTypes);
            if (method != null)
            {
                return method.Invoke(value, null)?.ToString() ?? "";
            }
        }
        catch
        {
            // 某些文本依赖运行时变量，直接格式化会抛异常；这里回退为原始文本。
        }

        return value.ToString() ?? "";
    }

    private static Control? FindRightmostInteractiveControl(Node root, params string[] excludedNameParts)
    {
        return EnumerateNodeTree(root)
            .OfType<Control>()
            .Where(control => control.Visible && control.IsVisibleInTree())
            .Where(IsGenericUiCandidate)
            .Where(control =>
            {
                var name = control.Name.ToString();
                return !excludedNameParts.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase));
            })
            .OrderByDescending(control => control.GlobalPosition.X)
            .ThenBy(control => control.GlobalPosition.Y)
            .FirstOrDefault();
    }

    private static Control? FindLeftmostInteractiveControl(Node root, params string[] excludedNameParts)
    {
        return EnumerateNodeTree(root)
            .OfType<Control>()
            .Where(control => control.Visible && control.IsVisibleInTree())
            .Where(IsGenericUiCandidate)
            .Where(control =>
            {
                var name = control.Name.ToString();
                return !excludedNameParts.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(control => control.GlobalPosition.X)
            .ThenBy(control => control.GlobalPosition.Y)
            .FirstOrDefault();
    }

    private static bool IsDescendantOf(Node node, Node ancestor)
    {
        var current = node;
        while (current.GetParent() is Node parent)
        {
            if (parent == ancestor)
            {
                return true;
            }
            current = parent;
        }
        return false;
    }

    private static Control? FindCardSelectionSideControl(Node root, Node[] cardHolders, bool preferRight)
    {
        if (cardHolders.Length == 0)
        {
            return preferRight ? FindRightmostInteractiveControl(root) : FindLeftmostInteractiveControl(root);
        }

        var minCardX = cardHolders.OfType<Control>().Min(holder => holder.GlobalPosition.X);
        var maxCardX = cardHolders.OfType<Control>().Max(holder => holder.GlobalPosition.X + holder.Size.X);

        var candidates = EnumerateNodeTree(root)
            .OfType<Control>()
            .Where(control => control.Visible && control.IsVisibleInTree())
            .Where(IsGenericUiCandidate)
            .Where(control => !cardHolders.Contains(control))
            .Where(control => !cardHolders.Any(holder => IsDescendantOf(control, holder)))
            .Where(control =>
            {
                var x = control.GlobalPosition.X;
                var right = x + control.Size.X;
                return preferRight ? x > maxCardX + 40f : right < minCardX - 40f;
            });

        return preferRight
            ? candidates.OrderByDescending(control => control.GlobalPosition.X).ThenBy(control => control.GlobalPosition.Y).FirstOrDefault()
            : candidates.OrderBy(control => control.GlobalPosition.X).ThenBy(control => control.GlobalPosition.Y).FirstOrDefault();
    }

    private static IEnumerable<object> EnumerateObjects(object? source)
    {
        if (source is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                if (item != null)
                {
                    yield return item;
                }
            }
        }
    }

    private static object[] GetCombatPotions(MegaCrit.Sts2.Core.Entities.Players.Player player)
    {
        var entries = GetCombatPotionEntries(player);
        return entries.Select((entry, index) =>
        {
            var potion = GetMemberValue(entry, "Potion", "Model", "Item") ?? entry;
            var title = GetMemberValue(potion, "Title", "Name");
            var titleText = PatchUtils.NormalizeGameText(SafeGetFormattedText(title));
            if (string.IsNullOrWhiteSpace(titleText))
            {
                titleText = GetMemberValue(potion, "Id")?.ToString() ?? $"Potion {index}";
            }
            var description = GetMemberValue(potion, "DynamicDescription", "Description");
            var descriptionText = SafeGetFormattedText(description);
            var targetType = GetMemberValue(potion, "TargetType")?.ToString() ?? "";
            var normalizedTargetType = GetPotionTargetMode(potion);

            return new
            {
                index,
                id = GetMemberValue(potion, "Id")?.ToString() ?? "",
                name = titleText,
                description = PatchUtils.NormalizeGameText(descriptionText),
                target_type = targetType,
                target_mode = normalizedTargetType,
                requires_target = normalizedTargetType != "none",
                usable = true
            };
        }).Cast<object>().ToArray();
    }

    private static object[] GetCombatPotionEntries(MegaCrit.Sts2.Core.Entities.Players.Player player)
    {
        var potionContainer = GetMemberValue(player, "Potions", "PotionBelt", "PotionSlots")
                              ?? GetMemberValue(player.PlayerCombatState, "Potions", "PotionBelt", "PotionSlots");
        var entries = EnumerateObjects(potionContainer).ToArray();
        if (entries.Length == 0 && potionContainer != null)
        {
            var slots = GetMemberValue(potionContainer, "Slots", "Potions", "Entries", "_slots", "_potions");
            entries = EnumerateObjects(slots).ToArray();
        }

        return entries.Where(entry =>
        {
            var isUsable = (GetMemberValue(entry, "IsUsable", "CanUse", "Enabled") as bool?) ?? true;
            var isEmpty = (GetMemberValue(entry, "IsEmpty", "Empty") as bool?) ?? false;
            return isUsable && !isEmpty;
        }).ToArray();
    }

    private static string GetPotionTargetMode(object? potion)
    {
        var targetType = GetMemberValue(potion, "TargetType")?.ToString() ?? "";
        if (targetType.Contains("Enemy", StringComparison.OrdinalIgnoreCase) ||
            targetType.Contains("Any", StringComparison.OrdinalIgnoreCase))
        {
            return "enemy";
        }

        if (targetType.Contains("Self", StringComparison.OrdinalIgnoreCase) ||
            targetType.Contains("Player", StringComparison.OrdinalIgnoreCase) ||
            targetType.Contains("Friendly", StringComparison.OrdinalIgnoreCase))
        {
            return "self";
        }

        if ((GetMemberValue(potion, "RequiresTarget", "NeedsTarget") as bool?) == true)
        {
            return "enemy";
        }

        return "none";
    }

    private static bool InvokeAnyMethod(object target, string[] methodNames, params object?[] args)
    {
        var targetType = target.GetType();
        foreach (var methodName in methodNames)
        {
            var candidates = targetType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(m => m.Name == methodName && m.GetParameters().Length == args.Length);

            foreach (var method in candidates)
            {
                try
                {
                    method.Invoke(target, args);
                    return true;
                }
                catch
                {
                    // 继续尝试其他重载
                }
            }
        }

        return false;
    }

    private static bool TryInvokeMethodRespectingResult(object target, string[] methodNames, params object?[] args)
    {
        var targetType = target.GetType();
        foreach (var methodName in methodNames)
        {
            var candidates = targetType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(m => m.Name == methodName && m.GetParameters().Length == args.Length);

            foreach (var method in candidates)
            {
                try
                {
                    var result = method.Invoke(target, args);
                    if (method.ReturnType == typeof(bool) || method.ReturnType == typeof(bool?))
                    {
                        if (result is bool boolResult)
                        {
                            return boolResult;
                        }

                        continue;
                    }

                    return true;
                }
                catch
                {
                    // 继续尝试其他重载
                }
            }
        }

        return false;
    }

    private static IEnumerable<object?[]> BuildPotionInvocationArgumentSets(MegaCrit.Sts2.Core.Entities.Players.Player player, Creature? target)
    {
        var playerCombatState = player.PlayerCombatState;
        var playerCreature = player.Creature;
        var candidates = new List<object?[]>();

        if (target != null)
        {
            candidates.Add(new object?[] { target });
            if (playerCreature != null)
            {
                candidates.Add(new object?[] { playerCreature, target });
            }

            candidates.Add(new object?[] { player, target });
            if (playerCombatState != null)
            {
                candidates.Add(new object?[] { playerCombatState, target });
            }
        }

        if (playerCreature != null)
        {
            candidates.Add(new object?[] { playerCreature });
        }

        candidates.Add(new object?[] { player });
        if (playerCombatState != null)
        {
            candidates.Add(new object?[] { playerCombatState });
        }

        candidates.Add(Array.Empty<object?>());

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var args in candidates)
        {
            var key = string.Join("|", args.Select(arg => arg?.GetType().FullName ?? "null"));
            if (seen.Add(key))
            {
                yield return args;
            }
        }
    }

    private static bool TryExecutePotionViaReflection(object entry, object potion, MegaCrit.Sts2.Core.Entities.Players.Player player, Creature? target)
    {
        var methodNames = new[]
        {
            "OnTryUseWrapper",
            "TryUseWrapper",
            "TryUse",
            "UsePotion",
            "UsePotionOnTarget",
            "Use",
            "TryDrink",
            "Drink",
            "Consume"
        };

        foreach (var args in BuildPotionInvocationArgumentSets(player, target))
        {
            if (TryInvokeMethodRespectingResult(entry, methodNames, args))
            {
                return true;
            }

            if (TryInvokeMethodRespectingResult(potion, methodNames, args))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryEnqueuePotionAction(object entry, object potion, MegaCrit.Sts2.Core.Entities.Players.Player player, Creature? target)
    {
        var playerCreature = player.Creature;
        return EnqueueReflectedAction("UsePotionAction", entry, target)
            || EnqueueReflectedAction("UsePotionAction", player, entry, target)
            || EnqueueReflectedAction("UsePotionAction", potion, target)
            || EnqueueReflectedAction("UsePotionAction", player, potion, target)
            || EnqueueReflectedAction("UsePotionAction", entry)
            || EnqueueReflectedAction("UsePotionAction", player, entry)
            || EnqueueReflectedAction("UsePotionAction", potion)
            || EnqueueReflectedAction("UsePotionAction", player, potion)
            || (playerCreature != null && EnqueueReflectedAction("UsePotionAction", playerCreature, potion, target))
            || EnqueueReflectedAction("DrinkPotionAction", entry, target)
            || EnqueueReflectedAction("DrinkPotionAction", player, entry, target)
            || EnqueueReflectedAction("DrinkPotionAction", potion, target)
            || EnqueueReflectedAction("DrinkPotionAction", player, potion, target)
            || EnqueueReflectedAction("DrinkPotionAction", entry)
            || EnqueueReflectedAction("DrinkPotionAction", player, entry)
            || EnqueueReflectedAction("DrinkPotionAction", potion)
            || EnqueueReflectedAction("DrinkPotionAction", player, potion);
    }

    private static string BuildActionFailureMessage(string actionName)
    {
        return actionName switch
        {
            "ui_click" => "当前交互已失效或页面已变化，已刷新当前页面动作",
            "combat_use_potion" => "药水未能使用，可能当前不可用、目标不合法，或战斗页面已变化",
            "reward_proceed" => "当前页面没有可继续的按钮",
            "card_confirm" or "card_skip" or "card_select" => "当前选牌界面已变化，已刷新可用操作",
            _ => "未找到可执行的目标控件"
        };
    }

    private static bool EnqueueReflectedAction(string typeName, params object?[] ctorArgs)
    {
        var assembly = typeof(CombatState).Assembly;
        var actionType = assembly.GetTypes().FirstOrDefault(t => t.Name == typeName);
        if (actionType == null) return false;

        foreach (var ctor in actionType.GetConstructors())
        {
            var parameters = ctor.GetParameters();
            if (parameters.Length != ctorArgs.Length) continue;

            var invocationArgs = new object?[ctorArgs.Length];
            var match = true;
            for (int i = 0; i < parameters.Length; i++)
            {
                var arg = ctorArgs[i];
                if (arg == null)
                {
                    invocationArgs[i] = null;
                    continue;
                }

                if (!parameters[i].ParameterType.IsInstanceOfType(arg))
                {
                    match = false;
                    break;
                }

                invocationArgs[i] = arg;
            }

            if (!match) continue;

            var actionInstance = ctor.Invoke(invocationArgs);
            var queue = RunManager.Instance?.ActionQueueSynchronizer;
            if (queue == null) return false;

            var requestEnqueue = queue.GetType().GetMethods().FirstOrDefault(m =>
                m.Name == "RequestEnqueue" && m.GetParameters().Length == 1);
            if (requestEnqueue == null) return false;

            requestEnqueue.Invoke(queue, new[] { actionInstance });
            return true;
        }

        return false;
    }

    public static object BuildCombatStateJson(CombatState state, MegaCrit.Sts2.Core.Entities.Players.Player player, string eventType)
    {
        var pcs = player.PlayerCombatState!;
        var playerTargets = state.Enemies.Where(e => e.IsAlive).Cast<Creature>().ToArray();
        var potions = GetCombatPotions(player);
        var readyToEndTurn = CombatManager.Instance != null && CombatManager.Instance.IsPlayerReadyToEndTurn(player);
        var exhaustCards = GetCardTitlesFromContainer(GetMemberValue(pcs, "ExhaustPile", "Exhaust"));
        var recentPlayedCards = GetCardTitlesFromContainer(GetMemberValue(pcs, "CardsPlayedPile", "PlayedCards", "PlayedCardsThisTurn", "CardsPlayedThisTurnPile"));
        var exhaustPileCount = ParseInt(GetMemberValue(GetMemberValue(pcs, "ExhaustPile", "Exhaust"), "Count"));
        if (exhaustPileCount <= 0)
        {
            exhaustPileCount = exhaustCards.Length;
        }
        _genericUiActions.Clear();
        var aliveEnemies = state.Enemies.Where(e => e.IsAlive).ToArray();

        var combatActions = new List<GenericUiActionEntry>();
        var availableOptions = new List<string>();
        for (int cardIndex = 0; cardIndex < pcs.Hand.Cards.Count; cardIndex++)
        {
            var card = pcs.Hand.Cards[cardIndex];
            var cardLabel = $"[⚡{card.EnergyCost?.GetAmountToSpend() ?? 0}] {card.Title}";
            if (card.TargetType.ToString() == "AnyEnemy")
            {
                for (int enemyIndex = 0; enemyIndex < aliveEnemies.Length; enemyIndex++)
                {
                    var enemy = aliveEnemies[enemyIndex];
                    var enemyId = enemy.CombatId;
                    var enemyLabel = enemy.Monster?.Id.Entry ?? enemyId.ToString();
                    if (enemyId.HasValue)
                    {
                        availableOptions.Add($"combat_play_card {card.Id.Entry} {enemyId.Value}");
                    }
                    combatActions.Add(RegisterGenericUiCallback($"[牌{cardIndex}] {cardLabel} -> [怪{enemyIndex}] {enemyLabel}", () =>
                    {
                        ExecuteCombatPlayCard(card.Id.Entry, enemyId);
                        return true;
                    }));
                }
            }
            else
            {
                var cardId = card.Id.Entry;
                availableOptions.Add($"combat_play_card {cardId}");
                combatActions.Add(RegisterGenericUiCallback($"[牌{cardIndex}] {cardLabel}", () =>
                {
                    ExecuteCombatPlayCard(cardId, null);
                    return true;
                }));
            }
        }

        for (int potionListIndex = 0; potionListIndex < potions.Length; potionListIndex++)
        {
            var potion = potions[potionListIndex];
            var potionIndexObj = potion.GetType().GetProperty("index")?.GetValue(potion);
            var potionName = potion.GetType().GetProperty("name")?.GetValue(potion)?.ToString() ?? "药水";
            var targetMode = potion.GetType().GetProperty("target_mode")?.GetValue(potion)?.ToString() ?? "none";
            if (potionIndexObj is not int potionIndex)
            {
                continue;
            }

            if (string.Equals(targetMode, "enemy", StringComparison.OrdinalIgnoreCase))
            {
                for (int enemyIndex = 0; enemyIndex < aliveEnemies.Length; enemyIndex++)
                {
                    var enemy = aliveEnemies[enemyIndex];
                    var enemyId = enemy.CombatId;
                    var enemyLabel = enemy.Monster?.Id.Entry ?? enemyId.ToString();
                    if (enemyId.HasValue)
                    {
                        availableOptions.Add($"combat_use_potion {potionIndex} {enemyId.Value}");
                    }
                    combatActions.Add(RegisterGenericUiCallback($"[药{potionListIndex}] {potionName} -> [怪{enemyIndex}] {enemyLabel}", () => ExecuteCombatUsePotion(potionIndex, enemyId)));
                }
            }
            else if (string.Equals(targetMode, "self", StringComparison.OrdinalIgnoreCase))
            {
                availableOptions.Add($"combat_use_potion {potionIndex}");
                combatActions.Add(RegisterGenericUiCallback($"[药{potionListIndex}] {potionName} -> 自身", () => ExecuteCombatUsePotion(potionIndex, null)));
            }
            else
            {
                availableOptions.Add($"combat_use_potion {potionIndex}");
                combatActions.Add(RegisterGenericUiCallback($"[药{potionListIndex}] {potionName}", () => ExecuteCombatUsePotion(potionIndex, null)));
            }
        }

        if (!readyToEndTurn)
        {
            availableOptions.Add("combat_end_turn");
            var endTurnNode = FindCombatButtonNode("EndTurnButton", "结束回合", "回合结束", "End Turn");
            if (endTurnNode != null)
            {
                combatActions.Add(RegisterGenericUiNode(endTurnNode, "结束回合"));
            }
            else
            {
                combatActions.Add(RegisterGenericUiCallback("结束回合", ExecuteCombatEndTurn));
            }
        }
        else
        {
            var cancelEndTurnNode = FindCombatButtonNode("CancelButton", "取消", "取消结束回合", "Cancel");
            if (cancelEndTurnNode != null)
            {
                combatActions.Add(RegisterGenericUiNode(cancelEndTurnNode, "取消结束回合"));
            }
            else
            {
                combatActions.Add(RegisterGenericUiCallback("取消结束回合", ExecuteCombatCancelEndTurn));
            }
        }

        return new
        {
            type = eventType,
            round = state.RoundNumber,
            player = new
            {
                hp = player.Creature.CurrentHp,
                max_hp = player.Creature.MaxHp,
                block = player.Creature.Block,
                energy = pcs.Energy,
                hand = pcs.Hand.Cards.Select(c => new
                {
                    id = c.Id.Entry,
                    name = c.Title,
                    cost = c.EnergyCost?.GetAmountToSpend() ?? 0,
                    type = c.Type.ToString(),
                    target_type = c.TargetType.ToString(),
                    description = PatchUtils.NormalizeGameText(c.GetDescriptionForPile(MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand))
                }).ToArray(),
                draw_pile_count = pcs.DrawPile.Cards.Count,
                discard_pile_count = pcs.DiscardPile.Cards.Count,
                exhaust_pile_count = exhaustPileCount,
                cards_played_this_turn = ParseInt(GetMemberValue(pcs, "CardsPlayedThisTurn", "CardsPlayedThisTurnCount", "NumCardsPlayedThisTurn")),
                cards_played_this_combat = ParseInt(GetMemberValue(pcs, "CardsPlayedThisCombat", "CardsPlayedThisCombatCount", "NumCardsPlayedThisCombat")),
                recent_played_cards = recentPlayedCards,
                exhausted_cards = exhaustCards,
                powers = GetCreaturePowers(player.Creature),
                potions,
                ready_to_end_turn = readyToEndTurn
            },
            available_options = availableOptions.Distinct().ToArray(),
            generic_actions = combatActions.ToArray(),
            monsters = state.Enemies.Where(e => e.IsAlive).Select(e =>
            {
                var move = e.Monster?.NextMove;
                var intents = move?.Intents ?? (IReadOnlyList<AbstractIntent>)Array.Empty<AbstractIntent>();

                // 解析意图详情
                var intentDetails = intents.Select(intent =>
                {
                    var detail = new Dictionary<string, object>
                    {
                        ["type"] = intent.IntentType.ToString()
                    };
                    if (intent is AttackIntent atkIntent)
                    {
                        try
                        {
                            detail["damage"] = atkIntent.GetSingleDamage(playerTargets, e);
                            detail["repeats"] = atkIntent.Repeats;
                            detail["total_damage"] = atkIntent.GetTotalDamage(playerTargets, e);
                        }
                        catch { /* 伤害计算可能在某些时刻失败 */ }
                    }

                    var amount = GetMemberValue(intent, "Amount", "Stacks", "Count", "Value");
                    if (amount != null && int.TryParse(amount.ToString(), out var parsedAmount))
                    {
                        detail["amount"] = parsedAmount;
                    }

                    var title = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(intent, "Title", "Name")));
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        detail["label"] = title;
                    }

                    var description = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(intent, "DynamicDescription", "Description")));
                    if (!string.IsNullOrWhiteSpace(description))
                    {
                        detail["description"] = description;
                    }

                    var card = GetMemberValue(intent, "Card", "PreviewCard", "CreatedCard", "StatusCard");
                    if (card != null)
                    {
                        var cardName = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(card, "Title", "Name")));
                        if (!string.IsNullOrWhiteSpace(cardName))
                        {
                            detail["card"] = cardName;
                        }
                    }

                    var power = GetMemberValue(intent, "Power", "PowerToApply", "Debuff", "Buff");
                    if (power != null)
                    {
                        var powerName = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(power, "Title", "Name")));
                        if (!string.IsNullOrWhiteSpace(powerName))
                        {
                            detail["power"] = powerName;
                        }
                    }

                    return detail;
                }).ToArray();

                return new
                {
                    id = e.Monster?.Id.Entry ?? "",
                    combat_id = e.CombatId,
                    hp = e.CurrentHp,
                    max_hp = e.MaxHp,
                    block = e.Block,
                    intent = move?.Id ?? "",
                    intent_details = intentDetails,
                    powers = GetCreaturePowers(e)
                };
            }).ToArray()
        };
    }

    private static T? GetActiveSubmenu<T>() where T : NSubmenu
    {
        if (CurrentMainMenu != null && GodotObject.IsInstanceValid(CurrentMainMenu) && CurrentMainMenu.IsInsideTree())
        {
            var top = CurrentMainMenu.SubmenuStack?.Peek();
            if (top is T tInst && GodotObject.IsInstanceValid(tInst) && tInst.IsInsideTree()) return tInst;
        }
        return null;
    }

    private static Node? GetActiveMenuNode()
    {
        if (CurrentMainMenu != null && GodotObject.IsInstanceValid(CurrentMainMenu) && CurrentMainMenu.IsInsideTree())
        {
            return CurrentMainMenu.SubmenuStack?.Peek();
        }

        return null;
    }

    private static void ProcessCommand(string json)
    {
        try
        {
            using JsonDocument cmdDoc = JsonDocument.Parse(json);
            JsonElement rootObj = cmdDoc.RootElement;
            if (rootObj.TryGetProperty("action", out JsonElement actEl))
            {
                string actName = actEl.GetString() ?? "";
                bool actionSucceeded = true;
                Log.Info($"Executing Agent Action: {actName}");
                switch (actName)
                {
                    case "refresh_state": break;
                    case "menu_singleplayer": ExecuteMainMenuButton("SingleplayerButton"); break;
                    case "menu_multiplayer": ExecuteMainMenuButton("MultiplayerButton"); break;
                    case "menu_continue": ExecuteMainMenuButton("ContinueButton"); break;
                    case "menu_abandon_run": ExecuteMainMenuButton("AbandonRunButton"); break;
                    case "menu_compendium": ExecuteMainMenuButton("CompendiumButton"); break;
                    case "menu_timeline": ExecuteMainMenuButton("TimelineButton"); break;
                    case "menu_settings": ExecuteMainMenuButton("SettingsButton"); break;
                    case "menu_quit": ExecuteMainMenuButton("QuitButton"); break;
                    case "menu_confirm_yes": ExecuteConfirmYes(); break;
                    case "menu_confirm_no": ExecuteConfirmNo(); break;
                    case "menu_back": ExecuteMenuBack(); break;
                    case "menu_choose_standard": ExecuteMenuChooseStandard(); break;
                    case "menu_choose_daily": ExecuteMenuChooseDaily(); break;
                    case "menu_choose_custom": ExecuteMenuChooseCustom(); break;
                    case "menu_host": ExecuteMenuHost(); break;
                    case "menu_join": ExecuteMenuJoin(); break;
                    case "menu_load": ExecuteMenuLoad(); break;
                    case "menu_abandon": ExecuteMenuAbandon(); break;
                    case "ui_click": actionSucceeded = rootObj.TryGetProperty("action_id", out JsonElement actionIdNode) && ExecuteGenericUiClick(actionIdNode.GetString() ?? ""); break;
                    case "menu_select_character": ExecuteMenuSelectCharacter(rootObj.GetProperty("char_id").GetString() ?? ""); break;
                    case "menu_embark": ExecuteMenuEmbark(); break;
                    case "menu_unready": actionSucceeded = ExecuteMenuUnready(); break;
                    case "combat_play_card": 
                        uint? targetIdVal = rootObj.TryGetProperty("target_id", out JsonElement tNode) && tNode.ValueKind == JsonValueKind.Number ? tNode.GetUInt32() : null;
                        ExecuteCombatPlayCard(rootObj.GetProperty("card_id").GetString() ?? "", targetIdVal); break;
                    case "combat_use_potion":
                        uint? potionTargetId = rootObj.TryGetProperty("target_id", out JsonElement potionTargetNode) && potionTargetNode.ValueKind == JsonValueKind.Number ? potionTargetNode.GetUInt32() : null;
                        actionSucceeded = rootObj.TryGetProperty("potion_index", out JsonElement potionIdxNode) && ExecuteCombatUsePotion(potionIdxNode.GetInt32(), potionTargetId); break;
                    case "combat_end_turn": actionSucceeded = ExecuteCombatEndTurn(); break;
                    case "map_select_node": actionSucceeded = rootObj.TryGetProperty("col", out JsonElement cNode) && rootObj.TryGetProperty("row", out JsonElement rNode) && ExecuteMapSelectNode(cNode.GetInt32(), rNode.GetInt32()); break;
                    case "event_choose": if (rootObj.TryGetProperty("index", out JsonElement iNode)) ExecuteEventChooseOption(iNode.GetInt32()); break;
                    case "shop_purchase": if (rootObj.TryGetProperty("shop_type", out JsonElement stNode) && rootObj.TryGetProperty("index", out JsonElement siNode)) ExecuteShopPurchase(stNode.GetString() ?? "", siNode.GetInt32()); break;
                    case "reward_select": if (rootObj.TryGetProperty("index", out JsonElement rwIdx)) ExecuteRewardSelect(rwIdx.GetInt32()); break;
                    case "reward_take_all": ExecuteRewardTakeAll(); break;
                    case "reward_proceed": actionSucceeded = ExecuteRewardProceed(); break;
                    case "treasure_relic_select": if (rootObj.TryGetProperty("index", out JsonElement trIdx)) ExecuteTreasureRelicSelect(trIdx.GetInt32()); break;
                    case "card_select": actionSucceeded = rootObj.TryGetProperty("index", out JsonElement csIdx) && ExecuteCardSelect(csIdx.GetInt32()); break;
                    case "card_skip": actionSucceeded = ExecuteCardSkip(); break;
                    case "card_confirm": actionSucceeded = ExecuteCardConfirm(); break;
                }
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(new
                {
                    type = "ACTION_RESULT",
                    success = actionSucceeded,
                    action = actName,
                    message = actionSucceeded ? "" : BuildActionFailureMessage(actName)
                }));
                ScheduleStatePushSequence(
                    includeDeferredPush: true,
                    processFrames: actionSucceeded ? 1 : 2,
                    timerDelaySeconds: actName == "refresh_state" ? null : 0.15);
            }
        }
        catch (Exception ex) { Log.Error($"Cmd exe error: {ex.Message}"); }
    }

    private static void ExecuteMenuBack() { if (CurrentMainMenu?.SubmenuStack?.SubmenusOpen == true) CurrentMainMenu.SubmenuStack.Pop(); }
    private static void ExecuteMenuChooseStandard()
    {
        var singleplayer = GetActiveSubmenu<NSingleplayerSubmenu>();
        if (singleplayer != null && TryClickButton(singleplayer, "StandardButton")) return;
        var multiplayer = GetActiveSubmenu<NMultiplayerSubmenu>();
        if (multiplayer != null && TryClickButton(multiplayer, "StandardButton", "ButtonContainer/StandardButton")) return;
        if (GetActiveMenuNode() is { } activeMenu && FindFirstInteractiveNodeByName(activeMenu, "StandardButton", "StandardModeButton", "Standard", "StandardMode") is { } node)
        {
            TryActivateMenuNode(node);
        }
    }
    private static void ExecuteMenuChooseDaily()
    {
        var singleplayer = GetActiveSubmenu<NSingleplayerSubmenu>();
        if (singleplayer != null && TryClickButton(singleplayer, "DailyButton")) return;
        var multiplayer = GetActiveSubmenu<NMultiplayerSubmenu>();
        if (multiplayer != null && TryClickButton(multiplayer, "DailyButton", "ButtonContainer/DailyButton")) return;
        if (GetActiveMenuNode() is { } activeMenu && FindFirstInteractiveNodeByName(activeMenu, "DailyButton", "DailyModeButton", "Daily", "DailyMode") is { } node)
        {
            TryActivateMenuNode(node);
        }
    }
    private static void ExecuteMenuChooseCustom()
    {
        var singleplayer = GetActiveSubmenu<NSingleplayerSubmenu>();
        if (singleplayer != null && TryClickButton(singleplayer, "CustomRunButton", "CustomButton")) return;
        var multiplayer = GetActiveSubmenu<NMultiplayerSubmenu>();
        if (multiplayer != null && TryClickButton(multiplayer, "CustomRunButton", "CustomButton", "ButtonContainer/CustomRunButton", "ButtonContainer/CustomButton")) return;
        if (GetActiveMenuNode() is { } activeMenu && FindFirstInteractiveNodeByName(activeMenu, "CustomRunButton", "CustomButton", "CustomModeButton", "Custom", "CustomMode") is { } node)
        {
            TryActivateMenuNode(node);
        }
    }
    private static void ExecuteMenuHost()
    {
        if (GetActiveSubmenu<NMultiplayerSubmenu>() is { } submenu)
        {
            TryClickButton(submenu, "ButtonContainer/HostButton", "HostButton");
        }
    }
    private static void ExecuteMenuJoin()
    {
        if (GetActiveSubmenu<NMultiplayerSubmenu>() is { } submenu)
        {
            TryClickButton(submenu, "ButtonContainer/JoinButton", "JoinButton");
        }
    }
    private static void ExecuteMenuLoad()
    {
        if (GetActiveSubmenu<NMultiplayerSubmenu>() is { } submenu && TryClickButton(submenu, "ButtonContainer/LoadButton", "LoadButton")) return;
        if (GetActiveMenuNode() is { } activeMenu && FindFirstInteractiveNodeByName(activeMenu, "LoadButton", "Load") is { } node)
        {
            TryActivateMenuNode(node);
        }
    }
    private static void ExecuteMenuAbandon()
    {
        if (GetActiveSubmenu<NMultiplayerSubmenu>() is { } submenu && TryClickButton(submenu, "ButtonContainer/AbandonButton", "AbandonButton")) return;
        if (GetActiveMenuNode() is { } activeMenu && FindFirstInteractiveNodeByName(activeMenu, "AbandonButton", "Abandon") is { } node)
        {
            TryActivateMenuNode(node);
        }
    }
    private static void ExecuteMenuSelectCharacter(string cid) => GetActiveSubmenu<MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectScreen>()?.GetNodeOrNull<NClickableControl>("CharSelectButtons/ButtonContainer/" + cid + "_button")?.ForceClick();
    private static void ExecuteMenuEmbark()
    {
        var screen = GetActiveSubmenu<MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectScreen>();
        if (screen != null)
        {
            if (TryClickButton(screen, "ConfirmButton", "EmbarkButton", "ReadyButton")) return;
            if (FindCharacterSelectPrimaryAction(screen) is { } node)
            {
                TryActivateMenuNode(node);
            }
        }
    }
    private static bool ExecuteMenuUnready()
    {
        var screen = GetActiveSubmenu<MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectScreen>();
        if (screen != null && TryClickButton(screen, "UnreadyButton", "CancelReadyButton"))
        {
            return true;
        }

        if (GetActiveMenuNode() is { } activeMenu && FindFirstInteractiveNodeByName(activeMenu, "UnreadyButton", "CancelReadyButton") is { } node)
        {
            return TryActivateMenuNode(node);
        }

        return false;
    }
    private static void ExecuteMainMenuButton(string name) => CurrentMainMenu?.GetNodeOrNull<NClickableControl>($"MainMenuTextButtons/{name}")?.ForceClick();

    private static void ExecuteCombatPlayCard(string cardIdStr, uint? tId)
    {
        var cState = CombatManager.Instance.DebugOnlyGetState();
        if (cState == null) return;
        var mePlayer = LocalContext.GetMe(cState);
        if (mePlayer?.PlayerCombatState == null) return;
        var cardToPlay = mePlayer.PlayerCombatState.Hand.Cards.FirstOrDefault(c => c.Id.Entry == cardIdStr);
        if (cardToPlay == null) return;
        var monsterTarget = tId.HasValue ? cState.GetCreature(tId.Value) : null;
        var targetLabel = GetCreatureLabel(monsterTarget);
        BroadcastInfoLog("combat", $"打出卡牌: {cardToPlay.Title} -> {targetLabel}");
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(cardToPlay, monsterTarget));
    }

    private static bool ExecuteCombatUsePotion(int potionIndex, uint? targetId)
    {
        var cState = CombatManager.Instance.DebugOnlyGetState();
        if (cState == null) return false;

        var mePlayer = LocalContext.GetMe(cState);
        if (mePlayer == null) return false;

        var potionEntries = GetCombatPotionEntries(mePlayer);

        if (potionIndex < 0 || potionIndex >= potionEntries.Length) return false;

        var entry = potionEntries[potionIndex];
        var potion = GetMemberValue(entry, "Potion", "Model", "Item") ?? entry;
        var targetMode = GetPotionTargetMode(potion);
        var target = targetId.HasValue ? cState.GetCreature(targetId.Value) : null;
        if (target == null && string.Equals(targetMode, "enemy", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (target == null && string.Equals(targetMode, "self", StringComparison.OrdinalIgnoreCase))
        {
            target = mePlayer.Creature;
        }
        var potionName = PatchUtils.NormalizeGameText(SafeGetFormattedText(GetMemberValue(potion, "Title", "Name")));
        var targetLabel = GetCreatureLabel(target);

        if (TryExecutePotionViaReflection(entry, potion, mePlayer, target))
        {
            BroadcastInfoLog("combat", $"使用药水: {potionName} -> {targetLabel}");
            return true;
        }

        var enqueued = TryEnqueuePotionAction(entry, potion, mePlayer, target);
        if (enqueued)
        {
            BroadcastInfoLog("combat", $"使用药水: {potionName} -> {targetLabel}");
        }
        return enqueued;
    }

    private static bool ExecuteCombatEndTurn()
    {
        var endTurnNode = FindCombatButtonNode("EndTurnButton", "结束回合", "回合结束", "End Turn");
        if (endTurnNode != null)
        {
            return TryActivateMenuNode(endTurnNode);
        }

        var cState = CombatManager.Instance.DebugOnlyGetState();
        var mePlayer = cState != null ? LocalContext.GetMe(cState) : null;
        if (mePlayer == null || CombatManager.Instance == null) return false;
        if (CombatManager.Instance.IsPlayerReadyToEndTurn(mePlayer)) return false;
        CombatManager.Instance.SetReadyToEndTurn(mePlayer, true);
        return true;
    }

    private static bool ExecuteCombatCancelEndTurn()
    {
        var cancelNode = FindCombatButtonNode("CancelButton", "取消", "取消结束回合", "Cancel");
        if (cancelNode != null)
        {
            return TryActivateMenuNode(cancelNode);
        }

        var cState = CombatManager.Instance.DebugOnlyGetState();
        var mePlayer = cState != null ? LocalContext.GetMe(cState) : null;
        if (mePlayer == null || CombatManager.Instance == null) return false;
        if (!CombatManager.Instance.IsPlayerReadyToEndTurn(mePlayer)) return false;
        CombatManager.Instance.SetReadyToEndTurn(mePlayer, false);
        return true;
    }

    private static bool ExecuteMapSelectNode(int colVal, int rowVal)
    {
        var rState = RunManager.Instance.DebugOnlyGetState();
        if (rState == null) return false;
        var mePlayer = LocalContext.GetMe(rState);
        if (mePlayer == null) return false;
        BroadcastInfoLog("map", $"选择路线 ({colVal},{rowVal})");
        var actionObj = new VoteForMapCoordAction(mePlayer, new RunLocation(rState.CurrentMapCoord, rState.CurrentActIndex), new MegaCrit.Sts2.Core.Multiplayer.Game.MapVote { coord = new MegaCrit.Sts2.Core.Map.MapCoord(colVal, rowVal), mapGenerationCount = RunManager.Instance.MapSelectionSynchronizer.MapGenerationCount });
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(actionObj);
        return true;
    }

    private static void ExecuteEventChooseOption(int idx)
    {
        var eRoom = MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom.Instance;
        if (eRoom?.Layout == null) return;
        var allBtns = eRoom.Layout.OptionButtons.ToList();
        if (idx < 0 || idx >= allBtns.Count) return;
        var eBtn = allBtns[idx];
        if (!eBtn.Option.IsLocked)
        {
            BroadcastInfoLog("event", $"选择事件选项: {SafeGetFormattedText(eBtn.Option.Title)}");
            eRoom.OptionButtonClicked(eBtn.Option, idx);
        }
    }

    private static void ExecuteShopPurchase(string sType, int sIdx)
    {
        var iNode = MegaCrit.Sts2.Core.Nodes.NRun.Instance?.GlobalUi.GetNodeOrNull<MegaCrit.Sts2.Core.Nodes.Screens.Shops.NMerchantInventory>("%MerchantInventory");
        if (iNode?.Inventory == null || !iNode.IsOpen) return;
        var sInv = iNode.Inventory;
        MerchantEntry? sEntry = null;
        if (sType == "cards" && sIdx < sInv.CharacterCardEntries.Count) sEntry = sInv.CharacterCardEntries[sIdx];
        else if (sType == "colorless_cards" && sIdx < sInv.ColorlessCardEntries.Count) sEntry = sInv.ColorlessCardEntries[sIdx];
        else if (sType == "relics" && sIdx < sInv.RelicEntries.Count) sEntry = sInv.RelicEntries[sIdx];
        else if (sType == "potions" && sIdx < sInv.PotionEntries.Count) sEntry = sInv.PotionEntries[sIdx];
        else if (sType == "card_removal") sEntry = sInv.CardRemovalEntry;
        if (sEntry != null && sEntry.IsStocked && sEntry.EnoughGold) _ = sEntry.OnTryPurchaseWrapper(sInv, false);
    }

    private static void ExecuteConfirmYes()
    {
        if (NModalContainer.Instance == null) return;
        foreach (var c in NModalContainer.Instance.GetChildren())
        {
            var p = c.GetNodeOrNull<NVerticalPopup>("VerticalPopup") ?? c as NVerticalPopup ?? c.GetNodeOrNull<NVerticalPopup>("Popup/VerticalPopup");
            if (p?.YesButton != null) { p.YesButton.ForceClick(); return; }
        }
    }

    private static void ExecuteConfirmNo()
    {
        if (NModalContainer.Instance == null) return;
        foreach (var c in NModalContainer.Instance.GetChildren())
        {
            var p = c.GetNodeOrNull<NVerticalPopup>("VerticalPopup") ?? c as NVerticalPopup ?? c.GetNodeOrNull<NVerticalPopup>("Popup/VerticalPopup");
            if (p?.NoButton != null) { p.NoButton.ForceClick(); return; }
        }
    }

    // ====== 奖励界面操作 ======

    private static void ExecuteRewardSelect(int index)
    {
        // 在 OverlayStack 中找到 NRewardsScreen，然后点击对应的奖励按钮
        var overlayStack = NOverlayStack.Instance;
        if (overlayStack == null) return;

        foreach (var child in overlayStack.GetChildren())
        {
            if (child is NRewardsScreen rewardsScreen)
            {
                var container = rewardsScreen.GetNodeOrNull<Godot.Control>("%RewardsContainer");
                if (container == null) continue;

                int idx = 0;
                foreach (var rewardChild in container.GetChildren())
                {
                    if (rewardChild is NRewardButton btn)
                    {
                        if (idx == index)
                        {
                            if (btn.Reward != null)
                            {
                                BroadcastInfoLog("reward", $"领取奖励: {PatchUtils.NormalizeGameText(btn.Reward.Description.GetFormattedText())}");
                            }
                            btn.ForceClick();
                            return;
                        }
                        idx++;
                    }
                }
            }
        }
    }

    private static void ExecuteRewardTakeAll()
    {
        var overlayStack = NOverlayStack.Instance;
        if (overlayStack == null) return;

        var rewardScreen = overlayStack.GetChildren().OfType<NRewardsScreen>().LastOrDefault();
        if (rewardScreen == null || !rewardScreen.Visible) return;

        var container = rewardScreen.GetNodeOrNull<Control>("%RewardsContainer");
        if (container == null) return;

        foreach (var child in container.GetChildren())
        {
            if (child is NRewardButton btn && btn.IsEnabled && btn.Visible)
            {
                if (btn.Reward != null)
                {
                    BroadcastInfoLog("reward", $"领取奖励: {PatchUtils.NormalizeGameText(btn.Reward.Description.GetFormattedText())}");
                }
                // 注意：点击可能导致按钮被销毁或列表刷新，但在 Godot 中遍历子节点通常是安全的快照
                btn.ForceClick();
            }
        }
    }

    private static bool ExecuteRewardProceed()
    {
        var overlayStack = NOverlayStack.Instance;
        if (overlayStack != null)
        {
            foreach (var child in overlayStack.GetChildren())
            {
                if (child is NRewardsScreen rewardsScreen)
                {
                    var proceedButton = rewardsScreen.GetNodeOrNull<NClickableControl>("ProceedButton");
                    if (proceedButton?.IsEnabled == true && proceedButton.Visible)
                    {
                        proceedButton.ForceClick();
                        return true;
                    }
                }
            }
        }

        var treasureProceedButton = NRun.Instance?.TreasureRoom?.ProceedButton;
        if (treasureProceedButton?.IsEnabled == true && treasureProceedButton.Visible)
        {
            treasureProceedButton.ForceClick();
            return true;
        }

        var merchantProceedButton = NRun.Instance?.MerchantRoom?.ProceedButton;
        if (merchantProceedButton?.IsEnabled == true && merchantProceedButton.Visible)
        {
            merchantProceedButton.ForceClick();
            return true;
        }

        return false;
    }

    // ====== 选牌界面操作 ======

    private static bool TryActivateCardHolder(Node holder)
    {
        if (holder is NClickableControl clickable && clickable.Visible && clickable.IsEnabled)
        {
            clickable.ForceClick();
            return true;
        }

        if (InvokeAnyMethod(holder, new[] { "ForceClick", "OnPressed", "Pressed", "Select", "Choose" }))
        {
            return true;
        }

        try
        {
            holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
            return true;
        }
        catch
        {
        }

        try
        {
            holder.EmitSignal(NCardHolder.SignalName.Pressed);
            return true;
        }
        catch
        {
        }

        return false;
    }

    private static bool ExecuteCardSelect(int index)
    {
        foreach (var root in new Node?[] { NOverlayStack.Instance, NEventRoom.Instance, NRun.Instance?.GlobalUi, NRun.Instance })
        {
            if (root == null || !GodotObject.IsInstanceValid(root) || !root.IsInsideTree()) continue;

            var visibleHolders = FindCardHolders(root)
                .Where(node => node is not Control control || control.Visible)
                .ToArray();

            if (index < 0 || index >= visibleHolders.Length) continue;

            if (TryActivateCardHolder(visibleHolders[index]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ExecuteCardSkip()
    {
        foreach (var root in new Node?[] { NOverlayStack.Instance, NEventRoom.Instance, NRun.Instance?.GlobalUi, NRun.Instance })
        {
            if (root == null || !GodotObject.IsInstanceValid(root) || !root.IsInsideTree()) continue;
            if (TryClickButton(root, "SkipButton", "UI/SkipButton", "%SkipButton")) return true;
            var found = FindFirstInteractiveNodeByName(root, "SkipButton");
            if (found != null) return TryActivateMenuNode(found);
        }
        return false;
    }

    private static bool ExecuteCardConfirm()
    {
        foreach (var root in new Node?[] { NOverlayStack.Instance, NEventRoom.Instance, NRun.Instance?.GlobalUi, NRun.Instance })
        {
            if (root == null || !GodotObject.IsInstanceValid(root) || !root.IsInsideTree()) continue;
            if (TryClickButton(root, "ConfirmButton", "UI/ConfirmButton", "%ConfirmButton", "ProceedButton", "UI/ProceedButton", "Confirm")) return true;
            var found = FindFirstInteractiveNodeByName(root, "ConfirmButton", "ProceedButton", "Confirm");
            if (found != null) return TryActivateMenuNode(found);
        }
        return false;
    }

    private static void ExecuteTreasureRelicSelect(int index)
    {
        var run = NRun.Instance;
        if (run == null) return;
        var tRoom = run.TreasureRoom;
        if (tRoom == null || !GodotObject.IsInstanceValid(tRoom)) return;

        var relicScreen = tRoom.GetNodeOrNull<NTreasureRoomRelicCollection>("%RelicCollection");
        if (relicScreen == null || !relicScreen.Visible) return;

        // 寻找匹配索引的 Holder
        NTreasureRoomRelicHolder? targetHolder = null;
        if (relicScreen.SingleplayerRelicHolder != null && relicScreen.SingleplayerRelicHolder.Visible && relicScreen.SingleplayerRelicHolder.Index == index)
        {
            targetHolder = relicScreen.SingleplayerRelicHolder;
        }
        else
        {
            // 在 Container 节点下搜索（参考 NTreasureRoomRelicCollection.cs 121行）
            var container = relicScreen.GetNodeOrNull<Control>("Container");
            if (container != null)
            {
                foreach (var child in container.GetChildren())
                {
                    if (child is NTreasureRoomRelicHolder holder && holder.Index == index && holder.Visible)
                    {
                        targetHolder = holder;
                        break;
                    }
                }
            }
        }

        if (targetHolder != null)
        {
            targetHolder.ForceClick();
        }
    }
}
