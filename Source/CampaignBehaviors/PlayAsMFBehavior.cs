using System;
using System.Collections.Generic;
using System.Linq;
using ImprovedMinorFactions.Patches;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Encounters;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Library;

namespace ImprovedMinorFactions.Source.CampaignBehaviors
{
    /// <summary>
    /// Sets things up when the player plays as a minor faction: makes sure the clan has an active camp the player knows about,
    /// and makes the camp notables support the player's clan.
    /// </summary>
    internal class PlayAsMFBehavior : CampaignBehaviorBase
    {
        public override void RegisterEvents()
        {
            CampaignEvents.OnCharacterCreationIsOverEvent.AddNonSerializedListener(this, OnCharacterCreationIsOver);
            CampaignEvents.OnPlayerCharacterChangedEvent.AddNonSerializedListener(this, OnPlayerCharacterChanged);
            CampaignEvents.OnSessionLaunchedEvent.AddNonSerializedListener(this, delegate { SupportPlayerClan(); });
        }

        private void OnCharacterCreationIsOver(int _)
        {
            // sets up camps through game code (notables, militia), a broken template throws there
            try
            {
                SetUpPlayerClanCamps();
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("PlayAsMF OnCharacterCreationIsOver failed:", ex);
            }
        }

        private void OnPlayerCharacterChanged(Hero oldHero, Hero newHero, MobileParty newMainParty, bool isMainPartyChanged)
        {
            // sets up camps through game code (notables, militia), a broken template throws there
            try
            {
                SetUpPlayerClanCamps();
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("PlayAsMF OnPlayerCharacterChanged failed:", ex);
            }
        }

        /// <summary>
        /// Activates one of the player clan's camps if none is active, marks its camps as found and makes the notables supporters.
        /// </summary>
        private void SetUpPlayerClanCamps()
        {
            Clan playerClan = Clan.PlayerClan;
            if (playerClan == null || !playerClan.IsMinorFaction || playerClan.IsEliminated || IMFManager.Current == null)
                return;
            MFData? mfData = IMFManager.Current.GetClanMFData(playerClan);
            if (mfData?.Hideouts == null || mfData.Hideouts.Count == 0)
            {
                IMFDiagnostics.Info($"PlayAsMF: player clan {playerClan.Name} has no hideouts");
                return;
            }

            List<MinorFactionHideout> activeCamps = mfData.Hideouts.Where(h => h.IsActive).ToList();
            if (activeCamps.Count == 0)
            {
                MinorFactionHideout camp = mfData.Hideouts.FirstOrDefault(h => !h.IsActiveOrScheduled) ?? mfData.Hideouts[0];
                camp.ActivateHideoutFirstTime();
                if (!camp.IsActive)
                {
                    IMFDiagnostics.Info($"PlayAsMF: could not activate {camp.Settlement.StringId} for player clan {playerClan.Name}");
                    return;
                }
                activeCamps.Add(camp);
            }
            foreach (MinorFactionHideout camp in activeCamps)
            {
                if (!camp.IsSpotted)
                    camp.PlayerSpotHideout();
            }
            SupportPlayerClan();
        }

        /// <summary>
        /// Makes the notables in the player's camps supporters of the player's clan, used when the player plays as a minor faction.
        /// </summary>
        private static void SupportPlayerClan()
        {
            Clan playerClan = Clan.PlayerClan;
            if (playerClan == null || !playerClan.IsMinorFaction || IMFManager.Current == null)
                return;
            MFData? mfData = IMFManager.Current.GetClanMFData(playerClan);
            if (mfData?.Hideouts == null)
                return;
            int changedCount = 0;
            foreach (MinorFactionHideout hideout in mfData.Hideouts)
            {
                Settlement? settlement = hideout?.Settlement;
                if (settlement == null)
                    continue;
                foreach (Hero notable in new List<Hero>(settlement.Notables))
                {
                    if (notable != null && notable.IsAlive && notable.SupporterOf != playerClan)
                    {
                        notable.SupporterOf = playerClan;
                        changedCount++;
                    }
                }
            }
            if (changedCount > 0)
                IMFDiagnostics.Info($"PlayAsMF: {changedCount} hideout notable(s) now support {playerClan.Name}");
        }

        public override void SyncData(IDataStore dataStore)
        {
        }
    }
}
