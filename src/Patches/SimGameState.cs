using System;
using BattleTech;
using BattleTech.Save.SaveGameStructure;
using BTCantinaMissions.Domain;
using HarmonyLib;

namespace BTCantinaMissions.Patches
{
    [HarmonyPatch(typeof(SimGameState), "Init")]
    public static class SimGameState_InitPatch
    {
        public static void Postfix(SimGameState __instance)
        {
            Core.Debug("SimGameState Init");
            // New campaign: no save block will be loaded for it — start clean
            Core.ResetState();
            RumorService.PreloadPool(__instance);
        }
    }

    /// <summary>Campaign save load entry point (both Load overloads funnel here).
    /// JwTweaks' LoadCustomSaveBlocks runs later in this pipeline (inside
    /// SaveBlock.GetSaveData) and only calls our LoadData when the block exists in
    /// the save — a pre-mod save would otherwise keep state from the previous
    /// playthrough, so reset before the save is read.</summary>
    [HarmonyPatch(typeof(SaveGameStructure), "Load", new Type[] { typeof(string) })]
    public static class SaveGameStructure_LoadPatch
    {
        public static void Prefix()
        {
            Core.Debug("SaveGameStructure Load");
            Core.ResetState();
        }
    }

    /// <summary>After a save is rehydrated, re-syncs Deliver job progress with
    /// the actual holdings — self-healing against any drift between saves.
    /// v0.7: covers all three carriers — items (inventory stats), mech parts
    /// (family part stats) and whole units (hangar recount). Old saves with
    /// pre-v0.7 monotonic counters heal on the first load.</summary>
    [HarmonyPatch(typeof(SimGameState), "Rehydrate")]
    public static class SimGameState_RehydratePatch
    {
        public static void Postfix(SimGameState __instance)
        {
            BoardGenerator.RefreshDisplayNames(__instance);
            RumorService.ReapplyContractDecorations(__instance);
            RumorService.PreloadPool(__instance);

            foreach (var job in Core.State.ActiveJobs)
            {
                var def = JobCatalog.GetDef(job.DefId);
                if (def?.ItemMode != ItemModeType.Deliver) continue;

                var before = job.Progress;
                switch (def.ObjectiveType)
                {
                    case ObjectiveType.CollectItems:
                        job.SyncProgress(ItemCatalog.GetInventoryCount(__instance, def, job));
                        break;
                    case ObjectiveType.CollectMechParts:
                        job.SyncProgress(FamilyInventory.CountParts(__instance, job.ResolvedTarget));
                        break;
                    case ObjectiveType.CollectMech:
                        job.SyncProgress(FamilyInventory.CountUnits(__instance, job.ResolvedTarget));
                        break;
                    default:
                        continue;
                }

                if (job.Progress != before)
                    Core.Log($"[Load] Progress sync: {job.ResolvedName} {before} → {job.Progress}/{job.TargetCount}");
            }
        }
    }
}
