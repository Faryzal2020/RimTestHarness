using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimTestHarness
{
    /// <summary>
    /// Cross-map world-object, shelling order, traveling-shell, settlement-health, goodwill, and retaliation commands
    /// supporting both Combat Extended (CombatExtended.*) and AMC Standalone (AbsolutelyMoreCannons.Standalone.*).
    /// </summary>
    public static class WorldCommands
    {
        public static void RegisterAll()
        {
            Commands.Register("world_objects", "List world objects and distances (mapId?, defName?, maxDist?, excludePlayer?)", ListWorldObjects);
            Commands.Register("world_spawn_settlement", "Spawn an NPC Settlement/Site/PeaceTalks near current map (mapId?, factionDef?, kind?, minTiles?, maxTiles?)", SpawnSettlement);
            Commands.Register("world_order_shelling", "Order a turret to shell a world object/tile (id, worldObjectId?|tileId?, x?, z?, clear?)", OrderShelling);
            Commands.Register("world_traveling_shells", "List active TravelingShell world objects in flight", ListTravelingShells);
            Commands.Register("world_object_health", "Read or set world-object health (id, setHealth?)", ObjectHealth);
            Commands.Register("world_generate_map", "Generate or fetch the map for a MapParent world object (id, size?)", GenerateMap);
            Commands.Register("faction_goodwill", "Read or adjust a faction's goodwill with player (worldObjectId?|factionDef?|faction?, set?)", FactionGoodwill);
            Commands.Register("queued_incidents", "List Find.Storyteller.incidentQueue entries", ListQueuedIncidents);
            Commands.Register("world_retaliation_state", "Inspect counter-battery, raid scheduling, and faction strength multiplier (id?, factionDef?|faction?)", RetaliationState);
        }

        static WorldObject ReqWorldObject(int id)
        {
            var all = Find.WorldObjects?.AllWorldObjects;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i].ID == id) return all[i];
                }
            }
            throw new CommandException($"no world object with id {id}");
        }

        static PlanetTile MapOriginTile(Args a)
        {
            if (Find.CurrentMap == null && !a.Has("mapId"))
                return Find.AnyPlayerHomeMap?.Tile ?? PlanetTile.Invalid;
            return Commands.MapArg(a).Tile;
        }

        static int TileDistance(PlanetTile from, PlanetTile to)
        {
            if (!from.Valid || !to.Valid || from.Layer != to.Layer || Find.WorldGrid == null) return -1;
            if (from == to) return 0;
            int d = Find.WorldGrid.TraversalDistanceBetween(from, to, passImpassable: true, maxDist: int.MaxValue, canTraverseLayers: false);
            return d >= int.MaxValue / 2 ? -1 : d;
        }

        static WorldObjectComp FindCompByTypeNames(WorldObject wo, params string[] fullNames)
        {
            if (wo == null || wo.AllComps == null) return null;
            for (int i = 0; i < wo.AllComps.Count; i++)
            {
                var c = wo.AllComps[i];
                var tn = c.GetType().FullName;
                for (int j = 0; j < fullNames.Length; j++)
                {
                    if (tn == fullNames[j]) return c;
                }
            }
            return null;
        }

        static bool TryReadHealth(WorldObject wo, out float health, out float maxHealth, out float healthPct, out int recentShellsCount)
        {
            health = 0f;
            maxHealth = 0f;
            healthPct = 0f;
            recentShellsCount = 0;
            if (wo == null) return false;

            var ceComp = FindCompByTypeNames(wo, "CombatExtended.WorldObjects.HealthComp");
            if (ceComp != null)
            {
                maxHealth = Convert.ToSingle(Reflect.Get(ceComp, "TotalDamageRequired"));
                healthPct = Convert.ToSingle(Reflect.Get(ceComp, "Health"));
                health = healthPct * maxHealth;
                var recent = Reflect.Get(ceComp, "recentShells") as ICollection;
                recentShellsCount = recent?.Count ?? 0;
                return true;
            }

            var stComp = FindCompByTypeNames(wo, "AbsolutelyMoreCannons.Standalone.WorldObjectHealthComp");
            if (stComp != null)
            {
                maxHealth = Convert.ToSingle(Reflect.Get(stComp, "MaxHealth"));
                health = Convert.ToSingle(Reflect.Get(stComp, "Health"));
                healthPct = Convert.ToSingle(Reflect.Get(stComp, "HealthPercent"));
                recentShellsCount = Convert.ToInt32(Reflect.Get(stComp, "RememberedShellCount"));
                return true;
            }

            return false;
        }

        static Faction ResolveFaction(Args a)
        {
            if (a.Has("worldObjectId"))
            {
                var wo = ReqWorldObject(a.ReqInt("worldObjectId"));
                return wo.Faction ?? throw new CommandException($"world object {wo.ID} has no faction");
            }
            var fDef = a.Str("factionDef");
            var fName = a.Str("faction");
            var all = Find.FactionManager?.AllFactionsListForReading;
            if (all == null) throw new CommandException("no FactionManager");
            if (fDef != null)
            {
                return all.FirstOrDefault(f => f.def?.defName == fDef)
                    ?? throw new CommandException($"no faction with defName '{fDef}'");
            }
            if (fName != null)
            {
                return all.FirstOrDefault(f => string.Equals(f.Name, fName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new CommandException($"no faction named '{fName}'");
            }
            throw new CommandException("provide worldObjectId, factionDef, or faction");
        }

        static object ListWorldObjects(Args a)
        {
            var origin = MapOriginTile(a);
            var defFilter = a.Str("defName");
            var maxDist = a.IntOrNull("maxDist");
            var excludePlayer = a.Bool("excludePlayer", false);

            var list = new List<object>();
            var all = Find.WorldObjects?.AllWorldObjects;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    var wo = all[i];
                    if (defFilter != null && wo.def?.defName != defFilter) continue;
                    if (excludePlayer && wo.Faction == Faction.OfPlayer) continue;
                    int dist = origin.Valid ? TileDistance(origin, wo.Tile) : -1;
                    if (maxDist.HasValue && (dist < 0 || dist > maxDist.Value)) continue;

                    var mp = wo as MapParent;
                    bool hasHealth = TryReadHealth(wo, out float hp, out float maxHp, out float pct, out int recent);
                    list.Add(new
                    {
                        id = wo.ID,
                        defName = wo.def?.defName,
                        cls = wo.GetType().FullName,
                        label = wo.LabelCap.ToString(),
                        tileId = wo.Tile.tileId,
                        layerId = wo.Tile.Layer?.LayerID ?? 0,
                        faction = wo.Faction?.Name,
                        factionDef = wo.Faction?.def?.defName,
                        hostile = wo.Faction != null && Faction.OfPlayer != null && wo.Faction.HostileTo(Faction.OfPlayer),
                        hasMap = mp?.HasMap ?? false,
                        mapId = mp != null && mp.HasMap ? mp.Map.uniqueID : (int?)null,
                        distance = dist,
                        hasHealth,
                        health = hasHealth ? hp : (float?)null,
                        maxHealth = hasHealth ? maxHp : (float?)null,
                        healthPct = hasHealth ? pct : (float?)null,
                        recentShellsCount = hasHealth ? recent : (int?)null,
                        destroyed = wo.Destroyed,
                    });
                }
            }

            return new { mapTile = origin.tileId, count = list.Count, objects = list };
        }

        static object SpawnSettlement(Args a)
        {
            var map = Commands.MapArg(a);
            var origin = map.Tile;
            if (!origin.Valid || Find.WorldGrid == null || Find.WorldObjects == null)
                throw new CommandException("no valid world grid");

            string kind = a.Str("kind", "Settlement");
            string factionDef = a.Str("factionDef", "Pirate");
            int minTiles = Math.Max(1, a.Int("minTiles", 3));
            int maxTiles = Math.Max(minTiles, a.Int("maxTiles", 8));

            Faction faction = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(f => f.def?.defName == factionDef);
            if (faction == null && kind != "PeaceTalks")
                faction = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(f => !f.IsPlayer && !f.Hidden);
            if (faction == null)
                throw new CommandException($"no faction found matching '{factionDef}'");

            PlanetTile chosen = FindFreeTileInRange(origin, minTiles, maxTiles);
            if (!chosen.Valid)
                throw new CommandException($"no unoccupied tile found at distance {minTiles}..{maxTiles} from tile {origin.tileId}");

            WorldObject created;
            if (string.Equals(kind, "Site", StringComparison.OrdinalIgnoreCase))
            {
                created = SiteMaker.MakeSite(SitePartDefOf.BanditCamp, chosen, faction, true, null, null);
                if (created == null) throw new CommandException("SiteMaker.MakeSite returned null");
                Find.WorldObjects.Add(created);
            }
            else if (string.Equals(kind, "PeaceTalks", StringComparison.OrdinalIgnoreCase))
            {
                var ptDef = DefDatabase<WorldObjectDef>.GetNamed("PeaceTalks");
                created = WorldObjectMaker.MakeWorldObject(ptDef);
                created.Tile = chosen;
                created.SetFaction(faction);
                Find.WorldObjects.Add(created);
            }
            else
            {
                var s = (Settlement)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
                s.Tile = chosen;
                s.SetFaction(faction);
                s.Name = SettlementNameGenerator.GenerateSettlementName(s, null) ?? "Test Settlement";
                Find.WorldObjects.Add(s);
                created = s;
            }

            TryReadHealth(created, out float hp, out float maxHp, out float pct, out int recent);
            return new
            {
                id = created.ID,
                defName = created.def?.defName,
                label = created.LabelCap.ToString(),
                tileId = created.Tile.tileId,
                distance = TileDistance(origin, created.Tile),
                faction = created.Faction?.Name,
                factionDef = created.Faction?.def?.defName,
                health = hp,
                maxHealth = maxHp,
                healthPct = pct,
                recentShellsCount = recent,
            };
        }

        static PlanetTile FindFreeTileInRange(PlanetTile origin, int minTiles, int maxTiles)
        {
            var visited = new HashSet<int> { origin.tileId };
            var queue = new Queue<(PlanetTile tile, int depth)>();
            var neighbors = new List<PlanetTile>();
            queue.Enqueue((origin, 0));

            PlanetTile fallbackPassable = PlanetTile.Invalid;
            while (queue.Count > 0)
            {
                var (cur, depth) = queue.Dequeue();
                if (depth >= minTiles && depth <= maxTiles && !Find.WorldObjects.AnyWorldObjectAt(cur))
                {
                    if (Find.World == null || !Find.World.Impassable(cur))
                    {
                        int d = TileDistance(origin, cur);
                        if (d >= minTiles && d <= maxTiles) return cur;
                    }
                    else if (!fallbackPassable.Valid)
                    {
                        int d = TileDistance(origin, cur);
                        if (d >= minTiles && d <= maxTiles) fallbackPassable = cur;
                    }
                }
                if (depth >= maxTiles) continue;

                neighbors.Clear();
                Find.WorldGrid.GetTileNeighbors(cur, neighbors);
                for (int i = 0; i < neighbors.Count; i++)
                {
                    var n = neighbors[i];
                    if (n.Valid && visited.Add(n.tileId)) queue.Enqueue((n, depth + 1));
                }
            }
            return fallbackPassable;
        }

        static object OrderShelling(Args a)
        {
            var turret = Commands.ReqThing(a, "id");
            var backend = TurretCommands.BackendName();
            if (backend == "none") throw new CommandException("neither CombatExtended nor AMC Standalone turret type is loaded");

            if (a.Bool("clear", false))
            {
                if (backend == "Standalone")
                {
                    Reflect.Call(turret, "ClearWorldTarget", true);
                }
                else
                {
                    Reflect.Set(turret, "globalTargetInfo", GlobalTargetInfo.Invalid);
                    Reflect.Set(turret, "targetingWorldMap", false);
                    ((Building_Turret)turret).OrderAttack(LocalTargetInfo.Invalid);
                }

                return new { ordered = false, hasWorldTarget = ReadHasWorldTarget(turret, backend), backend };
            }

            GlobalTargetInfo target;
            if (a.Has("worldObjectId"))
            {
                var wo = ReqWorldObject(a.ReqInt("worldObjectId"));
                target = new GlobalTargetInfo(wo);
            }
            else if (a.Has("tileId"))
            {
                int tid = a.ReqInt("tileId");
                PlanetTile pt = Find.CurrentMap != null && Find.CurrentMap.Tile.Layer != null
                    ? new PlanetTile(tid, Find.CurrentMap.Tile.Layer)
                    : new PlanetTile(tid);
                target = new GlobalTargetInfo(pt);
            }
            else
            {
                throw new CommandException("provide worldObjectId, tileId, or clear=true");
            }

            IntVec3? localCell = (a.Has("x") && a.Has("z")) ? new IntVec3(a.ReqInt("x"), 0, a.ReqInt("z")) : (IntVec3?)null;
            object ret = Reflect.Call(turret, "TryOrderAttackWorldTile", target, localCell);
            bool hasTarget = ReadHasWorldTarget(turret, backend);
            var gti = (GlobalTargetInfo)Reflect.Get(turret, backend == "Standalone" ? "WorldTarget" : "globalTargetInfo");
            return new
            {
                ordered = ret is bool b ? b : hasTarget,
                hasWorldTarget = hasTarget,
                targetTile = gti.IsValid ? gti.Tile.tileId : -1,
                backend,
            };
        }

        static bool ReadHasWorldTarget(Thing turret, string backend)
        {
            if (backend == "Standalone") return Convert.ToBoolean(Reflect.Get(turret, "HasWorldTarget"));
            var gti = (GlobalTargetInfo)Reflect.Get(turret, "globalTargetInfo");
            return gti.IsValid;
        }

        static object ListTravelingShells(Args a)
        {
            var list = new List<object>();
            var all = Find.WorldObjects?.AllWorldObjects;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    var wo = all[i];
                    var tn = wo.GetType().FullName;
                    if (tn != "CombatExtended.TravelingShell" && tn != "AbsolutelyMoreCannons.Standalone.TravelingShell") continue;

                    var startTile = (PlanetTile)Reflect.Get(wo, "startingTile");
                    var destTile = (PlanetTile)Reflect.Get(wo, "destinationTile");
                    var gti = (GlobalTargetInfo)Reflect.Get(wo, "globalTarget");
                    var sd = Reflect.Get(wo, "shellDef") as Def;
                    list.Add(new
                    {
                        id = wo.ID,
                        defName = wo.def?.defName,
                        cls = tn,
                        startingTile = startTile.tileId,
                        destinationTile = destTile.tileId,
                        distanceInTiles = Convert.ToInt32(Reflect.Get(wo, "distanceInTiles")),
                        distanceTraveled = Convert.ToSingle(Reflect.Get(wo, "distanceTraveled")),
                        tilesPerTick = Convert.ToSingle(Reflect.Get(wo, "tilesPerTick")),
                        shellDef = sd?.defName,
                        targetTile = gti.IsValid ? gti.Tile.tileId : destTile.tileId,
                        targetId = gti.HasWorldObject ? gti.WorldObject.ID : (int?)null,
                    });
                }
            }
            return new { count = list.Count, shells = list };
        }

        static object ObjectHealth(Args a)
        {
            int id = a.ReqInt("id");
            var wo = Find.WorldObjects?.AllWorldObjects?.FirstOrDefault(x => x.ID == id);
            if (wo == null || wo.Destroyed)
            {
                return new { id, destroyed = true, hasHealth = false, health = 0f, maxHealth = 0f, healthPct = 0f, recentShellsCount = 0 };
            }

            if (a.Has("setHealth"))
            {
                float targetHp = a.Float("setHealth", 0f);
                var ceComp = FindCompByTypeNames(wo, "CombatExtended.WorldObjects.HealthComp");
                if (ceComp != null)
                {
                    float maxHp = Convert.ToSingle(Reflect.Get(ceComp, "TotalDamageRequired"));
                    float frac = maxHp > 0f ? Mathf.Clamp01(targetHp / maxHp) : 0f;
                    Reflect.Set(ceComp, "health", frac);
                }
                else
                {
                    var stComp = FindCompByTypeNames(wo, "AbsolutelyMoreCannons.Standalone.WorldObjectHealthComp");
                    if (stComp != null)
                    {
                        float maxHp = Convert.ToSingle(Reflect.Get(stComp, "MaxHealth"));
                        Reflect.Set(stComp, "health", Mathf.Clamp(targetHp, 0f, maxHp));
                    }
                }
            }

            bool hasHealth = TryReadHealth(wo, out float hp, out float max, out float pct, out int recent);
            return new
            {
                id = wo.ID,
                destroyed = wo.Destroyed,
                hasHealth,
                health = hp,
                maxHealth = max,
                healthPct = pct,
                recentShellsCount = recent,
                inspectString = wo.GetInspectString(),
            };
        }

        static object GenerateMap(Args a)
        {
            var wo = ReqWorldObject(a.ReqInt("id"));
            if (!(wo is MapParent mp)) throw new CommandException($"world object {wo.ID} ({wo.def?.defName}) is not a MapParent");
            int size = Math.Max(75, a.Int("size", 150));
            Map map = GetOrGenerateMapUtility.GetOrGenerateMap(mp.Tile, new IntVec3(size, 1, size), mp.def);
            return new
            {
                id = mp.ID,
                mapId = map.uniqueID,
                tileId = mp.Tile.tileId,
                width = map.Size.x,
                height = map.Size.z,
                fires = map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count,
                filth = map.listerThings.ThingsInGroup(ThingRequestGroup.Filth).Count,
                pawns = map.mapPawns.AllPawnsSpawnedCount,
                projectiles = map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile).Count,
            };
        }

        static object FactionGoodwill(Args a)
        {
            var f = ResolveFaction(a);
            if (a.Has("set") && f.HasGoodwill && !f.IsPlayer && Faction.OfPlayer != null)
            {
                int target = Mathf.Clamp(a.Int("set", 0), -100, 100);
                int delta = target - f.PlayerGoodwill;
                if (delta != 0)
                    f.TryAffectGoodwillWith(Faction.OfPlayer, delta, canSendMessage: false, canSendHostilityLetter: false, reason: null, lookTarget: null);
            }

            return new
            {
                faction = f.Name,
                factionDef = f.def?.defName,
                hasGoodwill = f.HasGoodwill,
                goodwill = f.HasGoodwill && Faction.OfPlayer != null ? f.PlayerGoodwill : 0,
                relationKind = Faction.OfPlayer != null ? f.RelationKindWith(Faction.OfPlayer).ToString() : "None",
            };
        }

        static object ListQueuedIncidents(Args a)
        {
            var iq = Find.Storyteller?.incidentQueue;
            var list = new List<object>();
            int now = Find.TickManager?.TicksGame ?? 0;
            if (iq != null)
            {
                var queued = Reflect.Get(iq, "queuedIncidents") as IList;
                if (queued != null)
                {
                    for (int i = 0; i < queued.Count; i++)
                    {
                        var qi = queued[i] as QueuedIncident;
                        if (qi == null) continue;
                        var inc = qi.FiringIncident;
                        list.Add(new
                        {
                            defName = inc?.def?.defName,
                            fireTick = qi.FireTick,
                            ticksFromNow = qi.FireTick - now,
                            faction = inc?.parms?.faction?.Name,
                            factionDef = inc?.parms?.faction?.def?.defName,
                            points = inc?.parms?.points ?? 0f,
                        });
                    }
                }
            }
            return new { count = list.Count, ticksGame = now, incidents = list };
        }

        static object RetaliationState(Args a)
        {
            string backend = TurretCommands.BackendName();
            WorldObject wo = a.Has("id") ? Find.WorldObjects?.AllWorldObjects?.FirstOrDefault(x => x.ID == a.ReqInt("id")) : null;
            Faction f = wo?.Faction;
            if (f == null && (a.Has("worldObjectId") || a.Has("factionDef") || a.Has("faction")))
                f = ResolveFaction(a);

            bool cbActive = false;
            int lastRaidTick = -1;
            if (wo != null)
            {
                var ceHost = FindCompByTypeNames(wo, "CombatExtended.WorldObjects.HostilityComp");
                if (ceHost != null)
                {
                    cbActive = Reflect.Get(ceHost, "sheller") != null;
                    lastRaidTick = Convert.ToInt32(Reflect.Get(ceHost, "lastRaidTick"));
                }
                else
                {
                    var stHost = FindCompByTypeNames(wo, "AbsolutelyMoreCannons.Standalone.WorldObjectHostilityComp");
                    if (stHost != null)
                    {
                        cbActive = Convert.ToBoolean(Reflect.Get(stHost, "CounterBatteryActive"));
                        lastRaidTick = Convert.ToInt32(Reflect.Get(stHost, "LastRaidScheduledTick"));
                    }
                }
            }

            float strengthMul = 1f;
            int destroyedCount = 0;
            if (f != null && Find.World != null)
            {
                var ceTrackerType = Reflect.T("CombatExtended.WorldStrengthTracker");
                if (ceTrackerType != null)
                {
                    var tracker = Find.World.GetComponent(ceTrackerType);
                    var ft = tracker != null ? Reflect.Call(tracker, "GetFactionTracker", f) : null;
                    if (ft != null) strengthMul = Convert.ToSingle(Reflect.Get(ft, "StrengthPointsMultiplier"));
                }
                else
                {
                    var stTrackerType = Reflect.T("AbsolutelyMoreCannons.Standalone.WorldStrengthTracker");
                    var tracker = stTrackerType != null ? Find.World.GetComponent(stTrackerType) : null;
                    if (tracker != null)
                    {
                        strengthMul = Convert.ToSingle(Reflect.Call(tracker, "GetStrengthMultiplier", f));
                        destroyedCount = Convert.ToInt32(Reflect.Call(tracker, "GetDestroyedCount", f));
                    }
                }
            }

            return new
            {
                backend,
                counterBatteryActive = cbActive,
                lastRaidTick,
                strengthMultiplier = strengthMul,
                destroyedCount,
                faction = f?.Name,
                factionDef = f?.def?.defName,
            };
        }
    }
}
