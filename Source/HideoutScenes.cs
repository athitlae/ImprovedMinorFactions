using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System;
using ImprovedMinorFactions.Patches;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.ModuleManager;
using Utilities = TaleWorlds.Engine.Utilities;

namespace ImprovedMinorFactions
{
    /// <summary>
    /// Picks the battle scene for nomad camps: a village scene that matches the ground around the camp.
    /// Other camps keep the scene their map row or mf_data.xml gives them.
    /// </summary>
    internal static class HideoutScenes
    {
        private static List<string>? _nomadPool;

        /// <summary>
        /// Village scenes nomad camps can use: the known vanilla ones that exist plus village scenes found in loaded modules.
        /// </summary>
        private static List<string> NomadPool() =>
            _nomadPool ??= SceneBiomes.KnownNomadVillageScenes.Where(SceneCatalog.Usable).Concat(SceneCatalog.Villages()).Distinct().ToList();

        /// <summary>
        /// Finds the most common dry terrain on the land navmesh around a point.
        /// </summary>
        private static Ground SampleGround(CampaignVec2 center)
        {
            var wrapper = Campaign.Current.MapSceneWrapper;
            Vec2 centerPoint = center.ToVec2();
            var terrainNames = new List<string>();
            foreach ((float radius, int count) in new[] { (0f, 1), (4f, 12), (9f, 16) })
            {
                for (int i = 0; i < count; i++)
                {
                    double angle = i * 2.0 * Math.PI / count;
                    var point = new Vec2(centerPoint.X + (float)(Math.Cos(angle) * radius), centerPoint.Y + (float)(Math.Sin(angle) * radius));
                    PathFaceRecord face = wrapper.GetFaceIndex(new CampaignVec2(point, true));
                    if (face.IsValid())
                        terrainNames.Add(wrapper.GetFaceTerrainType(face).ToString());
                }
            }
            return SceneBiomes.Classify(terrainNames);
        }

        /// <summary>
        /// Picks a village scene for a nomad camp's battles, matching the terrain around it.
        /// </summary>
        /// <returns>the scene name, or an empty string if there's no camp or map</returns>
        internal static string ResolveNomadVillage(MinorFactionHideout hideout)
        {
            Settlement? settlement = hideout.Settlement;
            if (settlement == null || Campaign.Current?.MapSceneWrapper == null)
                return "";
            Ground ground = SampleGround(settlement.Position);
            string scene = SceneBiomes.ChooseNomadVillageScene(ground, StableHash(settlement.StringId), NomadPool());
            IMFDiagnostics.Verbose($"[Scene] nomad camp {settlement.StringId} ({hideout.OwnerClan?.StringId}) stands on {ground}: battle scene '{scene}' (village)");
            return scene;
        }

        /// <summary>
        /// Hash that's the same every run, so a camp always picks the same scene among equally good ones.
        /// </summary>
        private static int StableHash(string text)
        {
            unchecked
            {
                int hash = 17;
                foreach (char ch in text ?? "")
                    hash = hash * 31 + ch;
                return hash;
            }
        }
    }

    /// <summary>
    /// The main dry terrain around a camp.
    /// </summary>
    internal enum Ground { Plain, Desert, Forest, Mountain, Steppe, Snow, Swamp }

    /// <summary>
    /// Matches scene names to terrain. Pure functions over names, nothing here touches the game.
    /// </summary>
    internal static class SceneBiomes
    {
        private static readonly string[] SteppeVillages = { "khuzait_village_b", "khuzait_village_c", "khuzait_village_d", "khuzait_village_e", "khuzait_village_f", "khuzait_village_g", "khuzait_village_h" };
        private static readonly string[] DesertVillages = { "aserai_village_b", "aserai_village_c", "aserai_village_d", "aserai_village_g", "aserai_village_k", "aserai_village_m" };
        private static readonly string[] ForestVillages = { "battania_village", "battania_village_c", "battania_village_e", "battania_village_f", "battania_village_g", "battania_village_m" };
        private static readonly string[] ColdVillages = { "sturgia_village_a", "sturgia_village_b", "sturgia_village_c", "sturgia_village_d", "sturgia_village_k" };
        private static readonly string[] PlainVillages = { "empire_village_a", "empire_village_b", "empire_village_c", "vlandia_village_b", "vlandia_village_c" };

        internal static readonly string[] KnownNomadVillageScenes =
            SteppeVillages.Concat(DesertVillages).Concat(ForestVillages).Concat(ColdVillages).Concat(PlainVillages).ToArray();

