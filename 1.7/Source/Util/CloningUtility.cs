using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using RimWorld;
using Verse;

namespace FactionLoadout.Util
{
    public static class CloningUtility
    {
        private static Dictionary<string, Func<FactionDef, FieldInfo, object>> customFac;
        private static Dictionary<string, Func<PawnKindDef, FieldInfo, object>> customKind;
        private static List<FieldInfo> toCloneFac;
        private static Dictionary<string, PawnKindDef> replacements;
        private static int cloneID;

        // Cached fields per mod-extension type, for CloneModExtension.
        private static readonly Dictionary<Type, FieldInfo[]> extensionFields = new();

        // Cached cloneable fields per pawnkind runtime type (hierarchy walk), for Clone(PawnKindDef).
        private static readonly Dictionary<Type, List<FieldInfo>> kindCloneFields = new();

        static CloningUtility()
        {
            customFac = new Dictionary<string, Func<FactionDef, FieldInfo, object>>()
            {
                { "pawnGroupMakers", CloneGroupMakers },
                { "basicMemberKind", CloneBasicMemberType },
                { "fixedLeaderKinds", CloneLeaderKinds },
                { "apparelStuffFilter", CloneThingFilter },
            };
            customKind = new Dictionary<string, Func<PawnKindDef, FieldInfo, object>>() { { "inventoryOptions", CloneInventory } };

            replacements = new Dictionary<string, PawnKindDef>();

            toCloneFac = new List<FieldInfo>();
            toCloneFac.AddRange(typeof(FactionDef).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        }

        private static object CloneThingFilter(FactionDef def, FieldInfo info)
        {
            var filter = info.GetValue(def) as ThingFilter;
            if (filter == null)
                return null;

            var f2 = new ThingFilter();
            f2.CopyAllowancesFrom(filter);
            return f2;
        }

        private static object CloneList(object def, FieldInfo info)
        {
            var current = info.GetValue(def);
            if (current == null)
                return null;

            var elementType = info.FieldType.GetGenericArguments()[0];
            var created = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType));

            foreach (var item in (IList)current)
                created.Add(CloneListElement(item, elementType));
            return created;
        }

        private static object CloneListElement(object item, Type elementType)
        {
            if (item == null)
                return null;
            if (item is IDeepCopyable<object> cloneable)
                return cloneable.DeepClone();
            if (elementType == typeof(ThingFilter))
            {
                var tf = new ThingFilter();
                tf.CopyAllowancesFrom((ThingFilter)item);
                return tf;
            }
            if (item is BackstoryCategoryFilter backstoryFilter)
                return new BackstoryFilter(backstoryFilter); // copy ctor deep-copies its lists
            if (item is DefModExtension extension)
                return CloneModExtension(extension);
            // Defs are shared singletons; other elements are shared (limited options).
            return item;
        }

        // Copies a DefModExtension field-by-field so mutating the clone's extension
        // (e.g. ForcedExtrasModExtension lists appended by PawnKindApplicator) does
        // not mutate the source def's extension. List fields get fresh lists with
        // deep-cloned elements where supported; Def/value fields are shared.
        private static object CloneModExtension(DefModExtension extension)
        {
            var type = extension.GetType();
            if (!extensionFields.TryGetValue(type, out var fields))
            {
                fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                extensionFields[type] = fields;
            }

            object created;
            try
            {
                created = Activator.CreateInstance(type);
            }
            catch
            {
                return extension; // No usable parameterless constructor - share rather than fail cloning.
            }

            foreach (var field in fields)
            {
                var value = field.GetValue(extension);
                if (value is IList genericList && field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(List<>))
                {
                    var elementType = field.FieldType.GetGenericArguments()[0];
                    var newList = (IList)Activator.CreateInstance(field.FieldType);
                    foreach (var element in genericList)
                        newList.Add(CloneListElement(element, elementType));
                    field.SetValue(created, newList);
                }
                else
                {
                    field.SetValue(created, value);
                }
            }
            return created;
        }

        private static object CloneInventory(PawnKindDef def, FieldInfo info)
        {
            var op = info.GetValue(def) as PawnInventoryOption;
            if (op == null)
                return op;

            // Just gonna do this because I can't be bothered to write another recursive inventory clone.
            return new InventoryOptionEdit(op).ConvertToVanilla();
        }

        private static object CloneLeaderKinds(FactionDef def, FieldInfo info)
        {
            var list = info.GetValue(def) as List<PawnKindDef>;
            if (list == null)
                return null;

            var created = new List<PawnKindDef>();
            foreach (var item in list)
                created.Add(MakeReplacement(item));
            return created;
        }

        private static object CloneBasicMemberType(FactionDef def, FieldInfo info)
        {
            var type = info.GetValue(def) as PawnKindDef;
            if (type == null)
                return null;

            return MakeReplacement(type);
        }

        private static PawnKindDef MakeReplacement(PawnKindDef def)
        {
            if (def == null)
                return null;

            if (replacements.TryGetValue(def.defName, out var found))
                return found;

            var created = Clone(def);
            replacements.Add(def.defName, created);
            return created;
        }

        private static object CloneGroupMakers(FactionDef def, FieldInfo info)
        {
            var list = info.GetValue(def) as List<PawnGroupMaker>;
            if (list == null)
                return null;

            List<PawnGenOption> CloneOptions(List<PawnGenOption> value)
            {
                if (value == null)
                    return null;
                var list = new List<PawnGenOption>(value.Count);
                foreach (var item in value)
                    list.Add(CloneOption(item));

                return list;
            }

