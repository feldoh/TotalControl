using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FactionLoadout.Modules;
using FactionLoadout.Patches;
using FactionLoadout.UISupport;
using FactionLoadout.Util;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace FactionLoadout;

[HotSwappable]
public class FactionEditUI : Window
{
    public static string BaselinerDefName = "Baseliner";

    public readonly FactionEdit Current;

    private readonly List<PawnKindEdit> bin = [];
    private FactionDef clonedFac;
    private ThingFilterUI.UIState filterState = new();
    private int framesSinceF;
    private readonly List<Pawn> pawns = [];
    private readonly HashSet<PawnKindDef> tempKinds = [];
    private bool _ThingIDPatch = false;
    private bool _previewFailed = false;
    private Vector2 overridesScrollPos;
    private float overridesContentHeight = 10000f; // measured after first frame; init large so nothing clips

    public FactionEditUI(FactionEdit fac)
    {
        Current = fac;
        draggable = true;
        resizeable = true;
        doCloseX = true;
        closeOnCancel = true;
        closeOnClickedOutside = false;
    }

    public static void OpenEditor(FactionEdit fac)
    {
        if (fac == null)
            return;

        Find.WindowStack.Add(new FactionEditUI(fac));
    }

    public override void PostOpen()
    {
        base.PostOpen();
        Rect copy = windowRect;
        copy.y = 110;
        copy.x -= copy.width * 0.5f + 15;
        copy.height = 800;
        windowRect = copy;
    }

    public override void PostClose()
    {
        base.PostClose();

        DestroyPawns();
        clonedFac = null;

        Find.WindowStack.WindowOfType<PawnKindEditUI>()?.Close();
    }

    // Null = no preview run yet; an empty set is a valid snapshot (no pre-existing edits).
    private HashSet<PawnKindDef> _previewRegistrations;

    private void DestroyPawns()
    {
        // Drop the preview's static registrations (cloned kinds + faction replacements
        // + generation caches) so repeated regenerations don't retain unused clones
        // forever. Only entries added after the snapshot are removed - gameplay
        // registrations are untouched.
        if (_previewRegistrations != null)
        {
            PawnKindEdit.RemoveRegistrationsAfter(_previewRegistrations);
            DefCache.RemoveCachesAfter(_previewRegistrations);
            foreach (var module in ModuleRegistry.Modules.OfType<IPreviewCleanupModule>())
                module.CleanupPreviewData(_previewRegistrations);
            _previewRegistrations = null;
        }
        if (clonedFac != null)
            FactionEdit.RemoveReplacementsFor(clonedFac);

        foreach (Pawn pawn in pawns)
        {
            if (pawn == null)
                continue;

            if (Find.WorldPawns?.Contains(pawn) == true)
            {
                Find.WorldPawns.RemoveAndDiscardPawnViaGC(pawn);
            }
            else if (!pawn.Discarded)
            {
                Find.WorldPawns?.PassToWorld(pawn, PawnDiscardDecideMode.Discard);
            }
        }

        pawns.Clear();
    }

