using System;
using System.Linq;
using FactionLoadout.Modules;
using FactionLoadout.Patches;
using FactionLoadout.UISupport;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace FactionLoadout;

public class ModCore : Mod
{
    public Dialog_FactionLoadout settingsDialog = null;
    public static MySettings Settings;
    public Dialog_FactionLoadout SettingsDialog => settingsDialog ??= new Dialog_FactionLoadout();

    public static void Debug(string msg)
    {
        if (!MySettings.VerboseLogging)
            return;
        Verse.Log.Message($"<color=#1c6beb>[FacLoadout] [DEBUG]</color> {msg ?? "<null>"}");
    }

    public static void Log(string msg)
    {
        Verse.Log.Message($"<color=#1c6beb>[FacLoadout]</color> {msg ?? "<null>"}");
    }

    public static void Warn(string msg)
    {
        Verse.Log.Warning($"<color=#1c6beb>[FacLoadout]</color> {msg ?? "<null>"}");
    }

    public static void Error(string msg, Exception e = null)
    {
        Verse.Log.Error($"<color=#1c6beb>[FacLoadout]</color> {msg ?? "<null>"}");
        if (e != null)
            Verse.Log.Error(e.ToString());
    }

    public ModCore(ModContentPack content)
        : base(content)
    {
        Settings = GetSettings<MySettings>();
        LongEventHandler.QueueLongEvent(LoadLate, "FactionLoadout_LoadingScreenText", false, null);
    }

    public override string SettingsCategory()
    {
        return "FactionLoadout_SettingName".Translate();
    }

    public override void DoSettingsWindowContents(Rect inRect)
    {
        SettingsDialog.DoWindowContents(inRect);
    }

    private void LoadLate()
    {
        // Populate DefaultFactionKinds before preset application: pawnkinds referenced
        // only via defaultFactionDef are discovered through this cache in Apply().
        DefCache.ScanDefs();
        ModuleRegistry.InitializeAll();
        Preset.LoadAllPresets();

        int count = 0;
        int edits = 0;
        foreach (Preset preset in Preset.LoadedPresets)
        {
            if (MySettings.ActivePreset != preset.GUID)
                continue;
            int changed = preset.TryApplyAll();
            edits += changed;
            count++;

            Messages.Message($"Applied faction edit '{preset.Name}': modified {changed} factions.", MessageTypeDefOf.PositiveEvent);
        }

        Harmony harmony = new Harmony("co.uk.epicguru.factionloadout");
#if DEBUG
        Harmony.DEBUG = true;
#endif
        harmony.Patch(AccessTools.Method(typeof(PawnApparelGenerator), "GenerateStartingApparelFor"), postfix: new HarmonyMethod(typeof(ApparelGenPatch), "Postfix"));
        harmony.Patch(AccessTools.Method(typeof(PawnApparelGenerator), "CanUsePair"), postfix: new HarmonyMethod(AccessTools.Method(typeof(CanUsePairBlacklistPatch), "Postfix")));
        harmony.Patch(AccessTools.Method(typeof(PawnApparelGenerator), "CanUseStuff"), postfix: new HarmonyMethod(AccessTools.Method(typeof(CanUseStuffMaterialPatch), "Postfix")));
        harmony.Patch(
            AccessTools.Method(typeof(Faction), "TryGenerateNewLeader"),
            prefix: new HarmonyMethod(AccessTools.Method(typeof(FactionLeaderPatch), "Prefix"), priority: Priority.First)
        );
        harmony.Patch(
            AccessTools.Method(typeof(FactionUtility), "HostileTo"),
            prefix: new HarmonyMethod(AccessTools.Method(typeof(FactionUtilityPawnGenPatch), "Prefix"), priority: Priority.First)
        );
        harmony.Patch(
            AccessTools.Method(typeof(ThingIDMaker), "GiveIDTo"),
            prefix: new HarmonyMethod(AccessTools.Method(typeof(ThingIDPatch), nameof(ThingIDPatch.Prefix)), priority: Priority.First)
        );
        harmony.Patch(
            AccessTools.Method(typeof(IdeoUtility), nameof(IdeoUtility.IdeoChangeToWeight)),
            prefix: new HarmonyMethod(AccessTools.Method(typeof(IdeoUtilityPatch), nameof(IdeoUtilityPatch.Prefix)), priority: Priority.First)
        );
        harmony.Patch(
            AccessTools.Method(typeof(PawnWeaponGenerator), "TryGenerateWeaponFor"),
            postfix: new HarmonyMethod(AccessTools.Method(typeof(WeaponGenPatch), "Postfix")) { before = new[] { "CombatExtended.HarmonyCE" } }
        );
        harmony.Patch(
            AccessTools.Method(typeof(PawnWeaponGenerator), "GetCommonality"),
            postfix: new HarmonyMethod(AccessTools.Method(typeof(WeaponGetCommonalityBlacklistPatch), "Postfix"))
        );
        harmony.Patch(
            AccessTools.Method(typeof(PawnGenerator), "GenerateNewPawnInternal"),
            postfix: new HarmonyMethod(AccessTools.Method(typeof(PawnGenPatchCore), nameof(PawnGenPatchCore.Postfix)))
        );
        // Forced-ideology hooks are meaningless without the DLC
        if (ModsConfig.IdeologyActive)
        {
            harmony.Patch(
                AccessTools.Method(typeof(PawnGenerator), "GenerateNewPawnInternal"),
                prefix: new HarmonyMethod(AccessTools.Method(typeof(PawnGenPatchIdeo), nameof(PawnGenPatchIdeo.Prefix)))
            );
            harmony.Patch(
                AccessTools.Method(typeof(FactionManager), nameof(FactionManager.Add)),
                postfix: new HarmonyMethod(AccessTools.Method(typeof(FactionAddIdeoPatch), nameof(FactionAddIdeoPatch.Postfix)))
            );
        }
        harmony.Patch(
            AccessTools.Method(typeof(PawnGenerator), nameof(PawnGenerator.GenerateRandomAge)),
            prefix: new HarmonyMethod(AccessTools.Method(typeof(PawnGenAgePatchCore), nameof(PawnGenAgePatchCore.Prefix)))
        );
        harmony.Patch(
            AccessTools.Method(typeof(PawnGenerator), "GetBodyTypeFor"),
            postfix: new HarmonyMethod(AccessTools.Method(typeof(PawnGenPatchBodyTypeDef), nameof(PawnGenPatchBodyTypeDef.Postfix)))
        );

        harmony.Patch(
            AccessTools.Method(typeof(OptionListingUtility), nameof(OptionListingUtility.DrawOptionListing)),
            prefix: new HarmonyMethod(typeof(OptionListingUtility_Patch), nameof(OptionListingUtility_Patch.DrawOptionListing_Patch))
        );

        harmony.Patch(
            AccessTools.Method(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.SetupRecruitable)),
            prefix: new HarmonyMethod(typeof(PawnGenPatchRecruitable), nameof(PawnGenPatchRecruitable.Prefix))
        );

