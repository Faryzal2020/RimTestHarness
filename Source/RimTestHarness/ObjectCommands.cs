using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarmonyLib;
using Verse;

namespace RimTestHarness
{
    /// <summary>
    /// Generic reading and writing of game objects by reflection: read_object and set_member walk a dotted member path
    /// from a thing, a comp, a map component or a type's statics; things_near lists what the map's thing grid holds
    /// around a cell (motes, filth and projectiles included).
    /// </summary>
    public static class ObjectCommands
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        const int DefaultDepth = 2;

        /// <summary>A point on a path: the value reached, or a type's statics (Value null, Static true).</summary>
        struct Cursor
        {
            public object Value;
            public Type StaticType;
            public bool Static => StaticType != null;
            public Type Type => StaticType ?? Value?.GetType();
        }

        /// <summary>One path segment: Name, Name() or Name[i][j], or [i] alone.</summary>
        sealed class Segment
        {
            public string Text, Name;
            public bool Call;
            public List<int> Indexes = new List<int>();
        }

        static readonly Regex SegmentRx = new Regex(@"^(?<name>[A-Za-z_<][\w<>`]*)?(?<call>\(\))?(?<idx>(\[\d+\])*)$", RegexOptions.Compiled);

        public static void RegisterAll()
        {
            Commands.Register("read_object", "Read any object by reflection. args: root (thing:<id> | comp:<id>:<CompTypeName> | mapComponent:<TypeName> | static:<Full.TypeName>), path (dotted members of any visibility; [i] indexes; a segment Name() calls a zero-argument method), depth (2), mapId. Or call (Full.Type.Method, a static method of one argument) with arg (a root, e.g. thing:<id>), then path on its result. Returns type and value (def_dump formatter: 300-item cap, cycle markers). A path segment that does not resolve gives ok:false naming it", a =>
            {
                int depth = a.Int("depth", DefaultDepth);
                Cursor cur;
                if (a.Has("call")) cur = new Cursor { Value = CallStatic(a.Req("call"), ResolveRoot(a.Req("arg"), a)) };
                else cur = ResolveRoot(a.Req("root"), a);
                foreach (var seg in ParsePath(a.Str("path")))
                    cur = Step(cur, seg);
                if (cur.Static) throw new CommandException("a static: root needs a path (a static member)");
                return new
                {
                    root = a.Str("root"),
                    call = a.Str("call"),
                    path = a.Str("path"),
                    type = cur.Value == null ? null : DefCommands.NeutralName(cur.Value.GetType()),
                    value = DefCommands.Dump(cur.Value, depth),
                };
            });

            Commands.Register("set_member", "Set a field or property by reflection. args: root (as read_object), path (dotted; the last segment is the member set), value (required: bool, number, string, enum name, def name, thing:<id> or a thing id, a LocalTargetInfo as thing:<id> or invalid, or an explicit null), mapId. Returns old and new (read back)", a =>
            {
                // A missing key and an explicit JSON null both read as null from the JsonObject: tell them apart.
                if (!a.O.ContainsKey("value")) throw new CommandException("value is required (pass null explicitly to set null)");
                var segs = ParsePath(a.Req("path"));
                if (segs.Count == 0) throw new CommandException("path is empty");
                var last = segs[segs.Count - 1];
                if (last.Call || last.Indexes.Count > 0 || last.Name == null) throw new CommandException($"the last path segment '{last.Text}' must be a member name");
                var cur = ResolveRoot(a.Req("root"), a);
                for (int i = 0; i < segs.Count - 1; i++) cur = Step(cur, segs[i]);
                if (!cur.Static && cur.Value == null) throw new CommandException($"path segment '{last.Text}': the value before it is null");
                if (!cur.Static && cur.Value.GetType().IsValueType)
                    throw new CommandException($"path segment '{last.Text}': its owner is a struct ({cur.Value.GetType().Name}), a copy; set the whole struct instead");
                var member = FindMember(cur.Type, last.Name, cur.Static)
                    ?? throw new CommandException($"path segment '{last.Text}' does not resolve on {cur.Type.FullName}");
                var target = cur.Static ? null : cur.Value;
                Type memberType;
                object old;
                if (member is FieldInfo f) { memberType = f.FieldType; old = f.GetValue(target); }
                else
                {
                    var p = (PropertyInfo)member;
                    if (p.GetSetMethod(true) == null) throw new CommandException($"property '{last.Name}' has no setter");
                    memberType = p.PropertyType;
                    old = p.CanRead ? Invoke(p.GetGetMethod(true), target, new object[0]) : null;
                }
                var value = Convert(a.O["value"], memberType, a);
                object now;
                if (member is FieldInfo ff) { ff.SetValue(target, value); now = ff.GetValue(target); }
                else
                {
                    // Through Invoke, so a throwing setter or getter names its own exception (as read_object's getter path does).
                    var pp = (PropertyInfo)member;
                    Invoke(pp.GetSetMethod(true), target, new[] { value });
                    now = pp.CanRead ? Invoke(pp.GetGetMethod(true), target, new object[0]) : value;
                }
                return new Dictionary<string, object>
                {
                    ["root"] = a.Str("root"),
                    ["path"] = a.Str("path"),
                    ["type"] = DefCommands.NeutralName(memberType),
                    ["old"] = DefCommands.Dump(old, 1),
                    ["new"] = DefCommands.Dump(now, 1),
                };
            });

            Commands.Register("things_near", "Things in the map's thing grid within radius of a cell (motes, filth, projectiles included), nearest first. args: x, z, radius (1, max 55), def (defName), category (ThingCategory name), class (type name substring), mapId. Rows: id, def, class, category, cell, and exactPosition for motes", a =>
            {
                var map = Commands.MapArg(a);
                var center = Commands.CellArg(a, map);
                float radius = Math.Min(a.Float("radius", 1f), 55f);
                var def = a.Str("def");
                var cls = a.Str("class");
                ThingCategory? category = null;
                if (a.Has("category"))
                {
                    if (!Enum.TryParse<ThingCategory>(a.Str("category"), true, out var c))
                        throw new CommandException($"unknown ThingCategory '{a.Str("category")}'. Valid: {string.Join(", ", Enum.GetNames(typeof(ThingCategory)))}");
                    category = c;
                }
                var seen = new HashSet<int>();
                var rows = new List<object>();
                foreach (var cell in GenRadial.RadialCellsAround(center, radius, true))
                {
                    if (!cell.InBounds(map)) continue;
                    foreach (var t in map.thingGrid.ThingsListAtFast(cell))
                    {
                        if (!seen.Add(t.thingIDNumber)) continue;
                        if (def != null && t.def?.defName != def) continue;
                        if (category.HasValue && t.def?.category != category.Value) continue;
                        if (cls != null && t.GetType().FullName.IndexOf(cls, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var row = new Dictionary<string, object>
                        {
                            ["id"] = t.thingIDNumber,
                            ["def"] = t.def?.defName,
                            ["class"] = t.GetType().FullName,
                            ["category"] = t.def?.category.ToString(),
                            ["cell"] = Commands.Cell(t.Position),
                        };
                        if (t is Mote m) row["exactPosition"] = new { x = m.exactPosition.x, y = m.exactPosition.y, z = m.exactPosition.z };
                        rows.Add(row);
                    }
                }
                return new { count = rows.Count, things = rows };
            });
        }

        /// <summary>
        /// read_object's walk (a root as read_object takes it, then a dotted path) as a reader for tick_sample: the path is
        /// parsed now (a bad segment throws here), the root is resolved and the path walked on every call, so one reader
        /// can be called after every tick. Returns the raw value; format it with DefCommands.Dump as read_object does.
        /// </summary>
        internal static Func<object> PathReader(string root, string path, Args a)
        {
            var segs = ParsePath(path);
            return () =>
            {
                var cur = ResolveRoot(root, a);
                foreach (var seg in segs) cur = Step(cur, seg);
                if (cur.Static) throw new CommandException("a static: root needs a path (a static member)");
                return cur.Value;
            };
        }

        // ------------------------------------------------------------------ roots

        static Cursor ResolveRoot(string root, Args a)
        {
            var parts = root.Split(':');
            switch (parts[0])
            {
                case "thing" when parts.Length == 2:
                    return new Cursor { Value = ThingById(parts[1]) };
                case "comp" when parts.Length == 3:
                {
                    var t = ThingById(parts[1]) as ThingWithComps ?? throw new CommandException($"thing {parts[1]} has no comps");
                    // A turret's gun is not spawned and has no id of its own, so its comps are searched as well.
                    var gun = t is RimWorld.Building_Turret ? Commands.TurretGun(t) as ThingWithComps : null;
                    var all = (t.AllComps ?? new List<ThingComp>()).Concat(gun?.AllComps ?? new List<ThingComp>()).ToList();
                    var comp = all.FirstOrDefault(c => IsOrDerives(c.GetType(), parts[2]))
                        ?? throw new CommandException($"thing {parts[1]} has no comp {parts[2]}. Comps: {string.Join(", ", all.Select(c => c.GetType().Name))}");
                    return new Cursor { Value = comp };
                }
                case "mapComponent" when parts.Length == 2:
                {
                    var map = Commands.MapArg(a);
                    var mc = map.components.FirstOrDefault(c => IsOrDerives(c.GetType(), parts[1]))
                        ?? throw new CommandException($"map {map.uniqueID} has no map component {parts[1]}");
                    return new Cursor { Value = mc };
                }
                case "static" when parts.Length == 2:
                    return new Cursor { StaticType = TypeByName(parts[1]) };
            }
            throw new CommandException($"bad root '{root}': use thing:<id>, comp:<id>:<CompTypeName>, mapComponent:<TypeName> or static:<Full.TypeName>");
        }

        static bool IsOrDerives(Type type, string name)
        {
            for (var t = type; t != null; t = t.BaseType)
                if (t.Name == name || t.FullName == name) return true;
            return false;
        }

        static Type TypeByName(string name)
            => GenTypes.GetTypeInAnyAssembly(name) ?? AccessTools.TypeByName(name) ?? throw new CommandException($"no type {name}");

        static Thing ThingById(string s)
        {
            if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) throw new CommandException($"bad thing id '{s}'");
            return FindAnyThing(id) ?? throw new CommandException($"no spawned thing with id {id}");
        }

        /// <summary>A spawned thing by id: from the listers first, then from the thing grids (motes are not listed).</summary>
        static Thing FindAnyThing(int id)
        {
            var t = Commands.FindThing(id);
            if (t != null || Find.Maps == null) return t;
            foreach (var map in Find.Maps)
            {
                int n = map.cellIndices.NumGridCells;
                for (int i = 0; i < n; i++)
                    foreach (var x in map.thingGrid.ThingsListAtFast(i))
                        if (x.thingIDNumber == id) return x;
            }
            return null;
        }

        // ------------------------------------------------------------------ paths

        static List<Segment> ParsePath(string path)
        {
            var segs = new List<Segment>();
            if (string.IsNullOrEmpty(path)) return segs;
            foreach (var text in path.Split('.'))
            {
                var m = SegmentRx.Match(text);
                if (text.Length == 0 || !m.Success) throw new CommandException($"bad path segment '{text}'");
                var seg = new Segment { Text = text, Name = m.Groups["name"].Success ? m.Groups["name"].Value : null, Call = m.Groups["call"].Success };
                if (seg.Call && seg.Name == null) throw new CommandException($"bad path segment '{text}'");
                foreach (Match ix in Regex.Matches(m.Groups["idx"].Value, @"\[(\d+)\]")) seg.Indexes.Add(int.Parse(ix.Groups[1].Value, CultureInfo.InvariantCulture));
                segs.Add(seg);
            }
            return segs;
        }

        static Cursor Step(Cursor cur, Segment seg)
        {
            if (seg.Name != null)
            {
                if (!cur.Static && cur.Value == null) throw new CommandException($"path segment '{seg.Text}': the value before it is null");
                var target = cur.Static ? null : cur.Value;
                object v;
                if (seg.Call)
                {
                    var mi = FindMethod(cur.Type, seg.Name, cur.Static)
                        ?? throw new CommandException($"path segment '{seg.Text}' does not resolve on {cur.Type.FullName} (no zero-argument {(cur.Static ? "static" : "instance")} method {seg.Name})");
                    v = Invoke(mi, target, new object[0]);
                }
                else
                {
                    var member = FindMember(cur.Type, seg.Name, cur.Static)
                        ?? throw new CommandException($"path segment '{seg.Text}' does not resolve on {cur.Type.FullName}");
                    if (member is FieldInfo f) v = f.GetValue(target);
                    else
                    {
                        var p = (PropertyInfo)member;
                        if (!p.CanRead) throw new CommandException($"path segment '{seg.Text}': property {seg.Name} has no getter");
                        v = Invoke(p.GetGetMethod(true), target, new object[0]);
                    }
                }
                cur = new Cursor { Value = v };
            }
            else if (cur.Static) throw new CommandException($"path segment '{seg.Text}': a type's statics cannot be indexed");
            foreach (int i in seg.Indexes)
            {
                if (cur.Value == null) throw new CommandException($"path segment '{seg.Text}': the value indexed is null");
                if (cur.Value is IList list)
                {
                    if (i >= list.Count) throw new CommandException($"path segment '{seg.Text}': index {i} is out of range (count {list.Count})");
                    cur = new Cursor { Value = list[i] };
                }
                else if (cur.Value is IEnumerable en && !(cur.Value is string))
                {
                    var items = en.Cast<object>().Skip(i).Take(1).ToList();
                    if (items.Count == 0) throw new CommandException($"path segment '{seg.Text}': index {i} is out of range");
                    cur = new Cursor { Value = items[0] };
                }
                else throw new CommandException($"path segment '{seg.Text}': {cur.Value.GetType().Name} cannot be indexed");
            }
            return cur;
        }

        /// <summary>A field or non-indexed property of any visibility, declared on the type or a base type.</summary>
        static MemberInfo FindMember(Type type, string name, bool isStatic)
        {
            var flags = Any | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
            for (var t = type; t != null; t = t.BaseType)
            {
                var f = t.GetField(name, flags);
                if (f != null) return f;
                var p = t.GetProperty(name, flags);
                if (p != null && p.GetIndexParameters().Length == 0) return p;
            }
            return null;
        }

        static MethodInfo FindMethod(Type type, string name, bool isStatic)
        {
            var flags = Any | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
            for (var t = type; t != null; t = t.BaseType)
            {
                var m = t.GetMethods(flags).FirstOrDefault(x => x.Name == name && x.GetParameters().Length == 0 && !x.ContainsGenericParameters);
                if (m != null) return m;
            }
            return null;
        }

        /// <summary>Invokes and unwraps the method's own exception, so the error names it rather than TargetInvocationException.</summary>
        static object Invoke(MethodInfo mi, object target, object[] args)
        {
            try { return mi.Invoke(target, args); }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                throw new CommandException($"{mi.DeclaringType?.Name}.{mi.Name} threw {e.InnerException.GetType().Name}: {e.InnerException.Message}");
            }
        }

