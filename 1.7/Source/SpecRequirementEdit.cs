using FactionLoadout.Util;
using RimWorld;
using UnityEngine;
using Verse;

namespace FactionLoadout
{
    public class SpecRequirementEdit : IExposable, IDeepCopyable<SpecRequirementEdit>
    {
        private ThingDef thing;
        private bool thingResolveFailed;

        // Lossless storage for Thing's defName (same pattern as ForcedHediff.hediffDef):
        // when the thing's mod is missing, Thing resolves to null but the name survives
        // a save/load cycle instead of being silently dropped.
        public string ThingDefName;

        public ThingDef Thing
        {
            get
            {
                if (thing == null && !thingResolveFailed && ThingDefName != null)
                {
                    thing = DefDatabase<ThingDef>.GetNamedSilentFail(ThingDefName);
                    thingResolveFailed = thing == null;
                }
                return thing;
            }
            set
            {
                thing = value;
                thingResolveFailed = false;
                ThingDefName = value?.defName;
            }
        }

        // defName of the thing whether or not it currently resolves.
        public string ThingKey => Thing != null ? Thing.defName : ThingDefName;

        public ThingDef Material;
        public ThingStyleDef Style;
        public QualityCategory? Quality;
        public bool Biocode;
        public Color Color;
        public ApparelSelectionMode SelectionMode = ApparelSelectionMode.AlwaysTake;
        public float SelectionChance = 1f;

        public SpecRequirementEdit DeepClone()
        {
            var copy = new SpecRequirementEdit
            {
                Thing = Thing,
                Material = Material,
                Style = Style,
                Quality = Quality,
                Biocode = Biocode,
                Color = Color,
                SelectionMode = SelectionMode,
                SelectionChance = SelectionChance,
            };
            // Preserve the name when the def is unresolved (the setter above clears it).
            copy.ThingDefName = ThingDefName;
            return copy;
        }

        public void ExposeData()
        {
            if (thing != null)
                ThingDefName = thing.defName;

            // Capture the legacy <thing> text before Scribe_Defs.Look consumes it:
            // old-format files (pre-thingDefName) stored only the defName there, and
            // it is the only copy if the def's mod is missing at load time.
            string legacyThingText = null;
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                legacyThingText = Scribe.loader.curXmlParent?["thing"]?.InnerText?.Trim();

            Scribe_Values.Look(ref ThingDefName, "thingDefName", null, true);

            ThingDef loaded = thing;
            Scribe_Defs.Look(ref loaded, "thing");
            thing = loaded;
            thingResolveFailed = thing == null && ThingDefName != null;

            if (thing != null)
            {
                ThingDefName = thing.defName;
            }
            else if (ThingDefName == null && !string.IsNullOrEmpty(legacyThingText))
            {
                ThingDefName = legacyThingText;
                thingResolveFailed = true;
            }

            // Allow a later retry if the def appears after this load pass completes
            // (e.g. defs still registering when the preset was read).
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                thingResolveFailed = false;
            Scribe_Defs.Look(ref Material, "material");
            Scribe_Defs.Look(ref Style, "style");
            Scribe_Values.Look(ref Quality, "quality");
            Scribe_Values.Look(ref Biocode, "biocode");
            Scribe_Values.Look(ref Color, "color");
            Scribe_Values.Look(ref SelectionMode, "selectionMode", ApparelSelectionMode.AlwaysTake);
            Scribe_Values.Look(ref SelectionChance, "selectionChance");
        }
    }

    public enum ApparelSelectionMode
    {
        AlwaysTake,
        RandomChance,
        FromPool1,
        FromPool2,
        FromPool3,
        FromPool4,
    }
}
