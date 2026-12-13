using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using Path = System.IO.Path;
using TaleWorlds.Library;
using TaleWorlds.ModuleManager;
using TaleWorlds.ObjectSystem;

namespace ImprovedMinorFactions.Patches
{
    /// <summary>
    /// Turns the map's own bandit hideouts into minor faction camps while settlements are still being read from XML,
    /// using the options in imf_hideouts.xml. When a save is loaded, the camps are rebuilt the way they were saved.
    /// </summary>
    [HarmonyPatch(typeof(MBObjectManager))]
    [HarmonyPatch("LoadXml")]
    public class LoadXmlHideoutsPatch
    {
        internal static readonly ClanRegistry Registry = new ClanRegistry();
        // ids of clans that another mod spawns later through CustomPartySpawns.xml, their camps wait for the first party
        internal static readonly HashSet<string> SpawnGatedClans = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Reads the clans other modules only spawn later, so their camps wait for them instead of being made at the start.
        /// </summary>
        private static void FindSpawnGatedClans()
        {
            SpawnGatedClans.Clear();
            // reads other modules' files, which can be locked or not valid xml
            try
            {
                foreach (string moduleId in Utilities.GetModulesNames())
                {
                    string spawnsFile = Path.Combine(ModuleHelper.GetModuleFullPath(moduleId), ExternalSpawns.FileName);
                    if (!File.Exists(spawnsFile))
                        continue;
                    foreach (string clanId in ExternalSpawns.ParseClanIds(File.ReadAllText(spawnsFile)))
                        SpawnGatedClans.Add(clanId);
                }
                if (SpawnGatedClans.Count > 0)
                    IMFDiagnostics.Info("[Hideouts] spawn-gated clans: " + string.Join(", ", SpawnGatedClans));
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("FindSpawnGatedClans failed:", ex);
            }
        }

        [HarmonyPriority(Priority.First)]
        static void Prefix(XmlDocument doc, bool isDevelopment)
        {
            string? rootName = doc?.DocumentElement?.Name;
            if (rootName == "Factions")
            {
                Registry.Capture(doc!);
                FindSpawnGatedClans();
                IMFDiagnostics.Info($"[Hideouts] Factions document captured, registry clans={Registry.Count}");
            }
            else if (rootName == "SPCultures" || rootName == "Cultures")
            {
                Registry.CaptureCultures(doc!);
                IMFDiagnostics.Info($"[Hideouts] {rootName} document captured, bandit cultures={Registry.BanditCultureCount}");
            }
            else if (rootName == "Settlements")
            {
                // the generator works on whatever settlements other mods ship and reads our option files, a broken row or file must not stop the load
                try
                {
                    GeneratorContext? context = BuildContext(doc!);
                    int placed = context?.SetWarSailsPositions(doc!) ?? 0;
                    if (placed > 0)
                        IMFDiagnostics.Info($"[Hideouts] {placed} camps placed at their War Sails positions");
                    if (Helpers.IsLoadingSavedCampaign())
                    {
                        // a load skips Factions, so read the spawn-gated clans from the module files
                        FindSpawnGatedClans();
                        ApplyFromSave(doc!, context);
                    }
                    else
                    {
                        GeneratorOptions options = GeneratorOptions.Load(OptionsPath());
                        GeneratorReport report = HideoutGenerator.Apply(doc!, Registry, options, ClanExists, context, ConfigLoader.Config);
                        IMFDiagnostics.Info(report.Summary());
                    }
                }
                catch (Exception ex)
                {
                    IMFDiagnostics.Log("[Hideouts] failed, Settlements document left as loaded:", ex);
                }
            }
        }

        /// <summary>
        /// Rebuilds the camps from the save's own settlements, since Settlements is read again on load but Factions isn't.
        /// </summary>
        private static void ApplyFromSave(XmlDocument doc, GeneratorContext? context)
        {
            int foundInSave = 0;
            GeneratorReport report = HideoutGenerator.ApplySaved(doc,
                GetSavedHideout,
                settlementId =>
                {
                    bool inSave = GetSavedSettlement(settlementId) != null;
                    if (inSave)
                        foundInSave++;
                    return inSave;
                },
                ClanExists,
                IsBanditCulture,
                context,
                ConfigLoader.Config);
            IMFDiagnostics.Info(report.SavedSummary() + $" settlements_found_in_save={foundInSave}");
        }

        private static Settlement? GetSavedSettlement(string settlementId) => MBObjectManager.Instance?.GetObject<Settlement>(settlementId);