    public override void DoWindowContents(Rect inRect)
    {
        framesSinceF++;

        if (Current == null || Current.DeletedOrClosed)
        {
            Close();
            return;
        }

        Listing_Standard ui = new();
        ui.Begin(inRect);

        // --- Header (always visible) ---
        Rect r = ui.GetRect(50);
        Widgets.Label(r, $"<size=34><b>Faction: <color=#cf9af5>{Current.Faction.Def?.LabelCap ?? "None".Translate()}</color></b></size>");
        if (Current.Faction.IsMissing)
        {
            ui.Label($"<color=orange>{"FactionLoadout_FactionMissingEditWarning".Translate()}</color>");
        }

        if (Current.Faction.DefName == Preset.SpecialCreepjoinerFactionDefName)
            ui.Label($"<color=yellow>{"FactionLoadout_FactionEdit_ExperimentalCreepjoiner".Translate()}</color>");
        if (Current.Faction.DefName == Preset.SpecialWildManFactionDefName)
            ui.Label($"<color=yellow>{"FactionLoadout_FactionEdit_ExperimentalWildMan".Translate()}</color>");
        if (Current.Faction.DefName == Preset.SpecialFactionlessPawnsFactionDefName)
            ui.Label($"<color=yellow>{"FactionLoadout_Special_FactionlessWarning".Translate()}</color>");

        // Disabled for now
        // DrawMaterialFilter(ui);

        if (!Current.Faction.IsMissing)
        {
            DrawFactionClipboardToolbar(ui);
        }

        // --- Scrollable overrides ---
        // Outer container fills available space (no content dependency = no feedback loop).
        // Inner rect uses previous frame's measurement and buffer so content is never clipped.
        const float minFooterHeight = 200f;
        float scrollOutH = Mathf.Max(60f, inRect.height - ui.CurHeight - minFooterHeight);
        Rect scrollOutRect = ui.GetRect(scrollOutH);
        float innerH = Mathf.Max(overridesContentHeight + 100f, scrollOutH);
        Rect scrollViewRect = new(0f, 0f, scrollOutRect.width - 16f, innerH);

        Widgets.BeginScrollView(scrollOutRect, ref overridesScrollPos, scrollViewRect);
        Listing_Standard inner = new();
        inner.Begin(scrollViewRect);

        if (
            inner.ButtonTextLabeled(
                "FactionLoadout_Faction_Techlevel".Translate(),
                Current.TechLevel?.ToStringHuman() ?? "FactionLoadout_NotOverriden_WithDefault".Translate((Current.Faction?.Def?.techLevel ?? TechLevel.Undefined).ToStringHuman())
            )
        )
        {
            IEnumerable<TechLevel?> enums = Enum.GetValues(typeof(TechLevel)).Cast<TechLevel?>().Append(null);
            FloatMenuUtility.MakeMenu(
                enums,
                e => e?.ToStringHuman() ?? "FactionLoadout_NotOverriden_WithDefault".Translate((Current.Faction?.Def?.techLevel ?? TechLevel.Undefined).ToStringHuman()),
                e =>
                    () =>
                    {
                        Current.TechLevel = e;
                    }
            );
        }

        // Skip synthetic special factions - they aren't real factions, so basicMemberKind is inert there.
        if (
            Current.Faction is { IsMissing: false }
            && Current.Faction?.Def != Preset.SpecialWildManFaction
            && Current.Faction?.Def != Preset.SpecialCreepjoinerFaction
            && Current.Faction?.Def != Preset.SpecialFactionlessPawnsFaction
        )
        {
            PawnKindDef defaultBasic = Current.Faction?.Def?.basicMemberKind;
            string basicLabel = Current.BasicMemberKind switch
            {
                { HasValue: true } => Current.BasicMemberKind.LabelCap,
                { IsMissing: true } => "FactionLoadout_DefRef_Missing"
                    .Translate(Current.BasicMemberKind.DefName, Current.BasicMemberKind.ModName ?? "FactionLoadout_DefRef_UnknownMod".Translate())
                    .ToString(),
                _ => "FactionLoadout_NotOverriden_WithDefault".Translate(defaultBasic?.LabelCap ?? "None".Translate()).ToString(),
            };
            if (inner.ButtonTextLabeled("FactionLoadout_Faction_BasicMemberKind".Translate(), basicLabel, tooltip: "FactionLoadout_Faction_BasicMemberKindTooltip".Translate()))
            {
                OpenBasicMemberKindPicker(defaultBasic);
            }
        }

        // Because this is faction level and these aren't real factions skip
        if (
            ModsConfig.IdeologyActive
            && Current.Faction is { IsMissing: false }
            && Current.Faction?.Def != Preset.SpecialWildManFaction
            && Current.Faction?.Def != Preset.SpecialCreepjoinerFaction
            && Current.Faction?.Def != Preset.SpecialFactionlessPawnsFaction
        )
        {
            inner.GapLine();
            string primaryLabel =
                ForcedIdeoRefUI.DisabledByClassicMode ? "FactionLoadout_General_IdeoClassicDisabled".Translate().ToString()
                : string.IsNullOrEmpty(Current.ForcedPrimaryIdeoKey) ? "FactionLoadout_Faction_PrimaryIdeoNotOverridden".Translate().ToString()
                : ForcedIdeoRefUI.DisplayName(Current.ForcedPrimaryIdeoSourceKind, Current.ForcedPrimaryIdeoKey);
            if (
                inner.ButtonTextLabeled("FactionLoadout_Faction_PrimaryIdeo".Translate(), primaryLabel, tooltip: "FactionLoadout_Faction_PrimaryIdeoTooltip".Translate())
                && !ForcedIdeoRefUI.DisabledByClassicMode
            )
            {
                ForcedIdeoRefUI.OpenPicker(
                    includeFactionPrimary: false,
                    (source, key) =>
                    {
                        Current.ForcedPrimaryIdeoSourceKind = source;
                        Current.ForcedPrimaryIdeoKey = key;
                    },
                    onClear: () => Current.ForcedPrimaryIdeoKey = null,
                    clearLabel: "FactionLoadout_Faction_PrimaryIdeoNotOverridden".Translate().ToString()
                );
            }
        }

        if (
            ModsConfig.BiotechActive
            && Current.Faction is { IsMissing: false }
            && Current.Faction?.Def != Preset.SpecialWildManFaction
            && Current.Faction?.Def != Preset.SpecialFactionlessPawnsFaction
        )
        {
            if (!Current.OverrideFactionXenotypes)
            {
                Current.xenotypeChances.Clear();
                Current.xenotypeChancesByDef.Clear();
            }

            inner.GapLine();
            string xenoState = Current.OverrideFactionXenotypes
                ? "FactionLoadout_Xenotype_ActiveCount".Translate(Current.xenotypeChances.Count)
                : "FactionLoadout_Xenotype_Off".Translate();
            if (inner.ButtonTextLabeled("FactionLoadout_EditXenoSpawnRates".Translate(), xenoState))
                Find.WindowStack.Add(new Dialog_XenotypeEdit(Current));
        }

        // --- Spawn Groups section ---
        if (Current.Faction is not { IsMissing: true })
        {
            inner.GapLine();

            // Summary row: "Spawn Groups: N groups [Edit Spawn Groups]"
            Rect groupsRow = inner.GetRect(28f);
            float editBtnW = 160f;
            Rect editGroupsBtn = new(groupsRow.xMax - editBtnW, groupsRow.y, editBtnW, 24f);

            Text.Anchor = TextAnchor.MiddleLeft;
            string groupsSummary;
            int groupCount;
            if (Current.PawnGroupMakerEdits != null)
            {
                groupCount = Current.PawnGroupMakerEdits.Count;
                groupsSummary = "FactionLoadout_SpawnGroups_SummaryModified".Translate(groupCount, "FactionLoadout_GroupEditor_NewTag".Translate().ToString().ToLower());
            }
            else
            {
                groupCount = Current?.Faction?.Def?.pawnGroupMakers?.Count ?? 0;
                groupsSummary = "FactionLoadout_SpawnGroups_Summary".Translate(groupCount);
            }

            Rect summaryLabelRect = new(groupsRow.x, groupsRow.y, groupsRow.width - editBtnW - 4f, groupsRow.height);
            GUI.color = Color.grey;
            Widgets.Label(summaryLabelRect, "FactionLoadout_SpawnGroups_Label".Translate() + "  " + groupsSummary);
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;

            if (Widgets.ButtonText(editGroupsBtn, "FactionLoadout_SpawnGroups_EditButton".Translate()))
                GroupEditorUI.OpenEditor(Current);

            // Orphan warning (conditional) - lists which pawnkinds are missing from groups
            HashSet<PawnKindDef> orphaned = Current?.GetOrphanedKinds() ?? [];
            if (orphaned.Count > 0)
            {
                string names = orphaned.Select(k => k.LabelCap.ToString()).OrderBy(n => n).ToCommaList();
                string warnText = "FactionLoadout_SpawnGroups_OrphanWarning".Translate(names);
                float warnH = Text.CalcHeight(warnText, inner.ColumnWidth);
                Rect warnRow = inner.GetRect(warnH);
                GUI.color = new Color(1f, 0.6f, 0.1f);
                Widgets.Label(warnRow, warnText);
                GUI.color = Color.white;
            }
        }

        // Give each active module a chance to add faction-level UI (e.g. a button row).
        foreach (ITotalControlModule module in ModuleRegistry.Modules)
        {
            if (!module.IsActive)
                continue;
            try
            {
                module.AddFactionUI(Current, inner);
            }
            catch (Exception e)
            {
                ModCore.Error($"Error drawing faction UI for module '{module.ModuleName}'", e);
            }
        }

        inner.GapLine();
        inner.Label($"<b>{"FactionLoadout_FactionEdit_LoadoutOverrides".Translate()}</b>");
        inner.Gap();

        HashSet<PawnKindDef> orphanedKinds = Current?.GetOrphanedKinds() ?? [];
        foreach (PawnKindEdit edit in Current.KindEdits)
        {
            Rect rect = inner.GetRect(30);
            string delText = "Delete".Translate();
            float delW = Mathf.Max(38, Text.CalcSize(delText).x + 10);
            GUI.color = Color.red;
            if (Widgets.ButtonText(new Rect(rect.x, rect.y, delW, 24), delText))
            {
                bin.Add(edit);
                edit.DeletedOrClosed = true;
            }

            GUI.color = Color.white;
            rect.x += delW + 4;
            string editText = "FactionLoadout_Edit".Translate().CapitalizeFirst();
            float editW = Mathf.Max(50, Text.CalcSize(editText).x + 10);
            if (Widgets.ButtonText(new Rect(rect.x, rect.y, editW, 24), editText))
                Find.WindowStack.Add(new PawnKindEditUI(edit));

            rect.x += editW + 4;
            if (Widgets.ButtonImageFitted(new Rect(rect.x, rect.y, 24, 24), TexButton.Copy))
                PawnKindClipboard.Copy(edit);
            TooltipHandler.TipRegion(new Rect(rect.x, rect.y, 24, 24), "FactionLoadout_Clipboard_CopyTooltip".Translate());

            rect.x += 28;
            if (PawnKindClipboard.HasData)
            {
                if (Widgets.ButtonImageFitted(new Rect(rect.x, rect.y, 24, 24), TexButton.Paste))
                {
                    PawnKindClipboard.PasteAll(edit);
                    // If this kind's editor is already open, its tab buffers now hold
                    // pre-paste text that would overwrite the pasted values.
                    if (Find.WindowStack.WindowOfType<PawnKindEditUI>() is { Current: { } openEdit } openUI && ReferenceEquals(openEdit, edit))
                        openUI.ResetAllTabBuffers();
                }
                TooltipHandler.TipRegion(new Rect(rect.x, rect.y, 24, 24), "FactionLoadout_Clipboard_PasteAllTooltip".Translate(PawnKindClipboard.GetDescription()));
            }
            else
            {
                GUI.color = Color.gray;
                Widgets.DrawTextureFitted(new Rect(rect.x, rect.y, 24, 24), TexButton.Paste, 1f);
                GUI.color = Color.white;
                TooltipHandler.TipRegion(new Rect(rect.x, rect.y, 24, 24), "FactionLoadout_Clipboard_Empty".Translate());
            }

            rect.x += 28;

            // Orphan warning icon
            bool isOrphaned = !edit.IsGlobal && edit.Def != null && orphanedKinds.Contains(edit.Def);
            if (isOrphaned)
            {
                GUI.color = Color.yellow;
                Widgets.Label(new Rect(rect.x, rect.y, 20f, 24f), "⚠");
                GUI.color = Color.white;
                TooltipHandler.TipRegion(new Rect(rect.x, rect.y, 20f, 24f), "FactionLoadout_SpawnGroups_OrphanKindTooltip".Translate());
                rect.x += 22f;
            }

            // Def may be null while DefName is preserved (pawnkind's mod disabled).
            string editLabel =
                edit.IsGlobal ? $"<color=cyan>{"FactionLoadout_GlobalLabel".Translate()}</color>"
                : edit.Def != null ? edit.Def.LabelCap.ToString()
                : $"<color=grey>{edit.DefName ?? "?"} ({"FactionLoadout_Missing".Translate()})</color>";
            Widgets.Label(rect, $"<b>{editLabel}</b>");
        }

        foreach (PawnKindEdit item in bin)
            Current.KindEdits.Remove(item);
        bin.Clear();

        if (!Current.Faction.IsMissing && inner.ButtonText("Add".Translate().CapitalizeFirst() + "..."))
        {
            IEnumerable<PawnKindDef> MakeKinds()
            {
                tempKinds.Clear();
                if (!Current.HasGlobalEditor())
                    tempKinds.Add(null);

                // Collect all pawnkinds from group edits (if active) or the
                // live faction def. When PawnGroupMakerEdits is null,
                // GetAllKindDefsForUI delegates to GetAllPawnKinds which already
                // includes basicMemberKind and fixedLeaderKinds.
                foreach (PawnKindDef kind in Current.GetAllKindDefsForUI())
                {
                    if (!Current.HasEditFor(kind))
                        tempKinds.Add(kind);
                }

                // fixedLeaderKinds are NOT included in the PawnGroupMaker-based path of
                // GetAllKindDefsForUI (they aren't part of any group maker entry). When
                // PawnGroupMakerEdits is null, the GetAllPawnKinds path already covers them, so
                // only add them here when group edits are active to avoid duplicates.
                // (basicMemberKind, including any override, is handled by GetAllKindDefsForUI.)
                if (Current.PawnGroupMakerEdits != null && Current.Faction.Def?.fixedLeaderKinds != null)
                {
                    foreach (PawnKindDef item in Current.Faction.Def.fixedLeaderKinds)
                    {
                        if (!Current.HasEditFor(item))
                            tempKinds.Add(item);
                    }
                }

                foreach (PawnKindDef item in tempKinds)
                    yield return item;

                if (tempKinds.Count(k => k != null) == 0)
                {
                    if (Current.Faction.Def == FactionDefOf.Ancients || Current.Faction.Def == FactionDefOf.AncientsHostile)
                    {
                        yield return PawnKindDefOf.AncientSoldier;
                        yield return PawnKindDefOf.Slave;
                    }
                }

                tempKinds.Clear();
            }

            List<PawnKindDef> kinds = MakeKinds().ToList();
            List<MenuItemBase> items = CustomFloatMenu.MakeItems(
                kinds,
                k =>
                    k != null
                        ? new MenuItemText(k, $"{k.LabelCap} ({k.defName})", tooltip: k.description)
                        : new MenuItemText(null, $"<color=cyan><b>{"FactionLoadout_GlobalLabel".Translate()}</b></color>")
            );
            CustomFloatMenu.Open(
                items,
                raw =>
                {
                    PawnKindDef k = raw.GetPayload<PawnKindDef>();
                    if (k != null)
                    {
                        // Menu kinds may be runtime _TCCln_ replacements from the live
                        // def; edits must reference the persistent original def instead.
                        Current.KindEdits.Add(new PawnKindEdit(PawnKindEdit.NormaliseDef(k)));
                    }
                    else
                    {
                        // Every kind may already have a specific edit (menu filtered them
                        // all out); fall back to an unfiltered faction kind as global base.
                        PawnKindDef kind =
                            kinds.FirstOrDefault(pawnKindDef => pawnKindDef != null) ?? Current.GetAllKindDefsForUI().FirstOrDefault() ?? Current.EffectiveBasicMemberKind;
                        kind = PawnKindEdit.NormaliseDef(kind);
                        ModCore.Log($"Using {kind} as global base.");
                        if (kind != null)
                            Current.KindEdits.Insert(0, new PawnKindEdit(kind) { IsGlobal = true });
                    }
                }
            );
        }

        overridesContentHeight = inner.CurHeight;
        inner.End();
        Widgets.EndScrollView();

        // --- Footer (always visible) ---
        ui.GapLine(26);

        if (Prefs.DevMode && clonedFac != null && ui.ButtonText("FactionLoadout_FactionEdit_DebugClonedKinds".Translate()))
            foreach (PawnKindDef kind in clonedFac.GetKindDefs())
            {
                ModCore.Log($"Kind: {kind.label} ({kind.defName})");
                ModCore.Log($" - Apparel Money: {kind.apparelMoney}");
                if (kind.apparelRequired == null)
                    continue;
                ModCore.Log(" - Apparel required:");
                foreach (ThingDef item in kind.apparelRequired)
                    ModCore.Log($"  * {item?.LabelCap ?? "<null>"}");
            }

        bool isInGame = Verse.Current.Game != null;

        if (!isInGame)
        {
            ui.Label($"<color=yellow>{"FactionLoadout_FactionEdit_PreviewError".Translate()}</color>");
        }
        else
        {
            ui.CheckboxLabeled("FactionLoadout_FactionEdit_ThingIDPatch".Translate(), ref _ThingIDPatch, "FactionLoadout_FactionEdit_ThingIDPatchTooltip".Translate());
            ui.Gap(20);
            Rect total = ui.GetRect(inRect.height - ui.CurHeight - 32);
            int count = pawns.Count;

            if (count != 0)
            {
                const float labelH = 26f;
                float maxIconH = Mathf.Max(total.height - labelH - 10f, 50f);
                float w = Mathf.Min(total.width / count, maxIconH);
                for (int i = 0; i < count; i++)
                {
                    Rect pawnArea = new(total.x + i * w, total.y, w, w);
                    Pawn pawn = pawns[i];

                    if (pawn != null)
                        Widgets.ThingIcon(pawnArea, pawn);
                    else
                        Widgets.DrawTextureFitted(pawnArea, Widgets.CheckboxOffTex, 1f);

                    Widgets.DrawHighlightIfMouseover(pawnArea);
                    TooltipHandler.TipRegion(pawnArea, pawn?.KindLabel?.CapitalizeFirst() ?? "<ERROR INVALID PAWN>");
                    if (Mouse.IsOver(pawnArea) && pawn != null)
                    {
                        Pawn p = pawns[i];
                        Rect window = windowRect;
                        window.y += 510;
                        window.x -= 465 - 40;
                        window.height = 550;
                        window.width = 410;
                        Find.WindowStack.ImmediateWindow(
                            90812358,
                            window,
                            WindowLayer.Super,
                            () =>
                            {
                                var list =
                                    typeof(Selector).GetField("selected", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(Find.Selector) as List<object>
                                    ?? new List<object>();
                                // This is the player's live selection list: save it and
                                // restore in finally so hovering/selecting nothing leaks
                                // the preview pawn into (or wipes) the real selection.
                                var savedSelection = new List<object>(list);
                                try
                                {
                                    list.Clear();
                                    list.Add(p);
                                    typeof(ITab_Pawn_Gear).GetMethod("FillTab", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(new ITab_Pawn_Gear(), []);
                                }
                                finally
                                {
                                    list.Clear();
                                    list.AddRange(savedSelection);
                                }
                            }
                        );
                    }

                    pawnArea.height = 200;
                    pawnArea.y += w + 10;
                    if (pawnArea.width >= 50)
                        Widgets.Label(pawnArea, pawns[i]?.KindLabel.CapitalizeFirst() ?? "<ERROR INVALID PAWN>");
                }
            }
        }

        // Previews clone the faction def; with a missing faction ("Edit Anyway") there
        // is nothing to clone, so keep the whole preview block disabled.
        bool previewEnabled = isInGame && Current.Faction.Def != null;
        GUI.enabled = previewEnabled;
        bool f = Input.GetKeyDown(KeyCode.F);
        if ((ui.ButtonText("FactionLoadout_FactionEdit_RegeneratePreviews".Translate()) || (pawns.Count == 0 && !_previewFailed) || (f && framesSinceF > 20)) && previewEnabled)
        {
            if (f)
                framesSinceF = 0;
            _previewFailed = false;

            // Clean up the previous preview (pawns and its static registrations) BEFORE
            // this one registers new clones, so the snapshot below only covers the new run.
            DestroyPawns();
            _previewRegistrations = PawnKindEdit.SnapshotRegistrations();

            FactionDef toClone = FactionEdit.TryGetOriginal(Current.Faction.DefName) ?? Current.Faction.Def;
            clonedFac = CloningUtility.Clone(toClone);
            clonedFac.defName = Current.Faction.Def.defName;
            clonedFac.humanlikeFaction = Current.Faction.Def.humanlikeFaction;
            clonedFac.fixedName = $"TEMP FACTION CLONE ({clonedFac.defName})";

            Current.Apply(clonedFac, false);

            Faction faction = new()
            {
                def = clonedFac,
                loadID = -1,
                colorFromSpectrum = Rand.Range(0f, 1f),
                hidden = true,
                ideos = Find.FactionManager?.FirstFactionOfDef(Current.Faction.Def)?.ideos,
                Name = clonedFac.fixedName,
                relations = Find
                    .FactionManager.AllFactionsVisible.Select(otherFaction => new FactionRelation
                    {
                        other = otherFaction,
                        baseGoodwill = 0,
                        kind = FactionRelationKind.Neutral,
                    })
                    .ToList(),
                temporary = true,
                deactivated = true,
            };

            ThingIDPatch.Active = _ThingIDPatch;
            IdeoUtilityPatch.Active = true;
            FactionUtilityPawnGenPatch.Active = true;

            foreach (PawnKindDef item in FactionEdit.GetAllPawnKinds(clonedFac))
                try
                {
                    Pawn pawn = PawnGenerator.GeneratePawn(
                        new PawnGenerationRequest(item, faction)
                        {
                            ForceGenerateNewPawn = true,
                            AllowDowned = false,
                            AllowDead = false,
                            CanGeneratePawnRelations = false,
                            RelationWithExtraPawnChanceFactor = 0,
                            ColonistRelationChanceFactor = 0,
                            ForceNoIdeo = true,
                            ForbidAnyTitle = true,
                        }
                    );
                    pawns.Add(pawn);
                }
                catch (Exception e)
                {
                    ModCore.Error($"Failed to generate pawn of type '{item.LabelCap}':", e);
                    pawns.Add(null);
                }

            Find.FactionManager.Remove(faction);

            ThingIDPatch.Active = false;
            FactionLeaderPatch.Active = false;
            FactionUtilityPawnGenPatch.Active = false;
            IdeoUtilityPatch.Active = false;

            // No eligible kinds (or every generation failed) would otherwise retrigger this
            // whole block on every subsequent GUI event, since the auto condition checks
            // pawns.Count == 0 && !_previewFailed. Require an explicit regenerate instead.
            _previewFailed = pawns.Count == 0;
        }

        GUI.enabled = true;
        ui.End();
    }

    private void OpenBasicMemberKindPicker(PawnKindDef defaultBasic)
    {
        // basicMemberKind is a humanlike "representative member"; offer humanlike kinds only,
        // with a leading "not overridden" entry (null payload) to clear the override.
        List<PawnKindDef> kinds = DefDatabase<PawnKindDef>.AllDefsListForReading.Where(k => k.RaceProps is { Humanlike: true }).OrderBy(k => k.LabelCap.ToString()).ToList();
        kinds.Insert(0, null);

        List<MenuItemBase> items = CustomFloatMenu.MakeItems(
            kinds,
            k =>
                k != null
                    ? new MenuItemText(k, $"{k.LabelCap} ({k.defName})", tooltip: k.description)
                    : new MenuItemText(null, $"<color=grey>{"FactionLoadout_NotOverriden_WithDefault".Translate(defaultBasic?.LabelCap ?? "None".Translate())}</color>")
        );
        CustomFloatMenu.Open(
            items,
            raw =>
            {
                // Normalize: the list may contain runtime _TCCln_ clones whose names
                // don't exist when presets load at the next startup.
                PawnKindDef k = PawnKindEdit.NormaliseDef(raw.GetPayload<PawnKindDef>());
                Current.BasicMemberKind = k != null ? new DefRef<PawnKindDef>(k) : new DefRef<PawnKindDef>();
            }
        );
    }

    private void DrawFactionClipboardToolbar(Listing_Standard ui)
    {
        Rect toolbar = ui.GetRect(28f);
        float x = toolbar.x;
        float y = toolbar.y;
        const float btnSize = 24f;
        const float gap = 4f;

        if (Widgets.ButtonImageFitted(new Rect(x, y, btnSize, btnSize), TexButton.Copy))
            FactionEditClipboard.Copy(Current);
        TooltipHandler.TipRegion(new Rect(x, y, btnSize, btnSize), "FactionLoadout_FactionClipboard_CopyTooltip".Translate());

        x += btnSize + gap;
        if (FactionEditClipboard.HasData)
        {
            if (Widgets.ButtonImageFitted(new Rect(x, y, btnSize, btnSize), TexButton.Paste))
                FactionEditClipboard.PasteAll(Current);
            TooltipHandler.TipRegion(new Rect(x, y, btnSize, btnSize), "FactionLoadout_FactionClipboard_PasteTooltip".Translate(FactionEditClipboard.GetDescription()));
        }
        else
        {
            GUI.color = Color.gray;
            Widgets.DrawTextureFitted(new Rect(x, y, btnSize, btnSize), TexButton.Paste, 1f);
            GUI.color = Color.white;
            TooltipHandler.TipRegion(new Rect(x, y, btnSize, btnSize), "FactionLoadout_Clipboard_Empty".Translate());
        }
    }

    private void DrawMaterialFilter(Listing_Standard ui)
    {
        Rect matRect = ui.GetRect(28);
        matRect.width = 300;
        if (
            Widgets.ButtonText(
                matRect,
                $"{"FactionLoadout_FactionEdit_CustomMaterials".Translate()}{(Current.ApparelStuffFilter == null ? $"<color=#ff4d4d>{"No".Translate()}</color>" : $"<color=#81f542>{"Yes".Translate()}</color>")}"
            )
        )
        {
            filterState = new ThingFilterUI.UIState();

            if (Current.ApparelStuffFilter != null)
            {
                Current.ApparelStuffFilter = null;
            }
            else
            {
                Current.ApparelStuffFilter = new ThingFilter();
                if (Current.Faction.Def.apparelStuffFilter != null)
                    Current.ApparelStuffFilter.CopyAllowancesFrom(Current.Faction.Def.apparelStuffFilter);
            }
        }

        if (Current.ApparelStuffFilter == null)
            return;
        Rect filter = ui.GetRect(240);
        ThingFilterUI.DoThingFilterConfigWindow(
            filter,
            filterState,
            Current.ApparelStuffFilter,
            forceHideHitPointsConfig: true,
            forceHiddenFilters:
            [
                SpecialThingFilterDefOf.AllowDeadmansApparel,
                SpecialThingFilterDefOf.AllowNonDeadmansApparel,
                SpecialThingFilterDefOf.AllowFresh,
                DefDatabase<SpecialThingFilterDef>.GetNamed("AllowRotten"),
            ]
        );
    }
}
