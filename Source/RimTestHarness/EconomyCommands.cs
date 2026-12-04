using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace RimTestHarness
{
    /// <summary>Workbench and trader inspection with base-game facilities: a bench's recipes and bills, and the stock a trader kind generates.</summary>
    public static class EconomyCommands
    {
        public static void RegisterAll()
        {
            Commands.Register("bench_recipes", "Recipes a bench def offers (ThingDef.AllRecipes). args: id (a spawned bench) | defName. Returns {def, count, recipes:[defNames, sorted]}", a =>
            {
                ThingDef def;
                if (a.Has("id")) def = Commands.ReqThing(a).def;
                else
                {
                    var name = a.Req("defName");
                    def = DefDatabase<ThingDef>.GetNamedSilentFail(name) ?? throw new CommandException("no ThingDef " + name);
                }
                var recipes = (def.AllRecipes ?? new List<RecipeDef>()).Select(r => r.defName).OrderBy(n => n, StringComparer.Ordinal).ToList();
                return new { def = def.defName, count = recipes.Count, recipes };
            });

            Commands.Register("add_bill", "Add a production bill to a bench. args: id, recipe (RecipeDef defName, must be one of the bench's recipes), count (1, repeat count). Returns the bench's bills as bills does", a =>
            {
                var t = Commands.ReqThing(a);
                var giver = t as IBillGiver ?? throw new CommandException($"{t.def.defName} is not a bill giver");
                var name = a.Req("recipe");
                var recipe = DefDatabase<RecipeDef>.GetNamedSilentFail(name) ?? throw new CommandException("no RecipeDef " + name);
                if (!t.def.AllRecipes.Contains(recipe)) throw new CommandException($"{t.def.defName} does not offer recipe {name}");
                if (giver.BillStack.Count >= BillStack.MaxCount) throw new CommandException("the bill stack is full");
                var bill = recipe.MakeNewBill();
                if (bill is Bill_Production bp) bp.repeatCount = a.Int("count", 1);
                giver.BillStack.AddBill(bill);
                return Bills(t, giver);
            });

            Commands.Register("bills", "List a bench's bills. args: id. Returns {bills:[{recipe, repeatCount, working}]}; working is whether a pawn's current job is that bill (repeatCount is null for bills that are not production bills)", a =>
            {
                var t = Commands.ReqThing(a);
                var giver = t as IBillGiver ?? throw new CommandException($"{t.def.defName} is not a bill giver");
                return Bills(t, giver);
            });

            Commands.Register("trader_stock", "Stock a new trader of a TraderKindDef would generate (the game's TraderStock thing-set maker; generated things are destroyed again). args: traderKind, seed (optional: fixes the random state so the list repeats). Returns {count, things:[{def, count}]} with stacks of one def summed, sorted by def", a =>
            {
                var kind = TraderKind(a);
                var parms = new ThingSetMakerParams { traderDef = kind };
                var made = new List<Thing>();
                int stacks = 0, leaked = 0, relatives = 0, restored = 0;
                var worldBefore = new HashSet<Pawn>(Find.WorldPawns.AllPawnsAliveOrDead);
                var sums = new SortedDictionary<string, int>(StringComparer.Ordinal);
                try
                {
                    if (a.Has("seed"))
                    {
                        Rand.PushState(a.Int("seed", 0));
                        try { made = ThingSetMakerDefOf.TraderStock.root.Generate(parms); }
                        finally { Rand.PopState(); }
                    }
                    else made = ThingSetMakerDefOf.TraderStock.root.Generate(parms);
                    foreach (var th in made)
                        sums[th.def.defName] = sums.TryGetValue(th.def.defName, out var n) ? n + th.stackCount : th.stackCount;
                }
                finally { stacks = made.Count; leaked = Discard(made, worldBefore); relatives = DiscardNewWorldPawns(worldBefore); restored = RestoreWorldPawns(worldBefore); }
                return new { count = sums.Count, generatedStacks = stacks, leaked, relativesDiscarded = relatives, worldPawnsRestored = restored, things = sums.Select(kv => new { def = kv.Key, count = kv.Value }).ToList() };
            });

            Commands.Register("trader_will_trade", "Whether a trader kind buys/sells a thing def (TraderKindDef.WillTrade). args: traderKind, defName. Returns {willTrade}", a =>
            {
                var kind = TraderKind(a);
                var name = a.Req("defName");
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(name) ?? throw new CommandException("no ThingDef " + name);
                return new { willTrade = kind.WillTrade(def) };
            });
        }

        /// <summary>Destroys generated stock, each item in its own try so one failure does not skip the rest. A pawn is destroyed (Pawn.Destroy tells the
        /// world-pawn tracker) and, if the tracker still lists it, removed and discarded the way the game discards a departed trader's stock.</summary>
        /// Returns how many things are neither destroyed nor back in the world pawns afterwards.
        static int Discard(List<Thing> things, HashSet<Pawn> worldBefore)
        {
            int leaked = 0;
            foreach (var th in things)
            {
                try
                {
                    // The generator may redress a pawn it took out of the world pawns (forceGenerateNewPawn is false): give it back, as the game
                    // does for a trader's leftover stock, instead of destroying someone who lived there before.
                    if (th is Pawn old && worldBefore.Contains(old)) { Find.WorldPawns.PassToWorld(old); continue; }
                    if (!th.Destroyed) th.Destroy();
                    if (th is Pawn p && Find.WorldPawns.Contains(p)) Find.WorldPawns.RemoveAndDiscardPawnViaGC(p);
                }
                catch (Exception e) { Log.Error("trader_stock: could not discard " + th + ": " + e.Message); }
                if (!th.Destroyed && !(th is Pawn q && worldBefore.Contains(q) && Find.WorldPawns.Contains(q))) leaked++;
            }
            return leaked;
        }

        /// <summary>Generating a pawn can create relatives (PawnGenerationRequest.CanGeneratePawnRelations) that the game registers as world pawns.
        /// Those exist only because of this call, so they are removed and discarded too. Returns how many.</summary>
        static int DiscardNewWorldPawns(HashSet<Pawn> before)
        {
            int n = 0;
            foreach (var p in Find.WorldPawns.AllPawnsAliveOrDead.Where(p => !before.Contains(p)).ToList())
            {
                try { Find.WorldPawns.RemoveAndDiscardPawnViaGC(p); n++; }
                catch (Exception e) { Log.Error("trader_stock: could not discard world pawn " + p + ": " + e.Message); }
            }
            return n;
        }

        /// <summary>The generator can take a pawn out of the world pawns for its own use (seen: an existing human, not part of the returned stock, vanished from
        /// them on some seeds). Any pawn that was a world pawn before the call and is now neither listed, spawned, destroyed nor discarded is passed back. Returns how many.</summary>
        static int RestoreWorldPawns(HashSet<Pawn> before)
        {
            int n = 0;
            foreach (var p in before)
            {
                if (Find.WorldPawns.Contains(p) || p.Spawned || p.Destroyed || p.Discarded) continue;
                try { Find.WorldPawns.PassToWorld(p); n++; }
                catch (Exception e) { Log.Error("trader_stock: could not return world pawn " + p + ": " + e.Message); }
            }
            return n;
        }

        static TraderKindDef TraderKind(Args a)
        {
            var name = a.Req("traderKind");
            return DefDatabase<TraderKindDef>.GetNamedSilentFail(name) ?? throw new CommandException("no TraderKindDef " + name);
        }

        static object Bills(Thing bench, IBillGiver giver)
        {
            var pawns = bench.Map?.mapPawns.AllPawnsSpawned ?? new List<Pawn>();
            var list = giver.BillStack.Bills.Select(b => new
            {
                recipe = b.recipe.defName,
                repeatCount = b is Bill_Production p ? (int?)p.repeatCount : null,
                working = pawns.Any(p => p.CurJob != null && p.CurJob.bill == b),
            }).ToList();
            return new { bills = list };
        }
    }
}
