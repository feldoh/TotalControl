using System;
using RimWorld;
using Verse;

namespace FactionLoadout;

/// <summary>
/// Defensive replacement for <see cref="PawnGenOption"/>. Stores the kind
/// defName as a raw string so that preset data survives mod removal without
/// data loss (the DefRef pattern).
/// </summary>
public class PawnGenOptionEdit : IExposable
{
    public string KindDefName = "";
    public float SelectionWeight = 1f;

    public PawnKindDef KindDef
    {
        get
        {
            PawnKindDef def = DefDatabase<PawnKindDef>.GetNamedSilentFail(KindDefName);
            if (def != null)
                return def;
            // Presets saved from a live post-Apply snapshot may contain deterministic
            // clone names ({original}_TCCln_{faction}) that don't exist at startup -
            // group edits resolve before Apply recreates the clones. Strip the suffix
            // back to the original kind, which Apply then re-clones and rewires.
            int cloneIdx = KindDefName?.LastIndexOf("_TCCln_", StringComparison.Ordinal) ?? -1;
            return cloneIdx > 0 ? DefDatabase<PawnKindDef>.GetNamedSilentFail(KindDefName.Substring(0, cloneIdx)) : null;
        }
    }

    public static PawnGenOptionEdit FromOption(PawnGenOption opt)
    {
        return new PawnGenOptionEdit { KindDefName = opt.kind?.defName ?? "", SelectionWeight = opt.selectionWeight };
    }

    public PawnGenOption ToPawnGenOption()
    {
        return new PawnGenOption { kind = KindDef, selectionWeight = SelectionWeight };
    }

    public void ExposeData()
    {
        Scribe_Values.Look(ref KindDefName, "kind", "");
        Scribe_Values.Look(ref SelectionWeight, "weight", 1f);
    }
}
