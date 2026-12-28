using BattleTech;
using BattleTech.UI;
using BattleTech.UI.TMProWrapper;
using BattleTech.UI.Tooltips;
using BTCantinaMissions.UI;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BTCantinaMissions.Patches
{
    /// <summary>Adds a dedicated Cantina button row under Store and Hiring in the
    /// ship's location panel, leaving the native Store button untouched (the old
    /// v1 Store-button takeover is gone — Store is a store again; the optional
    /// F7 hotkey stays). Matches the UCP-JumpShips / UCP-InsolvencyNotGameOver
    /// row pattern.</summary>
    [HarmonyPatch(typeof(SGLocationWidget), nameof(SGLocationWidget.RefreshLocation))]
    public static class SGLocationWidget_RefreshLocation
    {
        private const string RowName = "ucp_cantina_row";

        public static void Postfix(SimGameState ___simState, HBSDOTweenButton ___storeButton)
        {
            if (___simState == null || ___storeButton == null) return;

            var show = Core.Settings.ShowCantinaButton;
            var storeRow = ___storeButton.transform.parent;
            if (storeRow == null || storeRow.parent == null) return;

            var row = storeRow.parent.Find(RowName);
            if (row == null && !show) return;

            if (row == null)
                row = MakeRow(storeRow, ___storeButton);

            row.gameObject.SetActive(show);
            if (!show) return;

            var button = row.GetChild(0).GetComponent<HBSDOTweenButton>();
            if (button == null) return;

            var label = button.GetComponentInChildren<LocalizableText>();
            label?.SetText("Cantina");

            var currSystem = ___simState.CurSystem;
            var isCantina = currSystem != null && currSystem.Tags.Contains(Core.Settings.PlanetTag);

            // Same rule as the store: low rep = no service
            var repOk = !isCantina
                || ___simState.GetReputation(currSystem.OwnerValue) > SimGameReputation.LOATHED;

            // Titled tooltip like Store/Hiring: the tooltip manager routes
            // BaseDescriptionDef objects to the Generic prefab (Name → header,
            // Details → body). Texts mirror the vanilla TooltipArgo* defs —
            // full second-person sentences, a dedicated line for the low-rep
            // denial like their Disabled variants, empty Icon like theirs.
            var tooltip = button.GetComponentInChildren<HBSTooltip>();
            if (tooltip != null)
            {
                var data = new HBSTooltipStateData();
                data.SetObject(new BaseDescriptionDef(
                    "cantina_button_tooltip",
                    "Cantina",
                    isCantina
                        ? (repOk
                            ? "While in orbit around a cantina world, you may take jobs from the local notice board."
                            : "You may not currently do business in this system.")
                        : "You may review and deliver your active contracts from anywhere.",
                    ""));
                tooltip.SetDefaultStateData(data);
            }

            // Ledger mode: your own contracts are reviewable (and deliverable)
            // anywhere — only the job board itself needs a cantina
            button.SetState(repOk ? ButtonState.Enabled : ButtonState.Disabled, false);
        }

        /// <summary>Clones the Store row into a single-button Cantina row right
        /// below it: strip the extra children, kill the cloned persistent
        /// listeners (the clone would otherwise press Store's wired targets),
        /// then subscribe the cantina popup.</summary>
        private static Transform MakeRow(Transform storeRow, HBSDOTweenButton store)
        {
            var row = UnityEngine.Object.Instantiate(storeRow.gameObject, storeRow.parent, false).transform;
            row.name = RowName;
            row.SetSiblingIndex(storeRow.GetSiblingIndex() + 1);

            var storeIndex = store.transform.GetSiblingIndex();
            for (var i = row.childCount - 1; i >= 0; i--)
            {
                if (i != storeIndex)
                    UnityEngine.Object.DestroyImmediate(row.GetChild(i).gameObject);
            }

            var button = row.GetChild(0).GetComponent<HBSDOTweenButton>();
            if (button != null)
            {
                for (var i = 0; i < button.OnClicked.GetPersistentEventCount(); i++)
                    button.OnClicked.SetPersistentListenerState(i, UnityEventCallState.Off);
                button.OnClicked.AddListener(CantinaPopup.Show);
                button.SetState(ButtonState.Enabled, false);
            }

            return row;
        }
    }

    /// <summary>Esc on our popups: vanilla HandleEscapeKeypress dismisses only the RESULT
    /// screen — in the options state it swallows the key. Prefix dismisses cantina events
    /// directly (same path as the Leave/Continue buttons) and reports the key handled.</summary>
    [HarmonyPatch(typeof(SGEventPanel), nameof(SGEventPanel.HandleEscapeKeypress))]
    public static class SGEventPanel_HandleEscapeKeypress
    {
        public static bool Prefix(SGEventPanel __instance, ref bool __result)
        {
            // the current event def sits in the interrupt entry's parameters (see
            // EventPopupEntry ctor); SetEvent itself does not store the def anywhere
            var entry = __instance.thisEntry;
            var def = (entry?.parameters?.Count > 0) ? entry.parameters[0] as SimGameEventDef : null;
            var id = def?.Description?.Id;
            if (id != "cantina_board" && id != "cantina_reward") return true; // vanilla behavior

            Core.Debug($"[UI] Esc dismissed {id}");
            __instance.Dismiss();
            __result = true;
            return false;
        }
    }

    /// <summary>Optional hotkey entry (CantinaHotkey, e.g. "F7"): opens the board or
    /// ledger from the ship room without the store-button takeover. SGTimeFloatyStack
    /// runs every frame while the ship room exists — the same scope the button lives
    /// in; queueHasActiveItem guards against stacking popups. Ignores presses while
    /// a text input field has focus and while the ship room is not the active
    /// screen (field bug: hotkey fired mid-typing / during room transitions).</summary>
    [HarmonyPatch(typeof(SGTimeFloatyStack), "Update")]
    public static class SGTimeFloatyStack_Update
    {
        private static KeyCode? hotkey;

        public static void Postfix()
        {
            if (hotkey == null)
            {
                if (string.IsNullOrEmpty(Core.Settings.CantinaHotkey)) return;
                if (!System.Enum.TryParse(Core.Settings.CantinaHotkey, true, out KeyCode parsed))
                {
                    Core.LogWarning($"[UI] CantinaHotkey '{Core.Settings.CantinaHotkey}' is not a KeyCode — hotkey disabled");
                    hotkey = KeyCode.None; // cache the failure, stay quiet
                    return;
                }
                hotkey = parsed;
            }
            if (hotkey == KeyCode.None) return;
            if (!Input.GetKeyDown(hotkey.Value)) return;
            if (IsTypingInInputField()) return;

            var sim = UnityGameInstance.BattleTechGame?.Simulation;
            if (sim == null) return;
            if (sim.InterruptQueue.queueHasActiveItem) return; // a popup is already up
            // ship room must be the ACTIVE screen — SGTimeFloatyStack can keep
            // ticking through room transitions; retail keeps the ship-room widgets
            // private, so the check rides the public room state instead (UCU's
            // variant tested the TimePlayPause widget's activeInHierarchy)
            if (sim.CurRoomState != DropshipLocation.SHIP) return;

            Core.Debug("[UI] Cantina hotkey pressed");
            CantinaPopup.Show();
        }

        /// <summary>True while a text input field has focus — the hotkey must not
        /// fire mid-typing (TMP and legacy input fields alike).</summary>
        private static bool IsTypingInInputField()
        {
            var selected = EventSystem.current?.currentSelectedGameObject;
            if (selected == null) return false;
            var tmpInput = selected.GetComponent<TMP_InputField>();
            if (tmpInput != null && tmpInput.isFocused) return true;
            var uiInput = selected.GetComponent<InputField>();
            if (uiInput != null && uiInput.isFocused) return true;
            return false;
        }
    }

    /// <summary>Body line spacing for cantina popups. The panel is shared with
    /// vanilla events, so the bump must be applied for ours and restored for
    /// everything else — the original value is captured once on first use.</summary>
    internal static class EventBodySpacing
    {
        internal const float Factor = 2f;
        private static float? vanilla;

        internal static void Apply(SGEventPanel panel, bool ours)
        {
            var text = panel?.eventDescription;
            if (text == null) return;
            if (vanilla == null) vanilla = text.lineSpacing;
            text.lineSpacing = ours ? vanilla.Value * Factor : vanilla.Value;
        }
    }

    /// <summary>Extends SGEventPanel's prebuilt option-button pool (cloning the first
    /// button) when an event has more options than the pool holds. Keeps the panel in
    /// its vanilla reuse mode — buttons are Init'ed and deactivated by ClearOptions,
    /// which avoids orphaned placeholder buttons from the dynamic PrefabCache path.</summary>
    [HarmonyPatch(typeof(SGEventPanel), nameof(SGEventPanel.SetEvent))]
    public static class SGEventPanel_SetEvent
    {
        public static void Prefix(SGEventPanel __instance, SimGameEventDef evt)
        {
            var evtId = evt?.Description?.Id;
            EventBodySpacing.Apply(__instance,
                evtId == "cantina_board" || evtId == "cantina_reward");

            // Restore vanilla options buttons state
            if (__instance.optionsList != null)
                foreach (var btn in __instance.optionsList)
                    if (btn != null && btn.button != null)
                        btn.button.enabled = true;

            if (evtId != "cantina_board") return;
            if (evt?.Options == null) return;

            var avail = __instance.availableOptionButtons;
            var inUse = __instance.optionsList;
            if (avail == null || inUse == null) return;

            // SetEvent returns the in-use buttons to the pool (ClearOptions) before taking
            // them again — count both. At prefix time the pool can be empty while all
            // buttons of the previous show are still in optionsList (Dismiss does not
            // call ClearOptions), so cloning from avail alone is not enough.
            var effective = avail.Count + inUse.Count;
            if (effective == 0) return; // no button to clone a template from

            var created = 0;
            while (effective < evt.Options.Length)
            {
                var template = (avail.Count > 0 ? avail[0] : inUse[0]).gameObject;
                var clone = Object.Instantiate(template, template.transform.parent);
                clone.name = template.name;
                avail.Add(clone.GetComponent<SGEventOption>());
                effective++;
                created++;
            }
            if (created > 0)
                Core.Debug($"[UI] Extended SGEventPanel option pool by {created} for {evt.Options.Length} options");
        }

        public static void Postfix(SGEventPanel __instance, SimGameEventDef evt)
        {
            var id = evt?.Description?.Id;
            if (id == "cantina_board")
            {
                Core.Debug("[UI] Board event started");
                CantinaPopup.MakeOptions(__instance);
            }
            else if (id == "cantina_reward")
            {
                Core.Debug("[UI] Reward event started");
                CantinaPopup.MakeRewardOptions(__instance);
            }
        }
    }

    /// <summary>Flushes toasts held while the sim room UI was torn down
    /// (combat / loading) once the room is ready again.</summary>
    [HarmonyPatch(typeof(SGRoomManager), nameof(SGRoomManager.OnSimGameReady))]
    public static class SGRoomManager_OnSimGameReady
    {
        public static void Postfix()
        {
            Notifications.Flush();
        }
    }
}
