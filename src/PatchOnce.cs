using System;
using System.Collections.Generic;
using HarmonyLib;

namespace AuxFuelCars
{
    // The per-group latch of the patch-once rule. Statics survive a mod-set change, so a group that
    // went on at the first load is still on at the second: Begin says "already in" and the caller carries on without patching again.
    //   Begin   true: patch now (then call Done, or Failed on a throw). False and why == null: the group is already in. False and a
    //           reason: it stays off (a failed earlier try, or hooks of this id that the latch doesn't know of).
    internal static class PatchOnce
    {
        private static readonly Dictionary<string, string> In = new Dictionary<string, string>();    // group key -> Harmony id, groups that went on
        private static readonly Dictionary<string, string> Bad = new Dictionary<string, string>();   // group key -> Harmony id, groups that threw or whose hooks were found on unlatched
        private static readonly HashSet<string> Threw = new HashSet<string>();                       // the groups of Bad that threw while going on
        internal const string Restart = "the hooks of an earlier load are still on, so restart the game";
        internal const string Retry = "it failed to go on at an earlier load, so restart the game to try again";

        internal static bool Begin(string key, out string why, string id)
        {
            why = null;
            if (In.ContainsKey(key)) return false;
            if (Bad.ContainsKey(key)) { why = Threw.Contains(key) ? Retry : Restart; return false; }
            // With no group of this id known yet, hooks of the id that are already on mean the latch was lost: leave the group off.
            bool known = In.ContainsValue(id) || Bad.ContainsValue(id), any = false;
            if (!known) { try { any = Harmony.HasAnyPatches(id); } catch (Exception) { } }
            if (any) { Bad[key] = id; why = Restart; return false; }
            return true;
        }

        internal static void Done(string key, string id) { In[key] = id; }
        internal static void Failed(string key, string id) { Bad[key] = id; Threw.Add(key); }
    }
}
