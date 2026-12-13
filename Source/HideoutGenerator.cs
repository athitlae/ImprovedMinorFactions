using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using ImprovedMinorFactions.Patches;
using TaleWorlds.Library;
using System;

namespace ImprovedMinorFactions
{
    /// <summary>
    /// What the save remembers about a converted or moved camp, so the next load can rebuild it the same way.
    /// </summary>
    public sealed class SavedHideout
    {
        public string OwnerId { get; set; } = "";
        public string? CultureRef { get; set; }       // "Culture.x" of the owner clan, null if we don't know
    }

    /// <summary>
    /// Gives minor factions camps on maps that don't ship IMF hideout data. Runs on settlements.xml while the game loads it,
    /// before any settlement exists: picks bandit hideout rows near each clan's home and rewrites them into minor faction camps.
    /// On a saved game ApplySaved redoes the conversions the save remembers instead of planning new ones.
    /// </summary>
    public static class HideoutGenerator
    {
        private const string MfComplexTemplate = "LocationComplexTemplate.mf_hideout_complex";
        private const string MfCenterId = "mf_hideout_center";

        private const string UnassignedOwner = "none";

        /// <summary>
        /// A bandit hideout row that can be turned into a camp.
        /// </summary>
        private sealed class Donor
        {
            public XmlElement Row = null!;
            public string Id = "";
            public Vec2 Position;
            public string Scene = "";
            public string BanditCulture = "";   // the row's "Culture.x", donors are capped per bandit culture
        }

        /// <summary>
        /// A donor row picked for a clan, with the culture the camp will get.
        /// </summary>
        private sealed class CampAssignment
        {
            public Donor Donor = null!;
            public ClanInfo Clan = null!;
            public string Culture = "";
        }

