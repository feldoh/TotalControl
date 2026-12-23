using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using FactionLoadout.Modules;
using FactionLoadout.Util;
using HarmonyLib;
using RimWorld;
using Verse;

namespace FactionLoadout;

[HotSwappable]
public class FactionEdit : IExposable
{
    private static readonly Dictionary<string, FactionDef> originalFactionDefs = new();
    private static Dictionary<(FactionDef, PawnKindDef), PawnKindDef> factionSpecificPawnKindReplacements = new();

    /// <summary>FactionDef defName → the FactionEdit applied to it by the active preset(s). Rebuilt on preset apply.</summary>
    public static readonly Dictionary<string, FactionEdit> ActiveFactionEdits = new();

    /// <summary>Returns the active <see cref="FactionEdit"/> for a runtime faction's def, or null.</summary>
    public static FactionEdit GetActiveEditFor(FactionDef def) =>
        def == null ? null
        : ActiveFactionEdits.TryGetValue(def.defName, out FactionEdit edit) ? edit
        : null;

    public bool Active = true;
    public ThingFilter ApparelStuffFilter;
    public TechLevel? TechLevel = null;
    public DefRef<PawnKindDef> BasicMemberKind = new();
    public bool DeletedOrClosed;

    /// <summary>Raw XML preserved for faction-level module data belonging to inactive modules.</summary>
    private Dictionary<string, string> preservedFactionModuleXml;

    public DefRef<FactionDef> Faction = new();

    /// <summary>
    /// Portable forced PRIMARY ideology reference for this faction (a <c>.rid</c> filename or an
    /// <see cref="IdeoPresetDef"/> defName; null = don't force). Each real faction instance
    /// realises this once per save via <see cref="ForcedIdeoGameComponent"/> and has it set as its
    /// primary ideology, so the ideology listing matches what pawns actually believe. Pawnkind
    /// edits referencing the same source+key resolve to the same realised instance.
    /// </summary>
    public string ForcedPrimaryIdeoKey = null;
    public ForcedIdeoSource ForcedPrimaryIdeoSourceKind = ForcedIdeoSource.SavedFile;

    public List<PawnKindEdit> KindEdits = [];
    public List<PawnGroupMakerEdit> PawnGroupMakerEdits = null;
    public Dictionary<string, float> xenotypeChances = [];
    public Dictionary<XenotypeDef, float> xenotypeChancesByDef = [];
    public bool OverrideFactionXenotypes = false;

    public static PawnKindDef GetReplacementForPawnKind(FactionDef faction, PawnKindDef original)
    {
        if (original == null)
            return null;
        if (original == PawnKindDefOf.WildMan)
            faction = Preset.SpecialWildManFaction;
        else if (original is CreepJoinerFormKindDef)
            // Regardless of any supplied faction: creepjoiner edits live on the
            // synthetic faction (consistent with ForcedFactionForEditing).
            faction = Preset.SpecialCreepjoinerFaction;
        else if (faction == null)
            // Factionless spawns request the original kind directly, bypassing any
            // faction's spawn groups; route them to the synthetic faction's clones.
            // Preview replacements are keyed by the preview clone instance, so they
            // stay isolated from gameplay lookups by the original synthetic def.
            faction = Preset.SpecialFactionlessPawnsFaction;
        factionSpecificPawnKindReplacements.TryGetValue((faction, original), out PawnKindDef replacement);
        ModCore.Debug($"Found replacement for {original.defName} in {faction?.defName ?? "<null>"}: {replacement?.defName ?? "<null>"}");
        return replacement ?? original;
    }

