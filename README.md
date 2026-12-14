# Improved Minor Factions
![Screenshot 2024-05-03 041844](https://github.com/slelyukh/ImprovedMinorFactions/assets/76859592/dc61bee8-eb2a-4dfd-af25-0b903b46abe3)


This mod focuses on adding more flavor to Minor Factions in Mount and Blade II: Bannerlord by adding a new settlement type called Minor Faction Hideouts, new game mechanics, new dialogs and new Quests.

If you would like to contribute to this project please reach out to the team in our Discord channel.

[Nexus Mods Link](https://www.nexusmods.com/mountandblade2bannerlord/mods/6771)

[Discord Link](https://discord.gg/GzUvhrf3MB)




Added War Sails camp placement and camp map models to this PR (4 commits on top of the review fixes). Like you suggested, camps get fixed spots from a file now; nothing gets moved at runtime.

What's new

ModuleData/settlements_war_sails.xml: a War Sails position for each of our 78 camp rows. It isn't in SubModule.xml, so the game never loads it as Settlements; we only read it ourselves. settlements.xml is unchanged.
Map detection (LoadXmlHideoutsPatch.BuildContext / IsModuleMap): compares the loaded settlement positions with SandBox's and NavalDLC's settlements.xml, which gives CampaignMap.Native, WarSails or Other. This replaces the old BaseMapPresent bool. Module ids are compared ignoring case, because the base game's id is "Sandbox" and the old lookup of "SandBox" never found it.
GeneratorContext.SetWarSailsPositions: on the War Sails map it writes those positions into our rows before the game reads them and drops gate_posX/Y, so the gate ends up on the camp. A row with no War Sails spot counts as foreign and gets dropped, same as before.
HideoutGenerator.ApplySaved: a War Sails save started before this change already has converted hideouts as camps, so our new rows stay out of it and it keeps the camps it has.
SettlementVisualFixPatch: spare camps with no owner get a map model too. Without one, vanilla looked one up by id, found nothing and crashed on a new game.
IMFDiagnostics: IMF.log goes to Documents\Mount and Blade II Bannerlord\Configs\ImprovedMinorFactions. Next to the dll, a Workshop update wipes it, and a Program Files install can't write there.
Placement

Every camp sits near the same settlements as on the native map, on campable ground you can reach by land. They're at least 15 from towns, 12 from castles, 9 from villages and 6 from other camps, and most are 30+ from towns so outlaw camps aren't next to a city gate.

Beni Zilal are on the Aserai frontier around Husn Fulq, Tamnuh and Razih, matching your native spots, so the desert isn't crowded with Jawwal and Ghilman camps.

Camp map models (last commit)

Camps used to all look like the same hideout icon. Now each faction can pick its look in mf_data.xml, using only native prefabs:

map_icon: the main model. Anything that isn't a hideout icon gets scaled to hideout-icon size so it reads right next to towns.
camp_layout: Single, Ring (a few tents in a loose ring) or Grid (rows, like an army camp). Ring and Grid camps fly the clan banner on a pole.
tent_icon, tent_color, camp_walls, wall_icon, camp_fire (Campfire or SmokeColumn).
With no settings: mercenaries get military tents, nomads yurts, everyone else a hideout that matches the ground.
What I set for your factions: Legion is a walled army camp in rows, Skolderbroda log houses inside a round palisade, Boar red tents, Jawwal black tents, Karakhuzaits yurts, the Forest People huts under a smoke column, Wolfskins just a hideout with a campfire. Easy to change if you see them differently.

How it works: the layout comes from a hash of the camp id, so a camp looks the same on every load. Parts skip water, sea, cliffs and steep ground. Everything is built once in SettlementVisual.OnStartup, nothing runs per frame. Banners get painted after MapScreen.OnInitialize, since it clears the banner textures and earlier flags came out black. Camp bodies are Moveable, otherwise parties at a camp stood on top of its collider.

Tested: a War Sails save (map detected, all 78 camps at their spots, no camp on bad ground), a new War Sails campaign, and a native campaign.