        // Always patch: the postfix applies MySettings.PatchKindInRequests to regular
        // faction requests, but synthetic (factionless/WildMan/CreepJoiner) routing must
        // work regardless of that opt-in setting.
        harmony.Patch(
            AccessTools.PropertyGetter(typeof(PawnGenerationRequest), nameof(PawnGenerationRequest.KindDef)),
            postfix: new HarmonyMethod(AccessTools.Method(typeof(PawnGenRequestKindPatch), nameof(PawnGenRequestKindPatch.Postfix)))
        );

        harmony.Patch(
            AccessTools.Method(typeof(PlayDataLoader), nameof(PlayDataLoader.HotReloadDefs)),
            postfix: new HarmonyMethod(typeof(HotReloadDefsHook), nameof(HotReloadDefsHook.Postfix))
        );

        Preset.AddMissingSpecialFactionsIfNeeded();
        RewarmVEFactionCache();
        ForcedIdeoGameComponent.RecomputeAnyEditsActive();
        Log($"Game comp finalized init, applied {count} presets that affected {edits} factions.");
    }

    private static void RemoveTCClonesFromDefDatabase()
    {
        var clones = DefDatabase<PawnKindDef>.AllDefsListForReading.Where(d => d.defName.Contains("_TCCln_")).ToList();
        foreach (PawnKindDef clone in clones)
        {
            DefDatabase<PawnKindDef>.defsList.Remove(clone);
            DefDatabase<PawnKindDef>.defsByName.Remove(clone.defName);
            DefDatabase<PawnKindDef>.defsByShortHash.Remove(clone.shortHash);
        }
        Debug($"Removed {clones.Count} TC clone defs from DefDatabase before reapply.");
    }

    public static void ReapplyAfterHotReload()
    {
        Log("Hot reload detected - reapplying Total Control preset...");
        RemoveTCClonesFromDefDatabase();
        FactionEdit.ClearState();
        PawnKindEdit.ClearState();

        int count = 0;
        int edits = 0;
        foreach (Preset preset in Preset.LoadedPresets)
        {
            if (MySettings.ActivePreset != preset.GUID)
                continue;
            int changed = preset.TryApplyAll();
            edits += changed;
            count++;
        }

        Preset.AddMissingSpecialFactionsIfNeeded();
        RewarmVEFactionCache();
        ForcedIdeoGameComponent.RecomputeAnyEditsActive();
        Log($"Reapply after hot reload complete: applied {count} presets affecting {edits} factions.");
    }

    /**
     * Fixes https://github.com/feldoh/TotalControl/issues/34
     * VE Assumes it has a few caches of the original faction goodwill etc.
     * As our factions are added later than the cache is warmed this fails.
     * So we re-warm the cache after we've added our factions.
     */
    public static void RewarmVEFactionCache()
    {
        AccessTools.Method(AccessTools.TypeByName("VFECore.ScenPartUtility"), "SetCache")?.Invoke(null, null);
    }
}

public class HotSwappableAttribute : Attribute;