        /// <summary>
        /// Plans and converts camps for every minor faction that doesn't have one in the document yet.
        /// Each clan takes the bandit hideouts nearest its home. Of each bandit culture's hideouts at most MaxDonorFraction
        /// can become camps, so every bandit culture keeps most of its hideouts (they set how many bandit parties spawn).
        /// When there aren't enough, the cap goes up to MaxFairDonorFraction and every clan gets one camp before anyone gets a second. Camp rows for missing or disabled clans are removed.
        /// </summary>
        /// <param name="doc">the settlements document, changed in place</param>
        /// <param name="registry">clans and cultures read earlier in the load</param>
        /// <param name="options">settings from imf_hideouts.xml</param>
        /// <param name="resolveClan">extra lookup for clans the registry doesn't have, e.g. ones another mod adds later</param>
        /// <param name="context">tells which map is loaded and which of our shipped rows don't fit it</param>
        /// <param name="config">per-faction settings from mf_data.xml</param>
        /// <returns>counts for the summary line in IMF.log</returns>
        public static GeneratorReport Apply(XmlDocument doc, ClanRegistry registry, GeneratorOptions options, Func<string, bool>? resolveClan = null,
            GeneratorContext? context = null, IMFConfig? config = null)
        {
            var report = new GeneratorReport();
            XmlElement? root = doc.DocumentElement;
            if (root == null || root.Name != "Settlements")
            {
                report.Skipped = "not a Settlements document";
                return report;
            }
            if (!options.Enabled)
            {
                report.Skipped = "disabled";
                return report;
            }
            if (registry.Count == 0)
            {
                // Clans aren't loaded yet. If we ran now every row in settlements.xml would look like it has no clan.
                report.Skipped = "no clans captured";
                return report;
            }

            List<XmlElement> rows = root.ChildNodes.OfType<XmlElement>().Where(e => e.Name == "Settlement").ToList();
            // settlement id -> its map position
            var coords = new Dictionary<string, Vec2>(StringComparer.Ordinal);
            foreach (XmlElement row in rows)
                if (TryReadPosition(row, out Vec2 position))
                    coords[row.GetAttribute("id")] = position;

            var toRemove = new List<XmlElement>();
            // clan ids that already have a camp row in the document
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (XmlElement row in rows)
            {
                if (!HasMfComponent(row))
                    continue;
                string owner = ClanRegistry.StripPrefix(row.GetAttribute("owner"), "Faction.");
                if (options.Force)
                {
                    toRemove.Add(row);
                    report.ForcedRemoved++;
                    continue;
                }
                if (context != null && context.IsForeign(row.GetAttribute("id")))
                {
                    toRemove.Add(row);
                    report.ForeignDropped++;
                    IMFDiagnostics.Verbose($"[Hideouts] foreign {row.GetAttribute("id")} (no spot for it on this map) dropped");
                    continue;
                }
                if (config != null && owner.Length > 0 && owner != UnassignedOwner && !config.IsEnabled(owner))
                {
                    toRemove.Add(row);
                    report.DisabledDropped++;
                    IMFDiagnostics.Verbose($"[Hideouts] disabled {row.GetAttribute("id")} (faction {owner} is switched off in mf_data.xml) dropped");
                    continue;
                }
                if (owner == UnassignedOwner)
                    continue;
                bool known = registry.Contains(owner) || (resolveClan != null && resolveClan(owner));
                if (!known)
                {
                    toRemove.Add(row);
                    report.OrphansDropped++;
                    IMFDiagnostics.Verbose($"[Hideouts] orphan {row.GetAttribute("id")} owner={owner} dropped");
                    continue;
                }
                covered.Add(owner);
            }

            // settlement ids that are some clan's home, those rows are never taken as donors
            var homes = new HashSet<string>(
                registry.All.Where(c => !string.IsNullOrEmpty(c.HomeId)).Select(c => c.HomeId!),
                StringComparer.Ordinal);
            var donors = new List<Donor>();
            foreach (XmlElement row in rows)
            {
                string id = row.GetAttribute("id");
                if (id.Length == 0 || homes.Contains(id) || !coords.TryGetValue(id, out Vec2 pos))
                    continue;
                if (!HasComponent(row, "Hideout"))
                    continue;
                string scene = GetFirstScene(row);
                if (scene.Length == 0)
                    continue;
                donors.Add(new Donor { Row = row, Id = id, Position = pos, Scene = scene, BanditCulture = row.GetAttribute("culture") });
            }
            report.Donors = donors.Count;

            List<ClanInfo> eligible = registry.All
                .Where(c => c.IsMinor && !c.IsBandit && !c.IsPlayer && c.Culture.Length > 0 && (config == null || config.IsEnabled(c.Id)))
                .OrderBy(c => c.Id, StringComparer.Ordinal)
                .ToList();
            List<ClanInfo> clansToPlan = eligible.Where(c => !covered.Contains(c.Id)).ToList();
            report.Clans = eligible.Count;
            report.Covered = eligible.Count - clansToPlan.Count;

            Vec2 centroid = donors.Count == 0
                ? Vec2.Zero
                : new Vec2(donors.Average(d => d.Position.X), donors.Average(d => d.Position.Y));
            Vec2 GetAnchor(ClanInfo clan, bool log)
            {
                if (clan.HomeId != null && coords.TryGetValue(clan.HomeId, out Vec2 home))
                    return home;
                if (log)
                    IMFDiagnostics.Verbose($"[Hideouts] clan {clan.Id}: home '{clan.HomeId ?? "?"}' not in document, anchored at donor centroid");
                return centroid;
            }

            int GetCampCount(ClanInfo clan)
            {
                int? configured = config?.HideoutCount(clan.Id);
                if (configured.HasValue)
                    return configured.Value;
                int active = config?.NumActiveHideouts(clan.Id) ?? 1;
                return Math.Max(options.PerClan ?? (1 + active), 1);
            }

            // clan id -> its own home row, when that row is a bandit hideout
            var ownBase = new Dictionary<string, Donor>(StringComparer.Ordinal);
            // home settlement ids already given to a clan
            var claimedHomes = new HashSet<string>(StringComparer.Ordinal);
            foreach (ClanInfo clan in clansToPlan)
            {
                if (clan.HomeId == null || GetCampCount(clan) == 0 || claimedHomes.Contains(clan.HomeId))
                    continue;
                XmlElement? homeRow = rows.FirstOrDefault(r => r.GetAttribute("id") == clan.HomeId);
                if (homeRow == null || !HasComponent(homeRow, "Hideout") || HasMfComponent(homeRow) || !coords.TryGetValue(clan.HomeId, out Vec2 homePos))
                    continue;
                string homeScene = GetFirstScene(homeRow);
                if (homeScene.Length == 0)
                    continue;
                claimedHomes.Add(clan.HomeId);
                ownBase[clan.Id] = new Donor { Row = homeRow, Id = clan.HomeId, Position = homePos, Scene = homeScene };
            }

            int GetCampsToPlan(ClanInfo clan) => Math.Max(GetCampCount(clan) - (ownBase.ContainsKey(clan.Id) ? 1 : 0), 0);

            List<Vec2> anchors = clansToPlan.Where(c => GetCampsToPlan(c) > 0).Select(c => GetAnchor(c, false)).ToList();

            List<CampAssignment> PlanNearestFirst(List<Donor> pool, bool log)
            {
                var free = new List<Donor>(pool);
                var planned = new List<CampAssignment>();
                foreach (ClanInfo clan in clansToPlan)
                {
                    Vec2 anchor = GetAnchor(clan, log);
                    int campsNeeded = GetCampsToPlan(clan);
                    int campsPlanned = 0;
                    while (campsPlanned < campsNeeded && free.Count > 0)
                    {
                        Donor donor = FindNearestDonor(free, anchor);
                        free.Remove(donor);
                        planned.Add(new CampAssignment { Donor = donor, Clan = clan, Culture = PickCampCulture(clan, donor, registry.IsBanditCulture, rows, coords) });
                        campsPlanned++;
                    }
                }
                return planned;
            }

            // one hideout each before anyone gets a second
            List<CampAssignment> PlanFairly(List<Donor> pool)
            {
                var free = new List<Donor>(pool);
                var planned = new List<CampAssignment>();
                foreach (ClanInfo clan in clansToPlan)
                {
                    if (GetCampsToPlan(clan) == 0)
                        continue;
                    if (free.Count == 0)
                        break;
                    Donor donor = FindNearestDonor(free, GetAnchor(clan, false));
                    free.Remove(donor);
                    planned.Add(new CampAssignment { Donor = donor, Clan = clan, Culture = PickCampCulture(clan, donor, registry.IsBanditCulture, rows, coords) });
                }
                foreach (ClanInfo clan in clansToPlan)
                {
                    int campsPlanned = planned.Count(p => p.Clan == clan);
                    if (campsPlanned == 0)
                        continue;
                    int campsNeeded = GetCampsToPlan(clan);
                    Vec2 anchor = GetAnchor(clan, false);
                    while (campsPlanned < campsNeeded && free.Count > 0)
                    {
                        Donor donor = FindNearestDonor(free, anchor);
                        free.Remove(donor);
                        planned.Add(new CampAssignment { Donor = donor, Clan = clan, Culture = PickCampCulture(clan, donor, registry.IsBanditCulture, rows, coords) });
                        campsPlanned++;
                    }
                }
                return planned;
            }

            List<Donor> pool = GetDonorPool(donors, anchors, options.MaxDonorFraction, true);
            report.Pool = pool.Count;
            List<CampAssignment> plan = PlanNearestFirst(pool, true);
            if (clansToPlan.Any(c => GetCampsToPlan(c) > 0 && plan.All(p => p.Clan != c)) && donors.Count > 0)
            {
                List<CampAssignment> fairPlan = PlanFairly(GetDonorPool(donors, anchors, options.MaxFairDonorFraction, false));
                if (fairPlan.Select(p => p.Clan).Distinct().Count() > plan.Select(p => p.Clan).Distinct().Count())
                {
                    plan = fairPlan;
                    IMFDiagnostics.Verbose("[Hideouts] scarce donors: every clan gets one hideout before any gets a spare");
                }
            }

            foreach (ClanInfo clan in clansToPlan)
                if (ownBase.TryGetValue(clan.Id, out Donor? homeDonor))
                {
                    plan.Add(new CampAssignment { Donor = homeDonor, Clan = clan, Culture = PickCampCulture(clan, homeDonor, registry.IsBanditCulture, rows, coords) });
                    IMFDiagnostics.Verbose($"[Hideouts] {homeDonor.Id} is {clan.Id}'s own home and a hideout row: it becomes the clan's first hideout");
                }

            foreach (CampAssignment assignment in plan)
            {
                Vec2 anchor = GetAnchor(assignment.Clan, false);
                IMFDiagnostics.Verbose(string.Format(CultureInfo.InvariantCulture,
                    "[Hideouts] {0} -> {1} scene={2} dist={3:F1}", assignment.Donor.Id, assignment.Clan.Id, assignment.Donor.Scene, anchor.Distance(assignment.Donor.Position)));
                if (assignment.Culture != assignment.Clan.Culture)
                    IMFDiagnostics.Verbose($"[Hideouts] {assignment.Donor.Id}: {assignment.Clan.Culture} is a bandit culture, hideout culture set to {assignment.Culture}");
            }
            foreach (ClanInfo clan in clansToPlan)
                if (plan.Count(p => p.Clan == clan) < GetCampCount(clan))
                    report.Short.Add(clan.Id);

            foreach (XmlElement row in toRemove)
                root.RemoveChild(row);
            foreach (CampAssignment assignment in plan)
                ConvertRow(doc, assignment.Donor, assignment.Clan.Id, assignment.Culture, ownBase.TryGetValue(assignment.Clan.Id, out Donor? ownDonor) && ownDonor == assignment.Donor);
            report.Converted = plan.Count;
            if (config != null)
                report.ScenesSet += ApplyConfigScenes(doc, config);
            return report;
        }

