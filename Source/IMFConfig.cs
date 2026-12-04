using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System;
using ImprovedMinorFactions.Patches;
using TaleWorlds.Engine;
using Path = System.IO.Path;

namespace ImprovedMinorFactions
{
    /// <summary>
    /// Loads mf_data.xml from the IMF module folder once per campaign and hands out each minor faction's settings.
    /// If the file is missing or broken the mod runs on its defaults.
    /// </summary>
    internal static class ConfigLoader
    {
        private static IMFConfig? _config;
        private static bool _loaded;

        /// <summary>
        /// The parsed mf_data.xml, or null if there is none. Read on first use.
        /// </summary>
        internal static IMFConfig? Config
        {
            get
            {
                if (!_loaded)
                    LoadConfig();
                return _config;
            }
        }

        /// <summary>
        /// Gets the merged settings for a minor faction.
        /// </summary>
        /// <returns>the settings, or null if mf_data.xml has no row for it</returns>
        internal static MFConfig? GetMFConfig(string? mfId)
        {
            if (string.IsNullOrEmpty(mfId))
                return null;
            return Config?.GetMFConfig(mfId!);
        }

        internal static bool IsEnabled(string mfId) => GetMFConfig(mfId)?.Enabled ?? true;

        /// <summary>
        /// Forgets the loaded file so the next campaign reads it again. Called in OnGameEnd.
        /// </summary>
        internal static void Reset()
        {
            _config = null;
            _loaded = false;
        }

        /// <summary>
        /// Reads and parses mf_data.xml from our ModuleData folder. Runs once, a second call does nothing until Reset.
        /// </summary>
        private static void LoadConfig()
        {
            _loaded = true;
            string configPath = Path.Combine(Helpers.GetModuleFolder(), "ModuleData", "mf_data.xml");
            if (!File.Exists(configPath))
            {
                IMFDiagnostics.Info("[Config] no mf_data.xml in the IMF module folder, running without config");
                return;
            }
            // reading the file can fail (locked, no permission), the parse itself never throws
            string xml;
            try
            {
                xml = File.ReadAllText(configPath);
            }
            catch (IOException ex)
            {
                IMFDiagnostics.Log("[Config] could not read mf_data.xml, running without config:", ex);
                return;
            }
            catch (UnauthorizedAccessException ex)
            {
                IMFDiagnostics.Log("[Config] could not read mf_data.xml, running without config:", ex);
                return;
            }
            string[] loadedModules = Utilities.GetModulesNames();
            _config = IMFConfig.Parse(xml, loadedModules);
            IMFDiagnostics.Info($"[Config] mf_data.xml read: {_config.RowCount} faction row(s) apply to this game ({loadedModules.Length} modules loaded)");
        }
    }

    /// <summary>
    /// One minor faction's settings from mf_data.xml. Anything not set in the file is null and the mod's default is used.
    /// </summary>
    public sealed class MFConfig
    {
        public bool? Enabled { get; set; }
        public int? Hideouts { get; set; }
        public List<string>? Scenes { get; set; }
        public int? NumActiveHideouts { get; set; }
        public int? NumMilitiaFirstTime { get; set; }
        public int? NumMilitiaPostRaid { get; set; }
        public int? NumLvl2Militia { get; set; }
        public int? NumLvl3Militia { get; set; }
        public int? MaxMilitia { get; set; }
        internal IMFModels.Gender? ClanGender { get; set; }
    }

    /// <summary>
    /// The parsed mf_data.xml. A minor faction can have several rows: rows with a module attribute only count when that module is loaded,
    /// and later modules in the load order override earlier ones, so a map mod can change settings for its own factions.
    /// </summary>
    public sealed class IMFConfig
    {
        private sealed class Row
        {
            public int ModuleRank = -1;   // load order index of the row's module, -1 if the row has no module
            public int RowNumber;         // position of the row in the file
            public MFConfig Values = new MFConfig();
        }

        // attributes an MFData row may have, anything else gets logged as unknown
        private static readonly HashSet<string> SupportedConfigOptions = new HashSet<string>(StringComparer.Ordinal)
        {
            "id", "minor_faction", "module", "enabled", "hideouts", "scenes", "num_active_hideouts", "num_militia_first_time",
            "num_militia_post_raid", "num_lvl2_militia", "num_lvl3_militia", "max_militia", "clan_gender"
        };

        // mf id -> every row in the file for that minor faction
        private readonly Dictionary<string, List<Row>> _rowsByMfId = new Dictionary<string, List<Row>>(StringComparer.Ordinal);
        // mf id -> its rows merged into one config, null if it has no rows
        private readonly Dictionary<string, MFConfig?> _mergedByMfId = new Dictionary<string, MFConfig?>(StringComparer.Ordinal);
        // mf id -> its listed scenes that exist in a loaded module
        private readonly Dictionary<string, IReadOnlyList<string>> _usableScenesByMfId = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        public int RowCount { get; private set; }

