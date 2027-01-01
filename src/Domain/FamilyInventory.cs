using System;
using System.Collections.Generic;
using BattleTech;
using BattleTech.Data;

namespace BTCantinaMissions.Domain
{
    /// <summary>Live inventory of a chassis family (v0.7 design, ARCHITECTURE.md §10):
    /// parts and whole units the player currently owns.
    /// Stat keys: parts — "Item.MECHPART.{id}" (id = mechdef_ with CustomSalvage,
    /// chassisdef_ as the vanilla fallback, vehicledef_ for LewdableTanks fakes);
    /// stored units — "Item.MechDef.{id}" (mechdef from AddMech, chassisdef from
    /// UnreadyMech — both key styles occur). Active units live in ActiveMechs,
    /// ReadyingMechs count as owned but are NOT deliverable.</summary>
    internal static class FamilyInventory
    {
        private const string PartPrefix = "Item.MECHPART.";
        private const string StoredMechPrefix = "Item.MechDef.";

        private static readonly Dictionary<string, string> familyByStatId =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal static void ClearCache()
        {
            familyByStatId.Clear();
        }

        internal struct PartsEntry
        {
            public string Id;        // raw stat id (mechdef_/chassisdef_/vehicledef_)
            public string DisplayName;
            public int Undamaged;
            public int Damaged;
            public int Total => Undamaged + Damaged;
        }

        internal struct UnitEntry
        {
            public string Key;       // stable key: "bay:{n}" or "stat:{statId}"
            public string DisplayName;
            public bool Active;
            public int BaySlot;      // valid when Active
            public string StatId;    // valid when !Active
        }

        /// <summary>Normalizes a raw part or stored-chassis stat id to its unit def
        /// id without corrupting vehiclechassisdef_ prefixes (a plain
        /// string.Replace("chassisdef", "mechdef") turned vehiclechassisdef_*
        /// into vehiclemechdef_* — field bug).</summary>
        internal static string NormalizePartDefId(string id)
        {
            if (string.IsNullOrEmpty(id)) return id;
            if (id.StartsWith("vehiclechassisdef_", StringComparison.OrdinalIgnoreCase))
                return "vehicledef_" + id.Substring("vehiclechassisdef_".Length);
            if (id.StartsWith("chassisdef_", StringComparison.OrdinalIgnoreCase))
                return "mechdef_" + id.Substring("chassisdef_".Length);
            return id;
        }

        /// <summary>Family of a raw part/mech stat id, or null. Normalizes the
        /// id via NormalizePartDefId (vehiclechassisdef_ → vehicledef_,
        /// chassisdef_ → mechdef_, everything else as-is); then the standard
        /// resolver cascade. The caller's DataManager wins over the global —
        /// patches pass __instance.DataManager, which is valid at lifecycle
        /// points where BattleTechGame.Simulation is stale or absent. Never
        /// caches null misses so definitions paged in later resolve cleanly
        /// (a lazy-loaded def cached as null stayed unresolvable for the
        /// whole campaign — field bug).</summary>
        internal static string StatIdToFamily(string id, DataManager dm = null)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (familyByStatId.TryGetValue(id, out var cached)) return cached;

            if (dm == null) dm = UnityGameInstance.BattleTechGame?.Simulation?.DataManager;
            if (dm == null) return null;

            var defId = NormalizePartDefId(id);

            string family = null;
            if (dm.MechDefs != null && dm.MechDefs.TryGet(defId, out MechDef mechDef))
                family = ChassisFamilyResolver.GetFamily(mechDef);

            if (!string.IsNullOrEmpty(family))
                familyByStatId[id] = family;
            return family;
        }

        /// <summary>All part entries of the family, sorted by display name.</summary>
        internal static List<PartsEntry> EnumerateParts(SimGameState sim, string family)
        {
            var result = new List<PartsEntry>();
            if (sim == null || string.IsNullOrEmpty(family)) return result;

            foreach (var statId in sim.GetAllInventoryStrings())
            {
                if (statId == null || !statId.StartsWith(PartPrefix, StringComparison.Ordinal)) continue;
                var rawId = statId.Substring(PartPrefix.Length);
                if (!IsFamily(rawId, family)) continue;

                var entry = new PartsEntry
                {
                    Id = rawId,
                    DisplayName = PartDisplayName(rawId),
                    Undamaged = sim.GetItemCount(rawId, "MECHPART", SimGameState.ItemCountType.UNDAMAGED_ONLY),
                    Damaged = sim.GetItemCount(rawId, "MECHPART", SimGameState.ItemCountType.DAMAGED_ONLY)
                };
                if (entry.Total > 0) result.Add(entry);
            }
            result.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
            return result;
        }

        internal static int CountParts(SimGameState sim, string family)
        {
            var total = 0;
            foreach (var e in EnumerateParts(sim, family)) total += e.Total;
            return total;
        }

        /// <summary>Owned unit count for the Acquire mirror: active + readying +
        /// stored. ReadyingMechs count as the player's property (v0.7 design
        /// table) even though they cannot be delivered.</summary>
        internal static int CountUnits(SimGameState sim, string family)
        {
            if (sim == null || string.IsNullOrEmpty(family)) return 0;
            var count = 0;

            foreach (var mech in sim.ActiveMechs.Values)
                if (mech != null && ChassisFamilyResolver.MatchesFamily(mech, family)) count++;
            foreach (var mech in sim.ReadyingMechs.Values)
                if (mech != null && ChassisFamilyResolver.MatchesFamily(mech, family)) count++;

            foreach (var statId in sim.GetAllInventoryStrings())
            {
                if (statId == null || !statId.StartsWith(StoredMechPrefix, StringComparison.Ordinal)) continue;
                var rawId = statId.Substring(StoredMechPrefix.Length);
                if (sim.GetItemCount(rawId, typeof(MechDef), SimGameState.ItemCountType.ALL) <= 0) continue;
                if (IsFamily(rawId, family)) count++;
            }
            return count;
        }