        /// <summary>
        /// Picks a village scene that fits the terrain, e.g. desert villages for desert camps. Falls back to any available scene.
        /// </summary>
        /// <param name="tieBreak">picks among equally good scenes, keeps the choice the same between loads</param>
        /// <param name="available">village scenes that actually exist</param>
        internal static string ChooseNomadVillageScene(Ground ground, int tieBreak, IReadOnlyList<string> available)
        {
            if (available == null || available.Count == 0)
                return "";

            string[] preferred;
            switch (ground)
            {
                case Ground.Desert:
                    preferred = DesertVillages;
                    break;
                case Ground.Forest:
                case Ground.Swamp:
                    preferred = ForestVillages;
                    break;
                case Ground.Snow:
                case Ground.Mountain:
                    preferred = ColdVillages;
                    break;
                case Ground.Plain:
                    preferred = SteppeVillages.Concat(PlainVillages).ToArray();
                    break;
                default:
                    preferred = SteppeVillages;
                    break;
            }

            var hits = available.Where(s => preferred.Contains(s) || VillageGround(s) == ground
                || (ground == Ground.Plain && VillageGround(s) == Ground.Steppe)
                || (ground == Ground.Mountain && VillageGround(s) == Ground.Snow)
                || (ground == Ground.Swamp && VillageGround(s) == Ground.Forest)).ToList();
            if (hits.Count == 0)
                hits = available.ToList();
            return hits[(int)((uint)tieBreak % (uint)hits.Count)];
        }

        private static readonly string[] DesertVillageWords = { "desert", "aserai", "sand", "dune" };
        private static readonly string[] ForestVillageWords = { "forest", "battania", "wood", "woods", "swamp", "marsh" };
        private static readonly string[] ColdVillageWords = { "snow", "sturgia", "ice", "highland", "north" };
        private static readonly string[] SteppeVillageWords = { "steppe", "khuzait", "nomad" };
        private static readonly string[] PlainVillageWords = { "empire", "vlandia", "plain", "plains", "farm", "meadow" };

        /// <summary>
        /// Guesses the terrain of a village scene from words in its name.
        /// </summary>
        /// <returns>the terrain, or null if the name doesn't say</returns>
        internal static Ground? VillageGround(string? scene)
        {
            string[] w = SceneContent.Words(scene);
            if (w.Any(x => DesertVillageWords.Contains(x))) return Ground.Desert;
            if (w.Any(x => ForestVillageWords.Contains(x))) return Ground.Forest;
            if (w.Any(x => ColdVillageWords.Contains(x))) return Ground.Snow;
            if (w.Any(x => SteppeVillageWords.Contains(x))) return Ground.Steppe;
            if (w.Any(x => PlainVillageWords.Contains(x))) return Ground.Plain;
            return null;
        }

        /// <summary>
        /// Maps a game terrain type name to our coarser Ground.
        /// </summary>
        /// <returns>the ground, or null for water and anything else that isn't dry land</returns>
        internal static Ground? GetGroundOfTerrain(string? terrainName)
        {
            switch (terrainName)
            {
                case "Desert":
                case "Dune":
                    return Ground.Desert;
                case "Forest":
                    return Ground.Forest;
                case "Mountain":
                case "Cliff":
                case "Canyon":
                    return Ground.Mountain;
                case "Steppe":
                    return Ground.Steppe;
                case "Snow":
                    return Ground.Snow;
                case "Swamp":
                    return Ground.Swamp;
                case "Plain":
                case "RuralArea":
                case "Bridge":
                case "UnderBridge":
                case "Fording":
                case "River":
                case "NonNavigableRiver":
                    return Ground.Plain;
                default:
                    return null;
            }
        }

        /// <summary>
        /// Turns sampled terrain names into one ground type. Anything other than plain has to make up at least 30% of the samples to win.
        /// </summary>
        /// <param name="terrainNames">terrain type names sampled around the camp, water is skipped</param>
        internal static Ground Classify(IEnumerable<string>? terrainNames)
        {
            // ground type -> how many probe points have it
            var counts = new Dictionary<Ground, int>();
            int total = 0;
            if (terrainNames != null)
                foreach (string name in terrainNames)
                {
                    Ground? ground = GetGroundOfTerrain(name);
                    if (!ground.HasValue)
                        continue;
                    total++;
                    counts[ground.Value] = counts.TryGetValue(ground.Value, out int count) ? count + 1 : 1;
                }

            Ground best = Ground.Plain;
            int bestCount = 0;
            foreach (Ground ground in new[] { Ground.Desert, Ground.Snow, Ground.Mountain, Ground.Swamp, Ground.Forest, Ground.Steppe })
                if (counts.TryGetValue(ground, out int count) && count > bestCount)
                {
                    best = ground;
                    bestCount = count;
                }
            if (total == 0 || bestCount < 0.3 * total)
                best = Ground.Plain;
            return best;
        }
    }

    /// <summary>
    /// Finds village scenes in the loaded modules' SceneObj folders for nomad camp battles, and checks that scenes exist.
    /// </summary>
    internal static class SceneCatalog
    {
        private sealed class Found
        {
            public string Name = "";
            public string Module = "";
        }

        private static List<Found>? _villages;