        /// <summary>
        /// Picks the camp's culture. An active camp with a bandit culture crashes, so bandit-culture clans get
        /// the culture of their home, or of the nearest town to the camp.
        /// </summary>
        private static string PickCampCulture(ClanInfo clan, Donor donor, Func<string, bool> isBanditCulture,
            List<XmlElement> rows, Dictionary<string, Vec2> coords)
        {
            if (!isBanditCulture(clan.Culture))
                return clan.Culture;

            if (clan.HomeId != null)
            {
                XmlElement? home = rows.FirstOrDefault(r => r.GetAttribute("id") == clan.HomeId);
                if (home != null && IsRegularCultureRow(home, isBanditCulture))
                    return home.GetAttribute("culture");
            }

            return GetNearestRegularCulture(donor.Position, isBanditCulture, rows, coords, clan.Culture);
        }

        /// <summary>
        /// Gets the culture of the closest non-bandit settlement to a point.
        /// </summary>
        /// <param name="fallback">returned when there is no such settlement</param>
        private static string GetNearestRegularCulture(Vec2 point, Func<string, bool> isBanditCulture,
            List<XmlElement> rows, Dictionary<string, Vec2> coords, string fallback)
        {
            XmlElement? nearest = null;
            double nearestDistance = double.MaxValue;
            foreach (XmlElement row in rows)
            {
                if (!IsRegularCultureRow(row, isBanditCulture) || !coords.TryGetValue(row.GetAttribute("id"), out Vec2 position))
                    continue;
                double distance = point.DistanceSquared(position);
                if (distance < nearestDistance)
                {
                    nearest = row;
                    nearestDistance = distance;
                }
            }
            return nearest != null ? nearest.GetAttribute("culture") : fallback;
        }

        private static bool IsRegularCultureRow(XmlElement row, Func<string, bool> isBanditCulture)
        {
            string culture = row.GetAttribute("culture");
            return culture.Length > 0
                && !isBanditCulture(culture)
                && !HasComponent(row, "Hideout")
                && !HasMfComponent(row);
        }

