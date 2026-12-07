using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimTestHarness.Telemetry
{
    /// <summary>
    /// Telemetry probe for turrets and projectiles built on the vanilla classes (AMC's Standalone kernel, or plain
    /// vanilla). Installed by HarnessMod only when CeProbe is not Available, so a CE run never carries these patches.
    /// The hook bodies are ProbeHooks' (shared with CeProbe); this class supplies the patch targets and a ProbeReader
    /// over the vanilla fields. No AMC or CE type is referenced.
    ///
    /// Patched (decompiled Assembly-CSharp.dll, RimWorld 1.7):
    ///   Projectile.Launch(Thing, Vector3, LocalTargetInfo, LocalTargetInfo, ProjectileHitFlags, bool, Thing, ThingDef)
    ///       the virtual overload; the 6-argument Launch calls it with Position.ToVector3Shifted()
    ///   Projectile.Tick()  runs every tick (Thing.DoTick). Movement is in TickInterval(delta), which runs only every
    ///       UpdateRateTicks (1 on screen, 15 off screen), so the position sampled here changes in steps off screen.
    ///   Projectile.Impact(Thing hitThing, bool blockedByShield)  subclasses call base.Impact (Bullet.Impact first thing)
    ///   ThingWithComps.Destroy(DestroyMode) prefix, filtered to Projectile (Projectile does not override Destroy)
    ///   Building_TurretGun.Tick() / BeginBurst() / BurstComplete()
    ///   FleckManager.CreateFleck(FleckCreationData) (ProbeHooks.PatchFleck; fleck events)
    ///   Thing.TakeDamage(DamageInfo) prefix and postfix (ProbeHooks.PatchDamage; damage events)
    ///   the backend CompAmmoUser.LoadAmmo(Thing, bool) (AMC Standalone kernel), late: see TryInstallReloadHook
    /// Read: Projectile.ExactPosition (y = def.Altitude, the draw altitude), origin, destination, ticksToImpact,
    ///   StartingTicksToImpact, Launcher, intendedTarget, def.projectile.speed; Building_TurretGun.burstWarmupTicksLeft,
    ///   burstCooldownTicksLeft, top. Per turret type: isReloading if the type has it. Per turret: the magazine through
    ///   TurretCommands.MagCount when the turret is a backend turret (-1 otherwise, or when that turret has no ammo comp).
    /// Reload events: same fields as the CE probe's (ProbeHooks.Post_LoadAmmo); CurMagCount and CurrentAmmo read on the
    ///   backend CompAmmoUser type; the turret holding a gun is a Building_TurretGun on the current map whose gun is it.
    ///   When that LoadAmmo returns bool (the kernel's), only calls that returned true are recorded (Post_LoadAmmoBool).
    /// Values without a vanilla counterpart: shot angle 0; shot rotation = flat heading origin->destination in degrees
    ///   (Vector3.AngleFlat: 0 = +z, clockwise); flight ticks = ceil(StartingTicksToImpact) - ticksToImpact.
    /// </summary>
    public static class VanillaProbe
    {
        public static bool Available;
        public static string InstallLog = "";

        static AccessTools.FieldRef<Projectile, Vector3> fOrigin, fDestination;
        static AccessTools.FieldRef<Projectile, LocalTargetInfo> fUsedTarget;
        static AccessTools.FieldRef<Projectile, int> fTicksToImpact;
        static Func<object, float> gStartingTicksToImpact;
        static AccessTools.FieldRef<Building_TurretGun, int> fWarmup, fCooldown;
        static AccessTools.FieldRef<Building_TurretGun, TurretTop> fTop;
        static Func<object, int> gCompMag;
        static Func<object, Def> gCompCurrentAmmo;
        static bool reloadHookDone;
        static string reloadHookLog = "";

        /// <summary>The install log plus the reload hook's state (waiting, patched or failed).</summary>
        public static string FullLog => InstallLog + reloadHookLog;

        sealed class TurretType
        {
            /// <summary>Derives from the backend turret type (Building_TurretGunCE); null until that type resolves.</summary>
            public bool? IsBackend;
            public Func<object, bool> Reloading;
        }
        static readonly Dictionary<Type, TurretType> turretTypes = new Dictionary<Type, TurretType>();

        // The backend turret type, kept once found. A miss is remembered only until the next telemetry_start, because a
        // by-name lookup that misses scans every loaded type, far too slow to repeat every tick.
        static Type backendTurret;
        static bool backendMissedThisRun;

        static Type BackendTurret()
        {
            if (backendTurret != null || backendMissedThisRun) return backendTurret;
            backendTurret = TurretCommands.BackendType("Building_TurretGunCE");
            backendMissedThisRun = backendTurret == null;
            return backendTurret;
        }

        public static void ResetPerRunState() => backendMissedThisRun = false;

        static TurretType InfoFor(Building_TurretGun t)
        {
            var type = t.GetType();
            if (!turretTypes.TryGetValue(type, out var info))
            {
                info = new TurretType { Reloading = Reflect.GetterOrNull<bool>(type, "isReloading") };
                turretTypes[type] = info;
            }
            if (info.IsBackend == null)
            {
                var b = BackendTurret();
                if (b != null) info.IsBackend = b.IsAssignableFrom(type);
            }
            return info;
        }

        sealed class VanillaReader : ProbeReader
        {
            public override bool IsProjectile(object thing) => thing is Projectile;
            public override Vector3 Position(object proj) => ((Projectile)proj).ExactPosition;
            public override float Speed(object proj) => ((Thing)proj).def.projectile?.speed ?? 0f;
            public override float ShotAngle(object proj) => 0f;
            public override float ShotRotation(object proj) { var p = (Projectile)proj; return (fDestination(p) - fOrigin(p)).AngleFlat(); }
            public override int FlightTicks(object proj) => Mathf.Max(1, Mathf.CeilToInt(gStartingTicksToImpact(proj))) - fTicksToImpact((Projectile)proj);
            public override int TicksToImpact(object proj) => fTicksToImpact((Projectile)proj);
            public override Thing Launcher(object proj) => ((Projectile)proj).Launcher;
            public override LocalTargetInfo IntendedTarget(object proj) => ((Projectile)proj).intendedTarget;
            public override LocalTargetInfo UsedTarget(object proj) => fUsedTarget((Projectile)proj);
            public override int Warmup(object turret) => fWarmup((Building_TurretGun)turret);
            public override int Cooldown(object turret) => fCooldown((Building_TurretGun)turret);
            public override bool Reloading(object turret) { var r = InfoFor((Building_TurretGun)turret).Reloading; return r != null && r(turret); }
            public override int Mag(object turret)
            {
                var t = (Building_TurretGun)turret;
                // Whether a turret has an ammo comp is per turret (its gun's comp), so ask for every turret.
                return InfoFor(t).IsBackend == true ? TurretCommands.MagCount(t) : -1;
            }
            public override TurretTop Top(object turret) => fTop((Building_TurretGun)turret);
            public override int CompMag(object ammoComp) => gCompMag != null ? gCompMag(ammoComp) : -1;
            public override Def CompCurrentAmmo(object ammoComp) => gCompCurrentAmmo?.Invoke(ammoComp);
            public override Thing TurretHoldingGun(Thing gun)
            {
                var map = Find.CurrentMap;
                if (map != null)
                    foreach (var b in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial))
                        if (b is Building_TurretGun bg && bg.gun == gun) return b;
                return null;
            }
        }

        public static void TryInstall(Harmony harmony)
        {
            try
            {
                fOrigin = AccessTools.FieldRefAccess<Projectile, Vector3>("origin");
                fDestination = AccessTools.FieldRefAccess<Projectile, Vector3>("destination");
                fUsedTarget = AccessTools.FieldRefAccess<Projectile, LocalTargetInfo>("usedTarget");
                fTicksToImpact = AccessTools.FieldRefAccess<Projectile, int>("ticksToImpact");
                gStartingTicksToImpact = Reflect.Getter<float>(typeof(Projectile), "StartingTicksToImpact");
                fWarmup = AccessTools.FieldRefAccess<Building_TurretGun, int>("burstWarmupTicksLeft");
                fCooldown = AccessTools.FieldRefAccess<Building_TurretGun, int>("burstCooldownTicksLeft");
                fTop = AccessTools.FieldRefAccess<Building_TurretGun, TurretTop>("top");

                var tProj = typeof(Projectile);
                var tTurret = typeof(Building_TurretGun);
                ProbeHooks.Patch(harmony, AccessTools.Method(tProj, "Launch", new[] { typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo), typeof(LocalTargetInfo), typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef) }), "vanilla", postfix: nameof(ProbeHooks.Post_Launch));
                ProbeHooks.Patch(harmony, AccessTools.DeclaredMethod(tProj, "Tick", Type.EmptyTypes), "vanilla", postfix: nameof(ProbeHooks.Post_ProjTick));
                ProbeHooks.Patch(harmony, AccessTools.DeclaredMethod(tProj, "Impact", new[] { typeof(Thing), typeof(bool) }), "vanilla", postfix: nameof(ProbeHooks.Post_Impact));
                ProbeHooks.Patch(harmony, AccessTools.Method(typeof(ThingWithComps), "Destroy", new[] { typeof(DestroyMode) }), "vanilla", prefix: nameof(ProbeHooks.Pre_Destroy));
                ProbeHooks.Patch(harmony, AccessTools.DeclaredMethod(tTurret, "Tick", Type.EmptyTypes), "vanilla", postfix: nameof(ProbeHooks.Post_TurretTick));
                ProbeHooks.Patch(harmony, AccessTools.DeclaredMethod(tTurret, "BeginBurst", Type.EmptyTypes), "vanilla", postfix: nameof(ProbeHooks.Post_BeginBurst));
                ProbeHooks.Patch(harmony, AccessTools.DeclaredMethod(tTurret, "BurstComplete", Type.EmptyTypes), "vanilla", postfix: nameof(ProbeHooks.Post_BurstComplete));
                ProbeHooks.PatchFleck(harmony, "vanilla");
                ProbeHooks.PatchDamage(harmony, "vanilla");
                ProbeHooks.Reader = new VanillaReader();
                Available = true;
                InstallLog += "vanilla probe installed";
            }
            catch (Exception ex)
            {
                Available = false;
                ProbeHooks.Reader = null;
                InstallLog = "vanilla probe install failed: " + ex;
                Log.Error("[RimTestHarness] " + InstallLog);
            }
        }

        /// <summary>
        /// Patches the backend CompAmmoUser.LoadAmmo(Thing, bool) with ProbeHooks.Post_LoadAmmo once it exists. AMC's kernel
        /// is loaded by AMC's loader mod class at an unordered point, so this is not done from TryInstall: HarnessMod calls it
        /// when loading has finished and telemetry_start calls it again, until it is patched. While the type or the method is
        /// missing it only records that it is waiting (one line in the log). Idempotent once patched; never throws. Main thread.
        /// </summary>
        public static void TryInstallReloadHook(Harmony harmony)
        {
            if (!Available || reloadHookDone || harmony == null) return;
            try
            {
                var tAmmoUser = TurretCommands.BackendType("CompAmmoUser");
                var load = tAmmoUser != null ? AccessTools.Method(tAmmoUser, "LoadAmmo", new[] { typeof(Thing), typeof(bool) }) : null;
                if (load == null)
                {
                    reloadHookLog = "; reload hook waiting: " + (tAmmoUser == null ? "no backend CompAmmoUser type loaded" : tAmmoUser.FullName + " has no LoadAmmo(Thing, bool)");
                    return;
                }
                reloadHookDone = true;
                gCompMag = Reflect.GetterOrNull<int>(tAmmoUser, "CurMagCount");
                gCompCurrentAmmo = Reflect.GetterOrNull<Def>(tAmmoUser, "CurrentAmmo");
                // A LoadAmmo that returns bool reports whether it loaded anything: record only the loads that did.
                bool returnsBool = load.ReturnType == typeof(bool);
                harmony.Patch(load, postfix: new HarmonyMethod(typeof(ProbeHooks), returnsBool ? nameof(ProbeHooks.Post_LoadAmmoBool) : nameof(ProbeHooks.Post_LoadAmmo)));
                reloadHookLog = "; " + tAmmoUser.FullName + ".LoadAmmo patched (reload events" + (returnsBool ? ", when it returns true)" : ")");
            }
            catch (Exception ex)
            {
                reloadHookDone = true;
                reloadHookLog = "; reload hook install failed: " + ex.Message;
                Log.Warning("[RimTestHarness] vanilla probe reload hook not installed: " + ex.Message);
            }
        }
    }
}
