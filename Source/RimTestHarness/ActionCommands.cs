using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimTestHarness
{
    /// <summary>
    /// Commands that do something to the game: damage_thing, ignite_thing, pawn_hold, pawn_down, set_roof, clear_area, designate_cells,
    /// set_guest_status, launch_projectile.
    /// The Harmony patches they need (the damage watch, the hold) are installed on first use, so a run that never calls
    /// them carries none of them.
    /// </summary>
    public static class ActionCommands
    {
        public static void RegisterAll()
        {
            Commands.Register("damage_thing", "Thing.TakeDamage with a DamageInfo of any DamageDef. args: id, def (DamageDef), amount, armorPenetration (the def's default, else 0), instigatorId, angle (-1). Returns hpBefore, hpAfter (null for a pawn), absorbed, destroyed, totalDamageDealt, and for a pawn healthBefore/After, downed, dead", a =>
            {
                var t = Commands.ReqThing(a);
                var defName = a.Req("def");
                var ddef = DefDatabase<DamageDef>.GetNamedSilentFail(defName) ?? throw new CommandException("no DamageDef " + defName);
                if (!a.Has("amount")) throw new CommandException("missing argument 'amount'");
                float amount = a.Float("amount", 0f);
                float ap = a.Has("armorPenetration") ? a.Float("armorPenetration", 0f) : Math.Max(0f, ddef.defaultArmorPenetration);
                Thing instigator = a.Has("instigatorId") ? Commands.ReqThing(a, "instigatorId") : null;
                float angle = a.Float("angle", -1f);
                var pawn = t as Pawn;
                int? hpBefore = t.def.useHitPoints ? t.HitPoints : (int?)null;
                float? healthBefore = pawn?.health?.summaryHealth?.SummaryHealthPercent;
                var dinfo = new DamageInfo(ddef, amount, ap, angle, instigator);
                var result = DamageWatch.TakeDamage(t, dinfo, out bool applied);
                return new Dictionary<string, object>
                {
                    ["id"] = t.thingIDNumber,
                    ["def"] = t.def.defName,
                    ["damageDef"] = ddef.defName,
                    ["amount"] = amount,
                    ["armorPenetration"] = ap,
                    ["hpBefore"] = hpBefore,
                    ["hpAfter"] = t.def.useHitPoints ? t.HitPoints : (int?)null,
                    // The damage worker's Apply was never reached: PreApplyDamage absorbed it (a shield, a comp), the amount
                    // was 0, or a mod's patch on TakeDamage stopped it.
                    ["absorbed"] = !applied,
                    ["destroyed"] = t.Destroyed,
                    ["totalDamageDealt"] = result?.totalDamageDealt ?? 0f,
                    ["deflected"] = result?.deflected ?? false,
                    ["healthBefore"] = healthBefore,
                    ["healthAfter"] = pawn?.health?.summaryHealth?.SummaryHealthPercent,
                    ["downed"] = pawn != null ? pawn.Downed : (bool?)null,
                    ["dead"] = pawn != null ? pawn.Dead : (bool?)null,
                };
            });

            Commands.Register("ignite_thing", "Set a thing on fire with the game's FireUtility: TryAttachFire for a thing that can carry a fire (a pawn), else TryStartFireIn on the cells under it (its position first). args: id, size (fire size, 1). Returns how (attached, started, none), cell, burning (Thing.IsBurning: a fire on it or under it)", a =>
            {
                var t = Commands.ReqThing(a);
                float size = a.Float("size", 1f);
                string how = "none";
                IntVec3? cell = null;
                if (t.CanEverAttachFire())
                {
                    t.TryAttachFire(size, null);
                    how = "attached";
                }
                else
                {
                    var map = t.Map;
                    var cells = new List<IntVec3> { t.Position };
                    foreach (var c in t.OccupiedRect()) if (c != t.Position) cells.Add(c);
                    foreach (var c in cells)
                    {
                        if (!FireUtility.TryStartFireIn(c, map, size, null)) continue;
                        how = "started"; cell = c;
                        break;
                    }
                }
                bool burning = t.IsBurning();
                var r = new Dictionary<string, object> { ["id"] = t.thingIDNumber, ["def"] = t.def.defName, ["how"] = how, ["burning"] = burning };
                if (cell.HasValue) r["cell"] = Commands.Cell(cell.Value);
                if (how == "none") r["reason"] = "no fire could be attached or started: FireUtility.ChanceToStartFireIn is 0 under it (nothing there, terrain included, is flammable) or a fire is already there";
                return r;
            });

            Commands.Register("pawn_hold", "Hold a pawn on its cell for ticks: every job it would start becomes a Wait job, and it starts no verb (attack) and no mental state. Released after ticks, or at once with ticks 0, or when it is downed, killed or despawned. args: id, ticks", a =>
            {
                var p = Commands.ReqPawn(a, "id");
                int ticks = a.ReqInt("ticks");
                if (ticks < 0) throw new CommandException("ticks must be >= 0 (0 releases)");
                if (ticks == 0)
                {
                    bool released = PawnHold.Release(p);
                    return new { id = p.thingIDNumber, held = false, released, curJob = p.CurJobDef?.defName };
                }
                if (p.Dead || p.Downed) throw new CommandException($"pawn {p.thingIDNumber} is {(p.Dead ? "dead" : "downed")}; only a standing pawn can be held");
                var hold = PawnHold.Start(p, ticks);
                return new { id = p.thingIDNumber, held = true, cell = Commands.Cell(hold.Cell), untilTick = hold.Until, curJob = p.CurJobDef?.defName };
            });

            Commands.Register("pawn_down", "Down a pawn without killing it, for good: releases any pawn_hold, then HealthUtility.DamageUntilDowned (the game's 'Damage until down' debug action) without bleeding wounds; the pawn is then kept down (the game's MakeUndowned is skipped for it). args: id. Returns downed, dead, keptDown", a =>
            {
                var p = Commands.ReqPawn(a, "id");
                if (p.Dead) throw new CommandException($"pawn {p.thingIDNumber} is dead");
                bool released = PawnHold.Release(p);
                HealthUtility.DamageUntilDowned(p, allowBleedingWounds: false);
                // DamageUntilDowned stops at the first downing; a pawn downed by pain shock with its pain right at the
                // threshold stands up again as soon as natural healing takes the pain under it (seen a few hundred ticks
                // later). Kept down, the pawn stays exactly as the downing left it (awake, in pain shock) but never gets up.
                bool kept = p.Downed && !p.Dead && PawnKeptDown.Keep(p);
                return new { id = p.thingIDNumber, downed = p.Downed, dead = p.Dead, releasedHold = released, keptDown = kept, health = p.health?.summaryHealth?.SummaryHealthPercent };
            });

            Commands.Register("set_roof", "Set or clear the roof of the cells within radius of a cell (RoofGrid.SetRoof; no collapse check, so a roof stays without support). args: x, z, radius (0: the cell only), roof (a RoofDef name, e.g. RoofRockThick, or none), mapId. Returns the cells changed, each with its roof read back", a =>
            {
                var map = Commands.MapArg(a);
                var center = Commands.CellArg(a, map);
                var roofName = a.Req("roof");
                RoofDef roof = null;
                if (!string.Equals(roofName, "none", StringComparison.OrdinalIgnoreCase))
                    roof = DefDatabase<RoofDef>.GetNamedSilentFail(roofName) ?? throw new CommandException("no RoofDef " + roofName + " (or none)");
                float radius = a.Float("radius", 0f);
                if (radius < 0f) throw new CommandException("radius must be >= 0");
                var cells = new List<object>();
                foreach (var c in GenRadial.RadialCellsAround(center, radius, useCenter: true))
                {
                    if (!c.InBounds(map)) continue;
                    map.roofGrid.SetRoof(c, roof);
                    var now = map.roofGrid.RoofAt(c);
                    cells.Add(new { x = c.x, z = c.z, roof = now?.defName, thick = now?.isThickRoof ?? false });
                }
                return new { count = cells.Count, cells };
            });

            Commands.Register("clear_area", "Clear a rectangle for a test range: removes roofs, destroys every thing that is not a pawn (pawns too unless keepPawns), removes fog and, with terrain, sets that terrain on every cell. args: x, z (the south-west cell), w, h, terrain (a TerrainDef name), keepPawns (true), mapId. Returns cells, thingsDestroyed, roofsRemoved, terrainSet", a =>
            {
                var map = Commands.MapArg(a);
                int x0 = a.ReqInt("x"), z0 = a.ReqInt("z"), w = a.ReqInt("w"), h = a.ReqInt("h");
                if (w < 1 || h < 1) throw new CommandException("w and h must be at least 1");
                TerrainDef terrain = null;
                var terrainName = a.Str("terrain");
                if (terrainName != null)
                    terrain = DefDatabase<TerrainDef>.GetNamedSilentFail(terrainName) ?? throw new CommandException("no TerrainDef " + terrainName);
                bool keepPawns = a.Bool("keepPawns", true);
                // Every cell is checked before anything changes; cells run row by row from the south-west corner.
                var cells = new List<IntVec3>(w * h);
                for (int z = z0; z < z0 + h; z++)
                    for (int x = x0; x < x0 + w; x++)
                    {
                        var c = new IntVec3(x, 0, z);
                        if (!c.InBounds(map)) throw new CommandException($"cell ({x}, {z}) is outside map {map.uniqueID} ({map.Size.x}x{map.Size.z})");
                        cells.Add(c);
                    }
                // Roofs first, so a support destroyed below leaves no roof to collapse.
                int roofs = 0;
                foreach (var c in cells)
                {
                    if (map.roofGrid.RoofAt(c) == null) continue;
                    map.roofGrid.SetRoof(c, null);
                    roofs++;
                }
                // A thing on several cells is destroyed once, even if it reaches outside the rectangle. A def that cannot
                // be destroyed (def.destroyable false) is left where it is.
                var doomed = new HashSet<Thing>();
                foreach (var c in cells)
                {
                    var list = c.GetThingList(map);
                    for (int i = 0; i < list.Count; i++)
                    {
                        var t = list[i];
                        if (t is Pawn && keepPawns) continue;
                        if (t.def.destroyable) doomed.Add(t);
                    }
                }
                int destroyed = 0;
                foreach (var t in doomed)
                {
                    if (t.Destroyed) continue;
                    t.Destroy(DestroyMode.Vanish);
                    destroyed++;
                }
                int terrainSet = 0;
                foreach (var c in cells)
                {
                    if (map.fogGrid.IsFogged(c)) map.fogGrid.Unfog(c);
                    if (terrain != null) { map.terrainGrid.SetTerrain(c, terrain); terrainSet++; }
                }
                return new { cells = cells.Count, thingsDestroyed = destroyed, roofsRemoved = roofs, terrainSet };
            });

            Commands.Register("designate_cells", "Use a cell tool of the architect menu (a Designator) on a rectangle, as a player dragging it would: the tool is looked up among the resolved designators of every DesignationCategoryDef (dropdown entries too), so a tool that is in no menu is an error; each cell inside the map is asked CanDesignateCell and, when accepted, given to DesignateSingleCell. A cell outside the map is refused without asking. args: designator (the tool's class, simple or full name), x, z (the south-west cell), w, h, mapId (must be the map on screen: a tool acts on Find.CurrentMap). Returns designator (full class name), category (the menu's def name), accepted, refused", a =>
            {
                var map = Commands.MapArg(a);
                if (map != Find.CurrentMap) throw new CommandException($"map {map.uniqueID} is not the map on screen; a designator acts on Find.CurrentMap");
                var name = a.Req("designator");
                int x0 = a.ReqInt("x"), z0 = a.ReqInt("z"), w = a.ReqInt("w"), h = a.ReqInt("h");
                if (w < 1 || h < 1) throw new CommandException("w and h must be at least 1");
                Designator tool = null;
                DesignationCategoryDef category = null;
                foreach (var cat in DefDatabase<DesignationCategoryDef>.AllDefsListForReading)
                {
                    foreach (var top in cat.AllResolvedDesignators)
                    {
                        IEnumerable<Designator> entries = top is Designator_Dropdown dd ? dd.Elements : new[] { top };
                        foreach (var d in entries)
                        {
                            var type = d.GetType();
                            if (type.Name != name && type.FullName != name) continue;
                            tool = d;
                            category = cat;
                            break;
                        }
                        if (tool != null) break;
                    }
                    if (tool != null) break;
                }
                if (tool == null) throw new CommandException("no designator of class " + name + " in any DesignationCategoryDef");
                int accepted = 0, refused = 0;
                for (int z = z0; z < z0 + h; z++)
                    for (int x = x0; x < x0 + w; x++)
                    {
                        var c = new IntVec3(x, 0, z);
                        if (!c.InBounds(map) || !tool.CanDesignateCell(c).Accepted) { refused++; continue; }
                        tool.DesignateSingleCell(c);
                        accepted++;
                    }
                return new { designator = tool.GetType().FullName, category = category.defName, accepted, refused };
            });

            Commands.Register("set_guest_status","Make a pawn a prisoner, guest or slave of a faction, or none of these (Pawn_GuestTracker.SetGuestStatus). args: id, status (Prisoner, Guest, Slave or none), faction (player, or a faction def name or name; not used for none). Returns isPrisoner, isSlave, hostFaction, hostileToPlayer", a =>
            {
                var p = Commands.ReqPawn(a, "id");
                if (p.guest == null) throw new CommandException($"pawn {p.thingIDNumber} has no guest tracker");
                var statusName = a.Req("status");
                if (string.Equals(statusName, "none", StringComparison.OrdinalIgnoreCase))
                {
                    p.guest.SetGuestStatus(null);
                }
                else
                {
                    if (!Enum.TryParse(statusName, ignoreCase: true, out GuestStatus status))
                        throw new CommandException($"unknown status {statusName}; one of {string.Join(", ", Enum.GetNames(typeof(GuestStatus)))}, none");
                    var factionArg = a.Str("faction") ?? "player";
                    Faction faction = string.Equals(factionArg, "player", StringComparison.OrdinalIgnoreCase)
                        ? Faction.OfPlayer
                        : Find.FactionManager.AllFactions.FirstOrDefault(f => f.def.defName == factionArg || f.Name == factionArg)
                          ?? throw new CommandException("no faction " + factionArg);
                    if (p.Faction == faction) throw new CommandException($"pawn {p.thingIDNumber} belongs to {faction.Name}; it cannot be its {status}");
                    p.guest.SetGuestStatus(faction, status);
                }
                return new { id = p.thingIDNumber, isPrisoner = p.IsPrisoner, isSlave = p.IsSlave, hostFaction = p.HostFaction?.Name, hostileToPlayer = p.HostileTo(Faction.OfPlayer) };
            });

            Commands.Register("launch_projectile", "Spawn a projectile of a def at a cell and launch it at another cell or at a thing, as its class flies. Verse.Projectile classes (vanilla, AMC kernel): Projectile.Launch(launcher, cell centre, target, target, hit flags All, or the ProjectileHitFlags named in hitFlags, e.g. [IntendedTarget, NonTargetPawns] as a pawn's aimed on-target shot has; the result's hitFlags reads them back). Combat Extended's ProjectileCE (hitFlags ignored, null in the result): ProjectileCE.Launch(launcher, cell centre, shot angle, shot rotation, height, def speed) with the angle and rotation the projectile's own trajectory worker gives (ShotAngle, ShotRotation) from (cell centre, height) to (target position, targetHeight), and intendedTarget set to the target. args: def, x, z, tx/tz or targetId, launcherId (none), height (CE: 1), targetHeight (CE: 0), mapId. Returns the projectile's id", a =>
            {
                var map = Commands.MapArg(a);
                var defName = a.Req("def");
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName) ?? throw new CommandException("no ThingDef " + defName);
                var cls = def.thingClass;
                bool ce = cls != null && IsCeProjectile(cls);
                if (cls == null || (!typeof(Projectile).IsAssignableFrom(cls) && !ce))
                    throw new CommandException($"{def.defName} is a {cls?.FullName ?? "null class"}, neither a Verse.Projectile nor a Combat Extended ProjectileCE");
                var from = Commands.CellArg(a, map);
                Thing targetThing = a.Has("targetId") ? Commands.ReqThing(a, "targetId") : null;
                var to = targetThing != null ? targetThing.Position : Commands.CellArg(a, map, "tx", "tz");
                Thing launcher = a.Has("launcherId") ? Commands.ReqThing(a, "launcherId") : null;
                var target = targetThing != null ? new LocalTargetInfo(targetThing) : new LocalTargetInfo(to);
                var thing = GenSpawn.Spawn(ThingMaker.MakeThing(def), from, map);
                object angle = null, rotation = null;
                object hitFlagsOut = null;
                if (!ce)
                {
                    var flags = ProjectileHitFlags.All;
                    var names = a.StrList("hitFlags");
                    if (names != null && names.Length > 0)
                    {
                        flags = ProjectileHitFlags.None;
                        foreach (var n in names)
                        {
                            if (!Enum.TryParse(n, false, out ProjectileHitFlags f) || !Enum.IsDefined(typeof(ProjectileHitFlags), f))
                                throw new CommandException($"no ProjectileHitFlags {n}");
                            flags |= f;
                        }
                    }
                    ((Projectile)thing).Launch(launcher, from.ToVector3Shifted(), target, target, flags, false, null, null);
                    hitFlagsOut = ((Projectile)thing).HitFlags.ToString();
                }
                else
                {
                    float height = a.Float("height", 1f), targetHeight = a.Float("targetHeight", 0f);
                    var o = new Vector2(from.x + 0.5f, from.z + 0.5f);
                    var tp = targetThing != null ? targetThing.DrawPos : to.ToVector3Shifted();
                    var src = new Vector3(o.x, height, o.y);
                    var dst = new Vector3(tp.x, targetHeight, tp.z);
                    var t = thing.GetType();
                    var worker = AccessTools.Property(t, "TrajectoryWorker")?.GetValue(thing) ?? throw new CommandException("ProjectileCE has no TrajectoryWorker");
                    var wt = worker.GetType();
                    float shotAngle = (float)AccessTools.Method(wt, "ShotAngle").Invoke(worker, new object[] { def.projectile, src, dst, null });
                    float shotRotation = (float)AccessTools.Method(wt, "ShotRotation").Invoke(worker, new object[] { def.projectile, src, dst });
                    AccessTools.Field(t, "intendedTarget").SetValue(thing, target);
                    var launch = AccessTools.Method(t, "Launch", new[] { typeof(Thing), typeof(Vector2), typeof(float), typeof(float), typeof(float), typeof(float), typeof(Thing), typeof(float) })
                        ?? throw new CommandException("ProjectileCE has no 8-argument Launch");
                    launch.Invoke(thing, new object[] { launcher, o, shotAngle, shotRotation, height, -1f, null, -1f });
                    angle = shotAngle; rotation = shotRotation;
                }
                return new { id = thing.thingIDNumber, def = def.defName, @class = thing.GetType().FullName, from = Commands.Cell(from), to = Commands.Cell(to), targetId = targetThing?.thingIDNumber ?? -1, launcherId = launcher?.thingIDNumber ?? -1, shotAngle = angle, shotRotation = rotation, hitFlags = hitFlagsOut };
            });

            Commands.Register("shot_report", "The game's own shot report (ShotReport.HitReportFor) of a caster's ranged verb at a target, as the hover tooltip and a vanilla verb's shot use it. args: casterId (a pawn: its attack verb for the target; a turret: its AttackVerb), targetId. Returns {verb, aimOnTargetChance, passCoverChance, totalHitChance, covers: [{id, def, blockChance}]}", a =>
            {
                var caster = Commands.ReqThing(a, "casterId");
                var target = Commands.ReqThing(a, "targetId");
                Verb verb = caster is Pawn pawn ? pawn.TryGetAttackVerb(target, true) : (caster as Building_Turret)?.AttackVerb;
                if (verb == null) throw new CommandException($"{caster.def.defName} has no attack verb for {target.def.defName}");
                var report = ShotReport.HitReportFor(caster, verb, target);
                var list = AccessTools.Field(typeof(ShotReport), "covers").GetValue(report) as List<CoverInfo> ?? new List<CoverInfo>();
                return new
                {
                    verb = verb.GetType().FullName,
                    aimOnTargetChance = report.AimOnTargetChance,
                    passCoverChance = report.PassCoverChance,
                    totalHitChance = report.TotalEstimatedHitChance,
                    covers = list.Select(c => new { id = c.Thing?.thingIDNumber ?? -1, def = c.Thing?.def?.defName, blockChance = c.BlockChance }).ToList(),
                };
            });

            Commands.Register("pawn_apparel", "Strips a pawn's worn apparel and/or dresses it. args: id, strip (false: destroys every worn apparel), wear (list of apparel ThingDef names, made of their default stuff and worn with Pawn_ApparelTracker.Wear, replacing what covers the same layers). Returns {id, worn: [defs]}", a =>
            {
                var pawn = Commands.ReqThing(a) as Pawn ?? throw new CommandException("not a pawn");
                if (pawn.apparel == null) throw new CommandException($"{pawn.def.defName} wears no apparel");
                if (a.Bool("strip", false))
                    foreach (var ap in pawn.apparel.WornApparel.ToList()) { pawn.apparel.Remove(ap); ap.Destroy(); }
                foreach (var name in a.StrList("wear") ?? new string[0])
                {
                    var d = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                    if (d == null || !d.IsApparel) throw new CommandException($"no apparel ThingDef {name}");
                    var ap = (Apparel)ThingMaker.MakeThing(d, d.MadeFromStuff ? GenStuff.DefaultStuffFor(d) : null);
                    pawn.apparel.Wear(ap, true);
                }
                return new { id = pawn.thingIDNumber, worn = pawn.apparel.WornApparel.Select(x => x.def.defName).ToList() };
            });

            Commands.Register("spawn_drop_pod", "Spawn an incoming DropPodIncoming carrying a generated pawn at a cell. args: x, z, faction (player|hostile|defName, default hostile), ticksToImpact (int, default 180), mapId. Returns {id, def, ticksToImpact, pawnId, faction}", a =>
            {
                var map = Commands.MapArg(a);
                var cell = Commands.CellArg(a, map);
                var defEnemy = Find.FactionManager.RandomEnemyFaction(allowHidden: false, allowDefeated: false, allowNonHumanlike: false)
                    ?? Find.FactionManager.RandomEnemyFaction();
                var faction = Commands.FactionArg(a, "faction", defEnemy ?? Faction.OfPlayer);
                int ticksToImpact = Math.Max(1, a.Int("ticksToImpact", 180));
                var kind = faction?.RandomPawnKind()
                    ?? DefDatabase<PawnKindDef>.GetNamedSilentFail("SpaceRefugee")
                    ?? DefDatabase<PawnKindDef>.AllDefs.FirstOrDefault(k => k.RaceProps?.Humanlike == true)
                    ?? throw new CommandException("no PawnKindDef available for drop pod");
                var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                    kind, faction, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true,
                    allowDead: false, allowDowned: false));
                var info = new ActiveTransporterInfo();
                info.innerContainer.TryAdd(pawn);
                info.openDelay = 110;
                info.leaveSlag = true;
                DropPodUtility.MakeDropPodAt(cell, map, info, faction);
                var pod = cell.GetThingList(map).OfType<DropPodIncoming>().LastOrDefault()
                    ?? throw new CommandException($"DropPodIncoming was not spawned at ({cell.x}, {cell.z})");
                pod.ticksToImpact = ticksToImpact;
                return new
                {
                    id = pod.thingIDNumber,
                    def = pod.def.defName,
                    ticksToImpact = pod.ticksToImpact,
                    pawnId = pawn.thingIDNumber,
                    faction = faction?.Name,
                };
            });
        }

        static bool IsCeProjectile(Type t)
        {
            for (var b = t; b != null; b = b.BaseType) if (b.FullName == "CombatExtended.ProjectileCE") return true;
            return false;
        }

        /// <summary>
        /// Calls Thing.TakeDamage and reports whether the damage worker's Apply ran: a prefix on the worker type's Apply
        /// (installed once per type) sets a flag while a damage_thing call is in progress.
        /// </summary>
        static class DamageWatch
        {
            static readonly HashSet<System.Reflection.MethodBase> patched = new HashSet<System.Reflection.MethodBase>();
            static bool watching, applied;

            public static DamageWorker.DamageResult TakeDamage(Thing t, DamageInfo dinfo, out bool wasApplied)
            {
                var worker = dinfo.Def.Worker;
                var apply = AccessTools.Method(worker.GetType(), nameof(DamageWorker.Apply), new[] { typeof(DamageInfo), typeof(Thing) })
                    ?? throw new CommandException($"{worker.GetType().FullName} has no Apply(DamageInfo, Thing)");
                // A worker type that inherits Apply (DamageWorker_Blunt inherits DamageWorker_AddInjury's) gets the method
                // as seen from the subclass, which Harmony refuses to patch: patch the declaring type's own method.
                apply = AccessTools.DeclaredMethod(apply.DeclaringType, nameof(DamageWorker.Apply), new[] { typeof(DamageInfo), typeof(Thing) }) ?? apply;
                if (patched.Add(apply))
                    HarnessMod.Harmony.Patch(apply, prefix: new HarmonyMethod(typeof(DamageWatch), nameof(Pre_Apply)));
                watching = true; applied = false;
                try { return t.TakeDamage(dinfo); }
                finally { watching = false; wasApplied = applied; }
            }

            public static void Pre_Apply() { if (watching) applied = true; }
        }
    }

    /// <summary>
    /// pawn_hold: a held pawn's every StartJob is replaced by its hold job (a Wait job on its cell, which never expires),
    /// or skipped while that job runs; Verb.TryStartCastOn (every ranged and melee attack, Combat Extended's verbs included:
    /// they call the base) and MentalStateHandler.TryStartMentalState return false for it. A postfix on
    /// TickManager.DoSingleTick releases holds that ran out or whose pawn is downed, dead or gone. Patched on first use.
    /// </summary>
    /// <summary>
    /// Pawns pawn_down keeps down: a prefix on the game's private <c>Pawn_HealthTracker.MakeUndowned</c> (the only way a
    /// downed pawn gets up) skips it for them, so nothing else about the pawn changes. Patched on first use. A pawn is kept
    /// down until it dies or the game ends; there is no command to let it up.
    /// </summary>
    public static class PawnKeptDown
    {
        static readonly HashSet<Pawn> kept = new HashSet<Pawn>();
        static bool patched;

        public static bool Keep(Pawn p)
        {
            EnsurePatched();
            kept.RemoveWhere(x => x.Dead || x.Destroyed);
            kept.Add(p);
            return true;
        }

        static void EnsurePatched()
        {
            if (patched) return;
            var target = AccessTools.Method(typeof(Pawn_HealthTracker), "MakeUndowned") ?? throw new CommandException("Pawn_HealthTracker.MakeUndowned not found");
            HarnessMod.Harmony.Patch(target, prefix: new HarmonyMethod(typeof(PawnKeptDown), nameof(MakeUndownedPrefix)));
            patched = true;
        }

        static bool MakeUndownedPrefix(Pawn ___pawn) => !kept.Contains(___pawn);
    }

    public static class PawnHold
    {
        public sealed class Hold
        {
            public Pawn Pawn;
            public IntVec3 Cell;
            public int Until;
            public Job Job;
            public int JobLoadId;
        }

        static readonly Dictionary<int, Hold> holds = new Dictionary<int, Hold>();
        static readonly List<Hold> ending = new List<Hold>();
        static bool patched;

        static int Now => Find.TickManager?.TicksGame ?? 0;

        public static Hold Start(Pawn p, int ticks)
        {
            EnsurePatched();
            if (!holds.TryGetValue(p.thingIDNumber, out var hold) || hold.Pawn != p)
            {
                hold = new Hold { Pawn = p };
                holds[p.thingIDNumber] = hold;
            }
            hold.Cell = p.Position;
            hold.Until = Now + ticks;
            // Registered first, so anything the steps below start goes through the hold.
            p.MentalState?.RecoverFromState();
            p.jobs?.ClearQueuedJobs();
            p.pather?.StopDead();
            p.stances?.CancelBusyStanceHard();
            if (p.verbTracker?.AllVerbs != null) foreach (var v in p.verbTracker.AllVerbs) v.Reset();
            if (p.equipment != null) foreach (var v in p.equipment.AllEquipmentVerbs) v.Reset();
            if (!IsHoldJob(hold, p.CurJob))
            {
                NewHoldJob(hold);
                p.jobs.StartJob(hold.Job, JobCondition.InterruptForced);
            }
            return hold;
        }

        /// <summary>Ends a pawn's hold (its hold job too, so it picks a job of its own). False when it was not held.</summary>
        public static bool Release(Pawn p)
        {
            if (!holds.TryGetValue(p.thingIDNumber, out var hold) || hold.Pawn != p) return false;
            End(hold, endJob: true);
            return true;
        }

        static void End(Hold hold, bool endJob)
        {
            holds.Remove(hold.Pawn.thingIDNumber);
            var p = hold.Pawn;
            if (endJob && InCurrentGame(p) && !p.Dead && IsHoldJob(hold, p.CurJob)) p.jobs.EndCurrentJob(JobCondition.InterruptForced);
        }

        // A pawn of an earlier game (a new game was started while it was held) still reads as spawned, and its Map (looked
        // up by index) is a map of the new game, which does not list it; its hold ends without touching it (its faction
        // has no relations in the new game).
        static bool InCurrentGame(Pawn p) => p.Spawned && p.Map != null && System.Linq.Enumerable.Contains(p.Map.mapPawns.AllPawnsSpawned, p);

        static bool Active(Hold h) => InCurrentGame(h.Pawn) && !h.Pawn.Dead && !h.Pawn.Downed && Now < h.Until;

        // A job ended may go back to JobMaker's pool and come out again as another job: the load id tells them apart.
        static bool IsHoldJob(Hold h, Job j) => j != null && j == h.Job && j.loadID == h.JobLoadId;

        static void NewHoldJob(Hold h)
        {
            var j = JobMaker.MakeJob(JobDefOf.Wait, h.Pawn.Position);
            j.expiryInterval = -1;
            j.canUseRangedWeapon = false;
            h.Job = j;
            h.JobLoadId = j.loadID;
        }

        static bool TryGet(Pawn p, out Hold h)
        {
            h = null;
            return p != null && holds.Count > 0 && holds.TryGetValue(p.thingIDNumber, out h) && h.Pawn == p;
        }

        static void EnsurePatched()
        {
            if (patched) return;
            var h = HarnessMod.Harmony;
            h.Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob)) ?? throw new MissingMethodException("Pawn_JobTracker.StartJob"),
                prefix: new HarmonyMethod(typeof(PawnHold), nameof(Pre_StartJob)));
            h.Patch(AccessTools.Method(typeof(Verb), nameof(Verb.TryStartCastOn), new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }) ?? throw new MissingMethodException("Verb.TryStartCastOn"),
                prefix: new HarmonyMethod(typeof(PawnHold), nameof(Pre_TryStartCastOn)));
            h.Patch(AccessTools.Method(typeof(MentalStateHandler), nameof(MentalStateHandler.TryStartMentalState)) ?? throw new MissingMethodException("MentalStateHandler.TryStartMentalState"),
                prefix: new HarmonyMethod(typeof(PawnHold), nameof(Pre_TryStartMentalState)));
            h.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)) ?? throw new MissingMethodException("TickManager.DoSingleTick"),
                postfix: new HarmonyMethod(typeof(PawnHold), nameof(Post_DoSingleTick)));
            patched = true;
        }

        public static bool Pre_StartJob(ref Job newJob, Pawn_JobTracker __instance, Pawn ___pawn)
        {
            if (!TryGet(___pawn, out var hold)) return true;
            if (!Active(hold)) { End(hold, endJob: false); return true; }
            if (IsHoldJob(hold, newJob)) return true;
            if (newJob != null) ___pawn.ClearReservationsForJob(newJob);
            if (IsHoldJob(hold, __instance.curJob)) return false;
            NewHoldJob(hold);
            newJob = hold.Job;
            return true;
        }

        public static bool Pre_TryStartCastOn(Verb __instance, ref bool __result)
        {
            if (holds.Count == 0 || !(__instance.caster is Pawn p) || !TryGet(p, out var hold) || !Active(hold)) return true;
            __result = false;
            return false;
        }

        public static bool Pre_TryStartMentalState(Pawn ___pawn, ref bool __result)
        {
            if (!TryGet(___pawn, out var hold) || !Active(hold)) return true;
            __result = false;
            return false;
        }

        public static void Post_DoSingleTick()
        {
            if (holds.Count == 0) return;
            ending.Clear();
            foreach (var h in holds.Values) if (!Active(h)) ending.Add(h);
            for (int i = 0; i < ending.Count; i++)
            {
                var h = ending[i];
                // A pawn that is downed, dead, gone or of an earlier game keeps whatever job the game gave it.
                End(h, endJob: InCurrentGame(h.Pawn) && !h.Pawn.Dead && !h.Pawn.Downed);
            }
            ending.Clear();
        }
    }
}