        /// <summary>
        /// Rewrites a bandit hideout row into a minor faction camp owned by the clan: swaps the Hideout component for
        /// MinorFactionHideout, keeps its icon and scene, and gives it the camp location complex.
        /// </summary>
        /// <param name="keepName">keep the map's name for the row, used when the row is the clan's own home</param>
        private static void ConvertRow(XmlDocument doc, Donor donor, string clanId, string culture, bool keepName = false)
        {
            XmlElement row = donor.Row;
            XmlElement hideoutComponent = row["Components"]!.ChildNodes.OfType<XmlElement>().First(c => c.Name == "Hideout");
            XmlElement? sourceLocation = row["Locations"]?.ChildNodes.OfType<XmlElement>()
                .FirstOrDefault(l => l.Name == "Location" && l.GetAttribute("scene_name").Length > 0);

            row.SetAttribute("owner", "Faction." + clanId);
            row.SetAttribute("culture", culture);
            if (!keepName)   // the clan's own home keeps the name the map gave it
                row.SetAttribute("name", "{=!}Hideout");
            row.RemoveAttribute("type");
            row.SetAttribute("imf_generated", "1");

            XmlElement mfComponent = doc.CreateElement("MinorFactionHideout");
            mfComponent.SetAttribute("id", donor.Id);
            mfComponent.SetAttribute("map_icon", ReadAttribute(hideoutComponent, "map_icon", "bandit_hideout_c"));
            mfComponent.SetAttribute("scene_name", donor.Scene);
            mfComponent.SetAttribute("background_crop_position", ReadAttribute(hideoutComponent, "background_crop_position", "0.0"));
            mfComponent.SetAttribute("background_mesh", ReadAttribute(hideoutComponent, "background_mesh", "empire_twn_scene_bg"));
            mfComponent.SetAttribute("wait_mesh", ReadAttribute(hideoutComponent, "wait_mesh", ""));
            mfComponent.SetAttribute("gate_rotation", ReadAttribute(hideoutComponent, "gate_rotation", "0.0"));
            hideoutComponent.ParentNode!.ReplaceChild(mfComponent, hideoutComponent);

            XmlElement? locations = row["Locations"];
            if (locations == null)
            {
                locations = doc.CreateElement("Locations");
                row.AppendChild(locations);
            }
            while (locations.FirstChild != null)
                locations.RemoveChild(locations.FirstChild);
            locations.SetAttribute("complex_template", MfComplexTemplate);

            XmlElement center = doc.CreateElement("Location");
            center.SetAttribute("id", MfCenterId);
            center.SetAttribute("scene_name", donor.Scene);
            for (int i = 1; i <= 3; i++)
            {
                string key = "scene_name_" + i;
                if (sourceLocation != null && sourceLocation.HasAttribute(key))
                    center.SetAttribute(key, sourceLocation.GetAttribute(key));
            }
            locations.AppendChild(center);
        }

        /// <summary>
        /// Checks if a settlement row is already a minor faction camp.
        /// </summary>
        private static bool HasMfComponent(XmlElement settlement)
        {
            XmlElement? components = settlement["Components"];
            if (components == null)
                return false;
            foreach (XmlElement component in components.ChildNodes.OfType<XmlElement>())
            {
                if (component.Name == "MinorFactionHideout")
                    return true;
                if (component.Name == "CustomSettlementComponent" && component.GetAttribute("component_name") == "MinorFactionHideout")
                    return true;
            }
            return false;
        }

        private static bool HasComponent(XmlElement settlement, string name)
        {
            XmlElement? components = settlement["Components"];
            return components != null && components.ChildNodes.OfType<XmlElement>().Any(c => c.Name == name);
        }

        /// <summary>
        /// Gets the first scene a settlement row lists, from its locations or its hideout component.
        /// </summary>
        /// <returns>the scene name, or an empty string</returns>
        private static string GetFirstScene(XmlElement settlement)
        {
            XmlElement? locations = settlement["Locations"];
            if (locations != null)
            {
                foreach (XmlElement location in locations.ChildNodes.OfType<XmlElement>())
                {
                    if (location.Name == "Location" && location.GetAttribute("scene_name").Length > 0)
                        return location.GetAttribute("scene_name");
                }
            }
            XmlElement? hideoutComponent = settlement["Components"]?.ChildNodes.OfType<XmlElement>().FirstOrDefault(c => c.Name == "Hideout");
            return hideoutComponent?.GetAttribute("scene_name") ?? "";
        }

