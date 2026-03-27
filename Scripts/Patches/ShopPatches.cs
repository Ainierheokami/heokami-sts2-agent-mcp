using System.Linq;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Logging;

namespace Heokami.Scripts.Patches;

[HarmonyPatch(typeof(NMerchantInventory))]
public static class ShopPatches
{
    [HarmonyPatch(nameof(NMerchantInventory.Open))]
    [HarmonyPostfix]
    public static void OpenPostfix(NMerchantInventory __instance)
    {
        Log.Info("Shop Opened! Sending inventory to Agent...");
        AgentActionExecutor.ScheduleUiUpdateSequence(
            "shop_inventory",
            () =>
            {
                var inv = __instance.Inventory;
                if (inv == null) return;

                var data = new
                {
                    type = "SHOP_INVENTORY",
                    cards = inv.CharacterCardEntries.Select((c, i) => new { idx = i, id = c.CreationResult?.Card?.Id.Entry ?? "", cost = c.Cost, stocked = c.IsStocked }).ToArray(),
                    colorless_cards = inv.ColorlessCardEntries.Select((c, i) => new { idx = i, id = c.CreationResult?.Card?.Id.Entry ?? "", cost = c.Cost, stocked = c.IsStocked }).ToArray(),
                    relics = inv.RelicEntries.Select((r, i) => new { idx = i, id = r.Model?.Id.Entry ?? "", cost = r.Cost, stocked = r.IsStocked }).ToArray(),
                    potions = inv.PotionEntries.Select((p, i) => new { idx = i, id = p.Model?.Id.Entry ?? "", cost = p.Cost, stocked = p.IsStocked }).ToArray(),
                    card_removal = inv.CardRemovalEntry != null ? new { cost = inv.CardRemovalEntry.Cost, stocked = inv.CardRemovalEntry.IsStocked } : null
                };
                WebSocketManager.Instance.BroadcastMessage(JsonSerializer.Serialize(data));
            },
            includeDeferredCallback: true,
            processFrames: 2,
            timerDelaySeconds: 0.15);
    }
}
