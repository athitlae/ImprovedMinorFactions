using HarmonyLib;
using TaleWorlds.CampaignSystem.GameMenus;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Settlements;

namespace ImprovedMinorFactions.Patches
{
    /// <summary>
    /// Brings back talk options in a camp menu that another mod disabled. The option's own condition still has to pass,
    /// and only options that open a conversation are touched.
    /// </summary>
    [HarmonyPatch(typeof(GameMenuOption), "GetConditionsHold")]
    public class MFHideoutTalkEnablePatch
    {
        static void Postfix(GameMenuOption __instance, MenuContext menuContext, ref bool __result)
        {
            // OnCondition is the menu option's own callback, from the game or another mod
            try
            {
                if (__result || __instance.OnCondition == null)
                    return;
                if (!(Settlement.CurrentSettlement?.SettlementComponent is MinorFactionHideout))
                    return;
                var args = new MenuCallbackArgs(menuContext, __instance.Text);
                // the condition itself said disabled, that's not ours to undo
                if (!__instance.OnCondition(args) || !args.IsEnabled || args.optionLeaveType != GameMenuOption.LeaveType.Conversation)
                    return;
                __instance.SetEnable(true);
                __result = true;
            }
            catch
            {
                // Another mod's condition threw, leave the option how the game had it.
            }
        }
    }
}
