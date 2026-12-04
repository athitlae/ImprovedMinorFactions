using System.Collections.Generic;
using System.Linq;
using System.Text;
using System;
using ImprovedMinorFactions.Patches;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.Party.PartyComponents;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace ImprovedMinorFactions.Source.CampaignBehaviors
{
    /// <summary>
    /// Sends beaten up minor faction parties (many wounded or low morale) to their nearest camp to recover.
    /// Parties in an army are never sent, and a party called into one on the way drops the trip.
    /// While a party is on its way its AI is locked to the trip, and it is let go when it has recovered, the camp is gone
    /// or the trip stops making sense.
    /// </summary>
    internal class MFHideoutVisitorCampaignBehavior : CampaignBehaviorBase
    {
        private const float EnterDistanceSquared = 9f;
        private const int MaxRefugeVisitorsPerClan = 2;

        internal static MFHideoutVisitorCampaignBehavior? Current { get; private set; }

        internal static void ClearCurrent() => Current = null;

        // party on its way to or staying in a camp -> where it goes, why, and for how long
        private Dictionary<MobileParty, VisitInfo> _visitors = new Dictionary<MobileParty, VisitInfo>();

        public override void RegisterEvents()
        {
            Current = this;
            CampaignEvents.DailyTickEvent.AddNonSerializedListener(this, new Action(OnDailyTick));
            CampaignEvents.HourlyTickEvent.AddNonSerializedListener(this, new Action(OnHourlyTick));
            // the game walks the party in by itself, the stay starts when it gets there
            CampaignEvents.SettlementEntered.AddNonSerializedListener(this, new Action<MobileParty, Settlement, Hero>(OnSettlementEntered));
        }

        private void OnDailyTick()
        {
            // sends parties through the game's AI and pathfinding, which can throw for parties other mods changed
            try
            {
                SendNewVisitors();
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("MFHideoutVisitorCampaignBehavior daily tick failed:", ex);
            }
        }

        private void OnHourlyTick()
        {
            // moves parties through the game's AI and pathfinding, which can throw for parties other mods changed
            try
            {
                UpdateCurrentVisitors();
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("MFHideoutVisitorCampaignBehavior hourly tick failed:", ex);
            }
        }

        /// <summary>
        /// Starts the visit when a tracked party walks into the camp it was sent to.
        /// </summary>
        private void OnSettlementEntered(MobileParty? party, Settlement? settlement, Hero? hero)
        {
            // Arrive moves the party into the settlement through game code
            try
            {
                if (party == null || settlement == null)
                    return;
                if (!_visitors.TryGetValue(party, out VisitInfo? info) || info.Arrived || info.TargetSettlement != settlement)
                    return;
                Arrive(party, info, settlement);
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("MFHideoutVisitorCampaignBehavior arrival failed:", ex);
            }
        }

        /// <summary>
        /// Marks the party as arrived, its stay starts now.
        /// </summary>
        private void Arrive(MobileParty visitor, VisitInfo info, Settlement hideout)
        {
            info.Arrived = true;
            info.VisitStart = CampaignTime.Now;
            IMFDiagnostics.Verbose($"[Visit] {visitor.StringId} ({visitor.LeaderHero?.Name}) reached {hideout.StringId}: sheltering, planned stay {info.PlannedStayHours:F0}h");
        }

        /// <summary>
        /// Checks every tracked party once an hour. Ends visits that are done or no longer make sense (party gone or fighting,
        /// called into an army, camp closed, low on food, trip too long, stuck), and walks parties that are next to the camp inside.
        /// </summary>
        private void UpdateCurrentVisitors()
        {
            if (_visitors.Count == 0)
                return;

            foreach (KeyValuePair<MobileParty, VisitInfo> entry in _visitors.ToList())
            {
                MobileParty visitor = entry.Key;
                VisitInfo info = entry.Value;

                if (visitor == null || !visitor.IsActive || visitor.MapEvent != null || visitor.IsDisbanding)
                {
                    End(visitor, info, leave: false, "the party is gone or fighting");
                    continue;
                }
                if (visitor.Army != null)
                {
                    End(visitor, info, leave: true, "called into an army");
                    continue;
                }

                MinorFactionHideout? target = Helpers.GetMFHideout(info.TargetSettlement);
                if (target == null || !target.IsActive)
                {
                    End(visitor, info, leave: visitor.CurrentSettlement == info.TargetSettlement, "the camp is gone");
                    continue;
                }

                Settlement targetSettlement = target.Settlement;
                double sinceStart = (CampaignTime.Now - info.VisitStart).ToHours;

                if (visitor.CurrentSettlement == targetSettlement)
                {
                    if (!info.Arrived)
                        Arrive(visitor, info, targetSettlement);   // we missed the enter event (happens after a load)
                    else if (visitor.GetNumDaysForFoodToLast() < LeaveWhenFoodDays)
                        End(visitor, info, leave: true, "low on food, the camp has no market");
                    else if (ReadyToLeave(sinceStart, info.PlannedStayHours,
                                 visitor.Party.NumberOfWoundedTotalMembers, visitor.Party.NumberOfAllMembers, visitor.Morale))
                        End(visitor, info, leave: true, "the visit is over");
                    continue;
                }

                if (visitor.CurrentSettlement != null)
                {
                    End(visitor, info, leave: false, "the party went into another settlement");
                    continue;
                }
                // the food check before leaving assumed the planned trip, a detour can still eat through it
                if (visitor.Party.IsStarving || visitor.GetNumDaysForFoodToLast() < LeaveWhenFoodDays)
                {
                    End(visitor, info, leave: false, "running out of food on the way");
                    continue;
                }
                if (sinceStart > info.TravelBudgetHours)
                {
                    End(visitor, info, leave: false, "the trip took too long");
                    continue;
                }
                double distance = visitor.GetPosition2D.Distance(targetSettlement.GetPosition2D);
                if (distance < info.BestDistance - ProgressStep)
                {
                    info.BestDistance = distance;
                    info.LastProgress = CampaignTime.Now;
                }
                else if ((CampaignTime.Now - info.LastProgress).ToHours > StuckHours)
                {
                    End(visitor, info, leave: false, "stopped getting closer to the camp");
                    continue;
                }
                if (visitor.GetPosition2D.DistanceSquared(targetSettlement.GetPosition2D) < EnterDistanceSquared)
                {
                    EnterSettlementAction.ApplyForParty(visitor, targetSettlement);
                    if (!info.Arrived)
                        Arrive(visitor, info, targetSettlement);
                }
            }
        }

        /// <summary>
        /// Stops tracking a party and gives its AI back.
        /// </summary>
        /// <param name="leave">also make the party leave the camp</param>
        /// <param name="why">reason for the log</param>
        private void End(MobileParty? visitor, VisitInfo info, bool leave, string why)
        {
            if (visitor != null)
            {
                _visitors.Remove(visitor);
                Release(visitor, leave);
                IMFDiagnostics.Verbose($"[Visit] {visitor.StringId} ({visitor.LeaderHero?.Name}) done with {info.TargetSettlement?.StringId}: {why}");
            }
        }

        /// <summary>
        /// Gives a party its AI back, and makes it leave the settlement if asked.
        /// </summary>
        private static void Release(MobileParty visitor, bool leave)
        {
            if (!visitor.IsActive)
                return;
            visitor.Ai.SetDoNotMakeNewDecisions(false);
            visitor.Ai.RethinkAtNextHourlyTick = true;
            // in a battle the map event owns it, it rethinks once that's over
            if (visitor.MapEvent != null)
                return;
            if (leave && visitor.CurrentSettlement != null && visitor.MapEvent == null)
                LeaveSettlementAction.ApplyForParty(visitor);
            visitor.RecalculateShortTermBehavior();
        }

        /// <summary>
        /// Once a day per clan: sends beaten up parties to the nearest camp, at most 2 at a time per clan.
        /// </summary>
        private void SendNewVisitors()
        {
            if (IMFManager.Current == null)
                return;

            foreach (Clan clan in Clan.All.ToList())
            {
                if (clan == null || !clan.IsMinorFaction || clan.IsEliminated || clan.IsRebelClan)
                    continue;

                List<MinorFactionHideout> hideouts = IMFManager.Current.GetActiveHideoutsOfClan(clan);
                if (hideouts.Count == 0)
                    continue;

                List<MobileParty> free = GetFreeParties(clan);
                if (free.Count == 0)
                    continue;

                int sheltering = _visitors.Count(v => GetPartyClan(v.Key) == clan);
                foreach (MobileParty party in free)
                {
                    if (sheltering >= MaxRefugeVisitorsPerClan)
                        break;
                    // a starving party needs a market not a camp, vanilla AI handles that
                    if (party.Party.IsStarving
                        || !NeedsRefuge(party.Party.NumberOfWoundedTotalMembers, party.Party.NumberOfAllMembers, party.Morale))
                        continue;
                    MinorFactionHideout? camp = NearestCampInReach(party, hideouts);
                    if (camp == null || !TrySendPartyToHideout(party, camp.Settlement))
                        continue;
                    sheltering++;
                }
            }
        }

        private static Clan? GetPartyClan(MobileParty party) => party.ActualClan ?? party.LeaderHero?.Clan;

        private static double DistanceTo(MobileParty party, MinorFactionHideout camp) =>
            party.GetPosition2D.Distance(camp.Settlement.GetPosition2D);

        /// <summary>
        /// Checks if a party and a camp are on the same navmesh island, so visitors don't pick camps across the sea.
        /// </summary>
        /// <returns>true if they are, or if it can't tell</returns>
        private static bool SameLand(MobileParty party, MinorFactionHideout camp)
        {
            // the navmesh lookups are native calls
            try
            {
                PathFaceRecord partyFace = Campaign.Current.MapSceneWrapper.GetFaceIndex(party.Position);
                PathFaceRecord campFace = Campaign.Current.MapSceneWrapper.GetFaceIndex(camp.Settlement.Position);
                if (!partyFace.IsValid() || !campFace.IsValid())
                    return true;
                return partyFace.FaceIslandIndex == campFace.FaceIslandIndex;
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Verbose($"[Visit] island check failed for {party.StringId} / {camp.Settlement.StringId}: {ex.Message}");
                return true;
            }
        }

        /// <summary>
        /// Gets the closest camp on the party's land that is within reach.
        /// </summary>
        /// <returns>the camp, or null if none is close enough</returns>
        private static MinorFactionHideout? NearestCampInReach(MobileParty party, List<MinorFactionHideout> camps)
        {
            var usable = camps.Where(c => SameLand(party, c)).ToList();
            int at = NearestWithinReach(usable.Select(c => DistanceTo(party, c)).ToArray());
            return at < 0 ? null : usable[at];
        }

        /// <summary>
        /// Gets the clan's parties that are free to visit a camp, see IsFree.
        /// </summary>
        private List<MobileParty> GetFreeParties(Clan clan)
        {
            var found = new List<MobileParty>();
            void AddIfFree(MobileParty? party)
            {
                if (party != null && !found.Contains(party) && IsFree(party))
                    found.Add(party);
            }

            foreach (WarPartyComponent component in clan.WarPartyComponents)
                AddIfFree(component.MobileParty);
            AddIfFree(clan.Leader?.PartyBelongedTo);
            foreach (Hero hero in clan.Heroes)
                if (hero != clan.Leader)
                    AddIfFree(hero.PartyBelongedTo);
            return found;
        }

        /// <summary>
        /// Checks that a party isn't busy: not the player's, not at sea, not fighting, besieging or in an army,
        /// not in a settlement, has a leader and troops, and isn't already locked by something else.
        /// </summary>
        private bool IsFree(MobileParty party)
        {
            if (!party.IsActive || party.IsMainParty || party.IsDisbanding || party.IsCurrentlyAtSea)
                return false;
            if (party.MapEvent != null || party.SiegeEvent != null || party.BesiegedSettlement != null || party.Army != null || party.AttachedTo != null)
                return false;
            if (party.CurrentSettlement != null || party.LeaderHero == null || party.MemberRoster.TotalManCount == 0)
                return false;
            if (party.Ai.DoNotMakeNewDecisions || party.Ai.IsDisabled)
                return false;
            return !_visitors.ContainsKey(party);
        }

        /// <summary>
        /// Sends a party to a camp and starts tracking it. Camps have no market, so the party only goes if it has food for the trip and the stay.
        /// </summary>
        /// <returns>true if the party was sent</returns>
        private bool TrySendPartyToHideout(MobileParty party, Settlement targetSettlement)
        {
            double distance = party.GetPosition2D.Distance(targetSettlement.GetPosition2D);
            double travel = PlanTravelHours(distance, party.Speed);
            double stay = PlanStayHours(MBRandom.RandomFloat);
            if (!HasFoodFor(party.GetNumDaysForFoodToLast(), travel + stay))
                return false;
            party.Ai.SetDoNotMakeNewDecisions(true);
            // pathfinding is a native call
            try
            {
                party.SetMoveGoToSettlement(targetSettlement, party.NavigationCapability, false);
                party.RecalculateShortTermBehavior();
            }
            catch (Exception ex)
            {
                // not tracked yet, so nothing else would ever unlock its AI
                party.Ai.SetDoNotMakeNewDecisions(false);
                party.Ai.RethinkAtNextHourlyTick = true;
                IMFDiagnostics.Log($"sending {party.StringId} to {targetSettlement.StringId} failed:", ex);
                return false;
            }
            _visitors[party] = new VisitInfo(CampaignTime.Now, targetSettlement, stay, travel);
            IMFDiagnostics.Verbose($"[Visit] {party.StringId} ({party.LeaderHero?.Name}, {GetPartyClan(party)?.StringId}) heads for {targetSettlement.StringId} " +
                                $"to recover ({distance:F0} units)");
            return true;
        }

        /// <summary>
        /// Lists the tracked parties and how far along their visits are, for the console.
        /// </summary>
        internal string Describe()
        {
            if (_visitors.Count == 0)
                return "No parties are on their way to a camp.";
            var sb = new StringBuilder();
            foreach (KeyValuePair<MobileParty, VisitInfo> visitor in _visitors)
            {
                double hours = (CampaignTime.Now - visitor.Value.VisitStart).ToHours;
                sb.AppendLine($"{visitor.Key.StringId} ({visitor.Key.LeaderHero?.Name}) -> {visitor.Value.TargetSettlement?.StringId}: " +
                              (visitor.Value.Arrived ? $"inside {hours:F0}h of {visitor.Value.PlannedStayHours:F0}h" : $"travelling {hours:F0}h, about {visitor.Value.TravelBudgetHours:F0}h expected"));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Saves and loads the tracked visits.
        /// They're saved as parallel lists, the save can't take a dictionary of a private type.
        /// </summary>
        public override void SyncData(IDataStore dataStore)
        {
            List<MobileParty>? parties = null;
            List<Settlement>? targets = null;
            List<CampaignTime>? starts = null;
            List<bool>? arrived = null;
            List<double>? stays = null;
            List<double>? budgets = null;
            if (dataStore.IsSaving)
            {
                List<KeyValuePair<MobileParty, VisitInfo>> live = _visitors.Where(e => e.Key != null && e.Value.TargetSettlement != null).ToList();
                parties = live.Select(e => e.Key).ToList();
                targets = live.Select(e => e.Value.TargetSettlement).ToList();
                starts = live.Select(e => e.Value.VisitStart).ToList();
                arrived = live.Select(e => e.Value.Arrived).ToList();
                stays = live.Select(e => e.Value.PlannedStayHours).ToList();
                budgets = live.Select(e => e.Value.TravelBudgetHours).ToList();
            }
            dataStore.SyncData("_mfhvParties", ref parties);
            dataStore.SyncData("_mfhvTargets", ref targets);
            dataStore.SyncData("_mfhvStarts", ref starts);
            dataStore.SyncData("_mfhvArrived", ref arrived);
            dataStore.SyncData("_mfhvStays", ref stays);
            dataStore.SyncData("_mfhvBudgets", ref budgets);

            if (dataStore.IsLoading)
            {
                _visitors = new Dictionary<MobileParty, VisitInfo>();
                if (parties != null && targets != null && starts != null && arrived != null && stays != null && budgets != null)
                {
                    int savedCount = new[] { parties.Count, targets.Count, starts.Count, arrived.Count, stays.Count, budgets.Count }.Min();
                    for (int i = 0; i < savedCount; i++)
                    {
                        if (parties[i] == null || targets[i] == null)
                            continue;
                        _visitors[parties[i]] = new VisitInfo(starts[i], targets[i], stays[i], budgets[i]) { Arrived = arrived[i] };
                    }
                }
            }
        }

        /// <summary>
        /// A tracked visit: where the party is going, when it left or arrived and how long it may take.
        /// </summary>
        private sealed class VisitInfo
        {
            public CampaignTime VisitStart;
            public readonly Settlement TargetSettlement;
            public bool Arrived;
            public readonly double PlannedStayHours;
            public readonly double TravelBudgetHours;
            public double BestDistance = double.MaxValue;
            public CampaignTime LastProgress = CampaignTime.Now;

            public VisitInfo(CampaignTime visitStart, Settlement targetSettlement, double plannedStayHours, double travelBudgetHours)
            {
                VisitStart = visitStart;
                TargetSettlement = targetSettlement;
                PlannedStayHours = plannedStayHours;
                TravelBudgetHours = travelBudgetHours;
            }
        }

        internal const double HideWoundedShare = 0.30;
        internal const float HideMorale = 35f;
        internal const double RecoveredWoundedShare = 0.10;
        internal const float RecoveredMorale = 50f;

        internal const double MinStayHours = 12;
        internal const double MaxStayHours = 96;

        // map units, one is about 15 minutes of walking
        internal const double MaxRefugeDistance = 90;

        internal const double StuckHours = 24;
        internal const double ProgressStep = 0.5;

        internal const double LeaveWhenFoodDays = 1;

        /// <summary>
        /// Checks if a party is beaten up enough to go recover at a camp: 30% wounded or morale under 35.
        /// </summary>
        internal static bool NeedsRefuge(int wounded, int total, float morale)
        {
            if (total <= 0)
                return false;
            return wounded >= HideWoundedShare * total || morale < HideMorale;
        }

        /// <summary>
        /// Checks if a recovering party is good to leave: at most 10% wounded and morale 50 or more.
        /// </summary>
        internal static bool Recovered(int wounded, int total, float morale)
        {
            return total <= 0 || (wounded <= RecoveredWoundedShare * total && morale >= RecoveredMorale);
        }

        /// <summary>
        /// How long a party plans to stay to recover: 2 to 4 days.
        /// </summary>
        /// <param name="roll01">random number from 0 to 1</param>
        internal static double PlanStayHours(double roll01)
        {
            double clampedRoll = Math.Min(Math.Max(roll01, 0.0), 1.0);
            return 48 + clampedRoll * 48;
        }

        /// <summary>
        /// Checks if a party in a camp should leave. It stays at least 12 hours and at most 4 days, otherwise until its planned time is up
        /// and it has recovered.
        /// </summary>
        /// <param name="stayedHours">hours since it arrived</param>
        /// <param name="plannedHours">from PlanStayHours</param>
        internal static bool ReadyToLeave(double stayedHours, double plannedHours, int wounded, int total, float morale)
        {
            if (stayedHours < MinStayHours)
                return false;
            if (stayedHours >= MaxStayHours)
                return true;
            if (stayedHours < plannedHours)
                return false;
            return Recovered(wounded, total, morale);
        }

        /// <summary>
        /// Checks that the party's food lasts the trip and stay plus one spare day.
        /// </summary>
        /// <param name="foodDays">days the party's food lasts</param>
        /// <param name="tripHours">travel plus stay</param>
        internal static bool HasFoodFor(double foodDays, double tripHours)
        {
            return foodDays * 24 >= tripHours + LeaveWhenFoodDays * 24;
        }

        /// <summary>
        /// How long a trip is allowed to take before we give up on it, from 1 to 5 days.
        /// </summary>
        /// <param name="speedUnitsPerHour">the party's map speed</param>
        internal static double PlanTravelHours(double distance, double speedUnitsPerHour)
        {
            double speed = Math.Max(0.5, speedUnitsPerHour);
            return Math.Min(120, Math.Max(24, distance / speed * 1.8 + 12));
        }

        /// <summary>
        /// Checks if a camp is close enough to go recover in.
        /// </summary>
        internal static bool WithinReach(double distance)
        {
            return distance >= 0 && distance <= MaxRefugeDistance;
        }

        /// <summary>
        /// Gets the index of the smallest distance that is within reach.
        /// </summary>
        /// <returns>the index, or -1 if none is</returns>
        internal static int NearestWithinReach(double[] distances)
        {
            int best = -1;
            if (distances == null)
                return best;
            for (int i = 0; i < distances.Length; i++)
                if (WithinReach(distances[i]) && (best < 0 || distances[i] < distances[best]))
                    best = i;
            return best;
        }
    }

    /// <summary>
    /// Console command for checking visits: imf.visits.
    /// </summary>
    internal static class ImfConsoleCommands
    {
        [CommandLineFunctionality.CommandLineArgumentFunction("visits", "imf")]
        public static string Visits(List<string> args)
        {
            MFHideoutVisitorCampaignBehavior? behavior = MFHideoutVisitorCampaignBehavior.Current;
            return behavior == null ? "No campaign is running." : behavior.Describe();
        }
    }

}
