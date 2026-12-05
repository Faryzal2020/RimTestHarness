using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RimWorld;
using Verse;

namespace RimTestHarness
{
    /// <summary>Def inspection: a reflective dump of a def's public fields, and a namespace-based type search.
    /// Type names are printed in a neutral form so a Combat Extended build and a standalone build of the same def can be compared.</summary>
    public static class DefCommands
    {
        const int MaxListItems = 300;
        const int DefaultDepth = 4;

        static readonly HashSet<string> SkippedFields = new HashSet<string>
        {
            "modContentPack", "fileName", "shortHash", "index", "debugRandomId", "generated",
        };

        static readonly string[] BackendNamespaces = { "CombatExtended.", "AbsolutelyMoreCannons.Standalone." };
        static readonly string[] BackendImpactFxNamespaces = { "ProjectileImpactFX.", "AbsolutelyMoreCannons.Standalone.ImpactFX." };

        public static void RegisterAll()
        {
            Commands.Register("def_dump", "Reflective dump of a def's public fields. args: defName, type (Def type name, default ThingDef; an unknown simple name is also tried in CombatExtended. and AbsolutelyMoreCannons.Standalone.), depth (4). Returns defName, defType, defClass, bases, mod, tree. Type names use neutral CE~. prefixes", a =>
            {
                var defName = a.Req("defName");
                var typeName = a.Str("type", "ThingDef");
                int depth = a.Int("depth", DefaultDepth);
                var type = ResolveDefType(typeName) ?? throw new CommandException("no Def type " + typeName);
                var db = typeof(DefDatabase<>).MakeGenericType(type);
                var def = (Verse.Def)db.GetMethod("GetNamedSilentFail", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { defName })
                    ?? throw new CommandException($"no {type.Name} {defName}");
                var bases = new List<string>();
                for (var t = def.GetType().BaseType; t != null && t != typeof(object); t = t.BaseType) bases.Add(NeutralName(t));
                var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
                visited.Add(def);
                return new Dictionary<string, object>
                {
                    ["defName"] = def.defName,
                    ["defType"] = type.Name,
                    ["defClass"] = NeutralName(def.GetType()),
                    ["bases"] = bases,
                    ["mod"] = def.modContentPack?.PackageId,
                    ["tree"] = DumpFields(def, depth, visited),
                };
            });

            Commands.Register("find_types", "Loaded types whose namespace equals prefix or starts with prefix + '.', over all assemblies, sorted. args: prefix, limit (1000). count is the total match count; types holds at most limit names", a =>
            {
                var prefix = a.Req("prefix");
                int limit = a.Int("limit", 1000);
                var found = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                    catch { continue; }
                    foreach (var t in types)
                    {
                        var ns = t.Namespace;
                        if (ns != null && (ns == prefix || ns.StartsWith(prefix + ".", StringComparison.Ordinal))) found.Add(t.FullName);
                    }
                }
                return new { count = found.Count, truncated = found.Count > limit, types = found.Take(limit).ToList() };
            });
        }

        /// <summary>A def type by name: as given, then in Verse and RimWorld, then (simple names only) in the CE and standalone namespaces.</summary>
        static Type ResolveDefType(string name)
        {
            var candidates = new List<string> { name, "Verse." + name, "RimWorld." + name };
            if (name.IndexOf('.') < 0) candidates.AddRange(BackendNamespaces.Select(ns => ns + name));
            foreach (var c in candidates)
            {
                var t = GenTypes.GetTypeInAnyAssembly(c);
                if (t != null && typeof(Verse.Def).IsAssignableFrom(t)) return t;
            }
            return null;
        }

        /// <summary>Full type name with backend namespaces replaced: CombatExtended. and AbsolutelyMoreCannons.Standalone. become CE~., the impact-effect namespaces become CE~.ImpactFX.</summary>
        public static string NeutralName(Type t)
        {
            if (t.IsGenericType && !t.IsGenericTypeDefinition)
            {
                var def = t.GetGenericTypeDefinition();
                return NeutralName(def) + "[" + string.Join(",", t.GetGenericArguments().Select(NeutralName)) + "]";
            }
            var name = t.FullName ?? t.Name;
            foreach (var p in BackendImpactFxNamespaces)
                if (name.StartsWith(p, StringComparison.Ordinal)) return "CE~.ImpactFX." + name.Substring(p.Length);
            foreach (var p in BackendNamespaces)
                if (name.StartsWith(p, StringComparison.Ordinal)) return "CE~." + name.Substring(p.Length);
            return name;
        }

