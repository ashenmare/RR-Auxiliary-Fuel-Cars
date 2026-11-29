using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Model;
using Model.Ops;
using Model.Physics;
using Model.Physics.Air;

namespace AuxFuelCars
{
    // 2.3.3: the debug log's proof lines for what the mod does to the game, so a tester with the debug log on
    // confirms each feature in minutes: the top-up (engines, takers, engine tanks) and helper engines working the air. Every
    // method here is called behind the DebugLog.On test (tools/debuggate.py holds each call site to it), so with the log off
    // nothing here runs and nothing is built. The lines are per event (a top-up starting, a tender coming full, a brake pipe
    // target moving, a helper starting or stopping) or at most one per engine or car per game minute while something goes on.
    // Main thread only (the engines' once-a-second update, the takers' tick, the air step), as the code that calls it.
    // Remote MU's own lines are in RemoteMu.cs; the settings, the Feed box and the world lines are where they happen.
    internal static class Proof
    {
        // A top-up that goes on is said once a game minute: 60 draws (one a second while an engine runs), or a minute by the
        // clock when the draws are farther apart (an idling diesel burns under Logic.MinMove a second, so it draws every few seconds).
        internal const int MinuteDraws = 60;
        private static readonly long Minute = 60L * Stopwatch.Frequency;

        private sealed class Flow
        {
            internal long Last;       // the last draw (0: never)
            internal long Window;     // when the line in progress began
            internal int Draws;       // draws since the last line
            internal float Sum;       // drawn since the last line
            internal float Was;       // the level when the line in progress began
            internal bool Filling;    // the last draw left it short of full (a real fill, not the burn put back)
            internal long None;       // the last "none" line (0: never)
        }

        private static readonly Dictionary<string, Flow> Flows = new Dictionary<string, Flow>(StringComparer.Ordinal);

        private sealed class AirState
        {
            internal int Steps;       // air steps worked
            internal int Since;       // air steps since the last line
            internal float Target;    // the pipe target of the last line
            internal bool Latched;
            internal bool Settling;   // the helper's pipe was away from the target at the last line: its arrival is said once
            internal bool Working;
            internal int Stops;       // times it stopped (a helper that keeps starting and stopping goes quiet after MaxStops)
        }

        private static readonly Dictionary<Car, AirState> Air = new Dictionary<Car, AirState>(ByRef.Instance);

        // A pipe target that moved this far is an application or a release; said at most every AirGap steps (about 5 s), and
        // a helper that just keeps working is said every AirMinute steps (about a minute at the game's 0.02 s air step).
        // After such a line (or a start with the pipe away from the target) one more line says the helper's pipe has come within
        // AirNear of the target: the number after.
        internal const float AirMove = 2f, AirNear = 1f;
        internal const int AirGap = 250, AirMinute = 3000;
        // A helper's start and stop lines end after this many stops in one world (a guard against a rule that flips every step).
        internal const int MaxStops = 20;

        // World load, world unload and every flip of the debug switch: a line in progress is dropped, the next draw starts anew.
        internal static void Reset()
        {
            Flows.Clear();
            Air.Clear();
        }

        private static Flow Of(string key)
        {
            if (!Flows.TryGetValue(key, out Flow f)) Flows[key] = f = new Flow();
            return f;
        }

        // Which line this draw is: 0 none, 1 the start, 2 the minute's, 3 it came full. was, drew and seconds are the line's.
        private static int Step(Flow f, float before, float after, float cap, float got, out float was, out float drew, out int seconds)
        {
            long t = Stopwatch.GetTimestamp();
            bool full = after >= cap - Logic.MinMove;
            was = before; drew = got; seconds = 1;
            if (f.Last == 0 || t - f.Last > Minute)
            {
                f.Last = t; f.Window = t; f.Draws = 0; f.Sum = 0f; f.Was = after; f.Filling = !full;
                return 1;
            }
            f.Last = t;
            f.Draws++; f.Sum += got;
            int kind = 0;
            if (f.Filling && full) kind = 3;
            else if (f.Draws >= MinuteDraws || t - f.Window >= Minute) kind = 2;
            f.Filling = !full;
            if (kind == 0) return 0;
            was = f.Was; drew = f.Sum; seconds = f.Draws;
            f.Window = t; f.Draws = 0; f.Sum = 0f; f.Was = after;
            return kind;
        }

