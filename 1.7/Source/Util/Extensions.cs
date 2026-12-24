using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace FactionLoadout.Util
{
    public static class Extensions
    {
        private static HashSet<PawnKindDef> tempKinds = [];

        public static Rect GetCentered(this Rect area, float width, float height) => new Rect(area.center.x - width * 0.5f, area.center.y - height * 0.5f, width, height);

        public static Rect GetCentered(this Rect area, string text)
        {
            Vector2 size = Text.CalcSize(text);
            return area.GetCentered(size.x, size.y);
        }

        public static IEnumerable<PawnKindDef> GetKindDefs(this FactionDef def)
        {
            if (def == null)
                return null;

            tempKinds.Clear();

            void Register(List<PawnGenOption> list)
            {
                if (list == null)
                    return;
                foreach (PawnGenOption item in list)
                    tempKinds.Add(item.kind);
            }

            void RegisterSimple(List<PawnKindDef> list)
            {
                if (list == null)
                    return;

                foreach (PawnKindDef item in list)
                    tempKinds.Add(item);
            }

            if (def.pawnGroupMakers != null)
            {
                foreach (PawnGroupMaker item in def.pawnGroupMakers)
                {
                    Register(item.options);
                    Register(item.traders);
                    Register(item.guards);
                    Register(item.carriers);
                }
            }

            RegisterSimple(def.fixedLeaderKinds);
            if (def.basicMemberKind != null)
                tempKinds.Add(def.basicMemberKind);

            // DefaultFactionKinds is keyed by canonical faction instances; preview clones
            // (same defName, different instance) miss. Resolve to the live DefDatabase
            // instance (TryGetOriginal returns a detached snapshot, not the cache key)
            // and map kinds through this def's replacements (preview clones included).
            FactionDef canonical = DefDatabase<FactionDef>.GetNamedSilentFail(def.defName) ?? def;
            if (DefCache.DefaultFactionKinds != null && DefCache.DefaultFactionKinds.TryGetValue(canonical, out List<PawnKindDef> defaultKinds))
            {
                foreach (PawnKindDef kind in defaultKinds)
                    tempKinds.Add(FactionEdit.GetReplacementForPawnKind(def, kind));
            }

            return tempKinds;
        }

        public static PawnKindDef RandomKindDef(this FactionDef def)
        {
            return def.GetKindDefs().RandomElement();
        }
    }
}
