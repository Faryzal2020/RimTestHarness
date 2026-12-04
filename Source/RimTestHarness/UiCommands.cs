using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimTestHarness
{
    /// <summary>Player-interface commands built on base-game facilities: a thing's gizmos (what the command card shows when it is
    /// selected), pressing one, and a colonist's work priorities. A float menu a gizmo opens is driven with choose_option.</summary>
    public static class UiCommands
    {
        public static void RegisterAll()
        {
            Commands.Register("gizmos", "List a thing's gizmos as the player sees them (the thing is selected first). args: id. Returns {count, gizmos:[{index, type, label, desc, disabled, disabledReason}]}; label/desc are empty and disabled false for gizmos that are not Commands", a =>
            {
                var t = Commands.ReqThing(a);
                var list = GizmosOf(t);
                return new
                {
                    count = list.Count,
                    gizmos = Guard(t, "describing its gizmos", () => list.Select((g, i) => Describe(g, i)).ToList()),
                };
            });

            Commands.Register("gizmo_click", "Press a gizmo with a left click (Command.ProcessInput). args: id, index | label (exact, else unique case-insensitive substring). Returns {clicked, type, floatMenu:[option labels] when it opened a FloatMenu}; choose an option with choose_option. A disabled gizmo is an error carrying its reason", a =>
            {
                var t = Commands.ReqThing(a);
                var list = GizmosOf(t);
                Gizmo g;
                if (a.Has("index"))
                {
                    int i = a.Int("index", -1);
                    if (i < 0 || i >= list.Count) throw new CommandException($"gizmo index {i} out of range (0..{list.Count - 1})");
                    g = list[i];
                }
                else
                {
                    var label = a.Req("label");
                    var labelled = list.Select((x, i) => (g: x, label: LabelOf(x))).Where(p => p.label.Length > 0).ToList();
                    var hits = labelled.Where(p => p.label == label).ToList();
                    if (hits.Count == 0) hits = labelled.Where(p => p.label.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                    if (hits.Count != 1)
                        throw new CommandException(hits.Count == 0 ? $"no gizmo '{label}'. Gizmos: {string.Join(" | ", labelled.Select(p => p.label))}"
                                                                   : $"'{label}' matches {hits.Count} gizmos: {string.Join(" | ", hits.Select(h => h.label))}");
                    g = hits[0].g;
                }
                if (g is Command c && c.Disabled)
                    throw new CommandException($"gizmo '{LabelOf(g)}' is disabled" + (string.IsNullOrEmpty(c.disabledReason) ? "" : ": " + c.disabledReason.StripTags()));
                var before = Find.WindowStack.Windows.ToList();
                var ev = new Event { type = EventType.mouseDown, button = 0 };
                g.ProcessInput(ev);
                var menus = Find.WindowStack.Windows.Where(w => !before.Contains(w) && w is FloatMenu).Select(w => Commands.MenuOptions(w)).FirstOrDefault(o => o != null);
                var result = new Dictionary<string, object> { ["clicked"] = true, ["type"] = g.GetType().Name, ["label"] = LabelOf(g) };
                if (menus != null) result["floatMenu"] = menus.Select(o => o.label).ToList();
                return result;
            });

            Commands.Register("work_priority", "Set a colonist's priority for a work type. args: pawnId, workType (WorkTypeDef defName), priority (0 disables, 1-4). A priority other than 0 or 3 turns manual priorities on (PlaySettings.useWorkPriorities), reported as enabledManualPriorities. Returns {pawnId, workType, priority, useWorkPriorities, enabledManualPriorities}", a =>
            {
                var pawn = Commands.ReqPawn(a, "pawnId");
                var ws = pawn.workSettings ?? throw new CommandException("pawn has no work settings (not a colonist)");
                var wtName = a.Req("workType");
                var wt = DefDatabase<WorkTypeDef>.GetNamedSilentFail(wtName) ?? throw new CommandException("no WorkTypeDef " + wtName);
                int priority = a.ReqInt("priority");
                if (priority < 0 || priority > 4) throw new CommandException("priority must be 0..4");
                if (priority != 0 && pawn.WorkTypeIsDisabled(wt)) throw new CommandException($"{wtName} is disabled for this pawn");
                ws.EnableAndInitializeIfNotAlreadyInitialized();
                bool enabled = false;
                var play = Current.Game.playSettings;
                if (priority != 0 && priority != Pawn_WorkSettings.DefaultPriority && !play.useWorkPriorities)
                {
                    play.useWorkPriorities = true;
                    enabled = true;
                    foreach (var p in PawnsFinder.AllMapsWorldAndTemporary_Alive) p.workSettings?.Notify_UseWorkPrioritiesChanged();
                }
                ws.SetPriority(wt, priority);
                return new { pawnId = pawn.thingIDNumber, workType = wt.defName, priority = ws.GetPriority(wt), useWorkPriorities = play.useWorkPriorities, enabledManualPriorities = enabled };
            });
        }

        /// <summary>The gizmos of a thing as the player's command card lists them: the thing is selected first (several gizmos read the selection).</summary>
        static List<Gizmo> GizmosOf(Thing t)
        {
            var sel = Find.Selector ?? throw new CommandException("no Selector active");
            return Guard(t, "selecting it or listing its gizmos", () =>
            {
                sel.ClearSelection();
                sel.Select(t, playSound: false, forceDesignatorDeselect: true);
                return ((ISelectable)t).GetGizmos().ToList();
            });
        }

        /// <summary>Runs game code that may throw for some things (seen on another faction's mechanoid) and reports the exception with its top frames.</summary>
        static T Guard<T>(Thing t, string what, Func<T> body)
        {
            try { return body(); }
            catch (Exception e) when (!(e is CommandException))
            {
                var frames = (e.StackTrace ?? "").Split('\n').Take(3).Select(f => f.Trim());
                throw new CommandException($"{t.def.defName} threw while {what}: {e.GetType().Name}: {e.Message} ({string.Join(" <- ", frames)})");
            }
        }

        // A Command may have no label at all (Label is null; LabelCap would then throw), so capitalise only a real one.
        static string LabelOf(Gizmo g) => g is Command c && !string.IsNullOrEmpty(c.Label) ? c.LabelCap.StripTags() : "";

        static object Describe(Gizmo g, int index)
        {
            var c = g as Command;
            return new
            {
                index,
                type = g.GetType().Name,
                label = LabelOf(g),
                desc = c == null ? "" : (c.Desc ?? "").StripTags(),
                disabled = c != null && c.Disabled,
                disabledReason = c == null ? "" : (c.disabledReason ?? "").StripTags(),
            };
        }
    }
}