    public void ExposeData()
    {
        Scribe_Values.Look(ref Active, "active", true);
        Scribe_Deep.Look(ref ApparelStuffFilter, "apparelStuffFilter");
        Scribe_Deep.Look(ref Faction, "faction");
        Scribe_Values.Look(ref TechLevel, "techLevel");
        Scribe_Deep.Look(ref BasicMemberKind, "basicMemberKind");
        Scribe_Values.Look(ref ForcedPrimaryIdeoKey, "forcedPrimaryIdeoKey");
        Scribe_Values.Look(ref ForcedPrimaryIdeoSourceKind, "forcedPrimaryIdeoSourceKind", ForcedIdeoSource.SavedFile);
        Scribe_Collections.Look(ref KindEdits, "kindEdits", LookMode.Deep);
        Scribe_Collections.Look(ref xenotypeChances, "xenotypeChances", LookMode.Value, LookMode.Value);
        if (Scribe.mode == LoadSaveMode.Saving)
            MaterializeXenotypeChances();
        Scribe_Values.Look(ref OverrideFactionXenotypes, "overrideFactionXenotypes", false);
        Scribe_Collections.Look(ref PawnGroupMakerEdits, "groupEdits", LookMode.Deep);
        ExposeModuleFactionData();

        if (Scribe.mode != LoadSaveMode.PostLoadInit)
            return;

        // Old presets predate this field; Scribe_Deep leaves it null when the node is absent.
        BasicMemberKind ??= new DefRef<PawnKindDef>();
        xenotypeChances ??= [];
        MaterializeXenotypeChances();
        if (!(xenotypeChances.NullOrEmpty() && xenotypeChancesByDef.NullOrEmpty()))
            OverrideFactionXenotypes = true;
    }

