using System.Collections.Generic;
using System.Linq;
using FactionLoadout.Util;
using RimWorld;
using Verse;

namespace FactionLoadout
{
    [HotSwappable]
    public class InventoryOptionEdit() : IExposable, IDeepCopyable<InventoryOptionEdit>
    {
        public static int GetSize(InventoryOptionEdit option)
        {
            return option?.GetSize() ?? 0;
        }

        public static int GetSize(PawnInventoryOption option)
        {
            if (option == null)
                return 0;

            int count = option.thingDef != null ? 1 : 0;
            if (option.subOptionsTakeAll != null)
            {
                count += option.subOptionsTakeAll.Sum(GetSize);
            }
            if (option.subOptionsChooseOne != null)
            {
                count += option.subOptionsChooseOne.Sum(GetSize);
            }
            return count;
        }

        private ThingDef thing = ThingDefOf.WoodLog;
        private bool thingResolveFailed;

        // Lossless storage for Thing's defName - see SpecRequirementEdit.ThingDefName.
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

        public IntRange CountRange = IntRange.One;
        public float ChoiceChance = 1f;
        public float SkipChance;

        public string BufferA,
            BufferB;

        public List<InventoryOptionEdit> SubOptionsTakeAll;
        public List<InventoryOptionEdit> SubOptionsChooseOne;

        public InventoryOptionEdit DeepClone()
        {
            var copy = new InventoryOptionEdit
            {
                Thing = Thing,
                CountRange = CountRange,
                ChoiceChance = ChoiceChance,
                SkipChance = SkipChance,
                SubOptionsTakeAll = SubOptionsTakeAll?.Select(o => o.DeepClone()).ToList(),
                SubOptionsChooseOne = SubOptionsChooseOne?.Select(o => o.DeepClone()).ToList(),
            };
            // Preserve the name when the def is unresolved (the setter above clears it).
            copy.ThingDefName = ThingDefName;
            return copy;
        }

        public InventoryOptionEdit(PawnInventoryOption option)
            : this()
        {
            if (option == null)
                return;

            Thing = option.thingDef;
            CountRange = option.countRange;
            ChoiceChance = option.choiceChance;
            SkipChance = option.skipChance;

            SubOptionsTakeAll = option.subOptionsTakeAll is { Count: > 0 } optsTakeAll ? optsTakeAll.Select(x => new InventoryOptionEdit(x)).ToList() : null;
            SubOptionsChooseOne = option.subOptionsChooseOne is { Count: > 0 } optsChooseOne ? optsChooseOne.Select(x => new InventoryOptionEdit(x)).ToList() : null;
        }

        public PawnInventoryOption ConvertToVanilla() =>
            new()
            {
                thingDef = Thing,
                choiceChance = ChoiceChance,
                skipChance = SkipChance,
                countRange = CountRange,
                subOptionsTakeAll = SubOptionsTakeAll is { Count: > 0 } ? SubOptionsTakeAll.Select(o => o.ConvertToVanilla()).ToList() : null,
                subOptionsChooseOne = SubOptionsChooseOne is { Count: > 0 } ? SubOptionsChooseOne.Select(o => o.ConvertToVanilla()).ToList() : null,
            };

        public int GetSize()
        {
            int size = Thing != null ? 1 : 0;
            if (SubOptionsChooseOne != null)
            {
                size += SubOptionsChooseOne.Sum(item => item.GetSize());
            }
            if (SubOptionsTakeAll != null)
            {
                size += SubOptionsTakeAll.Sum(item => item.GetSize());
            }
            return size;
        }

        public void ExposeData()
        {
            if (thing != null)
                ThingDefName = thing.defName;

            // Capture the legacy <thing> text before Scribe_Defs.Look consumes it
            // (see SpecRequirementEdit.ExposeData).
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

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                thingResolveFailed = false;
            Scribe_Values.Look(ref CountRange, "count");
            Scribe_Values.Look(ref ChoiceChance, "choiceChance");
            Scribe_Values.Look(ref SkipChance, "skipChance");

            Scribe_Collections.Look(ref SubOptionsTakeAll, "takeAll", LookMode.Deep);
            Scribe_Collections.Look(ref SubOptionsChooseOne, "takeOne", LookMode.Deep);
        }
    }
}
