using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RimTestHarness
{
    /// <summary>Mod-loading introspection: loaded mods and assemblies, Harmony patches, and static member lookup.</summary>
    public static class ModCommands
    {
        const BindingFlags AnyMember = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

        public static void Register()
        {
            Commands.Register("mod_info", "Loaded mods in load order. args: mod (case-insensitive packageId substring)", a =>
            {
                var filter = a.Str("mod");
                var running = LoadedModManager.RunningModsListForReading;
                var handles = LoadedModManager.ModHandles;
                var mods = new List<object>();
                for (int i = 0; i < running.Count; i++)
                {
                    var m = running[i];
                    if (filter != null && (m.PackageId == null || m.PackageId.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                    mods.Add(new
                    {
                        packageId = m.PackageId,
                        name = m.Name,
                        rootDir = m.RootDir,
                        loadOrder = i,
                        loadFolders = m.foldersToLoadDescendingOrder?.ToList() ?? new List<string>(),
                        assemblies = m.assemblies.loadedAssemblies.Select(x => new { name = x.GetName().Name, location = SafeLocation(x) }).ToList(),
                        modClasses = handles.Where(h => h.Content == m).Select(h => h.GetType().FullName).ToList(),
                    });
                }
                return new { mods };
            });

            Commands.Register("harmony_patches", "Harmony patches as owner|kind|Target::Method(params)|Patch::Method. args: owner (case-insensitive substring)", a =>
            {
                var owner = a.Str("owner");
                var result = new List<string>();
                foreach (var target in Harmony.GetAllPatchedMethods().ToList())
                {
                    var info = Harmony.GetPatchInfo(target);
                    if (info == null) continue;
                    var targetName = (target.DeclaringType?.FullName ?? "") + "::" + target.Name + "(" + string.Join(",", target.GetParameters().Select(p => p.ParameterType.Name)) + ")";
                    void Add(string kind, IEnumerable<Patch> patches)
                    {
                        foreach (var p in patches)
                        {
                            if (owner != null && (p.owner == null || p.owner.IndexOf(owner, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                            result.Add(p.owner + "|" + kind + "|" + targetName + "|" + (p.PatchMethod.DeclaringType?.FullName ?? "") + "::" + p.PatchMethod.Name);
                        }
                    }
                    Add("prefix", info.Prefixes);
                    Add("postfix", info.Postfixes);
                    Add("transpiler", info.Transpilers);
                    Add("finalizer", info.Finalizers);
                }
                result.Sort(StringComparer.Ordinal);
                return new { count = result.Count, patches = result };
            });

            Commands.Register("get_static", "Read a static member by dotted path. args: type (full name), member (static field/property, then instance members). Unknown type/member gives found=false", a =>
            {
                var typeName = a.Req("type");
                var path = a.Req("member").Split('.');
                var notFound = new { found = false, value = (string)null };
                Type type = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { type = asm.GetType(typeName, false); } catch { }
                    if (type != null) break;
                }
                if (type == null) return notFound;
                var cur = ReadMember(type, path[0], null, true, out var ok);
                if (!ok) return notFound;
                for (int i = 1; i < path.Length; i++)
                {
                    if (cur == null) return notFound;
                    cur = ReadMember(cur.GetType(), path[i], cur, false, out ok);
                    if (!ok) return notFound;
                }
                return new { found = true, value = cur?.ToString() };
            });
        }

        static string SafeLocation(Assembly a)
        {
            try { return a.Location; } catch { return null; }
        }

        static object ReadMember(Type type, string name, object instance, bool isStatic, out bool found)
        {
            var flags = AnyMember & ~(isStatic ? BindingFlags.Instance : BindingFlags.Static);
            for (var t = type; t != null; t = t.BaseType)
            {
                var f = t.GetField(name, flags | BindingFlags.DeclaredOnly);
                if (f != null) { found = true; return f.GetValue(instance); }
                var p = t.GetProperty(name, flags | BindingFlags.DeclaredOnly);
                if (p != null && p.GetIndexParameters().Length == 0 && p.CanRead) { found = true; return p.GetValue(instance); }
            }
            found = false;
            return null;
        }
    }
}