        /// <summary>
        /// Reads the file. Bad rows and values are skipped and logged, an unreadable file gives an empty config.
        /// </summary>
        /// <param name="xml">contents of mf_data.xml</param>
        /// <param name="loadedModules">module ids in load order</param>
        public static IMFConfig Parse(string xml, string[] loadedModules)
        {
            var config = new IMFConfig();
            var doc = new XmlDocument();
            try
            {
                doc.LoadXml(xml);
            }
            catch (XmlException ex)
            {
                IMFDiagnostics.Info($"[Config] mf_data.xml is not valid xml, file ignored ({ex.Message})");
                return config;
            }

            XmlElement? root = doc.DocumentElement;
            if (root == null || root.Name != "MFDatas")
            {
                IMFDiagnostics.Info("[Config] mf_data.xml: the root element is not <MFDatas>, file ignored");
                return config;
            }
            int rowNumber = 0;
            foreach (XmlElement rowElement in root.ChildNodes.OfType<XmlElement>())
            {
                if (rowElement.Name != "MFData")
                {
                    IMFDiagnostics.Verbose($"[Config] mf_data.xml: unknown element <{rowElement.Name}> ignored");
                    continue;
                }
                config.AddRow(rowElement, loadedModules, rowNumber++);
            }
            return config;
        }

        /// <summary>
        /// Merges all rows for a minor faction: rows without a module first, then by load order of their module, then file order.
        /// </summary>
        /// <returns>the merged settings, or null if there are no rows for it</returns>
        public MFConfig? GetMFConfig(string mfId)
        {
            if (_mergedByMfId.TryGetValue(mfId, out MFConfig? cached))
                return cached;

            MFConfig? merged = null;
            if (_rowsByMfId.TryGetValue(mfId, out List<Row>? rows))
            {
                merged = new MFConfig();
                foreach (Row row in rows.OrderBy(r => r.ModuleRank).ThenBy(r => r.RowNumber))
                    ApplyOverrides(merged, row.Values);
            }
            _mergedByMfId[mfId] = merged;
            return merged;
        }

        public bool IsEnabled(string mfId) => GetMFConfig(mfId)?.Enabled ?? true;

        public int? HideoutCount(string mfId) => GetMFConfig(mfId)?.Hideouts;

        public int? NumActiveHideouts(string mfId) => GetMFConfig(mfId)?.NumActiveHideouts;

        /// <summary>
        /// Gets the scenes listed for a minor faction. Only scenes from a loaded module count, so a typo can't make it into an attack.
        /// </summary>
        public IReadOnlyList<string> GetUsableScenes(string mfId)
        {
            if (_usableScenesByMfId.TryGetValue(mfId, out IReadOnlyList<string>? cached))
                return cached;

            var usableScenes = new List<string>();
            List<string>? configScenes = GetMFConfig(mfId)?.Scenes;
            if (configScenes != null)
            {
                foreach (string sceneId in configScenes)
                {
                    if (SceneCatalog.Usable(sceneId))
                        usableScenes.Add(sceneId);
                    else
                        IMFDiagnostics.Info($"[Config] faction {mfId}: scene '{sceneId}' is in no loaded module, or is not usable for a battle, ignored");
                }
            }
            _usableScenesByMfId[mfId] = usableScenes;
            return usableScenes;
        }

        /// <summary>
        /// Copies every value that is set in a later row over the merged config, values the row leaves out stay as they are.
        /// </summary>
        private static void ApplyOverrides(MFConfig merged, MFConfig overrides)
        {
            if (overrides.Enabled.HasValue) merged.Enabled = overrides.Enabled;
            if (overrides.Hideouts.HasValue) merged.Hideouts = overrides.Hideouts;
            if (overrides.Scenes != null) merged.Scenes = new List<string>(overrides.Scenes);
            if (overrides.NumActiveHideouts.HasValue) merged.NumActiveHideouts = overrides.NumActiveHideouts;
            if (overrides.NumMilitiaFirstTime.HasValue) merged.NumMilitiaFirstTime = overrides.NumMilitiaFirstTime;
            if (overrides.NumMilitiaPostRaid.HasValue) merged.NumMilitiaPostRaid = overrides.NumMilitiaPostRaid;
            if (overrides.NumLvl2Militia.HasValue) merged.NumLvl2Militia = overrides.NumLvl2Militia;
            if (overrides.NumLvl3Militia.HasValue) merged.NumLvl3Militia = overrides.NumLvl3Militia;
            if (overrides.MaxMilitia.HasValue) merged.MaxMilitia = overrides.MaxMilitia;
            if (overrides.ClanGender.HasValue) merged.ClanGender = overrides.ClanGender;
        }

