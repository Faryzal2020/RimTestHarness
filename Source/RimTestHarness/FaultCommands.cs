using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace RimTestHarness
{
    /// <summary>
    /// fault_inject / fault_status: makes a method throw for its next n calls, so a test can see that a mod's code survives
    /// an exception at that point (another mod's hook throwing, say). One shared Harmony prefix, installed per method on
    /// first use, counts every call and throws while throws remain; fault_status clear takes every such patch away.
    /// </summary>
    public static class FaultCommands
    {
        sealed class Fault
        {
            public string Name;
            public MethodBase Method;
            public int Calls;
            public int Thrown;
            public int Remaining;
        }

        static readonly Dictionary<MethodBase, Fault> Faults = new Dictionary<MethodBase, Fault>();

        public static void RegisterAll()
        {
            Commands.Register("fault_inject", "Make a method throw an InvalidOperationException (message 'RimTestHarness fault_inject: <method>') for its next `times` calls, counting every call (fault_status). args: method (Full.TypeName:Method, any visibility; an overloaded name is refused), times (1, at least 1). Injecting again resets the counts. Returns {method, times}", a =>
            {
                string name = a.Req("method");
                int times = a.Int("times", 1);
                if (times < 1) throw new CommandException("times must be at least 1");
                MethodBase method = Resolve(name);
                if (!Faults.TryGetValue(method, out Fault f))
                {
                    HarnessMod.Harmony.Patch(method, prefix: new HarmonyMethod(typeof(FaultCommands), nameof(Prefix)));
                    f = new Fault { Name = name, Method = method };
                    Faults[method] = f;
                }

                f.Calls = 0;
                f.Thrown = 0;
                f.Remaining = times;
                return new { method = name, times };
            });

            Commands.Register("fault_status", "The methods fault_inject made throw: calls counted since the injection, throws made, throws remaining. args: clear (false: true removes every fault patch and forgets them, after reading). Returns {faults:[{method, calls, thrown, remaining}], cleared}", a =>
            {
                var rows = Faults.Values.Select(f => new Dictionary<string, object>
                {
                    ["method"] = f.Name,
                    ["calls"] = f.Calls,
                    ["thrown"] = f.Thrown,
                    ["remaining"] = f.Remaining,
                }).ToList();
                int cleared = 0;
                if (a.Bool("clear", false))
                {
                    var prefix = AccessTools.Method(typeof(FaultCommands), nameof(Prefix));
                    foreach (var f in Faults.Values)
                    {
                        HarnessMod.Harmony.Unpatch(f.Method, prefix);
                        cleared++;
                    }

                    Faults.Clear();
                }

                return new Dictionary<string, object> { ["faults"] = rows, ["cleared"] = cleared };
            });
        }

        static MethodBase Resolve(string name)
        {
            int colon = name.LastIndexOf(':');
            if (colon <= 0 || colon == name.Length - 1) throw new CommandException($"method '{name}': expected Full.TypeName:Method");
            string typeName = name.Substring(0, colon);
            string methodName = name.Substring(colon + 1);
            Type type = AccessTools.TypeByName(typeName) ?? throw new CommandException($"no type '{typeName}'");
            var found = AccessTools.GetDeclaredMethods(type).Where(m => m.Name == methodName).ToList();
            if (found.Count == 0) throw new CommandException($"no method '{methodName}' declared on {type.FullName}");
            if (found.Count > 1) throw new CommandException($"'{methodName}' on {type.FullName} has {found.Count} overloads; fault_inject takes a name with one");
            if (found[0].IsAbstract) throw new CommandException($"'{methodName}' on {type.FullName} is abstract");
            return found[0];
        }

        static void Prefix(MethodBase __originalMethod)
        {
            if (__originalMethod == null || !Faults.TryGetValue(__originalMethod, out Fault f)) return;
            f.Calls++;
            if (f.Remaining <= 0) return;
            f.Remaining--;
            f.Thrown++;
            throw new InvalidOperationException("RimTestHarness fault_inject: " + f.Name);
        }
    }
}