        /// <summary>
        /// Gets the owner and culture a camp had in the save.
        /// </summary>
        /// <returns>the saved camp, or null if the settlement isn't a camp in the save</returns>
        private static SavedHideout? GetSavedHideout(string settlementId)
        {
            Settlement? settlement = GetSavedSettlement(settlementId);
            if (!(settlement?.SettlementComponent is MinorFactionHideout mfHideout) || mfHideout.OwnerClan == null)
                return null;
            Clan owner = mfHideout.OwnerClan;
            return new SavedHideout
            {
                OwnerId = owner.StringId,
                CultureRef = owner.Culture != null ? "Culture." + owner.Culture.StringId : null
            };
        }

        private static bool IsBanditCulture(string cultureRef)
        {
            string cultureId = ClanRegistry.StripPrefix(cultureRef, "Culture.");
            return MBObjectManager.Instance?.GetObject<CultureObject>(cultureId)?.IsBandit ?? false;
        }

        private static bool ClanExists(string clanId) => MBObjectManager.Instance?.GetObject<Clan>(clanId) != null;

        private static string OptionsPath() => Path.Combine(Helpers.GetModuleFolder(), "ModuleData", "imf_hideouts.xml");

        /// <summary>
        /// Gathers what the generator needs: which map is loaded (compared with the base game's and War Sails' settlements.xml),
        /// the ids of our shipped rows, and their War Sails positions.
        /// </summary>
        /// <returns>the context, or null if reading our own settlements.xml failed</returns>
        private static GeneratorContext? BuildContext(XmlDocument loaded)
        {
            // reads settlements.xml files from disk, any of them can be missing, locked or broken
            try
            {
                string moduleData = Path.Combine(Helpers.GetModuleFolder(), "ModuleData");
                var context = new GeneratorContext();
                XmlDocument? shipped = LoadXmlFile(Path.Combine(moduleData, "settlements.xml"));
                if (shipped != null)
                    context.ShippedRowIds = GeneratorContext.SettlementIds(shipped, regularOnly: false);
                XmlDocument? warSailsRows = LoadXmlFile(Path.Combine(moduleData, WarSailsRowsFile));
                if (warSailsRows != null)
                    context.WarSailsPositions = GeneratorContext.SettlementPositions(warSailsRows, regularOnly: false);

                Dictionary<string, Vec2> loadedPositions = GeneratorContext.SettlementPositions(loaded, regularOnly: true);
                bool? isNative = IsModuleMap("SandBox", loadedPositions);
                if (isNative == true)
                    context.LoadedMap = CampaignMap.Native;
                else if (IsModuleMap("NavalDLC", loadedPositions) == true)
                    context.LoadedMap = CampaignMap.WarSails;
                else if (isNative == false)
                    context.LoadedMap = CampaignMap.Other;
                IMFDiagnostics.Info($"[Hideouts] map={context.LoadedMap}, IMF ships {context.ShippedRowIds.Count} rows, {context.WarSailsPositions.Count} with War Sails positions");
                return context;
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("[Hideouts] map check failed, keeping shipped rows:", ex);
                return null;
            }
        }

        // our rows' positions on the War Sails map, in ModuleData
        internal const string WarSailsRowsFile = "settlements_war_sails.xml";

        /// <summary>
        /// Checks if the loaded map is the one a module's settlements.xml describes.
        /// </summary>
        /// <returns>null if the module isn't loaded or has no readable settlements.xml</returns>
        private static bool? IsModuleMap(string moduleId, IReadOnlyDictionary<string, Vec2> loadedPositions)
        {
            // the base game's module id is "Sandbox", so compare ids without case
            string? loadedId = Utilities.GetModulesNames().FirstOrDefault(name => string.Equals(name, moduleId, StringComparison.OrdinalIgnoreCase));
            if (loadedId == null)
                return null;
            // not next to us when IMF comes from the workshop folder
            XmlDocument? mapDoc = LoadXmlFile(Path.Combine(ModuleHelper.GetModuleFullPath(loadedId), "ModuleData", "settlements.xml"));
            return mapDoc == null ? null : GeneratorContext.IsSameMap(GeneratorContext.SettlementPositions(mapDoc, regularOnly: true), loadedPositions);
        }

        private static XmlDocument? LoadXmlFile(string path)
        {
            if (!File.Exists(path))
                return null;
            var xmlDoc = new XmlDocument();
            xmlDoc.Load(path);
            return xmlDoc;
        }
    }
}