        /// <summary>
        /// Reads one MFData row. Skips rows with no minor_faction and rows for modules that aren't loaded.
        /// </summary>
        /// <param name="rowNumber">position of the row in the file, breaks ties between rows of the same module</param>
        private void AddRow(XmlElement row, string[] loadedModules, int rowNumber)
        {
            string mfId = row.GetAttribute("minor_faction").Trim();
            if (mfId.StartsWith("Faction.", StringComparison.Ordinal))
                mfId = mfId.Substring("Faction.".Length);
            if (mfId.Length == 0)
            {
                IMFDiagnostics.Verbose($"[Config] mf_data.xml: row '{row.GetAttribute("id")}' has no minor_faction, ignored");
                return;
            }

            int moduleRank = -1;
            string module = row.GetAttribute("module").Trim();
            if (module.Length > 0)
            {
                moduleRank = Array.FindIndex(loadedModules, loaded => string.Equals(loaded, module, StringComparison.OrdinalIgnoreCase));
                if (moduleRank < 0)
                    return;   // row is for a module that isn't loaded, skip it
            }

            foreach (XmlAttribute attribute in row.Attributes)
                if (!SupportedConfigOptions.Contains(attribute.Name))
                    IMFDiagnostics.Verbose($"[Config] faction {mfId}: unknown attribute '{attribute.Name}' ignored");

            var mfConfig = new MFConfig
            {
                Enabled = ReadBool(row, "enabled", mfId),
                Hideouts = ReadNonNegativeInt(row, "hideouts", mfId),
                Scenes = ReadScenes(row, mfId),
                NumActiveHideouts = ReadNonNegativeInt(row, "num_active_hideouts", mfId),
                NumMilitiaFirstTime = ReadNonNegativeInt(row, "num_militia_first_time", mfId),
                NumMilitiaPostRaid = ReadNonNegativeInt(row, "num_militia_post_raid", mfId),
                NumLvl2Militia = ReadNonNegativeInt(row, "num_lvl2_militia", mfId),
                NumLvl3Militia = ReadNonNegativeInt(row, "num_lvl3_militia", mfId),
                MaxMilitia = ReadNonNegativeInt(row, "max_militia", mfId),
                ClanGender = ReadGender(row, mfId)
            };

            if (!_rowsByMfId.TryGetValue(mfId, out List<Row>? rows))
                _rowsByMfId[mfId] = rows = new List<Row>();
            rows.Add(new Row { ModuleRank = moduleRank, RowNumber = rowNumber, Values = mfConfig });
            RowCount++;
        }

        private static bool? ReadBool(XmlElement row, string attributeName, string mfId)
        {
            if (!row.HasAttribute(attributeName))
                return null;
            string value = row.GetAttribute(attributeName).Trim().ToLowerInvariant();
            switch (value)
            {
                case "true":
                    return true;
                case "false":
                    return false;
                default:
                    IMFDiagnostics.Verbose($"[Config] faction {mfId}: {attributeName}='{value}' is not true/false, ignored");
                    return null;
            }
        }

        // 0 is allowed (e.g. num_active_hideouts="0"), negative numbers are not
        private static int? ReadNonNegativeInt(XmlElement row, string attributeName, string mfId)
        {
            if (!row.HasAttribute(attributeName))
                return null;
            string value = row.GetAttribute(attributeName).Trim();
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) && number >= 0)
                return number;
            IMFDiagnostics.Verbose($"[Config] faction {mfId}: {attributeName}='{value}' is not a whole number >= 0, ignored");
            return null;
        }

        private static List<string>? ReadScenes(XmlElement row, string mfId)
        {
            if (!row.HasAttribute("scenes"))
                return null;
            var scenes = new List<string>();
            foreach (string sceneEntry in row.GetAttribute("scenes").Split(','))
            {
                string sceneId = sceneEntry.Trim();
                if (sceneId.Length > 0 && !scenes.Contains(sceneId))
                    scenes.Add(sceneId);
            }
            if (scenes.Count == 0)
            {
                IMFDiagnostics.Verbose($"[Config] faction {mfId}: scenes is empty, ignored");
                return null;
            }
            return scenes;
        }

        /// <summary>
        /// Reads clan_gender as Male, Female or Any, in any case.
        /// </summary>
        private static IMFModels.Gender? ReadGender(XmlElement row, string mfId)
        {
            if (!row.HasAttribute("clan_gender"))
                return null;
            string value = row.GetAttribute("clan_gender").Trim().ToLowerInvariant();
            switch (value)
            {
                case "male":
                    return IMFModels.Gender.Male;
                case "female":
                    return IMFModels.Gender.Female;
                case "any":
                    return IMFModels.Gender.Any;
                default:
                    IMFDiagnostics.Verbose($"[Config] faction {mfId}: clan_gender='{value}' must be Male, Female or Any, ignored");
                    return null;
            }
        }
    }
}