            var newList = new List<PawnGroupMaker>();
            foreach (var value in list)
            {
                var created = new PawnGroupMaker();
                created.kindDef = value.kindDef;
                created.commonality = value.commonality;
                created.maxTotalPoints = value.maxTotalPoints;
                created.disallowedStrategies = value.disallowedStrategies == null ? null : new List<RaidStrategyDef>(value.disallowedStrategies);
                created.options = CloneOptions(value.options);
                created.carriers = CloneOptions(value.carriers);
                created.guards = CloneOptions(value.guards);
                created.traders = CloneOptions(value.traders);
                newList.Add(created);
            }

            return newList;
        }

        private static PawnGenOption CloneOption(PawnGenOption op)
        {
            if (op == null)
                return op;

            var created = new PawnGenOption();
            created.kind = MakeReplacement(op.kind);
            created.selectionWeight = op.selectionWeight;

            return created;
        }

        public static FactionDef Clone(FactionDef def)
        {
            if (def == null)
                return null;

            replacements.Clear();

            FactionDef created = new FactionDef();
            foreach (FieldInfo field in toCloneFac)
                field.SetValue(created, CloneField(def, field));

            created.defName += $"_CLONED_{cloneID++}";

            ModCore.Log($"Cloned {created.LabelCap}, creating {replacements.Count} kindDefs: {string.Join(", ", replacements.Keys)}");
            replacements.Clear();

            return created;
        }

        private static object CloneField(FactionDef def, FieldInfo info)
        {
            if (info == null)
                return null;

            string name = info.Name;
            return customFac.TryGetValue(name, out Func<FactionDef, FieldInfo, object> found) ? found?.Invoke(def, info) : CloneFieldValue(def, info);
        }

        private static object CloneFieldValue(FactionDef def, FieldInfo info)
        {
            var value = info.GetValue(def);
            if (value == null)
                return null;

            // Deep-clone mutable types that aren't handled by custom patches.
            // Referenced FactionDefs stay shared: recursively cloning them cycles
            // faction -> pawnkind -> faction and Clone(FactionDef) clears the
            // replacements cache, so the recursion never terminates.
            if (info.FieldType == typeof(XenotypeSet))
                return CloneXenotypeSet((XenotypeSet)value);
            if (info.FieldType.IsGenericType && info.FieldType.GetGenericTypeDefinition() == typeof(List<>))
                return CloneList(def, info);

            return value;
        }

        private static XenotypeSet CloneXenotypeSet(XenotypeSet set)
        {
            if (set == null)
                return null;

            var clone = new XenotypeSet();
            foreach (var field in set.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var value = field.GetValue(set);
                // Lists (e.g. xenotypeChances) are mutated in place by applicators,
                // so the clone needs its own list rather than the source's.
                if (value is IList list && field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(List<>))
                {
                    var newList = (IList)Activator.CreateInstance(field.FieldType);
                    foreach (var item in list)
                        newList.Add(item);
                    field.SetValue(clone, newList);
                }
                else
                {
                    field.SetValue(clone, value);
                }
            }
            return clone;
        }

        public static PawnKindDef Clone(PawnKindDef def)
        {
            if (def == null)
                return null;

            // Detached, type-preserving clone - including WildMan and
            // CreepJoinerFormKindDef kinds, which used to be returned as the shared
            // original (so previews/editor applies mutated the live def). Falls back
            // to the shared instance only when the runtime type has no usable
            // parameterless constructor.
            PawnKindDef created = CreateKindInstance(def);
            if (created == null)
                return def;

            foreach (FieldInfo field in GetKindCloneFields(def.GetType()))
                field.SetValue(created, CloneField(def, field));

            return created;
        }

        private static PawnKindDef CreateKindInstance(PawnKindDef def)
        {
            Type type = def.GetType();
            if (type == typeof(PawnKindDef))
                return new PawnKindDef();
            try
            {
                return (PawnKindDef)Activator.CreateInstance(type);
            }
            catch
            {
                return null;
            }
        }

        private static List<FieldInfo> GetKindCloneFields(Type type)
        {
            if (kindCloneFields.TryGetValue(type, out List<FieldInfo> cached))
                return cached;

            var fields = new List<FieldInfo>();
            var seen = new HashSet<string>();
            // Walk the whole hierarchy through Def: stopping at PawnKindDef would lose
            // inherited Def metadata (defName, label, ...) and null-key replacement maps.
            for (Type cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                foreach (FieldInfo field in cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (seen.Add(field.DeclaringType.FullName + ":" + field.Name))
                        fields.Add(field);
                }
            }
            kindCloneFields[type] = fields;
            return fields;
        }

        private static object CloneField(PawnKindDef def, FieldInfo info)
        {
            if (info == null)
                return null;

            string name = info.Name;
            if (customKind.TryGetValue(name, out var found))
                return found?.Invoke(def, info);

            if (info.FieldType.IsGenericType && info.FieldType.GetGenericTypeDefinition() == typeof(List<>))
            {
                return CloneList(def, info);
            }

            // Deep-clone mutable types that aren't handled by custom patches.
            // Referenced FactionDefs stay shared (see CloneFieldValue for FactionDef).
            var value = info.GetValue(def);
            if (value == null)
                return null;

            if (info.FieldType == typeof(XenotypeSet))
                return CloneXenotypeSet((XenotypeSet)value);

            return value;
        }
    }
}