        static object CallStatic(string call, Cursor arg)
        {
            int dot = call.LastIndexOf('.');
            if (dot <= 0) throw new CommandException($"call must be Full.Type.Method: '{call}'");
            var type = TypeByName(call.Substring(0, dot));
            var name = call.Substring(dot + 1);
            if (arg.Static) throw new CommandException("arg must be a thing, comp or map component, not a static: root");
            var candidates = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Where(m => m.Name == name && m.GetParameters().Length == 1 && !m.ContainsGenericParameters).ToList();
            if (candidates.Count == 0) throw new CommandException($"{type.FullName} has no static method {name} of one argument");
            var mi = candidates.FirstOrDefault(m => arg.Value == null ? !m.GetParameters()[0].ParameterType.IsValueType : m.GetParameters()[0].ParameterType.IsInstanceOfType(arg.Value))
                ?? throw new CommandException($"{type.FullName}.{name} takes {string.Join(" or ", candidates.Select(m => m.GetParameters()[0].ParameterType.Name))}, not {arg.Value?.GetType().Name ?? "null"}");
            return Invoke(mi, null, new[] { arg.Value });
        }

        // ------------------------------------------------------------------ values

        // T when a List<T> can be assigned to a member of this type (List<T> itself, or an interface it implements such
        // as IList<T>), else null.
        static Type ListElementType(Type type)
        {
            Type element = type.IsGenericType ? type.GetGenericArguments().FirstOrDefault() : null;
            if (element == null || type.GetGenericArguments().Length != 1) return null;
            return type.IsAssignableFrom(typeof(List<>).MakeGenericType(element)) ? element : null;
        }