        /// <summary>
        /// Any value through the def_dump formatter: objects as their public fields down to depth levels, collections as
        /// lists (300-item cap), cycle markers. Unlike inside a dump, an empty collection is [] rather than left out.
        /// </summary>
        internal static object Dump(object v, int depth)
        {
            var r = Format(v, depth, new HashSet<object>(ReferenceEqualityComparer.Instance), out var omit);
            return omit && v != null ? new List<object>() : r;
        }

        static SortedDictionary<string, object> DumpFields(object obj, int depth, HashSet<object> visited)
        {
            // Ordinal key order, so dumps of the same content compare equal whatever order the backends declare fields in.
            var result = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (var f in obj.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (SkippedFields.Contains(f.Name) || f.Name.StartsWith("cached", StringComparison.Ordinal)) continue;
                try
                {
                    var v = Format(f.GetValue(obj), depth, visited, out var omit);
                    if (!omit) result[f.Name] = v;
                }
                catch (Exception e) { result[f.Name] = "<error: " + e.Message + ">"; }
            }
            return result;
        }

        /// <summary>One value as JSON-friendly data. omit is set for null and for empty lists. remaining is how many more levels of objects/lists may be expanded.</summary>
        static object Format(object v, int remaining, HashSet<object> visited, out bool omit)
        {
            omit = false;
            if (v == null) { omit = true; return null; }
            var t = v.GetType();
            if (v is string || v is bool) return v;
            if (t.IsEnum) return v.ToString();
            if (v is float fl) return float.IsFinite(fl) ? fl : (object)fl.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (v is double db) return double.IsFinite(db) ? db : (object)db.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (t.IsPrimitive) return v is char ? v.ToString() : v;
            if (v is decimal) return v;
            if (v is Verse.Def d) return d.GetType().Name + ":" + d.defName;
            if (v is Type ty) return NeutralName(ty);
            // A ThingFilter keeps its allowed defs in a non-public set, so the public-field walk would print nothing.
            if (v is ThingFilter tf)
                return new SortedDictionary<string, object>(StringComparer.Ordinal)
                {
                    ["$class"] = "Verse.ThingFilter",
                    ["allowed"] = tf.AllowedThingDefs.Select(d => d.defName).OrderBy(n => n, StringComparer.Ordinal).ToList(),
                };

            if (v is IEnumerable en)
            {
                var all = en.Cast<object>().ToList();
                if (all.Count == 0) { omit = true; return null; }
                if (remaining <= 0) return "<depth limit>";
                if (!t.IsValueType) { if (!visited.Add(v)) return "<cycle>"; }
                try
                {
                    var items = new List<object>();
                    foreach (var item in all)
                    {
                        try
                        {
                            if (item != null && item.GetType().IsGenericType && item.GetType().GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                            {
                                var it = item.GetType();
                                items.Add(new SortedDictionary<string, object>(StringComparer.Ordinal)
                                {
                                    ["key"] = Format(it.GetProperty("Key").GetValue(item), remaining - 1, visited, out _),
                                    ["value"] = Format(it.GetProperty("Value").GetValue(item), remaining - 1, visited, out _),
                                });
                            }
                            else items.Add(Format(item, remaining - 1, visited, out _));
                        }
                        catch (Exception e) { items.Add("<error: " + e.Message + ">"); }
                    }
                    // Hash-based collections have no stable order: sort by the item's JSON text.
                    if (v is IDictionary || (t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ISet<>))))
                        items = items.OrderBy(i => System.Text.Json.JsonSerializer.Serialize(i), StringComparer.Ordinal).ToList();
                    if (items.Count > MaxListItems)
                    {
                        items = items.Take(MaxListItems).ToList();
                        items.Add("<truncated: " + all.Count + " items total>");
                    }
                    return items;
                }
                finally { if (!t.IsValueType) visited.Remove(v); }
            }

            if (remaining <= 0) return "<depth limit>";
            if (!t.IsValueType && !visited.Add(v)) return "<cycle>";
            try
            {
                var o = new SortedDictionary<string, object>(StringComparer.Ordinal) { ["$class"] = NeutralName(t) };
                foreach (var kv in DumpFields(v, remaining - 1, visited)) o[kv.Key] = kv.Value;
                return o;
            }
            finally { if (!t.IsValueType) visited.Remove(v); }
        }
    }
}