        /// <summary>Deliverable units of the family: active bays + stored item
        /// stats. ReadyingMechs are excluded by design (mid-refit, not removable
        /// from the work queue). Units with a work order are excluded too —
        /// the order would outlive its unit (field bug found by the UCU crew).</summary>
        internal static List<UnitEntry> EnumerateDeliverableUnits(SimGameState sim, string family)
        {
            var result = new List<UnitEntry>();
            if (sim == null || string.IsNullOrEmpty(family)) return result;

            foreach (var bay in sim.ActiveMechs)
            {
                var mech = bay.Value;
                if (mech == null || !ChassisFamilyResolver.MatchesFamily(mech, family)) continue;
                if (sim.GetWorkOrderEntryForMech(mech) != null) continue;
                result.Add(new UnitEntry
                {
                    Key = "bay:" + bay.Key,
                    DisplayName = UnitName(mech.Description.UIName, bay.Key, true),
                    Active = true,
                    BaySlot = bay.Key
                });
            }

            foreach (var statId in sim.GetAllInventoryStrings())
            {
                if (statId == null || !statId.StartsWith(StoredMechPrefix, StringComparison.Ordinal)) continue;
                var rawId = statId.Substring(StoredMechPrefix.Length);
                if (sim.GetItemCount(rawId, typeof(MechDef), SimGameState.ItemCountType.ALL) <= 0) continue;
                if (!IsFamily(rawId, family)) continue;

                result.Add(new UnitEntry
                {
                    Key = "stat:" + statId,
                    DisplayName = UnitName(StoredMechName(rawId), 0, false),
                    Active = false,
                    StatId = rawId
                });
            }
            return result;
        }

        /// <summary>Removes a stored unit: plain stat removal, mirroring
        /// ScrapInactiveMech without the scrap payout.</summary>
        internal static void RemoveStoredUnit(SimGameState sim, string rawId)
        {
            sim.RemoveItemStat(rawId, typeof(MechDef), false);
        }

        /// <summary>Removes an active unit: StripMech — components return to the
        /// inventory (a lootable cockpit installed on the delivered mech comes
        /// back and H3 keeps collect jobs honest), the bay slot frees. Mirrors
        /// ScrapActiveMech without the scrap payout.</summary>
        internal static void RemoveActiveUnit(SimGameState sim, int baySlot)
        {
            if (!sim.ActiveMechs.TryGetValue(baySlot, out MechDef mech) || mech == null) return;
            sim.StripMech(baySlot, mech);
        }

        private static bool IsFamily(string rawId, string family)
        {
            var resolved = StatIdToFamily(rawId);
            return string.Equals(resolved, family, StringComparison.OrdinalIgnoreCase);
        }

        private static string PartDisplayName(string rawId)
        {
            var dm = UnityGameInstance.BattleTechGame?.Simulation?.DataManager;

            // mechdef-keyed parts (CustomSalvage) resolve directly; LT fake
            // vehicles live in MechDefs under their vehicledef id
            if (dm?.MechDefs != null && dm.MechDefs.TryGet(rawId, out MechDef mechDef))
            {
                var name = mechDef.Description.UIName;
                if (!string.IsNullOrEmpty(name)) return name;
            }

            // chassisdef-keyed parts (vanilla fallback): mechdef-style notation
            // straight from the chassis — no sibling-mechdef lookup needed
            if (rawId.StartsWith("chassisdef_", StringComparison.Ordinal) &&
                dm?.ChassisDefs != null && dm.ChassisDefs.TryGet(rawId, out ChassisDef chassis))
            {
                var name = ChassisStyleName(chassis);
                if (!string.IsNullOrEmpty(name)) return name;
            }

            if (rawId.StartsWith("vehiclechassisdef_", StringComparison.Ordinal))
            {
                var defId = "vehicledef_" + rawId.Substring("vehiclechassisdef_".Length);
                if (dm?.MechDefs != null && dm.MechDefs.TryGet(defId, out mechDef))
                {
                    var name = mechDef.Description.UIName;
                    if (!string.IsNullOrEmpty(name)) return name;
                }
            }
            return rawId;
        }

        /// <summary>Mechdef-style display: UIName + VariantName ("Panther PNT-9R").</summary>
        private static string ChassisStyleName(ChassisDef chassis)
        {
            if (!string.IsNullOrEmpty(chassis.VariantName))
                return chassis.Description.UIName + " " + chassis.VariantName;
            return chassis.Description.UIName;
        }

        private static string StoredMechName(string rawId)
        {
            var dm = UnityGameInstance.BattleTechGame?.Simulation?.DataManager;
            if (dm?.MechDefs != null && dm.MechDefs.TryGet(rawId, out MechDef mechDef))
            {
                var name = mechDef.Description.UIName;
                if (!string.IsNullOrEmpty(name)) return name;
            }

            // UnreadyMech stores under the chassisdef id — the variant code
            // lives right on the chassis (VariantName), no mechdef lookup needed
            if (rawId.StartsWith("chassisdef_", StringComparison.Ordinal) &&
                dm?.ChassisDefs != null && dm.ChassisDefs.TryGet(rawId, out ChassisDef chassis))
            {
                var name = ChassisStyleName(chassis);
                if (!string.IsNullOrEmpty(name)) return name;
            }
            return rawId;
        }

        private static string UnitName(string name, int bay, bool active)
        {
            return active ? $"{name} (bay {bay + 1})" : $"{name} (storage)";
        }
    }
}