        /// <summary>A JSON value as the member's type: bool, number, string, enum name, def name, thing (thing:&lt;id&gt; or id), a
        /// LocalTargetInfo on a thing (the same forms) or "invalid", null; a JSON array as a new List&lt;T&gt; of such values.</summary>
        static object Convert(JsonNode node, Type type, Args a)
        {
            var under = Nullable.GetUnderlyingType(type);
            if (node == null)
            {
                if (type.IsValueType && under == null) throw new CommandException($"null cannot be assigned to {type.Name}");
                return null;
            }
            if (under != null) type = under;
            if (node is JsonArray array)
            {
                // A JSON array sets a new List<T> (each element converted as a value of T) on a member a List<T> fits.
                Type element = ListElementType(type) ?? throw new CommandException($"a JSON array cannot be assigned to {type.Name} (only to a List<T> member)");
                var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element));
                foreach (JsonNode item in array) list.Add(Convert(item, element, a));
                return list;
            }
            if (node is JsonObject obj && obj["from"] is JsonObject from)
            {
                // {from: {root, path}}: the object read there (as read_object reads it), the same reference.
                var cur = ResolveRoot(from["root"]?.GetValue<string>() ?? throw new CommandException("from needs a root"), a);
                foreach (var seg in ParsePath(from["path"]?.GetValue<string>() ?? "")) cur = Step(cur, seg);
                if (cur.Static) throw new CommandException("from: a static: root needs a path (a static member)");
                object v = cur.Value;
                if (v == null)
                {
                    if (type.IsValueType && under == null) throw new CommandException($"from: null cannot be assigned to {type.Name}");
                    return null;
                }
                if (!type.IsInstanceOfType(v)) throw new CommandException($"from: a {v.GetType().Name} cannot be assigned to {type.Name}");
                return v;
            }
            var jv = node as JsonValue ?? throw new CommandException($"value must be a JSON scalar, an array or {{from: {{root, path}}}} for {type.Name}");
            string s = jv.TryGetValue<string>(out var str) ? str : null;
            try
            {
                if (type == typeof(string)) return s ?? jv.ToJsonString();
                if (type == typeof(bool))
                {
                    if (jv.TryGetValue<bool>(out var b)) return b;
                    if (s != null && bool.TryParse(s, out b)) return b;
                    throw new CommandException($"value {jv.ToJsonString()} is not a bool");
                }
                if (type.IsEnum)
                {
                    if (s != null) return Enum.Parse(type, s, true);
                    if (jv.TryGetValue<long>(out var n)) return Enum.ToObject(type, n);
                }
                else if (type.IsPrimitive || type == typeof(decimal))
                {
                    if (jv.TryGetValue<double>(out var d)) return System.Convert.ChangeType(d, type, CultureInfo.InvariantCulture);
                    if (s != null) return System.Convert.ChangeType(s, type, CultureInfo.InvariantCulture);
                }
                else if (typeof(Verse.Def).IsAssignableFrom(type) && s != null)
                {
                    var db = typeof(DefDatabase<>).MakeGenericType(type);
                    return db.GetMethod("GetNamedSilentFail", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { s })
                        ?? throw new CommandException($"no {type.Name} {s}");
                }
                else if (type == typeof(LocalTargetInfo) && s != null)
                {
                    // A target: "invalid" clears it, otherwise a thing as below (thing:<id> or a thing id).
                    if (s.Equals("invalid", StringComparison.OrdinalIgnoreCase)) return LocalTargetInfo.Invalid;
                    Thing t = ThingById(s.StartsWith("thing:", StringComparison.Ordinal) ? s.Substring(6) : s);
                    if (t != null) return new LocalTargetInfo(t);
                }
                else if (type == typeof(LocalTargetInfo) && jv.TryGetValue<long>(out var targetId))
                {
                    Thing t = ThingById(targetId.ToString(CultureInfo.InvariantCulture));
                    if (t != null) return new LocalTargetInfo(t);
                }
                else if (typeof(Thing).IsAssignableFrom(type))
                {
                    Thing t = s != null ? (s.StartsWith("thing:", StringComparison.Ordinal) ? ThingById(s.Substring(6)) : ThingById(s))
                        : jv.TryGetValue<long>(out var id) ? ThingById(id.ToString(CultureInfo.InvariantCulture)) : null;
                    if (t != null && !type.IsInstanceOfType(t)) throw new CommandException($"thing {t.thingIDNumber} is a {t.GetType().Name}, not a {type.Name}");
                    if (t != null) return t;
                }
            }
            catch (CommandException) { throw; }
            catch (Exception e) { throw new CommandException($"value {jv.ToJsonString()} cannot be converted to {type.Name}: {e.Message}"); }
            throw new CommandException($"value {jv.ToJsonString()} cannot be converted to {type.Name} (supported: bool, number, string, enum name, def name, thing:<id>, a target: thing:<id> or invalid, an array for a List<T>)");
        }
    }
}
