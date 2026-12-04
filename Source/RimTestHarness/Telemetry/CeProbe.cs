using System;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimTestHarness.Telemetry
{
    /// <summary>
    /// Combat Extended telemetry probe. Every CE type is resolved by name; when CE is absent nothing is patched and
    /// Available stays false. The hook bodies are ProbeHooks' (shared with VanillaProbe); this class supplies the patch
    /// targets and a ProbeReader over CE's fields. Hot paths (Tick postfixes) use precompiled field/property accessors
    /// and push structs into ring buffers: no allocation per tick, no Verse.Log.
    ///
    /// Patched (decompiled CombatExtended.dll):
    ///   ProjectileCE.Launch(Thing launcher, Vector2 origin, Thing equipment)        ProjectileCE.cs:883  (the 8-arg Launch at :856 calls it)
    ///   ProjectileCE.Tick()                                                          ProjectileCE.cs:1772
    ///   ProjectileCE.Impact(Thing hitThing)                                          ProjectileCE.cs:2031 (subclasses call base.Impact, e.g. ProjectileCE_Explosive.cs:62)
    ///   ThingWithComps.Destroy(DestroyMode) prefix, filtered to ProjectileCE          Verse/ThingWithComps.cs:323 (ProjectileCE : ThingWithComps, does not override Destroy)
    ///   Building_TurretGunCE.Tick() / BeginBurst() / BurstComplete()                 Building_TurretGunCE.cs:398,633,674
    ///   CompAmmoUser.LoadAmmo(Thing ammo, bool emptyMag)                             CompAmmoUser.cs:798
    ///   AbsolutelyMoreCannons.CompTurretModeSwap.TrySwapMode() (AMC, optional, late)  see ProbeHooks.TryInstallAmcHook
    /// Fields read: exactPosition (private Vector3, backing ExactPosition/Height), shotAngle, shotRotation, shotSpeed,
    ///   FlightTicks, intTicksToImpact, launcher, intendedTarget (ProjectileCE.cs:104-122,66-68,86,100);
    ///   burstWarmupTicksLeft, burstCooldownTicksLeft, isReloading, top (Building_TurretGunCE.cs:28,30,62; TurretTop.CurRotation RimWorld/TurretTop.cs:28)
    /// </summary>
    public static class CeProbe
    {
        public static bool Available;
        public static string InstallLog = "";

        static Type tProj, tTurret, tAmmoUser;
        static AccessTools.FieldRef<object, Vector3> fExactPos;
        static AccessTools.FieldRef<object, float> fShotAngle, fShotRot, fShotSpeed;
        static AccessTools.FieldRef<object, int> fFlightTicks, fTti, fWarmup, fCooldown;
        static AccessTools.FieldRef<object, Thing> fLauncher;
        static AccessTools.FieldRef<object, LocalTargetInfo> fIntendedTarget;
        static AccessTools.FieldRef<object, bool> fIsReloading;
        static Func<object, object> gCompAmmo;
        static Func<object, int> gCurMagCount;
        static Func<object, Def> gCurrentAmmo;
        static Func<object, TurretTop> gTop;
        static Func<object, Thing> gGun;

        static TelemetryStore Store => ProbeHooks.Store;
        static int Tick => ProbeHooks.Tick;
        static void Note(string text) => ProbeHooks.Note(text);

        sealed class CeReader : ProbeReader
        {
            public override bool IsProjectile(object thing) => tProj.IsInstanceOfType(thing);
            public override Vector3 Position(object proj) => fExactPos(proj);
            public override float Speed(object proj) => fShotSpeed(proj);
            public override float ShotAngle(object proj) => fShotAngle(proj);
            public override float ShotRotation(object proj) => fShotRot(proj);
            public override int FlightTicks(object proj) => fFlightTicks(proj);
            public override int TicksToImpact(object proj) => fTti(proj);
            public override Thing Launcher(object proj) => fLauncher(proj);
            public override LocalTargetInfo IntendedTarget(object proj) => fIntendedTarget(proj);
            public override int Warmup(object turret) => fWarmup(turret);
            public override int Cooldown(object turret) => fCooldown(turret);
            public override bool Reloading(object turret) => fIsReloading(turret);
            public override int Mag(object turret)
            {
                var ammo = gCompAmmo(turret);
                return ammo != null && gCurMagCount != null ? gCurMagCount(ammo) : -1;
            }
            public override TurretTop Top(object turret) => gTop(turret);
        }

        public static void TryInstall(Harmony harmony)
        {
            tProj = Reflect.T("CombatExtended.ProjectileCE");
            tTurret = Reflect.T("CombatExtended.Building_TurretGunCE");
            tAmmoUser = Reflect.T("CombatExtended.CompAmmoUser");
            if (tProj == null || tTurret == null)
            {
                InstallLog = "CombatExtended types not found; probe disabled";
                return;
            }
            try
            {
                fExactPos = AccessTools.FieldRefAccess<Vector3>(tProj, "exactPosition");
                fShotAngle = AccessTools.FieldRefAccess<float>(tProj, "shotAngle");
                fShotRot = AccessTools.FieldRefAccess<float>(tProj, "shotRotation");
                fShotSpeed = AccessTools.FieldRefAccess<float>(tProj, "shotSpeed");
                fFlightTicks = AccessTools.FieldRefAccess<int>(tProj, "FlightTicks");
                fTti = AccessTools.FieldRefAccess<int>(tProj, "intTicksToImpact");
                fLauncher = AccessTools.FieldRefAccess<Thing>(tProj, "launcher");
                fIntendedTarget = AccessTools.FieldRefAccess<LocalTargetInfo>(tProj, "intendedTarget");
                fWarmup = AccessTools.FieldRefAccess<int>(tTurret, "burstWarmupTicksLeft");
                fCooldown = AccessTools.FieldRefAccess<int>(tTurret, "burstCooldownTicksLeft");
                fIsReloading = AccessTools.FieldRefAccess<bool>(tTurret, "isReloading");
                gCompAmmo = Reflect.Getter<object>(tTurret, "CompAmmo");
                gTop = Reflect.Getter<TurretTop>(tTurret, "top");
                gGun = Reflect.GetterOrNull<Thing>(tTurret, "Gun");
                if (tAmmoUser != null)
                {
                    gCurMagCount = Reflect.Getter<int>(tAmmoUser, "CurMagCount");
                    gCurrentAmmo = Reflect.Getter<Def>(tAmmoUser, "CurrentAmmo");
                }

                ProbeHooks.Patch(harmony, AccessTools.Method(tProj, "Launch", new[] { typeof(Thing), typeof(Vector2), typeof(Thing) }), "CE", postfix: nameof(ProbeHooks.Post_Launch));
                ProbeHooks.Patch(harmony, AccessTools.Method(tProj, "Tick", Type.EmptyTypes), "CE", postfix: nameof(ProbeHooks.Post_ProjTick));
                ProbeHooks.Patch(harmony, AccessTools.Method(tProj, "Impact", new[] { typeof(Thing) }), "CE", postfix: nameof(ProbeHooks.Post_Impact));
                ProbeHooks.Patch(harmony, AccessTools.Method(typeof(ThingWithComps), "Destroy", new[] { typeof(DestroyMode) }), "CE", prefix: nameof(ProbeHooks.Pre_Destroy));
                ProbeHooks.Patch(harmony, AccessTools.Method(tTurret, "Tick", Type.EmptyTypes), "CE", postfix: nameof(ProbeHooks.Post_TurretTick));
                ProbeHooks.Patch(harmony, AccessTools.Method(tTurret, "BeginBurst", Type.EmptyTypes), "CE", postfix: nameof(ProbeHooks.Post_BeginBurst));
                ProbeHooks.Patch(harmony, AccessTools.Method(tTurret, "BurstComplete", Type.EmptyTypes), "CE", postfix: nameof(ProbeHooks.Post_BurstComplete));
                if (tAmmoUser != null)
                {
                    var load = AccessTools.Method(tAmmoUser, "LoadAmmo", new[] { typeof(Thing), typeof(bool) }) ?? throw new MissingMethodException("CE probe: target method missing for Post_LoadAmmo");
                    harmony.Patch(load, postfix: new HarmonyMethod(typeof(CeProbe), nameof(Post_LoadAmmo)));
                }
                ProbeHooks.Reader = new CeReader();
                Available = true;
                InstallLog += "CE probe installed";
            }
            catch (Exception ex)
            {
                Available = false;
                ProbeHooks.Reader = null;
                InstallLog = "CE probe install failed: " + ex;
                Log.Error("[RimTestHarness] " + InstallLog);
            }
        }

        public static void Post_LoadAmmo(object __instance)
        {
            if (!TelemetryStore.Active) return;
            try
            {
                var store = Store; if (store == null) return;
                var comp = (ThingComp)__instance;
                var gun = comp.parent;
                // The CompAmmoUser lives on the turret's gun thing; find the turret holding it, if any.
                Thing holder = gun;
                int turretId = -1;
                if (gun != null && !gun.Spawned)
                {
                    var map = Find.CurrentMap;
                    // Cheap heuristic: a Building_TurretGun whose gun == this comp's parent.
                    if (map != null && gGun != null)
                        foreach (var b in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial))
                            if (tTurret.IsInstanceOfType(b) && gGun(b) == gun) { holder = b; turretId = b.thingIDNumber; break; }
                }
                int mag = gCurMagCount != null ? gCurMagCount(__instance) : -1;
                var ammoDef = gCurrentAmmo?.Invoke(__instance);
                store.PushEvent(new Evt { tick = Tick, type = EvType.reload, id = turretId >= 0 ? turretId : (gun?.thingIDNumber ?? -1), otherId = gun?.thingIDNumber ?? -1, f1 = mag, x = holder?.Position.x ?? 0, z = holder?.Position.z ?? 0, detail = (ammoDef?.defName ?? "?") + "|gun=" + (gun?.def?.defName ?? "?") });
            }
            catch (Exception ex) { Note("reload hook error: " + ex.Message); }
        }
    }
}
