using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimTestHarness.Telemetry
{
    /// <summary>
    /// How one backend's projectiles and turrets are read. CeProbe reads Combat Extended's fields, VanillaProbe reads
    /// Verse.Projectile / RimWorld.Building_TurretGun. At most one probe is installed, and it sets ProbeHooks.Reader.
    /// </summary>
    public abstract class ProbeReader
    {
        public abstract bool IsProjectile(object thing);
        public abstract Vector3 Position(object proj);
        public abstract float Speed(object proj);
        public abstract float ShotAngle(object proj);
        public abstract float ShotRotation(object proj);
        public abstract int FlightTicks(object proj);
        public abstract int TicksToImpact(object proj);
        public abstract Thing Launcher(object proj);
        public abstract LocalTargetInfo IntendedTarget(object proj);
        /// <summary>The target the projectile was launched at (vanilla's usedTarget: the cover or the intended target); Invalid where the class has none.</summary>
        public virtual LocalTargetInfo UsedTarget(object proj) => LocalTargetInfo.Invalid;
        public abstract int Warmup(object turret);
        public abstract int Cooldown(object turret);
        public abstract bool Reloading(object turret);
        /// <summary>Rounds in the magazine, -1 when the turret has no ammo comp.</summary>
        public abstract int Mag(object turret);
        public abstract TurretTop Top(object turret);
        /// <summary>Rounds in an ammo comp's magazine, -1 when unreadable.</summary>
        public abstract int CompMag(object ammoComp);
        /// <summary>The ammo comp's CurrentAmmo, or null.</summary>
        public abstract Def CompCurrentAmmo(object ammoComp);
        /// <summary>The spawned turret whose gun is this (unspawned) thing, or null.</summary>
        public abstract Thing TurretHoldingGun(Thing gun);
    }

    /// <summary>
    /// Hook bodies shared by both probes: they build the events and samples (detail formats, turret edge-trigger) from
    /// whatever the installed probe's Reader returns. Patched methods are given as object/Thing parameters, so the same
    /// body serves CE and vanilla types. Every hook returns at once unless TelemetryStore.Active, and never throws into
    /// the game: an error becomes a 'note' event (tick hooks note only their first error per run).
    /// </summary>
    public static class ProbeHooks
    {
        public const float RotationEpsilon = 0.01f;
        public static ProbeReader Reader;

        static readonly Dictionary<int, TurretSample> lastTurret = new Dictionary<int, TurretSample>();
        static readonly HashSet<int> launched = new HashSet<int>();
        static bool projTickErrorNoted, turretTickErrorNoted;

        /// <summary>At most this many fleck events per run: a large explosion throws thousands.</summary>
        public const int FleckCap = 5000;
        static int flecksThisRun;

        internal static TelemetryStore Store => TelemetryStore.Instance;
        internal static int Tick => Current.Game?.tickManager?.TicksGame ?? -1;

        /// <summary>Which probe feeds the tables: "ce", "vanilla" or "none".</summary>
        public static string ProbeName => CeProbe.Available ? "ce" : VanillaProbe.Available ? "vanilla" : "none";

        /// <summary>Install log of the probe in use, or of both when neither is.</summary>
        public static string ProbeLog => CeProbe.Available ? CeProbe.InstallLog : VanillaProbe.Available ? VanillaProbe.FullLog : CeProbe.InstallLog + "; " + VanillaProbe.InstallLog;

        public static void ResetPerRunState() { lastTurret.Clear(); launched.Clear(); projTickErrorNoted = turretTickErrorNoted = false; flecksThisRun = 0; damageThisRun = 0; VanillaProbe.ResetPerRunState(); }

        internal static void Patch(Harmony h, System.Reflection.MethodInfo target, string probe, string prefix = null, string postfix = null)
        {
            if (target == null) throw new MissingMethodException(probe + " probe: target method missing for " + (prefix ?? postfix));
            h.Patch(target,
                prefix: prefix != null ? new HarmonyMethod(typeof(ProbeHooks), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(ProbeHooks), postfix) : null);
        }

        // ------------------------------------------------------------ projectile hooks

        public static void Post_Launch(object __instance)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; var r = Reader; if (store == null || r == null) return;
                var t = (Thing)__instance;
                launched.Add(t.thingIDNumber);
                var p = r.Position(__instance);
                var tgt = r.IntendedTarget(__instance);
                var launcher = r.Launcher(__instance);
                var e = new Evt
                {
                    tick = Tick, type = EvType.launch, id = t.thingIDNumber, otherId = launcher?.thingIDNumber ?? -1,
                    x = p.x, y = p.y, z = p.z, f1 = r.ShotAngle(__instance), f2 = r.ShotRotation(__instance),
                    tx = tgt.IsValid ? tgt.Cell.x : -1, tz = tgt.IsValid ? tgt.Cell.z : -1,
                    targetId = tgt.IsValid ? (tgt.HasThing ? tgt.Thing.thingIDNumber : 0) : -1,
                    detail = t.def.defName + "|speed=" + r.Speed(__instance).ToString("F2") + "|launcher=" + (launcher?.def?.defName ?? "null") + "|target=" + (tgt.IsValid ? (tgt.HasThing ? tgt.Thing.def.defName + "#" + tgt.Thing.thingIDNumber : "cell") : "none") + UsedText(r.UsedTarget(__instance)),
                };
                store.PushEvent(e);
            }
            catch (Exception ex) { Note("launch hook error: " + ex.Message); }
        }

        // "|used=<def>#<id>" or "|used=cell" for a projectile whose class records the target it was launched at; empty otherwise.
        static string UsedText(LocalTargetInfo used) => !used.IsValid ? "" : "|used=" + (used.HasThing ? used.Thing.def.defName + "#" + used.Thing.thingIDNumber : "cell");

        public static void Post_ProjTick(object __instance)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; var r = Reader; if (store == null || r == null) return;
                var t = (Thing)__instance;
                var p = r.Position(__instance);
                var s = new ProjSample
                {
                    tick = Tick, id = t.thingIDNumber, x = p.x, y = p.y, z = p.z, height = p.y,
                    speed = r.Speed(__instance), angle = r.ShotAngle(__instance), rot = r.ShotRotation(__instance),
                    flight = r.FlightTicks(__instance), tti = r.TicksToImpact(__instance),
                };
                store.Proj.TryPush(s);
            }
            catch (Exception ex)
            {
                if (!projTickErrorNoted) { projTickErrorNoted = true; Note("projectile tick hook error (noted once per run): " + ex.Message); }
            }
        }

        public static void Post_Impact(object __instance, Thing hitThing)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; var r = Reader; if (store == null || r == null) return;
                var t = (Thing)__instance;
                var p = r.Position(__instance);
                store.PushEvent(new Evt
                {
                    tick = Tick, type = EvType.impact, id = t.thingIDNumber, otherId = hitThing?.thingIDNumber ?? -1,
                    x = p.x, y = p.y, z = p.z, f1 = r.Speed(__instance), f2 = r.FlightTicks(__instance),
                    detail = hitThing != null ? hitThing.def.defName + (hitThing is Pawn pw ? "|pawn|" + (pw.Dead ? "dead" : pw.Downed ? "downed" : "up") : "") : "ground",
                });
            }
            catch (Exception ex) { Note("impact hook error: " + ex.Message); }
        }

        public static void Pre_Destroy(ThingWithComps __instance)
        {
            if (!TelemetryStore.Active || __instance == null) return;
            var r = Reader;
            if (r == null || !r.IsProjectile(__instance)) return;
            try
            {
                var store = Store; if (store == null) return;
                var p = r.Position(__instance);
                store.PushEvent(new Evt { tick = Tick, type = EvType.destroy, id = __instance.thingIDNumber, otherId = -1, x = p.x, y = p.y, z = p.z, f1 = r.FlightTicks(__instance), detail = __instance.def.defName });
                launched.Remove(__instance.thingIDNumber);
            }
            catch (Exception ex) { Note("destroy hook error: " + ex.Message); }
        }

        // ------------------------------------------------------------ turret hooks

        public static void Post_TurretTick(object __instance)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; var r = Reader; if (store == null || r == null) return;
                var turret = (Building_Turret)__instance;
                int id = turret.thingIDNumber;
                var target = turret.CurrentTarget;
                int warm = r.Warmup(__instance), cool = r.Cooldown(__instance);
                bool reloading = r.Reloading(__instance);
                int mag = r.Mag(__instance);
                var cur = new TurretSample
                {
                    tick = Tick, id = id, rot = TopRot(__instance),
                    targetId = target.IsValid ? (target.HasThing ? target.Thing.thingIDNumber : 0) : -1,
                    tx = target.IsValid ? target.Cell.x : -1, tz = target.IsValid ? target.Cell.z : -1,
                    warmup = warm, cooldown = cool, mag = mag,
                    flags = (warm > 0 ? 1 : 0) | (cool > 0 ? 2 : 0) | (target.IsValid ? 4 : 0) | (reloading ? 8 : 0),
                };
                bool emit;
                if (!lastTurret.TryGetValue(id, out var last)) emit = true;
                else
                {
                    emit = Mathf.Abs(cur.rot - last.rot) > RotationEpsilon
                        || cur.targetId != last.targetId || cur.tx != last.tx || cur.tz != last.tz
                        || (cur.flags & ~4) != (last.flags & ~4)
                        || cur.mag != last.mag;
                    if (cur.targetId != last.targetId || cur.tx != last.tx || cur.tz != last.tz)
                    {
                        store.PushEvent(new Evt { tick = cur.tick, type = EvType.target_change, id = id, otherId = cur.targetId, tx = cur.tx, tz = cur.tz, x = turret.Position.x, z = turret.Position.z, detail = target.IsValid && target.HasThing ? target.Thing.def.defName : (target.IsValid ? "cell" : "none") });
                    }
                }
                if (emit)
                {
                    store.Turret.TryPush(cur);
                    lastTurret[id] = cur;
                }
            }
            catch (Exception ex)
            {
                if (!turretTickErrorNoted) { turretTickErrorNoted = true; Note("turret tick hook error (noted once per run): " + ex.Message); }
            }
        }

        public static void Post_BeginBurst(object __instance)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; if (store == null || Reader == null) return;
                var turret = (Building_Turret)__instance;
                var target = turret.CurrentTarget;
                int shots = -1;
                try { shots = turret.AttackVerb?.verbProps?.burstShotCount ?? -1; } catch { }
                store.PushEvent(new Evt
                {
                    tick = Tick, type = EvType.burst_begin, id = turret.thingIDNumber, otherId = target.IsValid && target.HasThing ? target.Thing.thingIDNumber : -1,
                    x = turret.Position.x, z = turret.Position.z, f1 = shots, f2 = TopRot(__instance),
                    tx = target.IsValid ? target.Cell.x : -1, tz = target.IsValid ? target.Cell.z : -1,
                    detail = turret.def.defName + "|verb=" + (turret.AttackVerb?.GetType().Name ?? "null") + "|target=" + (target.IsValid ? (target.HasThing ? target.Thing.def.defName : "cell") : "none"),
                });
            }
            catch (Exception ex) { Note("burst_begin hook error: " + ex.Message); }
        }

        public static void Post_BurstComplete(object __instance)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; var r = Reader; if (store == null || r == null) return;
                var turret = (Building_Turret)__instance;
                store.PushEvent(new Evt { tick = Tick, type = EvType.burst_complete, id = turret.thingIDNumber, otherId = -1, x = turret.Position.x, z = turret.Position.z, f1 = r.Cooldown(__instance), f2 = r.Mag(__instance), detail = turret.def.defName });
            }
            catch (Exception ex) { Note("burst_complete hook error: " + ex.Message); }
        }

        static float TopRot(object turret) { var top = Reader.Top(turret); return top != null ? top.CurRotation : 0f; }

        // ------------------------------------------------------------ ammo hook

        /// <summary>
        /// Postfix on CompAmmoUser.LoadAmmo(Thing, bool) of either backend. The comp lives on a turret's (unspawned) gun or on
        /// a spawned holder such as an autoloader: id = the turret holding the gun, else the comp's parent; otherId = the
        /// comp's parent; f1 = magazine after; detail = ammo|gun=parentDef. Used as is for a LoadAmmo that returns nothing
        /// (Combat Extended's): every call is recorded. A LoadAmmo that returns bool (the AMC Standalone kernel's) is
        /// patched with <see cref="Post_LoadAmmoBool"/> instead.
        /// </summary>
        public static void Post_LoadAmmo(object __instance)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; var r = Reader; if (store == null || r == null) return;
                var comp = (ThingComp)__instance;
                var gun = comp.parent;
                Thing holder = gun;
                int turretId = -1;
                if (gun != null && !gun.Spawned)
                {
                    var turret = r.TurretHoldingGun(gun);
                    if (turret != null) { holder = turret; turretId = turret.thingIDNumber; }
                }
                int mag = r.CompMag(__instance);
                var ammoDef = r.CompCurrentAmmo(__instance);
                store.PushEvent(new Evt { tick = Tick, type = EvType.reload, id = turretId >= 0 ? turretId : (gun?.thingIDNumber ?? -1), otherId = gun?.thingIDNumber ?? -1, f1 = mag, x = holder?.Position.x ?? 0, z = holder?.Position.z ?? 0, detail = (ammoDef?.defName ?? "?") + "|gun=" + (gun?.def?.defName ?? "?") });
            }
            catch (Exception ex) { Note("reload hook error: " + ex.Message); }
        }

        /// <summary>
        /// Postfix on a CompAmmoUser.LoadAmmo(Thing, bool) that returns bool (the AMC Standalone kernel's, which returns
        /// false when it loaded nothing): records the <see cref="Post_LoadAmmo"/> event only when the load returned true.
        /// </summary>
        public static void Post_LoadAmmoBool(object __instance, bool __result)
        {
            if (__result) Post_LoadAmmo(__instance);
        }

        // ------------------------------------------------------------ fleck hook (either probe)

        /// <summary>
        /// Patches Verse.FleckManager.CreateFleck(FleckCreationData), the map's one entry point for flecks (every FleckMaker
        /// helper, Combat Extended's and AMC's code call it), with <see cref="Post_CreateFleck"/>. Called by both probes'
        /// TryInstall; throws like <see cref="Patch"/> when the method is missing, so a probe that cannot see flecks fails
        /// to install rather than staying silent.
        /// </summary>
        internal static void PatchFleck(Harmony h, string probe)
            => Patch(h, AccessTools.Method(typeof(FleckManager), nameof(FleckManager.CreateFleck), new[] { typeof(FleckCreationData) }), probe, postfix: nameof(Post_CreateFleck));

        /// <summary>
        /// fleck event: detail = fleck def name, xyz = the requested spawn position (y as given, before the manager sets
        /// the altitude), f1 = scale. Capped at <see cref="FleckCap"/> per run; reaching the cap writes one note.
        /// </summary>
        public static void Post_CreateFleck(FleckCreationData fleckData)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; if (store == null) return;
                if (flecksThisRun >= FleckCap) return;
                if (++flecksThisRun == FleckCap) Note("fleck cap reached: no more fleck events this run");
                var p = fleckData.spawnPosition;
                store.PushEvent(new Evt { tick = Tick, type = EvType.fleck, id = -1, otherId = -1, x = p.x, y = p.y, z = p.z, f1 = fleckData.scale, detail = fleckData.def?.defName });
            }
            catch (Exception ex) { Note("fleck hook error: " + ex.Message); }
        }

        // ------------------------------------------------------------ damage hook (either probe)

        /// <summary>At most this many damage events per run.</summary>
        public const int DamageCap = 5000;
        static int damageThisRun;

        /// <summary>What Pre_TakeDamage saw on entry, handed to Post_TakeDamage (Harmony __state: one per call, so nested
        /// calls, such as the worn apparel's own TakeDamage inside the armour step, keep theirs apart).</summary>
        public struct DamageEntry
        {
            public bool Watch, WasDowned, WasDead;
            public float Amount;
        }

        /// <summary>
        /// Patches Verse.Thing.TakeDamage(DamageInfo) (not virtual: every damage to any thing goes through it, from vanilla
        /// and kernel bullets, Combat Extended's projectiles, explosions, melee, damage_thing) with
        /// <see cref="Pre_TakeDamage"/> / <see cref="Post_TakeDamage"/>. Called by both probes' TryInstall; throws like
        /// <see cref="Patch"/> when the method is missing.
        /// </summary>
        internal static void PatchDamage(Harmony h, string probe)
            => Patch(h, AccessTools.Method(typeof(Thing), nameof(Thing.TakeDamage), new[] { typeof(DamageInfo) }), probe, prefix: nameof(Pre_TakeDamage), postfix: nameof(Post_TakeDamage));

        public static void Pre_TakeDamage(Thing __instance, DamageInfo dinfo, out DamageEntry __state)
        {
            __state = default;
            if (!TelemetryStore.Active || __instance == null || __instance.Destroyed || dinfo.Amount == 0f) return;
            __state.Watch = true;
            __state.Amount = dinfo.Amount;
            if (__instance is Pawn p) { __state.WasDowned = p.Downed; __state.WasDead = p.Dead; }
        }

        /// <summary>
        /// damage event, one per Thing.TakeDamage call on a thing not destroyed, with a non-zero amount, while a run is
        /// open: id = the thing, other_id = the instigator (-1 none), xz = its position, f1 = DamageResult.totalDamageDealt
        /// (dealt after armour; 0 when a shield or comp absorbed the hit), f2 = the armour penetration the hit carried,
        /// detail = damageDef|victim=thingDef|before=amount on entry|outcome=deflected, halved, full or null|downed=|killed=|destroyed=.
        /// outcome (pawns, without Combat Extended only): the vanilla armour step's DamageResult flags, deflected, else
        /// diminished (halved), else full. With CE its armour step is CE's and has no such three-way result: null, as for a
        /// thing that is not a pawn. downed/killed: whether this call downed or killed the pawn (null for a thing that is
        /// not a pawn); destroyed: whether the thing is destroyed after it. Capped at <see cref="DamageCap"/> per run.
        /// </summary>
        public static void Post_TakeDamage(Thing __instance, DamageInfo dinfo, DamageWorker.DamageResult __result, DamageEntry __state)
        {
            if (!__state.Watch || !TelemetryStore.Active) return;
            try
            {
                var store = Store; if (store == null) return;
                if (damageThisRun >= DamageCap) return;
                if (++damageThisRun == DamageCap) Note("damage cap reached: no more damage events this run");
                var pawn = __instance as Pawn;
                string outcome = "null", downed = "null", killed = "null";
                if (pawn != null)
                {
                    if (!CeProbe.Available && __result != null) outcome = __result.deflected ? "deflected" : __result.diminished ? "halved" : "full";
                    killed = (!__state.WasDead && pawn.Dead) ? "true" : "false";
                    downed = (!__state.WasDowned && pawn.Downed && !pawn.Dead) ? "true" : "false";
                }
                var pos = __instance.PositionHeld;
                store.PushEvent(new Evt
                {
                    tick = Tick, type = EvType.damage, id = __instance.thingIDNumber, otherId = dinfo.Instigator?.thingIDNumber ?? -1,
                    x = pos.x, z = pos.z, f1 = __result?.totalDamageDealt ?? 0f, f2 = dinfo.ArmorPenetrationInt,
                    detail = (dinfo.Def?.defName ?? "null") + "|victim=" + (__instance.def?.defName ?? "null") + "|before=" + __state.Amount.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                        + "|outcome=" + outcome + "|downed=" + downed + "|killed=" + killed + "|destroyed=" + (__instance.Destroyed ? "true" : "false"),
                });
            }
            catch (Exception ex) { Note("damage hook error: " + ex.Message); }
        }

        // ------------------------------------------------------------ AMC mode swap (either probe)

        static bool amcHookDone;

        /// <summary>
        /// Patches AMC's CompTurretModeSwap.TrySwapMode once AMC's types exist. AMC's code is loaded by AMC's own loader mod
        /// class, and the game constructs mod classes in no fixed order, so this is not done from the harness constructor:
        /// HarnessMod calls it when loading has finished, telemetry_start calls it again. Idempotent; without a probe or AMC
        /// nothing is patched. Main thread only.
        /// </summary>
        public static void TryInstallAmcHook(Harmony harmony)
        {
            if (amcHookDone || ProbeName == "none" || harmony == null) return;
            try
            {
                var tModeSwap = Reflect.T("AbsolutelyMoreCannons.CompTurretModeSwap");
                if (tModeSwap == null) return;
                amcHookDone = true;
                var swap = AccessTools.Method(tModeSwap, "TrySwapMode");
                if (swap != null) harmony.Patch(swap, prefix: new HarmonyMethod(typeof(ProbeHooks), nameof(Pre_ModeSwap)), postfix: new HarmonyMethod(typeof(ProbeHooks), nameof(Post_ModeSwap)));
                AppendLog(swap != null ? "; AMC CompTurretModeSwap.TrySwapMode patched" : "; AMC TrySwapMode not found");
                // cookoff_chance events: the turret comp's PostPostApplyDamage names the turret, its properties'
                // GetCookOffChance gives the chance it computed for the hit.
                var tCook = Reflect.T("AbsolutelyMoreCannons.CompTurretAmmoCookOff");
                var tCookProps = Reflect.T("AbsolutelyMoreCannons.CompProperties_TurretAmmoCookOff");
                var post = tCook == null ? null : AccessTools.Method(tCook, "PostPostApplyDamage");
                var chance = tCookProps == null ? null : AccessTools.Method(tCookProps, "GetCookOffChance");
                if (post != null && chance != null)
                {
                    harmony.Patch(post, prefix: new HarmonyMethod(typeof(ProbeHooks), nameof(Pre_CookOffDamage)), postfix: new HarmonyMethod(typeof(ProbeHooks), nameof(Post_CookOffDamage)));
                    harmony.Patch(chance, postfix: new HarmonyMethod(typeof(ProbeHooks), nameof(Post_GetCookOffChance)));
                    AppendLog("; AMC cook-off chance patched");
                }
                else AppendLog("; AMC cook-off chance not found");
            }
            catch (Exception ex)
            {
                amcHookDone = true;
                AppendLog("; AMC hook install failed: " + ex.Message);
                Log.Warning("[RimTestHarness] AMC mode-swap hook not installed: " + ex.Message);
            }
        }

        static void AppendLog(string text)
        {
            if (CeProbe.Available) CeProbe.InstallLog += text; else VanillaProbe.InstallLog += text;
        }

        [ThreadStatic] static int swapOldId; [ThreadStatic] static IntVec3 swapCell; [ThreadStatic] static Map swapMap; [ThreadStatic] static string swapOldDef;
        public static void Pre_ModeSwap(object __instance)
        {
            try
            {
                var comp = (ThingComp)__instance;
                swapOldId = comp.parent?.thingIDNumber ?? -1; swapCell = comp.parent?.Position ?? IntVec3.Invalid; swapMap = comp.parent?.Map; swapOldDef = comp.parent?.def?.defName;
            }
            catch { }
        }
        public static void Post_ModeSwap(object __instance)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; if (store == null) return;
                Thing replacement = null;
                if (swapMap != null && swapCell.IsValid)
                    foreach (var th in swapMap.thingGrid.ThingsListAt(swapCell)) if (th is Building_Turret && th.thingIDNumber != swapOldId) { replacement = th; break; }
                store.PushEvent(new Evt { tick = Tick, type = EvType.mode_swap, id = swapOldId, otherId = replacement?.thingIDNumber ?? -1, x = swapCell.x, z = swapCell.z, detail = swapOldDef + "->" + (replacement?.def?.defName ?? "none") });
                if (replacement != null) lastTurret.Remove(swapOldId);
            }
            catch (Exception ex) { Note("mode_swap hook error: " + ex.Message); }
        }

        // ------------------------------------------------------------ AMC cook-off chance (either probe)

        [ThreadStatic] static int cookTurretId;
        [ThreadStatic] static int cookDepth;
        public static void Pre_CookOffDamage(object __instance)
        {
            cookDepth++;
            try { cookTurretId = ((ThingComp)__instance).parent?.thingIDNumber ?? -1; } catch { cookTurretId = -1; }
        }
        public static void Post_CookOffDamage()
        {
            if (--cookDepth <= 0) { cookDepth = 0; cookTurretId = -1; }
        }

        /// <summary>
        /// cookoff_chance event, one per call of AMC's CompProperties_TurretAmmoCookOff.GetCookOffChance while a run is open:
        /// id = the turret whose comp asked (from its PostPostApplyDamage; -1 when the method was called from elsewhere),
        /// other_id = the hit's instigator, f1 = the chance returned, f2 = the hit's DamageInfo.ArmorPenetrationInt, detail =
        /// damageDef|amount=|dealt=|ammo=|hp=|lethal= (the method's own arguments).
        /// </summary>
        public static void Post_GetCookOffChance(DamageInfo dinfo, float totalDamageDealt, float ammoRatio, float hpPercent, bool isLethal, float __result)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; if (store == null) return;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                store.PushEvent(new Evt
                {
                    tick = Tick, type = EvType.cookoff_chance, id = cookDepth > 0 ? cookTurretId : -1, otherId = dinfo.Instigator?.thingIDNumber ?? -1,
                    f1 = __result, f2 = dinfo.ArmorPenetrationInt,
                    detail = (dinfo.Def?.defName ?? "null") + "|amount=" + dinfo.Amount.ToString("0.###", inv) + "|dealt=" + totalDamageDealt.ToString("0.###", inv)
                        + "|ammo=" + ammoRatio.ToString("0.###", inv) + "|hp=" + hpPercent.ToString("0.###", inv) + "|lethal=" + (isLethal ? "true" : "false"),
                });
            }
            catch (Exception ex) { Note("cookoff_chance hook error: " + ex.Message); }
        }

        // ------------------------------------------------------------ explosions (either probe)

        static bool explosionHookDone;
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Explosion, object> explosionsSeen = new System.Runtime.CompilerServices.ConditionalWeakTable<Explosion, object>();

        /// <summary>
        /// Patches Verse.Explosion.StartExplosion and the StartExplosion that any loaded subclass of Explosion declares
        /// itself with <see cref="Post_StartExplosion"/>, and Verse.DamageWorker.ExplosionStart(Explosion, ...) and every
        /// loaded override of it with <see cref="Post_ExplosionStart"/> (Combat Extended starts its explosions through
        /// code of its own, which reaches the damage worker's ExplosionStart, not Explosion.StartExplosion). Run when
        /// loading has finished (every mod assembly is loaded then) and again from telemetry_start; idempotent; without a
        /// probe nothing is patched. Main thread only.
        /// </summary>
        public static void TryInstallExplosionHook(Harmony harmony)
        {
            if (explosionHookDone || ProbeName == "none" || harmony == null) return;
            explosionHookDone = true;
            try
            {
                var post = new HarmonyMethod(typeof(ProbeHooks), nameof(Post_StartExplosion));
                var postWorker = new HarmonyMethod(typeof(ProbeHooks), nameof(Post_ExplosionStart));
                int n = 0, w = 0;
                foreach (var t in GenTypes.AllTypes)
                {
                    if (t == null) continue;
                    bool explosion = typeof(Explosion).IsAssignableFrom(t), worker = typeof(DamageWorker).IsAssignableFrom(t);
                    if (!explosion && !worker) continue;
                    foreach (var m in AccessTools.GetDeclaredMethods(t))
                    {
                        if (m.IsAbstract) continue;
                        if (explosion && m.Name == nameof(Explosion.StartExplosion)) { harmony.Patch(m, postfix: post); n++; }
                        else if (worker && m.Name == nameof(DamageWorker.ExplosionStart) && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType == typeof(Explosion)) { harmony.Patch(m, postfix: postWorker); w++; }
                    }
                }
                AppendLog("; explosions: " + n + " StartExplosion and " + w + " DamageWorker.ExplosionStart method(s) patched");
            }
            catch (Exception ex)
            {
                AppendLog("; explosion hook install failed: " + ex.Message);
                Log.Warning("[RimTestHarness] explosion hook not installed: " + ex.Message);
            }
        }

        /// <summary>The damage worker's ExplosionStart (the flash, heat and shake every explosion gets, whichever code starts it): as <see cref="Post_StartExplosion"/>.</summary>
        public static void Post_ExplosionStart(Explosion explosion) => Post_StartExplosion(explosion);

        /// <summary>
        /// explosion event, one per explosion that starts while a run is open, written by the first of Explosion.StartExplosion
        /// (or a subclass's own) and the damage worker's ExplosionStart to see it (so one explosion writes one event): id = the explosion thing, other_id = its instigator (-1 none), xz = its cell, f1 =
        /// radius, f2 = damage amount (at the centre), detail = damType|projectile=|weapon=|target=|ap=|shake=|propagation=
        /// |falloff=|neighbours=|class= (target: the intended target's thing id, -1 none; ap: armour penetration at the
        /// centre; shake: screenShakeFactor; class: the explosion's type).
        /// </summary>
        public static void Post_StartExplosion(Explosion __instance)
        {
            if (!TelemetryStore.Active || __instance == null) return;
            try
            {
                var store = Store; if (store == null) return;
                if (explosionsSeen.TryGetValue(__instance, out _)) return;
                explosionsSeen.Add(__instance, null);
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var e = __instance;
                var pos = e.Position;
                store.PushEvent(new Evt
                {
                    tick = Tick, type = EvType.explosion, id = e.thingIDNumber, otherId = e.instigator?.thingIDNumber ?? -1,
                    x = pos.x, z = pos.z, f1 = e.radius, f2 = e.damAmount,
                    detail = (e.damType?.defName ?? "null") + "|projectile=" + (e.projectile?.defName ?? "null") + "|weapon=" + (e.weapon?.defName ?? "null")
                        + "|target=" + (e.intendedTarget?.thingIDNumber ?? -1) + "|ap=" + e.armorPenetration.ToString("0.####", inv)
                        + "|shake=" + e.screenShakeFactor.ToString("0.###", inv) + "|propagation=" + e.propagationSpeed.ToString("0.###", inv)
                        + "|falloff=" + (e.damageFalloff ? "true" : "false") + "|neighbours=" + (e.applyDamageToExplosionCellsNeighbors ? "true" : "false")
                        + "|class=" + e.GetType().Name,
                });
            }
            catch (Exception ex) { Note("explosion hook error: " + ex.Message); }
        }

        public static void Note(string text)
        {
            var store = Store; if (store == null) return;
            store.PushEvent(new Evt { tick = Tick, type = EvType.note, id = -1, otherId = -1, detail = text });
        }
    }
}
