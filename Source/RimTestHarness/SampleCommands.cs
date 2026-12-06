using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using RimTestHarness.Telemetry;
using Verse;

namespace RimTestHarness
{
    /// <summary>
    /// tick_sample: steps the game one tick at a time and, after every tick, reads values (read_object's roots and paths)
    /// and collects telemetry events, all in one call, so a script does not pay one HTTP round trip per tick.
    /// </summary>
    public static class SampleCommands
    {
        public const int RowCap = 5000;

        sealed class Read
        {
            public string As;
            public Func<object> Reader;
            public int Depth;
        }

        sealed class Until
        {
            public bool IsEvent;
            public EvType Event;
            public int Count = 1;
            public string As;
            public JsonNode EqualsValue;
            public double? AtLeast;
        }

        public static void RegisterAll()
        {
            Commands.Register("tick_sample", "Step the game one tick at a time (as tick: paused, TickManager.DoSingleTick), at most maxTicks, sampling after every tick. args: maxTicks (required, 0..1000000); read (a list of {as, root, path, depth (2)}: root and path as read_object takes them; read before the first tick and after each, a row {tick, <as>: value, ...} with every value is appended when any differs from the previous read, the first row being the start); events (a list of telemetry event types: those raised in the call are returned in order, as the events command's rows without seq; needs an open telemetry run); until (stop early, at the end of the tick it is met in: {event: type, count (1)} the count-th such event, or {as, equals: value} / {as, atLeast: number} on a read value); budgetMs per frame (250); mapId (for mapComponent roots). Returns {ticked, stoppedBy: until|maxTicks, startTick, ticksGame, rows, truncated (rows are capped at 5000), events, readErrors (the first error per read after the start, its value then null), elapsedMs, frames}", a =>
            {
                if (Current.Game == null || Current.ProgramState != ProgramState.Playing) throw new CommandException("not in a playing game (ProgramState=" + Current.ProgramState + ")");
                var tm = Find.TickManager;
                if (LongEventHandler.AnyEventNowOrWaiting) throw new CommandException("a long event is running; wait for status.anyLongEvent=false");
                if (!a.Has("maxTicks")) throw new CommandException("missing argument 'maxTicks'");
                int maxTicks = a.Int("maxTicks", 0);
                if (maxTicks < 0 || maxTicks > 1_000_000) throw new CommandException("maxTicks must be 0..1000000");
                int budget = a.Int("budgetMs", 250);

                var reads = ParseReads(a);
                var types = new HashSet<EvType>();
                foreach (var name in a.StrList("events") ?? new string[0]) types.Add(ParseType(name, "events"));
                var until = ParseUntil(a, reads);
                if ((types.Count > 0 || (until != null && until.IsEvent)) && (TelemetryStore.Instance == null || !TelemetryStore.Active))
                    throw new CommandException("events and until.event need an open telemetry run: no telemetry run open; call telemetry_start first");

                // The start: a read that fails now is a bad path or root, so the call is refused before any tick.
                tm.Pause();
                int startTick = tm.TicksGame;
                var prev = new object[reads.Count];
                var prevJson = new string[reads.Count];
                for (int i = 0; i < reads.Count; i++)
                {
                    prev[i] = DefCommands.Dump(reads[i].Reader(), reads[i].Depth);
                    prevJson[i] = Json(prev[i]);
                }
                var rows = new List<Dictionary<string, object>> { Row(startTick, reads, prev) };
                bool truncated = false;
                var readErrors = new Dictionary<string, string>();

                var events = new List<Dictionary<string, object>>();
                int untilSeen = 0;
                bool untilEventMet = false;
                // The call stops at the end of the tick the until event is raised in; the events of that whole tick are kept
                // (a bullet's impact event comes before the damage it then does, in the same tick).
                Action<Evt> tap = e =>
                {
                    if (types.Contains(e.type)) events.Add(EventRow(e));
                    if (until != null && until.IsEvent && e.type == until.Event && ++untilSeen >= until.Count) untilEventMet = true;
                };

                int done = 0, frames = 0;
                string stoppedBy = null;
                var sw = Stopwatch.StartNew();
                if (until != null && !until.IsEvent && Met(until, prev[reads.FindIndex(r => r.As == until.As)])) stoppedBy = "until";
                return new Stepped
                {
                    Step = () =>
                    {
                        frames++;
                        var frameStart = sw.ElapsedMilliseconds;
                        TelemetryStore.Tap = tap;
                        try
                        {
                            while (stoppedBy == null && done < maxTicks)
                            {
                                Commands.SingleTick();
                                done++;
                                int tick = Find.TickManager.TicksGame;
                                bool changed = false;
                                var cur = new object[reads.Count];
                                for (int i = 0; i < reads.Count; i++)
                                {
                                    try { cur[i] = DefCommands.Dump(reads[i].Reader(), reads[i].Depth); }
                                    catch (Exception ex)
                                    {
                                        cur[i] = null;
                                        if (!readErrors.ContainsKey(reads[i].As)) readErrors[reads[i].As] = "tick " + tick + ": " + ex.Message;
                                    }
                                    var json = Json(cur[i]);
                                    if (json != prevJson[i]) { changed = true; prevJson[i] = json; }
                                }
                                prev = cur;
                                if (changed)
                                {
                                    if (rows.Count < RowCap) rows.Add(Row(tick, reads, cur));
                                    else truncated = true;
                                }
                                if (until != null && (until.IsEvent ? untilEventMet : Met(until, cur[reads.FindIndex(r => r.As == until.As)]))) stoppedBy = "until";
                                if (sw.ElapsedMilliseconds - frameStart > budget) break;
                            }
                        }
                        finally { TelemetryStore.Tap = null; }
                        if (stoppedBy == null && done >= maxTicks) stoppedBy = "maxTicks";
                        return stoppedBy != null;
                    },
                    Result = () => new Dictionary<string, object>
                    {
                        ["ticked"] = done,
                        ["stoppedBy"] = stoppedBy,
                        ["startTick"] = startTick,
                        ["ticksGame"] = Find.TickManager.TicksGame,
                        ["rows"] = rows,
                        ["truncated"] = truncated,
                        ["events"] = events,
                        ["readErrors"] = readErrors,
                        ["elapsedMs"] = sw.ElapsedMilliseconds,
                        ["frames"] = frames,
                    },
                };
            });
        }

