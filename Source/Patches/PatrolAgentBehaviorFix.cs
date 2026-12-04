using System.Reflection;
using HarmonyLib;
using SandBox.Missions.AgentBehaviors;
using SandBox.Objects;

namespace ImprovedMinorFactions.Patches
{
    /// <summary>
    /// Skips patrol behavior for agents in scenes that have no patrol points, instead of crashing on the missing list.
    /// </summary>
    [HarmonyPatch(typeof(PatrolAgentBehavior))]
    internal static class PatrolAgentBehaviorNullPointsFix
    {
        private static readonly FieldInfo PatrolPointsField = AccessTools.Field(typeof(PatrolAgentBehavior), "_patrolPoints");

        /// <summary>
        /// Checks if the behavior has patrol points to walk. Says yes when the field can't be read, so the game runs as usual.
        /// </summary>
        private static bool HasPatrolPoints(PatrolAgentBehavior behavior)
        {
            if (behavior == null)
                return false;
            if (PatrolPointsField == null)
                return true;
            var points = PatrolPointsField.GetValue(behavior) as PatrolPoint[];
            return points != null && points.Length > 0;
        }

        [HarmonyPatch("OnActivate")]
        [HarmonyPrefix]
        private static bool OnActivatePrefix(PatrolAgentBehavior __instance)
        {
            if (HasPatrolPoints(__instance))
                return true;
            IMFDiagnostics.Verbose("PatrolAgentBehavior.OnActivate skipped: no patrol points set");
            return false;
        }

        [HarmonyPatch("Tick")]
        [HarmonyPrefix]
        private static bool TickPrefix(PatrolAgentBehavior __instance)
        {
            return HasPatrolPoints(__instance);
        }

        [HarmonyPatch("OnDeactivate")]
        [HarmonyPrefix]
        private static bool OnDeactivatePrefix(PatrolAgentBehavior __instance)
        {
            return HasPatrolPoints(__instance);
        }
    }
}
