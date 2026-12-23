using System.Collections.Generic;
using Verse;

namespace FactionLoadout.Modules;

/// <summary>
/// Optional module hook for dropping caches keyed by preview-only PawnKindDef clones.
/// Faction editor previews clone and register kinds on every regeneration; modules
/// holding per-kind dictionaries should evict entries added since the snapshot so
/// repeated regeneration does not retain discarded clones. Gameplay entries (present
/// in the snapshot) must be preserved.
/// </summary>
public interface IPreviewCleanupModule
{
    /// <summary>
    /// Removes module cache entries whose PawnKindDef key is not in
    /// <paramref name="snapshot"/> (taken via <see cref="PawnKindEdit.SnapshotRegistrations"/>
    /// before the preview ran).
    /// </summary>
    void CleanupPreviewData(HashSet<PawnKindDef> snapshot);
}
