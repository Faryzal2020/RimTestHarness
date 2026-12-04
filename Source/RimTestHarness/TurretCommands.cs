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

        /// <summary>Rounds in the turret's magazine, -1 when it has no ammo comp (or the comp no CurMagCount).</summary>
        public static int MagCount(Thing t) => TryGet(CompAmmo(t), "CurMagCount", out var v) && v is int n ? n : -1;
        static object CompFireModes(Thing t) => TurretCE != null && TurretCE.IsInstanceOfType(t) && TryGet(t, "CompFireModes", out var c) ? c : null;

        public static void AddCeInfo(Building_Turret t, Dictionary<string, object> into)
        {
            if (TurretCE == null || !TurretCE.IsInstanceOfType(t)) return;
            var ammo = CompAmmo(t);
            if (ammo != null)
            {
                var block = new Dictionary<string, object>();
                Put(block, "magCount", ammo, "CurMagCount");
                Put(block, "magSize", ammo, "MagSize");
                Put(block, "hasMagazine", ammo, "HasMagazine");
                Put(block, "currentAmmo", ammo, "CurrentAmmo", v => (v as Def)?.defName);
                Put(block, "selectedAmmo", ammo, "SelectedAmmo", v => (v as Def)?.defName);
                Put(block, "useAmmo", ammo, "UseAmmo");
                Put(block, "ammoSet", ammo, "CurAmmoSet", v => (v as Def)?.defName);
                into["ammo"] = block;
            }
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

        static object ParseEnum(string typeName, string value, string argName)
        {
            var enumType = BackendType(typeName) ?? throw new CommandException(typeName + " not found (no CE or AMC Standalone backend loaded)");
            if (Enum.TryParse(enumType, value, true, out var val) && Enum.IsDefined(enumType, val)) return val;
            throw new CommandException($"{argName} '{value}' is not a {enumType.Name}; options: {string.Join(", ", Enum.GetNames(enumType))}");
        }

        public static void RegisterAll()
        {
            Commands.Register("turret_ammo", "Fill a CE or AMC Standalone turret magazine (CompAmmoUser.ResetAmmoCount). args: id, ammoDef (optional; must belong to the turret's ammo set)", a =>
            {
                var t = ReqTurretCE(a);
                var comp = CompAmmo(t) ?? throw new CommandException(string.Format(NoAmmoComp, t.def.defName));
                object ammoDef = null;
                if (a.Has("ammoDef"))
                {
                    var def = DefDatabase<ThingDef>.GetNamedSilentFail(a.Str("ammoDef")) ?? throw new CommandException("no ThingDef " + a.Str("ammoDef"));
                    if (AmmoDefType == null || !AmmoDefType.IsInstanceOfType(def)) throw new CommandException(def.defName + " is not an AmmoDef of the loaded backend");
                    TryGet(comp, "CurAmmoSet", out var set);
                    if (set != null)
                    {
                        var links = TryGet(set, "ammoTypes", out var lk) ? lk as System.Collections.IEnumerable : null;
                        var allowed = links?.Cast<object>().Select(l => (TryGet(l, "ammo", out var am) ? am as Def : null)?.defName).ToList();
                        if (allowed != null && !allowed.Contains(def.defName))
                            throw new CommandException($"{def.defName} is not in ammo set {((Def)set).defName}. Allowed: {string.Join(", ", allowed)}");
                    }
                    ammoDef = def;
                }
                Reflect.Call(comp, "ResetAmmoCount", ammoDef);
                var d = new Dictionary<string, object>();
                AddCeInfo((Building_Turret)t, d);
                return d;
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