        // The aux cars of the chain that give this load: how many, how many of them have Feed off, what the others hold now,
        // and the farthest one that is on (the one drawn from first).
        private static void Chain(List<Car> sources, string load, out int aux, out int feedOff, out float left, out string far)
        {
            aux = 0; feedOff = 0; left = 0f; far = "";
            for (int i = 0; i < sources.Count; i++)
            {
                Car c = sources[i];
                int slot = TopUp.SlotFor(c, load);
                if (slot < 0 || !OpenCars.Gives(c.DefinitionInfo.Identifier, load)) continue;
                aux++;
                if (!Feed.IsOn(c)) { feedOff++; continue; }
                CarLoadInfo? info = c.GetLoadInfo(slot);
                if (info.HasValue && info.Value.LoadId == load) left += info.Value.Quantity;
                if (far.Length == 0) far = c.id ?? "";
            }
        }

        private static string Family(Car loco) => loco is BaseLocomotive ? "topup" : "taker-topup";
        // The load as a word: water, coal, diesel-fuel (the game's "rr/" left off; another pack's load id as it is).
        private static string Word(string load) => load != null && load.StartsWith("rr/", StringComparison.Ordinal) ? load.Substring(3) : load;
        private static readonly string[] Suffix = { "", "-start", "", "-full" };

        // TopUp.Move wrote a holder's load: an engine's tender or tank, or a taker. was and now are the holder's quantity
        // before and after this second's draw (the start line), or over the line's seconds (the minute's and the full line).
        internal static void ProveTopUp(Car loco, Car holder, List<Car> sources, string load, float before, float after, float cap, float got, bool lashUp)
        {
            try
            {
                int kind = Step(Of(holder.id + "|" + load), before, after, cap, got, out float was, out float drew, out int seconds);
                if (kind == 0) return;
                Chain(sources, load, out int aux, out int feedOff, out float left, out string far);
                float speed = FasterFueling.Multiplier(load);
                DebugLog.Event(Main.Id, Family(loco) + Suffix[kind], "engine", loco.id, "holder", holder.id, "load", Word(load), "was", was, "now", after, "cap", cap,
                    "drew", drew, "seconds", seconds, "rate", Logic.RatePerSecond(load) * speed, "speed", speed, "aux", aux, "feedOff", feedOff, "far", far, "auxLeft", left, "lashUp", lashUp);
            }
            catch (Exception) { }
        }

        // TopUp.Move found a holder short and its chain gave nothing: every aux car that gives the load is empty or has Feed
        // off. Once a game minute for a holder and load. A chain with no car for the load at all (a steam engine's coal beside
        // a water car) says nothing.
        internal static void ProveNone(Car loco, Car holder, List<Car> sources, string load, float deficit, bool lashUp)
        {
            try
            {
                Flow f = Of(holder.id + "|" + load);
                long t = Stopwatch.GetTimestamp();
                if (f.None != 0 && t - f.None <= Minute) return;
                Chain(sources, load, out int aux, out int feedOff, out float left, out _);
                if (aux == 0) return;
                f.None = t;
                DebugLog.Event(Main.Id, Family(loco) + "-none", "engine", loco.id, "holder", holder.id, "load", Word(load), "short", deficit, "aux", aux, "feedOff", feedOff, "auxLeft", left, "lashUp", lashUp);
            }
            catch (Exception) { }
        }

        // EngineTankTopUp.Run raised a tank on an engine's keys: the level key's number before and after.
        internal static void ProveTank(Car loco, string levelKey, List<Car> sources, string load, float before, float after, float cap, float got, bool lashUp)
        {
            try
            {
                int kind = Step(Of(loco.id + "|" + levelKey), before, after, cap, got, out float was, out float drew, out int seconds);
                if (kind == 0) return;
                Chain(sources, load, out int aux, out int feedOff, out float left, out string far);
                float speed = FasterFueling.Multiplier(load);
                DebugLog.Event(Main.Id, "tank-topup" + Suffix[kind], "engine", loco.id, "key", levelKey, "load", Word(load), "was", was, "now", after, "cap", cap,
                    "drew", drew, "seconds", seconds, "rate", Logic.RatePerSecond(load) * speed, "speed", speed, "aux", aux, "feedOff", feedOff, "far", far, "auxLeft", left, "lashUp", lashUp);
            }
            catch (Exception) { }
        }

        // The same as ProveNone, for a tank on an engine's keys.
        internal static void ProveTankNone(Car loco, string levelKey, List<Car> sources, string load, float deficit, bool lashUp)
        {
            try
            {
                Flow f = Of(loco.id + "|" + levelKey);
                long t = Stopwatch.GetTimestamp();
                if (f.None != 0 && t - f.None <= Minute) return;
                Chain(sources, load, out int aux, out int feedOff, out float left, out _);
                if (aux == 0) return;
                f.None = t;
                DebugLog.Event(Main.Id, "tank-topup-none", "engine", loco.id, "key", levelKey, "load", Word(load), "short", deficit, "aux", aux, "feedOff", feedOff, "auxLeft", left, "lashUp", lashUp);
            }
            catch (Exception) { }
        }

