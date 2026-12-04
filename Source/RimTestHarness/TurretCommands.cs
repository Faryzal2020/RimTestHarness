using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimTestHarness
{
    /// <summary>
    /// Turret commands for either ammo backend: Combat Extended (namespace CombatExtended) or AMC's own Standalone kernel
    /// (namespace AbsolutelyMoreCannons.Standalone), which share simple type and member names. All access is by type name
    /// through reflection, so the harness loads and these commands fail with a clear error when neither is present, and a
    /// member a backend lacks is omitted from responses instead of failing them.
    /// Evidence (decompiled CombatExtended.dll, workshop 2890901044):
    ///   Building_TurretGunCE.CompAmmo / CompFireModes properties (Building_TurretGunCE.cs:185,197)
    ///   CompAmmoUser.ResetAmmoCount(AmmoDef newAmmo = null) sets currentAmmoInt/selectedAmmo and CurMagCount = MagSize (CompAmmoUser.cs:885)
    ///   CompAmmoUser.CurMagCount, CurrentAmmo, MagSize, HasMagazine, SelectedAmmo (CompAmmoUser.cs:151,249,85,247,403)
    ///   CompFireModes.CurrentFireMode / CurrentAimMode setters (CompFireModes.cs:79,91); enum FireMode { AutoFire, BurstFire, SingleFire }
    ///   Building_TurretGunCE.OrderAttack(LocalTargetInfo) overrides Building_Turret.OrderAttack (Building_TurretGunCE.cs:335)
    ///   CompAmmoUser.CurMagCount setter ignores negative values; SelectedAmmo setter (CompAmmoUser.cs:151,403)
    ///   Building_AutoloaderCE fields CompAmmoUser (set in SpawnSetup), shouldReplaceAmmo, ticksToComplete, isReloading,
    ///     TargetTurret (Building_AutoloaderCE.cs:17-29); CompVariableAmmoUser.SelectedAmmoSet field, UsableAmmoSets,
    ///     CurAmmoSet => SelectedAmmoSet (CompVariableAmmoUser.cs:17,23,35)
    /// AMC: AbsolutelyMoreCannons.CompTurretModeSwap.TrySwapMode() (private) destroys the parent and spawns Props.alternateDef.
    /// </summary>
    public static class TurretCommands
    {
        static readonly Dictionary<string, Type> foundBackendTypes = new Dictionary<string, Type>();

        /// <summary>
        /// A backend type by simple name: Combat Extended's if present, else AMC Standalone's, else null. A type once found
        /// is remembered (a name lookup that misses scans every loaded type); a miss is not, since the payload loads at an
        /// unordered point.
        /// </summary>
        public static Type BackendType(string simpleName)
        {
            lock (foundBackendTypes)
                if (foundBackendTypes.TryGetValue(simpleName, out var known)) return known;
            var t = Reflect.T("CombatExtended." + simpleName) ?? Reflect.T("AbsolutelyMoreCannons.Standalone." + simpleName);
            if (t != null) lock (foundBackendTypes) foundBackendTypes[simpleName] = t;
            return t;
        }

        /// <summary>Which turret type resolves right now: "CE", "Standalone" or "none". Not cached; the payload loads at an unordered point.</summary>
        public static string BackendName()
            => Reflect.T("CombatExtended.Building_TurretGunCE") != null ? "CE"
             : Reflect.T("AbsolutelyMoreCannons.Standalone.Building_TurretGunCE") != null ? "Standalone" : "none";

        static Type TurretCE => BackendType("Building_TurretGunCE");
        static Type AmmoDefType => BackendType("AmmoDef");

        static bool Has(object o, string name) => o != null && Reflect.Member(o.GetType(), name) != null;

        /// <summary>Reads a member if the object's type has it; false when it does not.</summary>
        static bool TryGet(object o, string name, out object value)
        {
            value = null;
            if (!Has(o, name)) return false;
            value = Reflect.Get(o, name);
            return true;
        }

        static void Put(Dictionary<string, object> into, string key, object from, string member, Func<object, object> map = null)
        {
            if (TryGet(from, member, out var v)) into[key] = map != null ? map(v) : v;
        }

        /// <summary>The turret's ammo comp (CE or AMC Standalone), or null when it has none.</summary>
        public static object CompAmmo(Thing t) => TurretCE != null && TurretCE.IsInstanceOfType(t) && TryGet(t, "CompAmmo", out var c) ? c : null;

        /// <summary>
        /// Whether the type is, or derives from, the backend type of that simple name, by full name. Needs no type lookup,
        /// so it is cheap for every thing of a query even when no backend is loaded.
        /// </summary>
        static bool IsBackend(Type type, string simpleName)
        {
            for (var t = type; t != null; t = t.BaseType)
                if (t.Name == simpleName && (t.Namespace == "CombatExtended" || t.Namespace == "AbsolutelyMoreCannons.Standalone")) return true;
            return false;
        }

        static bool IsAutoloader(Thing t) => t != null && IsBackend(t.GetType(), "Building_AutoloaderCE");

        /// <summary>
        /// The ammo comp of any thing that has one: a backend turret's (its gun's), an autoloader's own (its CompAmmoUser
        /// member when set), else the thing's own comp deriving from the backend CompAmmoUser. Null when there is none.
        /// </summary>
        public static object AmmoComp(Thing t)
        {
            if (t is Building_Turret) { var c = CompAmmo(t); if (c != null) return c; }
            if (IsAutoloader(t) && TryGet(t, "CompAmmoUser", out var own) && own != null) return own;
            if (t is ThingWithComps twc && twc.AllComps != null)
                foreach (var comp in twc.AllComps)
                    if (IsBackend(comp.GetType(), "CompAmmoUser")) return comp;
            return null;
        }

        static Dictionary<string, object> AmmoBlock(object ammo)
        {
            var block = new Dictionary<string, object>();
            Put(block, "magCount", ammo, "CurMagCount");
            Put(block, "magSize", ammo, "MagSize");
            Put(block, "hasMagazine", ammo, "HasMagazine");
            Put(block, "currentAmmo", ammo, "CurrentAmmo", v => (v as Def)?.defName);
            Put(block, "selectedAmmo", ammo, "SelectedAmmo", v => (v as Def)?.defName);
            Put(block, "useAmmo", ammo, "UseAmmo");
            Put(block, "ammoSet", ammo, "CurAmmoSet", v => (v as Def)?.defName);
            return block;
        }

        /// <summary>
        /// For a thing that is not a turret: its ammo block (when it has an ammo comp) and, for an autoloader, an
        /// autoloader block with each member the backend has.
        /// </summary>
        public static void AddAmmoHolderInfo(Thing t, Dictionary<string, object> into)
        {
            var ammo = AmmoComp(t);
            if (ammo != null) into["ammo"] = AmmoBlock(ammo);
            if (!IsAutoloader(t)) return;
            var block = new Dictionary<string, object>();
            Put(block, "isReloading", t, "isReloading");
            Put(block, "targetTurretId", t, "TargetTurret", v => (v as Thing)?.thingIDNumber ?? -1);
            Put(block, "shouldReplaceAmmo", t, "shouldReplaceAmmo");
            Put(block, "ticksToComplete", t, "ticksToComplete");
            into["autoloader"] = block;
        }

        /// <summary>Rounds in the turret's magazine, -1 when it has no ammo comp (or the comp no CurMagCount).</summary>
        public static int MagCount(Thing t) => TryGet(CompAmmo(t), "CurMagCount", out var v) && v is int n ? n : -1;
        static object CompFireModes(Thing t) => TurretCE != null && TurretCE.IsInstanceOfType(t) && TryGet(t, "CompFireModes", out var c) ? c : null;

        public static void AddCeInfo(Building_Turret t, Dictionary<string, object> into)
        {
            if (TurretCE == null || !TurretCE.IsInstanceOfType(t)) return;
            var ammo = CompAmmo(t);
            if (ammo != null) into["ammo"] = AmmoBlock(ammo);
            var fm = CompFireModes(t);
            if (fm != null)
            {
                Put(into, "fireMode", fm, "CurrentFireMode", v => v?.ToString());
                Put(into, "aimMode", fm, "CurrentAimMode", v => v?.ToString());
                Put(into, "availableFireModes", fm, "AvailableFireModes", v => (v as System.Collections.IEnumerable)?.Cast<object>().Select(o => o.ToString()).ToList());
            }
            Put(into, "isReloading", t, "isReloading");
            Put(into, "topRotation", t, "top", v => (v as TurretTop)?.CurRotation);
            // A backend turret exposes Gun; the vanilla Building_TurretGun field is the fallback.
            into["gun"] = ((TryGet(t, "Gun", out var g) ? g : (t as Building_TurretGun)?.gun) as Thing)?.def?.defName;
            into["verb"] = t.AttackVerb?.GetType().Name;
            Put(into, "warmupTicksLeft", t, "burstWarmupTicksLeft");
            Put(into, "cooldownTicksLeft", t, "burstCooldownTicksLeft");
            Put(into, "active", t, "Active");
            Put(into, "holdFire", t, "holdFire");
        }

        const string NoAmmoComp = "{0} has no ammo comp (not a CE or AMC Standalone turret)";

        static Thing ReqTurretCE(Args a)
        {
            var t = Commands.ReqThing(a);
            if (TurretCE == null || !TurretCE.IsInstanceOfType(t)) throw new CommandException(string.Format(NoAmmoComp, t.def.defName));
            return t;
        }

        /// <summary>The thing of args.id and its ammo comp (a backend turret's or an autoloader's, see AmmoComp).</summary>
        static Thing ReqAmmoHolder(Args a, out object comp)
        {
            var t = Commands.ReqThing(a);
            comp = AmmoComp(t) ?? throw new CommandException(string.Format(NoAmmoComp, t.def.defName));
            return t;
        }

        /// <summary>A backend turret's AddCeInfo; for another ammo holder its id, def, ammo block and autoloader block.</summary>
        static Dictionary<string, object> AmmoResponse(Thing t)
        {
            var d = new Dictionary<string, object>();
            if (t is Building_Turret bt && CompAmmo(t) != null) { AddCeInfo(bt, d); return d; }
            d["id"] = t.thingIDNumber;
            d["def"] = t.def.defName;
            AddAmmoHolderInfo(t, d);
            return d;
        }

        /// <summary>Throws naming the member unless the object's type has it as a field or a property with a setter.</summary>
        static void ReqSettable(object o, string name)
        {
            var m = Reflect.Member(o.GetType(), name);
            if (m == null || (m is System.Reflection.PropertyInfo p && !p.CanWrite))
                throw new CommandException($"{o.GetType().FullName} has no settable member {name}");
        }

        static void ReqMethod(object o, string name)
        {
            if (HarmonyLib.AccessTools.Method(o.GetType(), name) == null) throw new CommandException($"{o.GetType().FullName} has no method {name}");
        }

        /// <summary>
        /// The backend AmmoDef of that name; when the comp has a current ammo set, it must be in it (the error lists the
        /// set's ammo). requireSet: also refuse when the comp has no current ammo set.
        /// </summary>
        static Def ReqAmmoInSet(object comp, string defName, bool requireSet)
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName) ?? throw new CommandException("no ThingDef " + defName);
            if (AmmoDefType == null || !AmmoDefType.IsInstanceOfType(def)) throw new CommandException(def.defName + " is not an AmmoDef of the loaded backend");
            TryGet(comp, "CurAmmoSet", out var set);
            if (set == null)
            {
                if (requireSet) throw new CommandException($"{comp.GetType().FullName} has no current ammo set (CurAmmoSet)");
                return def;
            }
            var links = TryGet(set, "ammoTypes", out var lk) ? lk as System.Collections.IEnumerable : null;
            var allowed = links?.Cast<object>().Select(l => (TryGet(l, "ammo", out var am) ? am as Def : null)?.defName).ToList();
            if (allowed == null && requireSet) throw new CommandException($"ammo set {((Def)set).defName} has no ammoTypes list");
            if (allowed != null && !allowed.Contains(def.defName))
                throw new CommandException($"{def.defName} is not in ammo set {((Def)set).defName}. Allowed: {string.Join(", ", allowed)}");
            return def;
        }

        static object ParseEnum(string typeName, string value, string argName)
        {
            var enumType = BackendType(typeName) ?? throw new CommandException(typeName + " not found (no CE or AMC Standalone backend loaded)");
            if (Enum.TryParse(enumType, value, true, out var val) && Enum.IsDefined(enumType, val)) return val;
            throw new CommandException($"{argName} '{value}' is not a {enumType.Name}; options: {string.Join(", ", Enum.GetNames(enumType))}");
        }

        public static void RegisterAll()
        {
            Commands.Register("turret_ammo", "Fill the magazine of a CE or AMC Standalone turret or autoloader (CompAmmoUser.ResetAmmoCount), or set it to count rounds. args: id, ammoDef (optional; must belong to the comp's ammo set), count (optional; CurMagCount after the fill, clamped to 0..MagSize)", a =>
            {
                var t = ReqAmmoHolder(a, out var comp);
                object ammoDef = a.Has("ammoDef") ? ReqAmmoInSet(comp, a.Str("ammoDef"), requireSet: false) : null;
                int? count = a.IntOrNull("count");
                ReqMethod(comp, "ResetAmmoCount");
                if (count != null) { ReqSettable(comp, "CurMagCount"); if (!Has(comp, "MagSize")) throw new CommandException($"{comp.GetType().FullName} has no member MagSize"); }
                Reflect.Call(comp, "ResetAmmoCount", ammoDef);
                if (count != null)
                {
                    int size = Convert.ToInt32(Reflect.Get(comp, "MagSize"));
                    Reflect.Set(comp, "CurMagCount", Math.Max(0, Math.Min(count.Value, size)));
                }
                return AmmoResponse(t);
            });

            Commands.Register("turret_select_ammo", "Set SelectedAmmo of a CE or AMC Standalone turret or autoloader (no refill, no unload). args: id, ammoDef (must be in the comp's current ammo set)", a =>
            {
                var t = ReqAmmoHolder(a, out var comp);
                var def = ReqAmmoInSet(comp, a.Req("ammoDef"), requireSet: true);
                ReqSettable(comp, "SelectedAmmo");
                Reflect.Set(comp, "SelectedAmmo", def);
                return AmmoResponse(t);
            });

            Commands.Register("autoloader_set", "Set a CE or AMC Standalone autoloader's replace toggle (shouldReplaceAmmo) and/or its comp's SelectedAmmoSet (the field only: no unload, selected ammo unchanged). args: id, replace (bool), ammoSet (AmmoSetDef; one of UsableAmmoSets when the comp has it)", a =>
            {
                var t = Commands.ReqThing(a);
                if (!IsAutoloader(t)) throw new CommandException($"{t.def.defName} is not an autoloader (not a CE or AMC Standalone Building_AutoloaderCE)");
                if (!a.Has("replace") && !a.Has("ammoSet")) throw new CommandException("pass replace and/or ammoSet");
                // Check everything before changing anything.
                if (a.Has("replace")) ReqSettable(t, "shouldReplaceAmmo");
                object comp = null; Def set = null;
                if (a.Has("ammoSet"))
                {
                    comp = AmmoComp(t) ?? throw new CommandException(string.Format(NoAmmoComp, t.def.defName));
                    ReqSettable(comp, "SelectedAmmoSet");
                    var setType = BackendType("AmmoSetDef") ?? throw new CommandException("AmmoSetDef not found (no CE or AMC Standalone backend loaded)");
                    var name = a.Str("ammoSet");
                    set = GenDefDatabase.GetDefSilentFail(setType, name, false) ?? throw new CommandException("no AmmoSetDef " + name);
                    if (TryGet(comp, "UsableAmmoSets", out var usable) && usable is System.Collections.IEnumerable e)
                    {
                        var names = e.Cast<object>().Select(s => (s as Def)?.defName).ToList();
                        if (!names.Contains(set.defName)) throw new CommandException($"{set.defName} is not a usable ammo set of {t.def.defName}. Usable: {string.Join(", ", names)}");
                    }
                }
                if (a.Has("replace")) Reflect.Set(t, "shouldReplaceAmmo", a.Bool("replace", false));
                if (set != null) Reflect.Set(comp, "SelectedAmmoSet", set);
                return AmmoResponse(t);
            });

            Commands.Register("man_turret", "Have a pawn man a turret (job ManTurret) and step the game until CompMannable.MannedNow. args: id, pawnId (default: a new Colonist of the turret's faction spawned 3 cells south), timeoutTicks (600)", a =>
            {
                var t = Commands.ReqThing(a) as Building_Turret ?? throw new CommandException("not a Building_Turret");
                var mannable = t.TryGetComp<CompMannable>() ?? throw new CommandException($"{t.def.defName} has no CompMannable");
                var tm = Find.TickManager ?? throw new CommandException("no game");
                if (LongEventHandler.AnyEventNowOrWaiting) throw new CommandException("a long event is running; wait for status.anyLongEvent=false");
                int timeout = a.Int("timeoutTicks", 600);
                if (timeout < 0 || timeout > 100000) throw new CommandException("timeoutTicks must be 0..100000");
                Pawn pawn;
                if (a.Has("pawnId")) pawn = Commands.ReqPawn(a);
                else
                {
                    var map = t.Map;
                    var cell = t.Position + new IntVec3(0, 0, -3);
                    if (!cell.Standable(map)) cell = CellFinder.StandableCellNear(cell, map, 12f);
                    if (!cell.IsValid) throw new CommandException("no standable cell near the turret for the gunner");
                    pawn = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, t.Faction);
                    GenSpawn.Spawn(pawn, cell, map, WipeMode.Vanish);
                }
                var job = JobMaker.MakeJob(JobDefOf.ManTurret, t);
                if (!pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc))
                    throw new CommandException($"pawn {pawn.thingIDNumber} did not accept the ManTurret job for turret {t.thingIDNumber} (curJob {pawn.jobs.curJob?.def?.defName})");
                tm.Pause();
                int waited = 0;
                return new Stepped
                {
                    Step = () =>
                    {
                        var sw = Stopwatch.StartNew();
                        while (!mannable.MannedNow && waited < timeout)
                        {
                            Find.TickManager.DoSingleTick();
                            waited++;
                            if (sw.ElapsedMilliseconds > 250) break;
                        }
                        return mannable.MannedNow || waited >= timeout;
                    },
                    Result = () =>
                    {
                        if (!mannable.MannedNow)
                            throw new CommandException($"turret {t.thingIDNumber} was not manned within {timeout} ticks (pawn {pawn.thingIDNumber} curJob {pawn.jobs?.curJob?.def?.defName})");
                        bool? canForce = Reflect.Member(t.GetType(), "CanSetForcedTarget") != null ? Reflect.Get(t, "CanSetForcedTarget") as bool? : null;
                        return new { turretId = t.thingIDNumber, pawnId = pawn.thingIDNumber, manned = mannable.MannedNow, curJob = pawn.jobs?.curJob?.def?.defName, canSetForcedTarget = canForce, ticksWaited = waited };
                    },
                };
            });

            Commands.Register("turret_fire_mode", "Set CE or AMC Standalone fire/aim mode. args: id, mode (AutoFire|BurstFire|SingleFire), aimMode (optional)", a =>
            {
                var t = ReqTurretCE(a);
                var fm = CompFireModes(t) ?? throw new CommandException($"{t.def.defName} has no fire modes comp (not a CE or AMC Standalone turret)");
                if (a.Has("mode"))
                {
                    var val = ParseEnum("FireMode", a.Str("mode"), "mode");
                    var available = TryGet(fm, "AvailableFireModes", out var av) ? av as System.Collections.IList : null;
                    if (available != null && !available.Contains(val)) throw new CommandException($"fire mode {val} not available; options: {string.Join(", ", available.Cast<object>())}");
                    Reflect.Set(fm, "CurrentFireMode", val);
                }
                if (a.Has("aimMode"))
                {
                    Reflect.Set(fm, "CurrentAimMode", ParseEnum("AimMode", a.Str("aimMode"), "aimMode"));
                }
                var d = new Dictionary<string, object>();
                AddCeInfo((Building_Turret)t, d);
                return d;
            });

            Commands.Register("turret_order_attack", "Force a turret to attack (Building_Turret.OrderAttack). args: id, targetId | x+z; pass clear=true to reset", a =>
            {
                var t = Commands.ReqThing(a) as Building_Turret ?? throw new CommandException("not a Building_Turret");
                bool clear = a.Bool("clear", false);
                LocalTargetInfo target;
                if (clear) target = LocalTargetInfo.Invalid;
                else if (a.Has("targetId")) target = new LocalTargetInfo(Commands.ReqThing(a, "targetId"));
                else target = new LocalTargetInfo(Commands.CellArg(a, t.Map));
                // Vanilla and CE turrets drop a forced target on their next tick unless CanSetForcedTarget (a CompMannable
                // and player control; decompiled Building_TurretGunCE.cs:127,422), and the game only offers the attack
                // gizmo when it is true. Refuse instead of reporting a target that will vanish.
                if (!clear)
                {
                    var canForce = Reflect.Member(t.GetType(), "CanSetForcedTarget") != null ? Reflect.Get(t, "CanSetForcedTarget") as bool? : null;
                    if (canForce == false)
                        throw new CommandException($"turret {t.thingIDNumber} ({t.def.defName}) cannot hold a forced target: CanSetForcedTarget is false (needs a CompMannable and player control; unmanned turrets pick their own targets). The game resets it on the next tick.");
                }
                t.OrderAttack(target);
                // OrderAttack rejects out-of-range, below-minimum-range and out-of-fire-arc targets with only an on-screen
                // message (Building_TurretGunCE.cs:335-390), leaving the previous forced target in place.
                if (!clear && t.ForcedTarget != target)
                {
                    string reason = "OrderAttack did not accept the target";
                    var vp = t.AttackVerb?.verbProps;
                    if (vp != null)
                    {
                        float dist = (target.Cell - t.Position).LengthHorizontal;
                        if (dist < vp.minRange) reason = $"target is {dist:F1} cells away, below the minimum range {vp.minRange}";
                        else if (dist > vp.range) reason = $"target is {dist:F1} cells away, beyond the maximum range {vp.range}";
                        else if (t is ThingWithComps twc && twc.AllComps.Any(c => c.GetType().Name == "CompFireArc")) reason = "target is probably outside the turret's fire arc (CompFireArc)";
                    }
                    throw new CommandException($"{reason}; forced target is still {(t.ForcedTarget.IsValid ? t.ForcedTarget.ToString() : "none")}");
                }
                return new { id = t.thingIDNumber, forcedTarget = Commands.TargetSummary(t.ForcedTarget), currentTarget = Commands.TargetSummary(t.CurrentTarget) };
            });

            Commands.Register("turret_fcs", "Install an AMC Fire Control System item into a turret's CompTurretFCS (mirrors JobDriver_LoadTurretFCS: TryAdd into GetDirectlyHeldThings()). args: id, defName (AMC_FCS_Basic)", a =>
            {
                var t = Commands.ReqThing(a) as ThingWithComps ?? throw new CommandException("not a ThingWithComps");
                var comp = t.AllComps.FirstOrDefault(c => c.GetType().FullName == "AbsolutelyMoreCannons.CompTurretFCS")
                    ?? throw new CommandException("thing has no AbsolutelyMoreCannons.CompTurretFCS comp. Comps: " + string.Join(", ", t.AllComps.Select(c => c.GetType().Name)));
                var defName = a.Str("defName", "AMC_FCS_Basic");
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName) ?? throw new CommandException("no ThingDef " + defName);
                var holder = (IThingHolder)comp;
                var container = holder.GetDirectlyHeldThings();
                if (container.Count > 0 && !a.Bool("replace", false)) throw new CommandException("turret already has FCS " + container[0].def.defName + " (pass replace=true)");
                if (container.Count > 0) container.ClearAndDestroyContents();
                var item = ThingMaker.MakeThing(def);
                bool ok = container.TryAdd(item);
                Reflect.Set(comp, "targetFCSDef", null);
                return new { id = t.thingIDNumber, added = ok, fcs = (Reflect.Get(comp, "LoadedFCSItem") as Thing)?.def?.defName, inspect = comp.CompInspectStringExtra() };
            });

            Commands.Register("turret_mode_swap", "Invoke AMC CompTurretModeSwap.TrySwapMode (destroys and respawns alternateDef). args: id", a =>
            {
                var t = Commands.ReqThing(a) as ThingWithComps ?? throw new CommandException("not a ThingWithComps");
                var comp = t.AllComps.FirstOrDefault(c => c.GetType().FullName == "AbsolutelyMoreCannons.CompTurretModeSwap")
                    ?? throw new CommandException("thing has no AbsolutelyMoreCannons.CompTurretModeSwap comp. Comps: " + string.Join(", ", t.AllComps.Select(c => c.GetType().Name)));
                var map = t.Map; var cell = t.Position; int oldId = t.thingIDNumber;
                Reflect.Call(comp, "TrySwapMode");
                var replacement = map.thingGrid.ThingsListAt(cell).FirstOrDefault(x => x is Building_Turret && x.thingIDNumber != oldId);
                return new { oldId, oldDestroyed = t.Destroyed, replacement = replacement != null ? Commands.ThingSummary(replacement) : null };
            });
        }
    }
}