    /// <summary>
    /// Serializes/deserializes faction-level module data. Mirrors PawnKindEdit.ExposeModuleData
    /// but operates on a &lt;factionModules&gt; node and calls module.ExposeFactionData instead.
    /// Unrecognized child nodes are preserved as raw XML to prevent data loss when modules are
    /// temporarily disabled.
    /// </summary>
    private void ExposeModuleFactionData()
    {
        IReadOnlyList<ITotalControlModule> modules = ModuleRegistry.Modules;

        if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            XmlNode factionModulesNode = Scribe.loader.curXmlParent?["factionModules"];
            if (factionModulesNode == null)
                return;

            foreach (XmlNode child in factionModulesNode.ChildNodes)
            {
                ITotalControlModule module = ModuleRegistry.GetModule(child.Name);
                if (module is { IsActive: true })
                {
                    XmlNode previousParent = Scribe.loader.curXmlParent;
                    Scribe.loader.curXmlParent = child;
                    try
                    {
                        module.ExposeFactionData(this);
                    }
                    catch (Exception e)
                    {
                        ModCore.Error($"Error loading faction module data for '{module.ModuleName}' (key: {module.ModuleKey})", e);
                    }

                    Scribe.loader.curXmlParent = previousParent;
                }
                else
                {
                    preservedFactionModuleXml ??= new Dictionary<string, string>();
                    preservedFactionModuleXml[child.Name] = child.InnerXml;
                    ModCore.Debug($"Preserving faction module data for absent module '{child.Name}'");
                }
            }
        }
        else if (Scribe.mode == LoadSaveMode.Saving)
        {
            bool hasActiveModules = modules.Any(m => m.IsActive);
            bool hasPreserved = preservedFactionModuleXml is { Count: > 0 };

            if (!hasActiveModules && !hasPreserved)
                return;

            Scribe.saver.EnterNode("factionModules");
            try
            {
                foreach (ITotalControlModule module in modules)
                {
                    if (!module.IsActive)
                        continue;
                    Scribe.saver.EnterNode(module.ModuleKey);
                    try
                    {
                        module.ExposeFactionData(this);
                    }
                    catch (Exception e)
                    {
                        ModCore.Error($"Error saving faction module data for '{module.ModuleName}' (key: {module.ModuleKey})", e);
                    }

                    Scribe.saver.ExitNode();
                }

                if (preservedFactionModuleXml != null)
                {
                    HashSet<string> activeKeys = new(modules.Where(m => m.IsActive).Select(m => m.ModuleKey));
                    foreach (KeyValuePair<string, string> kvp in preservedFactionModuleXml)
                    {
                        if (activeKeys.Contains(kvp.Key))
                            continue;
                        Scribe.saver.writer.WriteStartElement(kvp.Key);
                        Scribe.saver.writer.WriteRaw(kvp.Value);
                        Scribe.saver.writer.WriteEndElement();
                    }
                }
            }
            finally
            {
                Scribe.saver.ExitNode();
            }
        }
        else if (Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            foreach (ITotalControlModule module in modules)
            {
                if (!module.IsActive)
                    continue;
                try
                {
                    module.ExposeFactionData(this);
                }
                catch (Exception e)
                {
                    ModCore.Error($"Error in post-load init for faction module '{module.ModuleName}' (key: {module.ModuleKey})", e);
                }
            }
        }
    }

    /**
     * Can't trust XenotypeDefs to actually exist, so we would like to stick to names.
     * So we need to update the actual defs from the names.
     */
    public void MaterializeXenotypeChances(bool replace = false)
    {
        if (replace)
            xenotypeChancesByDef.Clear();
        if (ModLister.BiotechInstalled && !xenotypeChances.NullOrEmpty())
        {
            xenotypeChances.Do(pair =>
            {
                if (DefDatabase<XenotypeDef>.GetNamedSilentFail(pair.Key) is { } def)
                {
                    xenotypeChancesByDef[def] = pair.Value;
                }
                else
                {
                    ModCore.Log($"XenotypeDef '{pair.Key}' not found while processing edit for '{Faction.DefName}', skipping.");
                }
            });
        }
    }

    public static void TweakAllPawnKinds(FactionDef def, Func<PawnKindDef, PawnKindDef> func)
    {
        if (def == null || func == null)
            return;

        if (def.pawnGroupMakers != null)
            foreach (PawnGroupMaker group in def.pawnGroupMakers)
            {
                WorkOn(group.options);
                WorkOn(group.traders);
                WorkOn(group.carriers);
                WorkOn(group.guards);
            }

        if (def.basicMemberKind != null)
            def.basicMemberKind = func(def.basicMemberKind);

        if (def.fixedLeaderKinds == null)
            return;
        {
            for (var i = 0; i < def.fixedLeaderKinds.Count; i++)
            {
                PawnKindDef replacement = func(def.fixedLeaderKinds[i]);
                def.fixedLeaderKinds[i] = replacement;
                if (replacement != null)
                    continue;
                def.fixedLeaderKinds.RemoveAt(i);
                i--;
            }
        }

        return;

        void WorkOn(IList<PawnGenOption> group)
        {
            if (group == null)
                return;

            foreach (PawnGenOption t in group)
            {
                PawnKindDef replace = func(t.kind);
                if (replace != null)
                {
                    t.kind = replace;
                }
            }
        }
    }

    public static IReadOnlyList<PawnKindDef> GetAllPawnKinds(FactionDef def)
    {
        if (def == null)
            return [];
        // Ordered list (not a set): spawn groups come first so that, when the same
        // logical kind appears as both an original and a detached clone, dedupe below
        // keeps the clone that the groups actually reference.
        List<PawnKindDef> kinds = (def.pawnGroupMakers ?? Enumerable.Empty<PawnGroupMaker>())
            .SelectMany(group =>
                Enumerable.Empty<PawnGenOption>().ConcatIfNotNull(group.options).ConcatIfNotNull(group.traders).ConcatIfNotNull(group.carriers).ConcatIfNotNull(group.guards)
            )
            .Select(pgo => pgo.kind)
            .ToList();

        if (def.basicMemberKind != null)
            kinds.Add(def.basicMemberKind);
        if (def.fixedLeaderKinds != null)
            kinds.AddRange(def.fixedLeaderKinds);

        // Keyed by canonical instances: resolve preview clones to the live
        // DefDatabase instance (TryGetOriginal returns a detached snapshot clone,
        // which is not the cache key) and map through this def's replacements.
        FactionDef canonical = DefDatabase<FactionDef>.GetNamedSilentFail(def.defName) ?? def;
        if (DefCache.DefaultFactionKinds != null && DefCache.DefaultFactionKinds.TryGetValue(canonical, out List<PawnKindDef> defaultKinds))
        {
            foreach (PawnKindDef defaultKind in defaultKinds)
                kinds.Add(GetReplacementForPawnKind(def, defaultKind));
        }

        // Deduplicate by canonical identity: cached defaults can resolve to originals
        // while the groups already hold detached clones of the same kinds, which would
        // otherwise be applied twice (duplicate pawns in previews). First occurrence
        // wins, i.e. the clone referenced by the groups is kept.
        List<PawnKindDef> unique = [];
        HashSet<string> seen = [];
        foreach (PawnKindDef kind in kinds)
        {
            if (kind == null)
                continue;
            string key = PawnKindEdit.NormaliseDef(kind)?.defName ?? kind.defName;
            if (seen.Add(key))
                unique.Add(kind);
        }

        return unique;
    }

    public static void ClearState()
    {
        originalFactionDefs.Clear();
        factionSpecificPawnKindReplacements.Clear();
        ActiveFactionEdits.Clear();
    }

    /// <summary>Drops kind replacements registered for <paramref name="faction"/> (preview cleanup).</summary>
    public static void RemoveReplacementsFor(FactionDef faction)
    {
        if (faction == null)
            return;
        foreach ((FactionDef, PawnKindDef) key in factionSpecificPawnKindReplacements.Keys.Where(k => k.Item1 == faction).ToList())
            factionSpecificPawnKindReplacements.Remove(key);
    }

    public static FactionDef TryGetOriginal(string factionDefName)
    {
        if (factionDefName == null)
            return null;

        return originalFactionDefs.TryGetValue(factionDefName, out FactionDef found) ? found : null;
    }

    private static FactionDef EnsureOriginal(FactionDef def)
    {
        if (def == null || originalFactionDefs.ContainsKey(def.defName))
            return def;

        FactionDef copy = CloningUtility.Clone(def);
        originalFactionDefs.Add(def.defName, copy);
        return def;
    }

    #region PawnGroupMakers

    /// <summary>
    /// Lazily snapshots the original faction's pawnGroupMakers into
    /// <see cref="PawnGroupMakerEdits"/> on first call. Returns the existing list if
    /// already initialised.
    /// </summary>
    public List<PawnGroupMakerEdit> GetOrInitPawnGroupMakerEdits()
    {
        if (PawnGroupMakerEdits != null)
            return PawnGroupMakerEdits;

        // Snapshot from the pre-Apply original when available: the live def's makers
        // may already reference renamed `_TCCln_` pawnkind clones created by Apply(),
        // and those names do not exist at the next startup, so storing them would
        // leave the restored groups empty.
        FactionDef def = TryGetOriginal(Faction.DefName) ?? Faction.Def;
        if (def?.pawnGroupMakers == null)
        {
            PawnGroupMakerEdits = [];
            return PawnGroupMakerEdits;
        }

        PawnGroupMakerEdits = def.pawnGroupMakers.Select(PawnGroupMakerEdit.FromPawnGroupMaker).ToList();
        return PawnGroupMakerEdits;
    }

    /// <summary>Clears <see cref="PawnGroupMakerEdits"/>, restoring live faction defaults.</summary>
    public void ResetGroupEdits()
    {
        PawnGroupMakerEdits = null;
    }

    /// <summary>
    /// The basicMemberKind this faction will actually use once the edit is applied: the
    /// <see cref="BasicMemberKind"/> override when set, otherwise the live def's value. The editor
    /// needs this because the override isn't written onto the real <see cref="FactionDef"/> until
    /// <see cref="Apply"/> runs at game load.
    /// </summary>
    public PawnKindDef EffectiveBasicMemberKind => BasicMemberKind is { HasValue: true } ? BasicMemberKind.Def : Faction.Def?.basicMemberKind;

    /// <summary>
    /// Returns all pawnkind defs known to TC for the "Add new…" discovery.
    /// When <see cref="PawnGroupMakerEdits"/> is set, reads from it; otherwise reads
    /// from the live <see cref="FactionDef"/>. The effective basicMemberKind is always included:
    /// it isn't part of any spawn group, and when overridden it isn't on the live def yet either.
    /// </summary>
    public IEnumerable<PawnKindDef> GetAllKindDefsForUI()
    {
        if (PawnGroupMakerEdits == null)
        {
            IEnumerable<PawnKindDef> liveKinds = GetAllPawnKinds(Faction.Def);
            if (EffectiveBasicMemberKind != null)
                liveKinds = liveKinds.Append(EffectiveBasicMemberKind);
            return liveKinds.Distinct();
        }

        // Group edits replace only the spawn groups. Apply() still includes the live
        // def's basicMemberKind, fixedLeaderKinds and defaultFactionDef kinds, so merge
        // them here too - otherwise they vanish from the Add picker and are wrongly
        // reported as orphaned.
        IEnumerable<PawnKindDef> kinds = PawnGroupMakerEdits.SelectMany(g => g.GetAllKinds());
        if (EffectiveBasicMemberKind != null)
            kinds = kinds.Append(EffectiveBasicMemberKind);
        if (Faction.Def?.fixedLeaderKinds != null)
            kinds = kinds.Concat(Faction.Def.fixedLeaderKinds);
        FactionDef canonical = DefDatabase<FactionDef>.GetNamedSilentFail(Faction.DefName);
        if (canonical != null && DefCache.DefaultFactionKinds != null && DefCache.DefaultFactionKinds.TryGetValue(canonical, out List<PawnKindDef> defaultKinds))
        {
            foreach (PawnKindDef defaultKind in defaultKinds)
                kinds = kinds.Append(GetReplacementForPawnKind(Faction.Def, defaultKind));
        }
        return kinds.Where(k => k != null).Distinct();
    }

    /// <summary>
    /// Returns the set of pawnkinds that have a <see cref="PawnKindEdit"/> in
    /// this faction edit but are not present in any spawn group.  These are
    /// "orphaned" and are unlikely to appear in game unless they are spawned by code or other triggers.
    /// </summary>
    public HashSet<PawnKindDef> GetOrphanedKinds()
    {
        // Normalise clone defs back to originals before comparing - after Apply(),
        // faction def group makers contain cloned PawnKindDefs (e.g. Archer_TCCln_Gentle)
        // while edit.Def references the original (Archer).
        HashSet<string> inGroups = GetAllKindDefsForUI().Select(k => PawnKindEdit.NormaliseDef(k).defName).ToHashSet();
        return KindEdits.Where(e => e.Def != null && !e.IsGlobal && !inGroups.Contains(e.Def.defName)).Select(e => e.Def).ToHashSet();
    }

    #endregion

    public bool HasEditFor(PawnKindDef def)
    {
        return GetEditFor(def) != null;
    }

    public PawnKindEdit GetEditFor(PawnKindDef def)
    {
        // Specific edits only: the global edit is applied separately in Apply() (and
        // returned by GetGlobalEditor), so matching it here would apply it twice and
        // block adding a specific override for the kind.
        return def == null ? null : Enumerable.FirstOrDefault(KindEdits, edit => !edit.IsGlobal && edit.AppliesTo(def));
    }

    public bool HasGlobalEditor()
    {
        return GetGlobalEditor() != null;
    }

    public PawnKindEdit GetGlobalEditor()
    {
        return Enumerable.FirstOrDefault(KindEdits, edit => edit.IsGlobal);
    }

    public void Apply(FactionDef def, bool updateDefDatabase = true)
    {
        if (!Active)
            ModCore.Warn($"Applying faction edit to {def.label}, but this edit is not active!");

        // DISABLED FOR NOW.
        //if (ApparelStuffFilter != null)
        //    def.apparelStuffFilter = ApparelStuffFilter;

        def = EnsureOriginal(def);
        // Register only for real application (updateDefDatabase == false marks editor
        // previews, which reuse the real defName on a clone and must not overwrite the
        // active preset's registration for real factions).
        if (updateDefDatabase)
            ActiveFactionEdits[def.defName] = this;

        // Apply group edits before discovering pawnkinds so that newly added
        // pawnkinds are visible to the rest of the Apply() pipeline.
        if (PawnGroupMakerEdits != null)
        {
            def.pawnGroupMakers = PawnGroupMakerEdits.Select(e => e.ToPawnGroupMaker()).ToList();
        }

        // Give each active module a chance to apply faction-level data to the FactionDef.
        foreach (ITotalControlModule module in ModuleRegistry.Modules)
        {
            if (!module.IsActive)
                continue;
            try
            {
                module.ApplyFaction(this, def);
            }
            catch (Exception e)
            {
                ModCore.Error($"Error applying faction module '{module.ModuleName}'", e);
            }
        }

        PawnKindEdit global = GetGlobalEditor();
        if ((global?.RaidCommonalityFromPointsCurve?.PointsCount ?? 0) > 0)
            def.raidCommonalityFromPointsCurve = global.RaidCommonalityFromPointsCurve;
        if ((global?.RaidLootValueFromPointsCurve?.PointsCount ?? 0) > 0)
            def.raidLootValueFromPointsCurve = global.RaidLootValueFromPointsCurve;
        if ((global?.MaxPawnCostPerTotalPointsCurve?.PointsCount ?? 0) > 0)
            def.maxPawnCostPerTotalPointsCurve = global.MaxPawnCostPerTotalPointsCurve;

        if (TechLevel != null)
            def.techLevel = TechLevel.Value;

        // Override the faction's basicMemberKind before discovering kinds so the chosen kind
        // flows through the normal clone/edit/xenotype pipeline below (and, if it isn't otherwise
        // referenced by a spawn group, still gets picked up by GetAllPawnKinds).
        if (BasicMemberKind is { HasValue: true })
            def.basicMemberKind = BasicMemberKind.Def;

        // Refresh resolved xenotype rates from the name-based dict (edited via
        // Dialog_XenotypeEdit) so previews/regeneration never use stale entries.
        MaterializeXenotypeChances(replace: true);

        IReadOnlyList<PawnKindDef> kinds = GetAllPawnKinds(def);

        foreach (PawnKindDef fkind in kinds)
        {
            PawnKindDef kind = PawnKindEdit.NormaliseDef(fkind);
            PawnKindEdit editor = GetEditFor(kind);
            // A missing specific editor does not force xenotypes, so the faction's
            // xenotype override applies to every humanlike kind (unless the edit forces
            // its own). Such kinds must also be cloned first: writing the override into
            // a shared original would corrupt the live def.
            // Also skip when the global edit forces xenotypes: global.Apply already wrote
            // that distribution and the block below would clear and replace it.
            bool applyFactionXenotypes =
                ModsConfig.BiotechActive && (xenotypeChancesByDef?.Count ?? 0) >= 1 && editor?.ForceSpecificXenos != true && global?.ForceSpecificXenos != true;
            PawnKindDef safeKind = global != null || editor != null || (applyFactionXenotypes && kind.RaceProps.Humanlike) ? CloningUtility.Clone(kind) : kind;
            global?.Apply(safeKind, null);
            if (editor?.Apply(safeKind, global) is { } newKind && newKind != safeKind)
                safeKind = newKind;

            if (applyFactionXenotypes && safeKind.RaceProps.Humanlike)
            {
                safeKind.xenotypeSet ??= new XenotypeSet();
                safeKind.xenotypeSet.xenotypeChances ??= [];
                safeKind.xenotypeSet.xenotypeChances.Clear();
                foreach (KeyValuePair<XenotypeDef, float> rate in xenotypeChancesByDef ?? [])
                    safeKind.xenotypeSet.xenotypeChances.Add(new XenotypeChance(rate.Key, rate.Value));
            }

            // Record owned clones in replacementToOriginal independent of renaming
            // (rename defaults to off), so normalization-based scans can map clones
            // back to originals. Shared ReplaceWith targets are not owned clones.
            if (safeKind != kind && !(editor?.ReplaceWith != null && safeKind == editor.ReplaceWith))
                PawnKindEdit.RecordReplacement(kind, safeKind);

            if ((global?.RenameDef ?? false) || (editor?.RenameDef ?? false))
            {
                // Renaming mutates defName in place, so safeKind must be an owned clone.
                // A shared ReplaceWith target is cloned first (moving the active-edit
                // registrations made on the discarded clone onto the new one).
                List<PawnKindEdit> stashedEdits = PawnKindEdit.RemoveActiveEdits(safeKind);
                if (safeKind == kind || (editor?.ReplaceWith != null && safeKind == editor.ReplaceWith))
                {
                    PawnKindDef owned = CloningUtility.Clone(safeKind);
                    if (owned != null && owned != safeKind)
                        safeKind = owned;
                }

                if (safeKind != kind)
                {
                    // Detached clones (including WildMan/CreepJoiner, now type-preserving)
                    // are safe to rename and register.
                    safeKind.defName = GetNewNameForPawnKind(kind, def);
                    if (stashedEdits != null)
                        PawnKindEdit.SetActiveEdits(safeKind, stashedEdits);
                    PawnKindEdit.RecordReplacement(kind, safeKind);
                    if (updateDefDatabase)
                        DefDatabase<PawnKindDef>.Add(safeKind);
                }
                else if (stashedEdits != null)
                {
                    // Cloning failed: keep the shared instance unrenamed, restore its edits.
                    PawnKindEdit.SetActiveEdits(safeKind, stashedEdits);
                }
            }
            if (kind != safeKind)
                ReplaceKind(def, kind, safeKind);
        }

        if (!ModsConfig.BiotechActive || xenotypeChancesByDef.NullOrEmpty())
            return;
        def.xenotypeSet ??= new XenotypeSet();
        def.xenotypeSet?.xenotypeChances?.Clear();
        foreach (KeyValuePair<XenotypeDef, float> rate in xenotypeChancesByDef)
            def.xenotypeSet?.xenotypeChances?.Add(new XenotypeChance(rate.Key, rate.Value));
    }

    public static string GetNewNameForPawnKind(PawnKindDef pawnKindDef, FactionDef factionDef) => GetNewNameForPawnKind(pawnKindDef, factionDef?.defName);

    public static string GetNewNameForPawnKind(PawnKindDef pawnKindDef, string factionDefName) => $"{pawnKindDef.defName}_TCCln_{factionDefName ?? string.Empty}";

    private void ReplaceKind(FactionDef faction, PawnKindDef original, PawnKindDef replacement)
    {
        ModCore.Debug($"Replacing PawnKind '{original?.defName ?? "<null>"}' with '{replacement?.defName ?? "<null>"}' in faction {faction.defName}");
        TweakAllPawnKinds(faction, current => current == original ? replacement : current);
        factionSpecificPawnKindReplacements.SetOrAdd((faction, original), replacement);
    }

    /// <summary>
    /// Copies top-level faction fields (tech level, xenotype overrides) from
    /// <paramref name="source"/> into this edit. KindEdits and identity fields
    /// (Faction, Active, DeletedOrClosed) are left untouched.
    /// </summary>
    public void CopyFrom(FactionEdit source)
    {
        TechLevel = source.TechLevel;
        BasicMemberKind = source.BasicMemberKind?.DeepClone() ?? new DefRef<PawnKindDef>();
        ForcedPrimaryIdeoKey = source.ForcedPrimaryIdeoKey;
        ForcedPrimaryIdeoSourceKind = source.ForcedPrimaryIdeoSourceKind;
        OverrideFactionXenotypes = source.OverrideFactionXenotypes;
        xenotypeChances = source.xenotypeChances != null ? new Dictionary<string, float>(source.xenotypeChances) : [];
        xenotypeChancesByDef = source.xenotypeChancesByDef != null ? new Dictionary<XenotypeDef, float>(source.xenotypeChancesByDef) : [];
        // Group edits are not copied by the faction-level clipboard - they are
        // structural changes that should not be blindly overwritten.
    }

    public override string ToString()
    {
        return $"FactionEdit [{Faction}]";
    }
}