        static List<Read> ParseReads(Args a)
        {
            var reads = new List<Read>();
            var node = a.O["read"];
            if (node == null) return reads;
            if (!(node is JsonArray arr)) throw new CommandException("read must be a list of {as, root, path}");
            foreach (var item in arr)
            {
                if (!(item is JsonObject o)) throw new CommandException("each read must be an object {as, root, path}");
                var r = new Args(o);
                var name = r.Req("as");
                if (name == "tick") throw new CommandException("read as 'tick' would hide the row's tick: choose another name");
                if (reads.Any(x => x.As == name)) throw new CommandException($"two reads are named '{name}'");
                // The path is parsed here: a bad segment refuses the call before any tick. Roots resolve on each read.
                reads.Add(new Read { As = name, Reader = ObjectCommands.PathReader(r.Req("root"), r.Str("path"), a), Depth = r.Int("depth", 2) });
            }
            return reads;
        }

        static Until ParseUntil(Args a, List<Read> reads)
        {
            var node = a.O["until"];
            if (node == null) return null;
            if (!(node is JsonObject o)) throw new CommandException("until must be an object: {event, count} or {as, equals} or {as, atLeast}");
            var u = new Args(o);
            if (u.Has("event"))
            {
                int count = u.Int("count", 1);
                if (count < 1) throw new CommandException("until.count must be at least 1");
                return new Until { IsEvent = true, Event = ParseType(u.Req("event"), "until.event"), Count = count };
            }
            var name = u.Str("as") ?? throw new CommandException("until needs event, or as with equals or atLeast");
            if (!reads.Any(r => r.As == name)) throw new CommandException($"until.as '{name}' names no read (reads: {string.Join(", ", reads.Select(r => r.As))})");
            if (o.ContainsKey("equals")) return new Until { As = name, EqualsValue = o["equals"] };
            if (u.Has("atLeast")) return new Until { As = name, AtLeast = u.Float("atLeast", 0f) };
            throw new CommandException("until with as needs equals or atLeast");
        }

        static EvType ParseType(string name, string what)
        {
            if (Enum.TryParse<EvType>(name, false, out var t) && Enum.IsDefined(typeof(EvType), t) && !int.TryParse(name, out _)) return t;
            throw new CommandException($"{what}: unknown event type '{name}'. Known: {string.Join(", ", Enum.GetNames(typeof(EvType)))}");
        }

        /// <summary>equals: numbers compare as numbers, anything else as its JSON text. atLeast: a number at or above it.</summary>
        static bool Met(Until u, object value)
        {
            if (u.AtLeast.HasValue) return Num(value, out var d) && d >= u.AtLeast.Value;
            if (u.EqualsValue == null) return value == null;
            if (u.EqualsValue is JsonValue jv && jv.TryGetValue<double>(out var want)) return Num(value, out var got) && got == want;
            return Json(value) == u.EqualsValue.ToJsonString();
        }

        static bool Num(object v, out double d)
        {
            switch (v)
            {
                case int or long or float or double or short or byte or sbyte or uint or ulong or ushort or decimal:
                    d = Convert.ToDouble(v, CultureInfo.InvariantCulture); return true;
                default: d = 0; return false;
            }
        }

        static string Json(object v) => JsonSerializer.Serialize(v, HarnessServer.JsonOpts);

        static Dictionary<string, object> Row(int tick, List<Read> reads, object[] values)
        {
            var row = new Dictionary<string, object>(reads.Count + 1) { ["tick"] = tick };
            for (int i = 0; i < reads.Count; i++) row[reads[i].As] = values[i];
            return row;
        }

        /// <summary>An event as the events command's row (the db's columns), without seq: it has none until written.</summary>
        static Dictionary<string, object> EventRow(in Evt e) => new Dictionary<string, object>
        {
            ["tick"] = e.tick, ["type"] = e.type.ToString(), ["id"] = e.id, ["other_id"] = e.otherId,
            ["x"] = e.x, ["y"] = e.y, ["z"] = e.z, ["f1"] = e.f1, ["f2"] = e.f2, ["tx"] = e.tx, ["tz"] = e.tz,
            ["detail"] = e.detail, ["target_id"] = e.type == EvType.launch ? (object)e.targetId : null,
        };
    }
}