        // RearAirPatch wrote a helper's brake pipe valves this air step. The line shows what it saw (the lead's pipe target,
        // the helper's own pipe and main reservoir) and what it set (the feed and vent valves; feeding is the latch, under
        // the Auto Engineer a helper that isn't latched only vents). helper-air-start: the first step it works; helper-air:
        // the target moved (an application or a release), or a minute passed; helper-air-settled: the helper's pipe has come
        // to the target after such a line; helper-air-feed: the latch changed.
        internal static void ProveAir(Car helper, Car lead, float target, ref AirGraph graph, int rs, int cs, bool latched)
        {
            try
            {
                string name;
                float was;
                if (!Air.TryGetValue(helper, out AirState s)) Air[helper] = s = new AirState();
                if (!s.Working)
                {
                    s.Working = true; s.Steps++; s.Since = 0; s.Target = target; s.Latched = latched;
                    if (s.Stops >= MaxStops) return;
                    name = "helper-air-start"; was = target;
                }
                else
                {
                    s.Steps++; s.Since++;
                    was = s.Target;
                    if (latched != s.Latched) name = "helper-air-feed";
                    else if (s.Since >= AirGap && Math.Abs(target - s.Target) >= AirMove) name = "helper-air";
                    else if (s.Settling && s.Since >= AirGap && Math.Abs(graph.GetReservoirPressure(rs) - target) < AirNear) name = "helper-air-settled";
                    else if (s.Since >= AirMinute) name = "helper-air";
                    else return;
                    s.Since = 0; s.Target = target; s.Latched = latched;
                }
                float pipe = graph.GetReservoirPressure(rs);
                s.Settling = Math.Abs(pipe - target) >= AirNear;
                DebugLog.Event(Main.Id, name, "helper", helper.id, "lead", lead?.id, "targetWas", was, "target", target, "pipe", pipe,
                    "mainRes", graph.GetReservoirPressure(rs + 3), "feed", graph.GetConnectionValve(cs + 2), "vent", graph.GetConnectionValve(cs + 3), "feeding", latched, "autoEngineer", RearAirMembers.AeDrives(lead), "steps", s.Steps);
            }
            catch (Exception) { }
        }

        // A train whose helper the hook worked on its last air step has none working on this one: each helper that was
        // working, and the first test of the hook's rule it fails now (RearAirMembers.WhyNot).
        internal static void ProveAirStop(SetAirGraph g, ref AirGraph graph, IReadOnlyList<Car> cars, Dictionary<Car, int> map)
        {
            try
            {
                if (Air.Count == 0 || cars == null) return;   // nothing said to have started (the log came on since)
                bool remoteOn = HostSetting.RemoteMu;
                HelperAir air = HostSetting.HelperAir;
                for (int i = 0; i < cars.Count; i++)
                {
                    Car car = cars[i];
                    if (!Air.TryGetValue(car, out AirState s) || !s.Working) continue;
                    s.Working = false;
                    if (++s.Stops > MaxStops) continue;
                    string why;
                    try { why = map == null || !graph.IsCreated ? "no-graph" : RearAirMembers.WhyNot(g, ref graph, cars, map, i, remoteOn, air); }
                    catch (Exception) { why = "unknown"; }
                    DebugLog.Event(Main.Id, "helper-air-stop", "helper", car.id, "why", why, "steps", s.Steps, "stops", s.Stops, "setting", HelperAirSetting.Name(air));
                }
            }
            catch (Exception) { }
        }

        // The air part stood down until the next world load (RearAirPatch.LetGo): every helper it worked is let go.
        internal static void ProveAirDown()
        {
            try
            {
                int n = Air.Count;
                Air.Clear();
                DebugLog.Event(Main.Id, "helper-air-down", "helpers", n);
            }
            catch (Exception) { }
        }

        // Reference identity (a Unity object's own GetHashCode asks the engine for its instance id).
        private sealed class ByRef : IEqualityComparer<Car>
        {
            internal static readonly ByRef Instance = new ByRef();
            public bool Equals(Car a, Car b) => ReferenceEquals(a, b);
            public int GetHashCode(Car o) => RuntimeHelpers.GetHashCode(o);
        }
    }
}