        /// <summary>
        /// Reads posX and posY from a settlement row.
        /// </summary>
        private static bool TryReadPosition(XmlElement row, out Vec2 position)
        {
            position = default;
            if (!double.TryParse(row.GetAttribute("posX"), NumberStyles.Float, CultureInfo.InvariantCulture, out double x))
                return false;
            if (!double.TryParse(row.GetAttribute("posY"), NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
                return false;
            position = new Vec2((float)x, (float)y);
            return true;
        }

        /// <summary>
        /// Gets the free donor closest to a point. Ties keep file order so every load plans the same.
        /// </summary>
        /// <summary>
        /// Gets the hideouts that may become camps: from each bandit culture, the share given by fraction (rounded down),
        /// taking the ones closest to a clan that needs a camp. The rest stay bandit hideouts.
        /// </summary>
        /// <param name="anchors">homes of the clans that still need camps</param>
        /// <param name="log">write each culture's count to IMF.log</param>
        private static List<Donor> GetDonorPool(List<Donor> donors, List<Vec2> anchors, double fraction, bool log)
        {
            var pool = new List<Donor>();
            if (anchors.Count == 0)
                return pool;
            foreach (IGrouping<string, Donor> banditCulture in donors.GroupBy(d => d.BanditCulture, StringComparer.Ordinal))
            {
                int hideoutCount = banditCulture.Count();
                int allowed = (int)Math.Floor(fraction * hideoutCount);
                pool.AddRange(banditCulture
                    .OrderBy(d => anchors.Min(anchor => anchor.DistanceSquared(d.Position)))
                    .ThenBy(d => d.Id, StringComparer.Ordinal)
                    .Take(allowed));
                if (log)
                    IMFDiagnostics.Verbose($"[Hideouts] {(banditCulture.Key.Length > 0 ? banditCulture.Key : "no culture")}: {allowed} of {hideoutCount} hideouts can become camps");
            }
            return pool;
        }

        private static Donor FindNearestDonor(List<Donor> free, Vec2 anchor)
        {
            Donor best = free[0];
            double bestDistance = anchor.DistanceSquared(best.Position);
            for (int i = 1; i < free.Count; i++)
            {
                double distance = anchor.DistanceSquared(free[i].Position);
                if (distance < bestDistance)
                {
                    best = free[i];
                    bestDistance = distance;
                }
            }
            return best;
        }

        private static string ReadAttribute(XmlElement element, string name, string fallback)
        {
            string value = element.GetAttribute(name);
            return value.Length > 0 ? value : fallback;
        }

        private static readonly string[] SceneAttributes = { "scene_name", "scene_name_1", "scene_name_2", "scene_name_3" };

        /// <summary>
        /// Sets the scenes mf_data.xml lists for a faction on that faction's camps, going through the list in order.
        /// </summary>
        /// <returns>how many rows changed</returns>
        internal static int ApplyConfigScenes(XmlDocument doc, IMFConfig config)
        {
            XmlElement? root = doc.DocumentElement;
            if (root == null)
                return 0;

            // clan id -> its camp rows
            var rowsByClan = new Dictionary<string, List<XmlElement>>(StringComparer.Ordinal);
            foreach (XmlElement row in root.ChildNodes.OfType<XmlElement>().Where(e => e.Name == "Settlement"))
            {
                if (!HasMfComponent(row))
                    continue;
                string owner = ClanRegistry.StripPrefix(row.GetAttribute("owner"), "Faction.");
                if (owner.Length == 0 || owner == UnassignedOwner)
                    continue;
                if (!rowsByClan.TryGetValue(owner, out List<XmlElement>? clanRows))
                    rowsByClan[owner] = clanRows = new List<XmlElement>();
                clanRows.Add(row);
            }

            int changed = 0;
            foreach (KeyValuePair<string, List<XmlElement>> pair in rowsByClan)
            {
                IReadOnlyList<string> scenes = config.GetUsableScenes(pair.Key);
                if (scenes.Count == 0)
                    continue;
                List<XmlElement> rows = pair.Value.OrderBy(r => r.GetAttribute("id"), StringComparer.Ordinal).ToList();
                for (int i = 0; i < rows.Count; i++)
                    if (SetScene(rows[i], scenes[i % scenes.Count]))
                        changed++;
            }
            return changed;
        }

        /// <summary>
        /// Puts one scene on a camp row's component and its location's scene slots.
        /// </summary>
        /// <returns>true if anything changed</returns>
        private static bool SetScene(XmlElement row, string scene)
        {
            bool changed = false;
            XmlElement? mfComponent = row["Components"]?.ChildNodes.OfType<XmlElement>().FirstOrDefault(c => c.Name == "MinorFactionHideout");
            if (mfComponent != null && mfComponent.GetAttribute("scene_name") != scene)
            {
                mfComponent.SetAttribute("scene_name", scene);
                changed = true;
            }
            XmlElement? locations = row["Locations"];
            if (locations != null)
            {
                foreach (XmlElement location in locations.ChildNodes.OfType<XmlElement>().Where(l => l.Name == "Location" && l.GetAttribute("scene_name").Length > 0))
                {
                    foreach (string sceneAttribute in SceneAttributes)
                    {
                        if (sceneAttribute != "scene_name" && !location.HasAttribute(sceneAttribute))
                            continue;
                        if (location.GetAttribute(sceneAttribute) != scene)
                        {
                            location.SetAttribute(sceneAttribute, scene);
                            changed = true;
                        }
                    }
                }
            }
            return changed;
        }

        /// <summary>
        /// Rebuilds camps on a saved game. settlements.xml is reread on every load but the conversions aren't in it,
        /// so rows the save remembers as camps are converted again and moved camps get their saved position back.
        /// Camp rows the save doesn't know are dropped if they don't fit the loaded map, belong to a disabled faction or a missing clan,
        /// or the save is a War Sails one from before our War Sails rows and already has its own camps.
        /// </summary>
        /// <param name="savedHideout">gets what the save stored for a row id, or null</param>
        /// <param name="settlementSaved">true if the save has a settlement with that id</param>
        /// <param name="clanExists">true if the clan exists in the save</param>
        /// <param name="isBanditCulture">true for bandit cultures, those can't be used on a camp</param>
        /// <returns>counts for the summary line in IMF.log</returns>
        public static GeneratorReport ApplySaved(XmlDocument doc,
            Func<string, SavedHideout?> savedHideout,
            Func<string, bool> settlementSaved,
            Func<string, bool> clanExists,
            Func<string, bool> isBanditCulture,
            GeneratorContext? context = null,
            IMFConfig? config = null)
        {
            var report = new GeneratorReport();
            XmlElement? root = doc.DocumentElement;
            if (root == null || root.Name != "Settlements")
            {
                report.Skipped = "not a Settlements document";
                return report;
            }

            List<XmlElement> rows = root.ChildNodes.OfType<XmlElement>().Where(e => e.Name == "Settlement").ToList();
            // settlement id -> its map position
            var coords = new Dictionary<string, Vec2>(StringComparer.Ordinal);
            foreach (XmlElement row in rows)
                if (TryReadPosition(row, out Vec2 position))
                    coords[row.GetAttribute("id")] = position;

            bool saveHasCamps = rows.Any(row => savedHideout(row.GetAttribute("id")) != null);

            var toRemove = new List<XmlElement>();
            foreach (XmlElement row in rows)
            {
                bool isMf = HasMfComponent(row);
                bool isBandit = !isMf && HasComponent(row, "Hideout");
                if (!isMf && !isBandit)
                    continue;

                string id = row.GetAttribute("id");
                SavedHideout? saved = id.Length == 0 ? null : savedHideout(id);

                if (saved == null || saved.OwnerId.Length == 0)
                {
                    if (isMf && id.Length > 0 && !settlementSaved(id))
                    {
                        if (context != null && context.IsForeign(id))
                        {
                            toRemove.Add(row);
                            report.ForeignDropped++;
                            IMFDiagnostics.Verbose($"[Hideouts] foreign {id} dropped");
                            continue;
                        }
                        // a War Sails save from before our War Sails rows has converted hideouts, it keeps those
                        if (saveHasCamps && context != null && context.LoadedMap == CampaignMap.WarSails && context.IsShipped(id))
                        {
                            toRemove.Add(row);
                            report.ForeignDropped++;
                            IMFDiagnostics.Verbose($"[Hideouts] {id} is not in this save, the save keeps its own camps");
                            continue;
                        }
                        string owner = ClanRegistry.StripPrefix(row.GetAttribute("owner"), "Faction.");
                        if (config != null && owner.Length > 0 && owner != UnassignedOwner && !config.IsEnabled(owner))
                        {
                            toRemove.Add(row);
                            report.DisabledDropped++;
                            IMFDiagnostics.Verbose($"[Hideouts] disabled {id} dropped");
                            continue;
                        }
                        if (owner.Length > 0 && owner != UnassignedOwner && !clanExists(owner))
                        {
                            toRemove.Add(row);
                            report.OrphansDropped++;
                            IMFDiagnostics.Verbose($"[Hideouts] orphan {id} owner={owner} dropped");
                        }
                    }
                    continue;
                }

                if (isBandit)
                {
                    string scene = GetFirstScene(row);
                    if (scene.Length == 0)
                    {
                        IMFDiagnostics.Verbose($"[Hideouts] {id}: saved as an IMF hideout of {saved.OwnerId} but the row has no battle scene, left as is");
                        continue;
                    }
                    coords.TryGetValue(id, out Vec2 position);
                    var donor = new Donor { Row = row, Id = id, Position = position, Scene = scene };
                    string culture = !string.IsNullOrEmpty(saved.CultureRef) && !isBanditCulture(saved.CultureRef!)
                        ? saved.CultureRef!
                        : GetNearestRegularCulture(position, isBanditCulture, rows, coords, row.GetAttribute("culture"));
                    ConvertRow(doc, donor, saved.OwnerId, culture);
                    report.Converted++;
                    IMFDiagnostics.Verbose($"[Hideouts] {id} -> {saved.OwnerId} (from the save)");
                }
            }

            foreach (XmlElement row in toRemove)
                root.RemoveChild(row);
            if (config != null)
                report.ScenesSet += ApplyConfigScenes(doc, config);
            return report;
        }

    }

    /// <summary>
    /// The campaign maps our shipped camp rows are placed for.
    /// </summary>
    public enum CampaignMap
    {
        Unknown,    // the base game's settlements.xml couldn't be read, our rows are kept as they are
        Native,     // the base Calradia map
        WarSails,   // the War Sails (NavalDLC) map, which moves every settlement
        Other       // a total conversion or another mod's map, our rows don't fit it
    }

    /// <summary>
    /// Tells which map is loaded and which of the camp rows we ship fit it. Our settlements.xml is placed for the native map,
    /// settlements_war_sails.xml gives the same rows their spots on the War Sails map.
    /// </summary>
    public sealed class GeneratorContext
    {
        // ids of the camp rows our settlements.xml ships
        public ISet<string> ShippedRowIds { get; set; } = new HashSet<string>(StringComparer.Ordinal);

        // shipped row id -> its position on the War Sails map
        public Dictionary<string, Vec2> WarSailsPositions { get; set; } = new Dictionary<string, Vec2>(StringComparer.Ordinal);

        public CampaignMap LoadedMap { get; set; } = CampaignMap.Unknown;

        public bool IsShipped(string rowId) => ShippedRowIds.Contains(rowId);

        /// <summary>
        /// Checks if a row is one of ours that doesn't fit the loaded map: any of them on another mod's map,
        /// and on the War Sails map the ones that have no War Sails position yet.
        /// </summary>
        public bool IsForeign(string rowId)
        {
            if (!IsShipped(rowId))
                return false;
            switch (LoadedMap)
            {
                case CampaignMap.WarSails:
                    return !WarSailsPositions.ContainsKey(rowId);
                case CampaignMap.Other:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// On the War Sails map, writes each shipped row's War Sails position into the document.
        /// The gate position is cleared too, so the game puts the gate on the camp.
        /// </summary>
        /// <returns>how many rows got a War Sails position</returns>
        public int SetWarSailsPositions(XmlDocument doc)
        {
            if (LoadedMap != CampaignMap.WarSails)
                return 0;
            int placed = 0;
            foreach (XmlElement row in Rows(doc, regularOnly: false))
            {
                if (!WarSailsPositions.TryGetValue(row.GetAttribute("id"), out Vec2 position))
                    continue;
                row.SetAttribute("posX", position.X.ToString("R", CultureInfo.InvariantCulture));
                row.SetAttribute("posY", position.Y.ToString("R", CultureInfo.InvariantCulture));
                row.RemoveAttribute("gate_posX");
                row.RemoveAttribute("gate_posY");
                placed++;
            }
            return placed;
        }

        /// <summary>
        /// Checks if the loaded map is a given map. Matching ids isn't enough, the towns also have to be where that map has them.
        /// </summary>
        /// <param name="mapRegular">town, castle and village positions of the map</param>
        /// <param name="loaded">the same for the loaded map</param>
        /// <param name="minFraction">share of the map's settlements that must be found</param>
        /// <param name="tolerance">how far a settlement may be from its position on the map</param>
        /// <returns>true or false, or null if there's nothing to compare</returns>
        public static bool? IsSameMap(IReadOnlyDictionary<string, Vec2> mapRegular,
            IReadOnlyDictionary<string, Vec2> loaded, double minFraction = 0.5, double tolerance = 1.0)
        {
            if (mapRegular.Count == 0)
                return null;
            int found = mapRegular.Count(mapSettlement =>
                loaded.TryGetValue(mapSettlement.Key, out Vec2 loadedPosition)
                && Math.Abs(loadedPosition.X - mapSettlement.Value.X) <= tolerance && Math.Abs(loadedPosition.Y - mapSettlement.Value.Y) <= tolerance);
            return found >= minFraction * mapRegular.Count;
        }

        public static HashSet<string> SettlementIds(XmlDocument doc, bool regularOnly) =>
            new HashSet<string>(Rows(doc, regularOnly).Select(r => r.GetAttribute("id")), StringComparer.Ordinal);

        /// <summary>
        /// Gets the position of each settlement row in a document.
        /// </summary>
        /// <param name="regularOnly">skip hideouts and camps</param>
        public static Dictionary<string, Vec2> SettlementPositions(XmlDocument doc, bool regularOnly)
        {
            // settlement id -> its map position
            var positions = new Dictionary<string, Vec2>(StringComparer.Ordinal);
            foreach (XmlElement row in Rows(doc, regularOnly))
            {
                if (double.TryParse(row.GetAttribute("posX"), NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                    && double.TryParse(row.GetAttribute("posY"), NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
                    positions[row.GetAttribute("id")] = new Vec2((float)x, (float)y);
            }
            return positions;
        }

        private static IEnumerable<XmlElement> Rows(XmlDocument doc, bool regularOnly)
        {
            XmlElement? root = doc.DocumentElement;
            if (root == null)
                yield break;
            foreach (XmlElement row in root.ChildNodes.OfType<XmlElement>().Where(e => e.Name == "Settlement"))
            {
                if (row.GetAttribute("id").Length == 0)
                    continue;
                if (regularOnly)
                {
                    XmlElement? components = row["Components"];
                    bool isHideout = components != null && components.ChildNodes.OfType<XmlElement>().Any(c =>
                        c.Name == "Hideout" || c.Name == "MinorFactionHideout" || c.Name == "CustomSettlementComponent");
                    if (isHideout)
                        continue;
                }
                yield return row;
            }
        }
    }

    /// <summary>
    /// Settings from the optional ModuleData/imf_hideouts.xml, e.g.
    /// &lt;HideoutGenerator enabled="true" force="false" per_clan="" max_donor_fraction="0.25" max_fair_donor_fraction="0.4"/&gt;
    /// Everything is optional, no file (or one we can't read) just means the defaults.
    /// </summary>
    public sealed class GeneratorOptions
    {
        public bool Enabled { get; set; } = true;

        // Force=true throws away every row from settlements.xml and generates hideouts for all clans.
        public bool Force { get; set; }

        public int? PerClan { get; set; }

        // share of each bandit culture's hideouts that may become camps
        public double MaxDonorFraction { get; set; } = 0.25;

        // the same share when there are too few hideouts for every clan to get one
        public double MaxFairDonorFraction { get; set; } = 0.4;

        /// <summary>
        /// Reads the options file, or returns the defaults if it's missing or broken.
        /// </summary>
        public static GeneratorOptions Load(string path)
        {
            var options = new GeneratorOptions();
            // reads a file from disk, it can be locked or not valid xml
            try
            {
                if (!File.Exists(path))
                    return options;
                var optionsDoc = new XmlDocument();
                optionsDoc.Load(path);
                XmlElement? root = optionsDoc.DocumentElement;
                if (root == null || root.Name != "HideoutGenerator")
                    return options;

                options.Enabled = ReadBool(root, "enabled", true);
                options.Force = ReadBool(root, "force", false);
                if (int.TryParse(root.GetAttribute("per_clan"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int perClan) && perClan > 0)
                    options.PerClan = perClan;
                if (double.TryParse(root.GetAttribute("max_donor_fraction"), NumberStyles.Float, CultureInfo.InvariantCulture, out double maxDonorFraction)
                    && maxDonorFraction >= 0.0 && maxDonorFraction <= 1.0)
                    options.MaxDonorFraction = maxDonorFraction;
                if (double.TryParse(root.GetAttribute("max_fair_donor_fraction"), NumberStyles.Float, CultureInfo.InvariantCulture, out double maxFairDonorFraction)
                    && maxFairDonorFraction >= 0.0 && maxFairDonorFraction <= 1.0)
                    options.MaxFairDonorFraction = maxFairDonorFraction;
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Verbose($"[Hideouts] imf_hideouts.xml unreadable, using defaults: {ex.Message}");
                return new GeneratorOptions();
            }
            return options;
        }

        private static bool ReadBool(XmlElement element, string name, bool fallback)
        {
            string value = element.GetAttribute(name);
            if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }
    }

    /// <summary>
    /// What the generator did, written to IMF.log after each load.
    /// </summary>
    public sealed class GeneratorReport
    {
        public string? Skipped { get; set; }

        public int Clans { get; set; }
        public int Covered { get; set; }
        public int Donors { get; set; }
        public int Pool { get; set; }       // donors that may become camps under the per-culture cap
        public int Converted { get; set; }
        public int OrphansDropped { get; set; }
        public int ForcedRemoved { get; set; }
        public int ForeignDropped { get; set; }      // our own rows dropped: no spot on the loaded map, or an old War Sails save that keeps its own camps
        public int DisabledDropped { get; set; }
        public int ScenesSet { get; set; }

        public List<string> Short { get; } = new List<string>();

        public string Summary() =>
            Skipped != null
                ? "[Hideouts] skipped: " + Skipped
                : $"[Hideouts] clans={Clans} covered={Covered} donors={Donors} pool={Pool} converted={Converted} " +
                  $"short=[{string.Join(",", Short)}] orphans_dropped={OrphansDropped} forced_removed={ForcedRemoved} foreign_dropped={ForeignDropped} disabled_dropped={DisabledDropped} scenes_set={ScenesSet}";

        public string SavedSummary() =>
            Skipped != null
                ? "[Hideouts] saved game: skipped: " + Skipped
                : $"[Hideouts] saved game: converted={Converted} orphans_dropped={OrphansDropped} foreign_dropped={ForeignDropped} disabled_dropped={DisabledDropped} scenes_set={ScenesSet}";
    }


    /// <summary>
    /// A clan as read from the factions XML, before any Clan object exists.
    /// </summary>
    public sealed class ClanInfo
    {
        public string Id { get; set; } = "";
        public string Culture { get; set; } = "";   // raw attribute, e.g. "Culture.darshi"
        public string? HomeId { get; set; }
        public bool IsMinor { get; set; }
        public bool IsNomad { get; set; }
        public bool IsBandit { get; set; }
        public bool IsPlayer { get; set; }
    }

    /// <summary>
    /// Clans and bandit cultures captured from the XML as it loads, for the generator to plan with.
    /// </summary>
    public sealed class ClanRegistry
    {
        // clan id -> what the factions xml says about it
        private readonly Dictionary<string, ClanInfo> _clans = new Dictionary<string, ClanInfo>(StringComparer.Ordinal);
        // "Culture.x" refs of bandit cultures
        private readonly HashSet<string> _banditCultures = new HashSet<string>(StringComparer.Ordinal);

        public int Count => _clans.Count;

        public int BanditCultureCount => _banditCultures.Count;

        public bool IsBanditCulture(string cultureRef) => _banditCultures.Contains(cultureRef);

        public IEnumerable<ClanInfo> All => _clans.Values;

        public bool Contains(string id) => _clans.ContainsKey(id);

        public void Clear()
        {
            _clans.Clear();
            _banditCultures.Clear();
        }

        public void CaptureCultures(XmlDocument culturesDoc)
        {
            foreach (XmlElement culture in culturesDoc.GetElementsByTagName("Culture"))
            {
                string cultureId = culture.GetAttribute("id");
                if (cultureId.Length > 0 && IsAttributeTrue(culture, "is_bandit"))
                    _banditCultures.Add("Culture." + cultureId);
            }
        }

        /// <summary>
        /// Reads every clan from a factions document.
        /// </summary>
        public void Capture(XmlDocument factionsDoc)
        {
            foreach (XmlElement faction in factionsDoc.GetElementsByTagName("Faction"))
            {
                string clanId = faction.GetAttribute("id");
                if (clanId.Length == 0)
                    continue;
                string owner = faction.GetAttribute("owner");
                string home = StripPrefix(faction.GetAttribute("initial_home_settlement"), "Settlement.");
                _clans[clanId] = new ClanInfo
                {
                    Id = clanId,
                    Culture = faction.GetAttribute("culture"),
                    HomeId = home.Length > 0 ? home : null,
                    IsMinor = IsAttributeTrue(faction, "is_minor_faction"),
                    IsNomad = IsAttributeTrue(faction, "is_nomad"),
                    IsBandit = IsAttributeTrue(faction, "is_bandit"),
                    IsPlayer = clanId == "player_faction" || owner.StartsWith("Hero.main_hero", StringComparison.Ordinal),
                };
            }
        }

        internal static string StripPrefix(string value, string prefix) =>
            value.StartsWith(prefix, StringComparison.Ordinal) ? value.Substring(prefix.Length) : value;

        private static bool IsAttributeTrue(XmlElement element, string attributeName) =>
            string.Equals(element.GetAttribute(attributeName), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads clan ids from another mod's CustomPartySpawns.xml, those clans spawn their own parties.
    /// </summary>
    public static class ExternalSpawns
    {
        public const string FileName = "CustomPartySpawns.xml";

        /// <summary>
        /// Gets each spawn_clan id in the file once, in file order. Broken XML gives an empty list.
        /// </summary>
        public static IEnumerable<string> ParseClanIds(string xml)
        {
            var found = new List<string>();
            // clan ids already returned, to list each once
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // the xml comes from another mod
            try
            {
                var doc = new XmlDocument();
                doc.LoadXml(xml);
                foreach (XmlNode node in doc.SelectNodes("//*[@spawn_clan]")!)
                {
                    string id = ClanRegistry.StripPrefix(node.Attributes!["spawn_clan"]!.Value.Trim(), "Faction.");
                    if (id.Length > 0 && seen.Add(id))
                        found.Add(id);
                }
            }
            catch (XmlException ex)
            {
                IMFDiagnostics.Verbose($"[Hideouts] spawn list is not valid xml: {ex.Message}");
            }
            return found;
        }
    }
}