        internal static IReadOnlyList<string> Villages()
        {
            Build();
            return _villages!.Select(f => f.Name).ToList();
        }

        /// <summary>
        /// Checks that a scene exists in a loaded module and has the spawn points a hideout or field battle needs.
        /// Scenes from official modules are trusted without reading the file.
        /// </summary>
        internal static bool Usable(string scene)
        {
            if (string.IsNullOrWhiteSpace(scene))
                return false;
            // reads scene files from disk
            try
            {
                foreach (string module in Utilities.GetModulesNames())
                {
                    string folder = Path.Combine(ModuleHelper.GetModuleFullPath(module), "SceneObj", scene);
                    if (!Directory.Exists(folder))
                        continue;
                    if (OfficialModules.Provides(module))
                        return true;
                    string file = Path.Combine(folder, "scene.xscene");
                    if (Passes(file, SceneContent.HideoutTags) || Passes(file, SceneContent.BattleTags))
                        return true;
                }
            }
            catch
            {
                // unreadable module folder, skip it
            }
            return false;
        }

        /// <summary>
        /// Scans every loaded module once for scenes that look like villages by name and have battle spawn points.
        /// </summary>
        private static void Build()
        {
            if (_villages != null)
                return;
            _villages = new List<Found>();
            // reads scene folders from disk
            try
            {
                // scene folder names already listed, a later module's copy of a scene is skipped
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string module in Utilities.GetModulesNames())
                {
                    string dir = Path.Combine(ModuleHelper.GetModuleFullPath(module), "SceneObj");
                    if (!Directory.Exists(dir))
                        continue;
                    bool official = OfficialModules.Provides(module);
                    foreach (string folder in Directory.GetDirectories(dir))
                    {
                        string name = Path.GetFileName(folder);
                        string file = Path.Combine(folder, "scene.xscene");
                        if (!seen.Add(name) || !File.Exists(file))
                            continue;
                        if (!official && SceneContent.LooksLikeVillage(name) && Passes(file, SceneContent.BattleTags))
                            _villages.Add(new Found { Name = name, Module = module });
                    }
                }
                if (_villages.Count > 0)
                    IMFDiagnostics.Info($"[Scene] {_villages.Count} village scene(s) found in loaded modules for nomad camp battles");
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("SceneCatalog could not scan the loaded modules:", ex);
            }
        }

        /// <summary>
        /// Checks that a scene file contains all the given tags.
        /// </summary>
        private static bool Passes(string file, string[] tags)
        {
            // reads a scene file from disk
            try
            {
                return File.Exists(file) && SceneContent.HasAllTags(File.ReadLines(file), tags);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Checks scene names and scene files for what they look like.
    /// </summary>
    internal static class SceneContent
    {
        internal static readonly string[] HideoutTags = { "sp_hideout_group_attacker", "sp_hideout_group_defender", "hideout_boss_fight" };

        internal static readonly string[] BattleTags = { "sp_battle_set" };

        private static readonly string[] NotVillageWords = { "raid", "navalraid", "interior", "tavern", "house", "dungeon", "castle", "stealth", "cutscene", "arena" };

        internal static string[] Words(string? name) =>
            Regex.Split((name ?? "").ToLowerInvariant(), "[^a-z]+").Where(w => w.Length > 0).ToArray();

        /// <summary>
        /// Checks if a scene name sounds like a village's outdoor scene and not a raid, interior or cutscene.
        /// </summary>
        internal static bool LooksLikeVillage(string? name)
        {
            string[] w = Words(name);
            return w.Contains("village") && !w.Any(x => NotVillageWords.Contains(x));
        }

        /// <summary>
        /// Reads lines until every tag has been seen.
        /// </summary>
        /// <returns>true if all tags are in the file</returns>
        internal static bool HasAllTags(IEnumerable<string> lines, IReadOnlyCollection<string> tags)
        {
            // tags the scene still has to match
            var missing = new HashSet<string>(tags, StringComparer.Ordinal);
            // scene files run to hundreds of thousands of lines, don't copy the set for each one
            foreach (string line in lines)
            {
                missing.RemoveWhere(tag => line.IndexOf(tag, StringComparison.Ordinal) >= 0);
                if (missing.Count == 0)
                    return true;
            }
            return missing.Count == 0;
        }
    }

    /// <summary>
    /// Modules whose scenes we use without checking them: the game, its DLCs and this mod.
    /// </summary>
    public static class OfficialModules
    {
        private static readonly string[] Ids =
        {
            "Native", "SandBoxCore", "Sandbox", "StoryMode", "CustomBattle", "BirthAndDeath", "NavalDLC",
            "ImprovedMinorFactions"
        };

        public static bool Provides(string moduleId) =>
            !string.IsNullOrEmpty(moduleId) && Ids.Any(i => string.Equals(i, moduleId, StringComparison.OrdinalIgnoreCase));
    }
}
