using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using SandBox;
using SandBox.View.Map;
using SandBox.View.Map.Visuals;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Map;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade.View;
using TaleWorlds.MountAndBlade.View.Tableaus.Thumbnails;

namespace ImprovedMinorFactions.Patches
{
    /// <summary>
    /// Gives camps made at load time a map model. The game expects a map icon for every settlement and throws without one.
    /// The model comes from the faction's map_icon or the clan's type and the ground (GetModelForClan), is sized to a hideout icon
    /// and stands on the ground. A tent camp gets more tents in a ring or in rows and flies its clan's banner; mf_data.xml can add
    /// siege walls, a tent colour and a fire (AddCampParts). Parties at a camp stand on the ground, not on its collider.
    /// </summary>
    [HarmonyPatch(typeof(SettlementVisual), "OnStartup")]
    public class SettlementVisualMFHideoutMapEntityPatch
    {
        // how far a camp model leans with the ground, 1 follows it fully; tents and huts that lean all the way look like they slide
        private const float GroundTiltShare = 0.6f;
        // how far from the model's centre the ground is checked, as a share of its width, so the model sits low enough that no edge floats
        private const float ModelFootprintShare = 0.35f;
        // a camp's main model when tents or huts stand around it, as a share of a hideout icon's width; the camp is about twice that wide
        private const float MainTentShare = 0.45f;
        // nomad camps without a map_icon get this yurt
        private const string NomadTentPrefab = "map_icons_khuzait_tent_a";
        // mercenary camps without a map_icon get this military tent; native's map_icon_siege_camp is only two siege walls
        private const string MercenaryTentPrefab = "map_icon_siege_camp_tent";
        // how many tents stand around a tent camp's main tent
        private const int MinExtraTents = 3;
        private const int MaxExtraTents = 5;
        // how far the tents stand from the main tent, in main tent widths
        private const float TentRingMin = 1.15f;
        private const float TentRingMax = 1.5f;
        // how far a tent's direction may stray from even spacing around the ring, in radians
        private const float TentAngleJitter = 0.28f;
        // the smallest tent, as a share of the main tent's size
        private const float MinTentScale = 0.75f;
        // how far apart the tents of a grid camp stand, in tent widths
        private const float GridTentSpacing = 1.3f;
        // how far outside the outermost tents the walls of a walled camp stand, in tent widths
        private const float WallMargin = 0.75f;
        // how many wall pieces stand around a walled ring camp, spread evenly with wide gaps between them
        private const int RingWallCount = 3;
        // how long each piece around a ring camp is, as a share of the ring: 0.7 of a sixth, so a piece is as big however many there are
        private const float RingWallArcShare = 0.7f / 6f;
        // how much of each side of a grid camp's square its two wall pieces cover, the rest are gaps
        private const float WallCoverShare = 0.7f;
        // native's two wooden siege walls, walled camps without a wall_icon stand them around their tents
        private const string DefaultWallPrefab = "map_icon_siege_camp";
        // native's fire and smoke over a plundered village; camp fires use it smaller
        private const string FirePrefab = "map_icon_fx_village_plunder";
        // a campfire's size next to the plundered-village fire it is made from
        private const float CampfireScale = 0.35f;
        // how far from the camp's centre its fire burns, in main model widths: a campfire beside the camp, a burning clearing past its tents
        private const float CampfireDistance = 0.6f;
        private const float SmokeColumnDistance = 2.2f;
        // how high a camp's flag reaches, in heights of the model it stands in
        private const float FlagHeightShare = 1.8f;
        // how far from the main model's centre the flag's pole stands, in widths of the model: just outside it, inside the ring of tents (TentRingMin)
        private const float FlagDistanceShare = 0.6f;
        // steeper ground than this gets no tent, wall or fire
        private const float MaxCampPartSlopeDegrees = 30f;
        // ground tents, walls and fires may stand on; War Sails adds sea and cliff terrains they must stay off
        private static readonly TerrainType[] CampPartTerrains =
        {
            TerrainType.Plain, TerrainType.Desert, TerrainType.Snow, TerrainType.Forest, TerrainType.Steppe,
            TerrainType.RuralArea, TerrainType.Swamp, TerrainType.Dune, TerrainType.Beach
        };

        static void Prefix(SettlementVisual __instance)
        {
            // creating and moving map entities are native calls
            try
            {
                PartyBase party = __instance.MapEntity;
                if (party == null || !party.IsSettlement)
                    return;
                Settlement settlement = party.Settlement;
                // spare camps without an owner need a model too, vanilla finds none by their id and crashes
                if (!(settlement.SettlementComponent is MinorFactionHideout camp))
                    return;

                Scene scene = ((MapScene)Campaign.Current.MapSceneWrapper).Scene;
                if (scene == null)
                    return;
                GameEntity existing = scene.GetCampaignEntityWithName(settlement.StringId);
                if (existing != null)
                {
                    // a model that came with the map, a bandit hideout turned into a camp
                    CreatedEntities[settlement.StringId] = existing;
                    existing.AddBodyFlags(BodyFlags.Moveable, true);
                    return;
                }

                MFConfig? mfConfig = ConfigLoader.GetMFConfig(camp.OwnerClan?.StringId);
                GameEntity? created = CreateHideoutMapEntity(scene, settlement, camp.OwnerClan, mfConfig?.MapIcon);
                if (created == null)
                {
                    IMFDiagnostics.Info("MFHideout map entity creation FAILED for " + settlement.StringId + " - vanilla OnStartup will crash");
                    return;
                }
                created.Name = settlement.StringId;
                CreatedEntities[settlement.StringId] = created;

                bool isTentCamp = IsTent(created);
                IMFModels.CampLayout layout = mfConfig?.CampLayout ?? (isTentCamp ? IMFModels.CampLayout.Ring : IMFModels.CampLayout.Single);
                // tents and map_icon models come in any size, some are too small to see on the map.
                // with tents or huts around it the main model is tent-sized, the camp around it about twice that
                if (!IsHideoutIcon(created))
                    ScaleModelToWidth(created, GetHideoutIconWidth(scene) * (layout != IMFModels.CampLayout.Single ? MainTentShare : 1f));
                // measured before the click body widens its box
                float modelWidth = GetModelWidth(created);
                CampaignVec2 position = settlement.Position;
                PositionHideoutEntity(scene, created, position, modelWidth * ModelFootprintShare);
                float modelHeight = created.GlobalBoxMax.z - created.GetGlobalFrame().origin.z;
                AddClickBodyIfMissing(created);
                if (isTentCamp && mfConfig?.TentColor != null)
                    created.SetFactorColor(mfConfig.TentColor.Value);
                if (layout != IMFModels.CampLayout.Single)
                {
                    AddClanFlag(scene, created, camp.OwnerClan, settlement.StringId, modelWidth, modelHeight);
                    AddCampParts(scene, created, settlement.StringId, modelWidth, layout, mfConfig);
                }
                AddCampFire(scene, created, settlement.StringId, modelWidth, mfConfig?.CampFire ?? IMFModels.CampFire.None);
                // a party's height on the map comes from the ground and every body that isn't Moveable or raycast-only (MapScene.GetHeightAtPoint),
                // so parties at a camp stood on top of its collider. Moveable bodies don't count for that but still take mouse clicks.
                created.AddBodyFlags(BodyFlags.Moveable, true);
                IMFDiagnostics.Verbose($"MFHideout map entity created: {settlement.StringId} at {position} prefab={created.GetPrefabName()} width={modelWidth:0.00}");
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("SettlementVisualMFHideoutMapEntityPatch failed:", ex);
            }
        }

        // vanilla only makes an empty entity for the mouse, add the visible model too or hover/click do nothing
        static void Postfix(SettlementVisual __instance)
        {
            // moving map entities is a native call
            try
            {
                Settlement? settlement = __instance.MapEntity?.Settlement;
                if (!(settlement?.SettlementComponent is MinorFactionHideout)
                    || !CreatedEntities.TryGetValue(settlement.StringId, out GameEntity? model)
                    || model == null || model == __instance.StrategicEntity)
                    return;
                var visuals = AccessTools.PropertyGetter(typeof(MapScreen), "VisualsOfEntities")?.Invoke(null, null)
                    as Dictionary<UIntPtr, MapEntityVisual>;
                if (visuals == null)
                    return;
                var parts = new List<GameEntity> { model };
                model.GetChildrenRecursive(ref parts);
                foreach (GameEntity part in parts)
                {
                    if (!visuals.ContainsKey(part.Pointer))
                        visuals.Add(part.Pointer, __instance);
                }
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("Registering the camp model for the mouse failed:", ex);
            }
        }

        /// <summary>
        /// Makes the camp's map model: the faction's map_icon from mf_data.xml, else one picked from the clan's type and the ground
        /// (GetModelForClan), else any hideout icon.
        /// </summary>
        private static GameEntity? CreateHideoutMapEntity(Scene scene, Settlement settlement, Clan? ownerClan, string? mapIcon)
        {
            if (!string.IsNullOrEmpty(mapIcon))
            {
                GameEntity factionModel = GameEntity.Instantiate(scene, mapIcon, false);
                if (factionModel != null)
                {
                    ApplyVanillaHideoutProperties(factionModel);
                    return factionModel;
                }
                IMFDiagnostics.Info($"MFHideout map_icon {mapIcon} for {settlement.StringId} is not a prefab, using the default icon");
            }
            string preferred = GetModelForClan(settlement, ownerClan);
            GameEntity created = GameEntity.Instantiate(scene, preferred, false);
            if (created != null)
            {
                ApplyVanillaHideoutProperties(created);
                return created;
            }
            foreach (string variant in new[] { "map_icons_hideout_desert", "map_icons_hideout_forest", "map_icons_hideout_seaside", "map_icons_hideout_mountain" })
            {
                if (variant == preferred)
                    continue;
                created = GameEntity.Instantiate(scene, variant, false);
                if (created != null)
                {
                    ApplyVanillaHideoutProperties(created);
                    return created;
                }
            }
            return null;
        }

        /// <summary>
        /// Shrinks a hideout icon to the size the map scene draws its own at (other camp models are sized to those, ScaleModelToWidth),
        /// and makes dynamic bodies raycast-only, simulated physics on map icons crashed. Static bodies stay.
        /// </summary>
        private static void ApplyVanillaHideoutProperties(GameEntity entity)
        {
            if (IsHideoutIcon(entity))
            {
                MatrixFrame frame = entity.GetFrame();
                frame.rotation.ApplyScaleLocal(0.598f);
                entity.SetFrame(ref frame);
            }
            if ((entity.BodyFlag & BodyFlags.Dynamic) != 0)
                entity.ConvertDynamicBodyToRayCast();
        }

        /// <summary>
        /// Picks a camp model from flags every mod sets on its clans and from the ground under the camp, so total conversions need no data:
        /// mercenaries get military tents, nomads yurts (forest nomads a forest hideout), outlaws and spare camps a hideout that fits the ground.
        /// </summary>
        private static string GetModelForClan(Settlement settlement, Clan? ownerClan)
        {
            TerrainType? terrain = GetTerrainAt(settlement.Position);
            if (ownerClan != null && ownerClan.IsClanTypeMercenary)
                return MercenaryTentPrefab;
            if (ownerClan != null && ownerClan.IsNomad && terrain != TerrainType.Forest)
                return NomadTentPrefab;
            switch (terrain)
            {
                case TerrainType.Desert:
                case TerrainType.Dune:
                    return "map_icons_hideout_desert";
                case TerrainType.Snow:
                case TerrainType.Mountain:
                    return "map_icons_hideout_mountain";
                case TerrainType.Swamp:
                case TerrainType.Lake:
                case TerrainType.Water:
                case TerrainType.River:
                case TerrainType.Beach:
                    return "map_icons_hideout_seaside";
                default:
                    return "map_icons_hideout_forest";
            }
        }

        /// <returns>the terrain at a map position, or null off the navmesh</returns>
        private static TerrainType? GetTerrainAt(CampaignVec2 position)
        {
            IMapScene? mapScene = Campaign.Current?.MapSceneWrapper;
            PathFaceRecord? face = mapScene?.GetFaceIndex(position);
            return face != null && face.Value.IsValid() ? mapScene!.GetFaceTerrainType(face.Value) : (TerrainType?)null;
        }

        // where one more model of a camp stands: its offset from the camp's centre on the map, its yaw on the map,
        // and its size as a share of the width it is given (a wall's length for walls)
        private readonly struct CampPartSpot
        {
            public readonly Vec2 Offset;
            public readonly float Yaw;
            public readonly float Scale;

            public CampPartSpot(Vec2 offset, float yaw, float scale)
            {
                Offset = offset;
                Yaw = yaw;
                Scale = scale;
            }
        }

        /// <summary>
        /// Puts a camp's other models around its main model: tents in a loose ring or in rows, the faction's tent_icon or more of the main model,
        /// and siege walls around them when the faction has camp_walls. The layout comes from the camp id, so the camp looks the same on every load.
        /// The parts are children of the main model, so they lean with it and the mouse treats them as the camp (Postfix).
        /// Spots off the navmesh, in water or on steep ground get none.
        /// </summary>
        private static void AddCampParts(Scene scene, GameEntity mainModel, string settlementId, float mainWidth, IMFModels.CampLayout layout, MFConfig? mfConfig)
        {
            string tentPrefab = mfConfig?.TentIcon ?? mainModel.GetPrefabName();
            // a hideout icon keeps its own size (a hideout with tents around it), so it's wider than a tent
            float tentWidth = IsHideoutIcon(mainModel) ? GetHideoutIconWidth(scene) * MainTentShare : mainWidth;
            float mainYaw = GetYaw(mainModel.GetGlobalFrame());
            List<CampPartSpot> tentSpots = layout == IMFModels.CampLayout.Grid
                ? GetGridTentSpots(tentWidth, mainYaw)
                : GetRingTentSpots(settlementId, tentWidth);
            int tentsAdded = 0;
            foreach (CampPartSpot spot in tentSpots)
            {
                if (AddCampPart(scene, mainModel, tentPrefab, spot, tentWidth, mfConfig?.TentColor))
                    tentsAdded++;
            }

            int wallsAdded = 0;
            if (mfConfig?.CampWalls == true)
            {
                string wallPrefab = mfConfig.WallIcon ?? DefaultWallPrefab;
                Vec2 wallSize = GetPrefabSize(scene, wallPrefab);
                // the walls run along the camp's edge, turn the model so its long side does
                float wallYawOffset = wallSize.x >= wallSize.y ? 0f : -(float)Math.PI / 2f;
                List<CampPartSpot> wallSpots = layout == IMFModels.CampLayout.Grid
                    ? GetSquareWallSpots(tentWidth * (GridTentSpacing + WallMargin), mainYaw)
                    : GetRingWallSpots(settlementId, tentWidth * (TentRingMax + WallMargin));
                foreach (CampPartSpot spot in wallSpots)
                {
                    var turnedSpot = new CampPartSpot(spot.Offset, spot.Yaw + wallYawOffset, 1f);
                    if (AddCampPart(scene, mainModel, wallPrefab, turnedSpot, spot.Scale, null))
                        wallsAdded++;
                }
            }
            mainModel.RecomputeBoundingBox();
            mainModel.UpdateGlobalBounds();
            IMFDiagnostics.Verbose($"MFHideout {settlementId}: {layout} camp, {tentsAdded} of {tentSpots.Count} tents ({tentPrefab}), {wallsAdded} wall pieces");
        }

        /// <returns>3 to 5 tents in a loose ring around the main tent, each turned and sized its own way</returns>
        private static List<CampPartSpot> GetRingTentSpots(string settlementId, float tentWidth)
        {
            int tentCount = MinExtraTents + (int)(Helpers.GetStableHash(settlementId + "/tents") % (MaxExtraTents - MinExtraTents + 1));
            double firstAngle = GetStableFraction(settlementId + "/first") * 2 * Math.PI;
            var spots = new List<CampPartSpot>();
            for (int i = 0; i < tentCount; i++)
            {
                string tentKey = settlementId + "/tent" + i;
                double angle = firstAngle + 2 * Math.PI * i / tentCount + (GetStableFraction(tentKey + "/angle") - 0.5) * TentAngleJitter;
                float distance = tentWidth * (TentRingMin + GetStableFraction(tentKey + "/distance") * (TentRingMax - TentRingMin));
                spots.Add(new CampPartSpot(
                    new Vec2((float)Math.Cos(angle), (float)Math.Sin(angle)) * distance,
                    GetStableFraction(tentKey + "/yaw") * 2f * (float)Math.PI,
                    MinTentScale + GetStableFraction(tentKey + "/scale") * (1f - MinTentScale)));
            }
            return spots;
        }

        /// <returns>8 tents of the same size in three straight rows around the main tent, all facing its way</returns>
        private static List<CampPartSpot> GetGridTentSpots(float tentWidth, float campYaw)
        {
            float spacing = tentWidth * GridTentSpacing;
            var spots = new List<CampPartSpot>();
            for (int row = -1; row <= 1; row++)
            {
                for (int column = -1; column <= 1; column++)
                {
                    if (row == 0 && column == 0)
                        continue;
                    var offset = new Vec2(column * spacing, row * spacing);
                    offset.RotateCCW(campYaw);
                    spots.Add(new CampPartSpot(offset, campYaw, 1f));
                }
            }
            return spots;
        }

        /// <returns>wall pieces evenly around a circle, each running along it with its front (the prefab's +y) facing out; Scale holds the piece's length</returns>
        private static List<CampPartSpot> GetRingWallSpots(string settlementId, float radius)
        {
            double firstAngle = GetStableFraction(settlementId + "/walls") * 2 * Math.PI;
            float wallLength = (float)(2 * Math.PI * radius) * RingWallArcShare;
            var spots = new List<CampPartSpot>();
            for (int i = 0; i < RingWallCount; i++)
            {
                double angle = firstAngle + 2 * Math.PI * i / RingWallCount;
                spots.Add(new CampPartSpot(
                    new Vec2((float)Math.Cos(angle), (float)Math.Sin(angle)) * radius,
                    (float)(angle - Math.PI / 2),
                    wallLength));
            }
            return spots;
        }

        /// <returns>two wall pieces on each side of a square turned to the camp's yaw, each running along its side with its front facing out;
        /// Scale holds the piece's length</returns>
        private static List<CampPartSpot> GetSquareWallSpots(float halfSide, float campYaw)
        {
            float wallLength = halfSide * WallCoverShare;
            var spots = new List<CampPartSpot>();
            for (int side = 0; side < 4; side++)
            {
                float outwardYaw = campYaw + side * (float)Math.PI / 2f;
                var outward = new Vec2((float)Math.Cos(outwardYaw), (float)Math.Sin(outwardYaw));
                var along = new Vec2(-outward.y, outward.x);
                // a yaw turns the prefab's +x that way and its +y a quarter turn further, so +y ends up facing out
                float runYaw = outwardYaw - (float)Math.PI / 2f;
                spots.Add(new CampPartSpot(outward * halfSide + along * (halfSide / 2f), runYaw, wallLength));
                spots.Add(new CampPartSpot(outward * halfSide - along * (halfSide / 2f), runYaw, wallLength));
            }
            return spots;
        }

        /// <summary>
        /// Puts one more model of a camp at its spot as a child of the main model, standing on the ground and as wide as width * spot.Scale.
        /// </summary>
        /// <param name="color">tint for tents, null keeps the model's own colours</param>
        /// <returns>false when the spot is no place for it or the prefab doesn't exist</returns>
        private static bool AddCampPart(Scene scene, GameEntity mainModel, string prefab, CampPartSpot spot, float width, uint? color)
        {
            MatrixFrame campFrame = mainModel.GetGlobalFrame();
            Vec2 partPosition = campFrame.origin.AsVec2 + spot.Offset;
            if (!CanPlaceCampPartAt(partPosition))
                return false;
            GameEntity part = GameEntity.Instantiate(scene, prefab, false);
            if (part == null)
                return false;
            ApplyVanillaHideoutProperties(part);
            // the prefab's own width, without any scale its frame carries
            float prefabWidth = GetModelWidth(part) / part.GetFrame().rotation.u.Length;
            // an empty prefab has no size to scale from
            if (!(prefabWidth > 0f))
            {
                part.Remove(0);
                return false;
            }
            if (color != null)
                part.SetFactorColor(color.Value);

            float partWidth = width * spot.Scale;
            var origin = new Vec3(partPosition.x, partPosition.y, 0f);
            origin.z = scene.GetGroundHeightAtPosition(origin);
            origin.z -= GetSinkDepth(scene, origin, campFrame.rotation.u.NormalizedCopy(), partWidth * ModelFootprintShare);
            MatrixFrame partFrame = MatrixFrame.Identity;
            partFrame.rotation.RotateAboutUp(spot.Yaw - GetYaw(campFrame));
            partFrame.rotation.ApplyScaleLocal(partWidth / (prefabWidth * campFrame.rotation.u.Length));
            partFrame.origin = ToLocalPosition(campFrame, origin);
            mainModel.AddChild(part);
            part.SetFrame(ref partFrame);
            part.RecomputeBoundingBox();
            part.UpdateGlobalBounds();
            AddClickBodyIfMissing(part);
            return true;
        }

        /// <summary>
        /// Flies the clan's banner on its own pole beside a camp's main model, on a side that comes from the camp id.
        /// The pole reaches FlagHeightShare of the model's height, so a flat shelter gets a short flag and a tall tent a tall one.
        /// </summary>
        private static void AddClanFlag(Scene scene, GameEntity mainModel, Clan? clan, string settlementId, float modelWidth, float modelHeight)
        {
            if (clan?.Banner == null)
                return;
            MetaMesh? flag = CreateFlagMesh(clan.Banner);
            // a total conversion may not ship native's flag mesh
            if (flag == null)
                return;
            float flagHeight = flag.GetBoundingBox().max.z;
            if (flagHeight <= 0f)
                return;

            GameEntity flagEntity = GameEntity.CreateEmpty(scene);
            flagEntity.AddMultiMesh(flag);
            MatrixFrame campFrame = mainModel.GetGlobalFrame();
            double sideAngle = GetStableFraction(settlementId + "/flag") * 2 * Math.PI;
            Vec2 polePosition = campFrame.origin.AsVec2 + new Vec2((float)Math.Cos(sideAngle), (float)Math.Sin(sideAngle)) * (FlagDistanceShare * modelWidth);
            var poleBase = new Vec3(polePosition.x, polePosition.y, 0f);
            poleBase.z = scene.GetGroundHeightAtPosition(poleBase);
            MatrixFrame flagFrame = MatrixFrame.Identity;
            // modelHeight is in world units, the flag sits in the model's scaled frame
            flagFrame.rotation.ApplyScaleLocal(FlagHeightShare * modelHeight / flagHeight / campFrame.rotation.u.Length);
            flagFrame.origin = ToLocalPosition(campFrame, poleBase);
            mainModel.AddChild(flagEntity);
            flagEntity.SetFrame(ref flagFrame);
        }

        /// <summary>
        /// Native's campaign flag mesh with a banner on it, made the way SandBoxViewHelpers.BannerVisualHelper.GetBanner makes it.
        /// GetBanner itself can't be used: it caches its materials on MapScreen.Instance, which is still null while the map screen builds settlement visuals.
        /// Until the map screen has started the banner waits in FlagsWaitingForBanner: starting clears every banner texture, and a flag painted before stays black.
        /// </summary>
        private static MetaMesh? CreateFlagMesh(Banner banner)
        {
            MetaMesh flag = MetaMesh.GetCopy("campaign_flag", false, true);
            if (flag == null)
                return null;
            for (int i = 0; i < flag.MeshCount; i++)
            {
                Mesh flagPart = flag.GetMeshAtIndex(i);
                if (flagPart.HasTag("dont_use_tableau"))
                    continue;
                Material bannerMaterial = flagPart.GetMaterial().CreateCopy();
                flagPart.SetMaterial(bannerMaterial);
                if (MapScreen.Instance == null)
                    FlagsWaitingForBanner.Add((bannerMaterial, banner));
                else
                    PaintBanner(bannerMaterial, banner);
            }
            return flag;
        }

        /// <summary>
        /// Paints a banner on a flag material once native has drawn the banner's texture, as SandBoxViewHelpers.BannerVisualHelper.GetBanner does.
        /// </summary>
        internal static void PaintBanner(Material flagMaterial, Banner banner)
        {
            BannerDebugInfo debugInfo = BannerDebugInfo.CreateManual("IMF camp flag");
            // the banner texture is drawn later, the material takes it when it's ready
            BannerVisualExtensions.GetTableauTextureLarge(banner, in debugInfo, texture =>
            {
                Shader? flagShader = flagMaterial.GetShader();
                if (texture == null || flagShader == null)
                    return;
                flagMaterial.SetTexture(Material.MBTextureType.DiffuseMap2, texture);
                uint tableauBlending = (uint)flagShader.GetMaterialShaderFlagMask("use_tableau_blending", true);
                flagMaterial.SetShaderFlags(flagMaterial.GetShaderFlags() | tableauBlending);
            });
        }

        /// <summary>
        /// Lights a fire at the camp from native's plundered-village fire: a small campfire or beacon beside the camp,
        /// or a burning clearing under a column of smoke past its tents. The direction comes from the camp id; when that side is water
        /// or too steep the fire goes a quarter turn further round, and a camp with no dry side gets none.
        /// </summary>
        private static void AddCampFire(Scene scene, GameEntity mainModel, string settlementId, float modelWidth, IMFModels.CampFire campFire)
        {
            if (campFire == IMFModels.CampFire.None)
                return;
            MatrixFrame campFrame = mainModel.GetGlobalFrame();
            double firstAngle = GetStableFraction(settlementId + "/fire") * 2 * Math.PI;
            float distance = modelWidth * (campFire == IMFModels.CampFire.Campfire ? CampfireDistance : SmokeColumnDistance);
            Vec2? firePosition = Enumerable.Range(0, 4)
                .Select(quarterTurns => firstAngle + quarterTurns * Math.PI / 2)
                .Select(angle => campFrame.origin.AsVec2 + new Vec2((float)Math.Cos(angle), (float)Math.Sin(angle)) * distance)
                .Where(CanPlaceCampPartAt)
                .Select(position => (Vec2?)position)
                .FirstOrDefault();
            if (firePosition == null)
            {
                IMFDiagnostics.Verbose($"MFHideout {settlementId}: no dry ground for its {campFire}");
                return;
            }
            GameEntity fire = GameEntity.Instantiate(scene, FirePrefab, false);
            if (fire == null)
                return;

            var origin = new Vec3(firePosition.Value.x, firePosition.Value.y, 0f);
            origin.z = scene.GetGroundHeightAtPosition(origin);
            MatrixFrame fireFrame = MatrixFrame.Identity;
            fireFrame.rotation.ApplyScaleLocal((campFire == IMFModels.CampFire.Campfire ? CampfireScale : 1f) / campFrame.rotation.u.Length);
            fireFrame.origin = ToLocalPosition(campFrame, origin);
            mainModel.AddChild(fire);
            fire.SetFrame(ref fireFrame);
            IMFDiagnostics.Verbose($"MFHideout {settlementId}: {campFire} lit");
        }

        /// <returns>true where a camp part may stand: on land you could camp on (not sea, cliffs or bridges) and not too steep</returns>
        private static bool CanPlaceCampPartAt(Vec2 spot)
        {
            TerrainType? terrain = GetTerrainAt(new CampaignVec2(spot, true));
            return terrain != null && Array.IndexOf(CampPartTerrains, terrain.Value) >= 0
                && GetSlopeDegrees(spot) <= MaxCampPartSlopeDegrees;
        }

        /// <returns>how steep the ground is at a point, 0 for flat</returns>
        private static float GetSlopeDegrees(Vec2 spot)
        {
            Vec3 normal = Campaign.Current.MapSceneWrapper.GetGroundNormal(spot);
            float upness = Math.Max(-1f, Math.Min(1f, normal.z / Math.Max(normal.Length, 0.0001f)));
            return (float)(Math.Acos(upness) * 180.0 / Math.PI);
        }

        /// <returns>a world position in a frame's own units, for a child entity's frame; the frame's axes carry its tilt and scale</returns>
        private static Vec3 ToLocalPosition(MatrixFrame frame, Vec3 worldPosition)
        {
            Vec3 offset = worldPosition - frame.origin;
            return new Vec3(
                Vec3.DotProduct(offset, frame.rotation.s) / frame.rotation.s.LengthSquared,
                Vec3.DotProduct(offset, frame.rotation.f) / frame.rotation.f.LengthSquared,
                Vec3.DotProduct(offset, frame.rotation.u) / frame.rotation.u.LengthSquared);
        }

        /// <returns>which way a frame's side axis points on the map, in radians</returns>
        private static float GetYaw(MatrixFrame frame) => (float)Math.Atan2(frame.rotation.s.y, frame.rotation.s.x);

        /// <returns>a prefab's size along its own x and y axes at scale 1, zero when the prefab doesn't exist. Measured once per map.</returns>
        private static Vec2 GetPrefabSize(Scene scene, string prefab)
        {
            if (PrefabSizes.TryGetValue(prefab, out Vec2 cachedSize))
                return cachedSize;

            Vec2 size = Vec2.Zero;
            GameEntity sample = GameEntity.Instantiate(scene, prefab, false);
            if (sample != null)
            {
                sample.RecomputeBoundingBox();
                sample.UpdateGlobalBounds();
                float frameScale = sample.GetFrame().rotation.u.Length;
                if (frameScale > 0f)
                    size = new Vec2((sample.GlobalBoxMax.x - sample.GlobalBoxMin.x) / frameScale, (sample.GlobalBoxMax.y - sample.GlobalBoxMin.y) / frameScale);
                sample.Remove(0);
            }
            PrefabSizes[prefab] = size;
            return size;
        }

        /// <returns>a number in [0, 1) that is the same for the same key on every run</returns>
        private static float GetStableFraction(string key) => Helpers.GetStableHash(key) % 10000 / 10000f;

        private static bool IsHideoutIcon(GameEntity entity) => entity.GetPrefabName().StartsWith("map_icons_hideout", StringComparison.Ordinal);

        // native names every tent prefab so: map_icons_khuzait_tent_a, map_icon_siege_camp_tent, map_icons_battania_tent_b
        private static bool IsTent(GameEntity entity) => IsTentPrefab(entity.GetPrefabName());

        private static bool IsTentPrefab(string prefabName) => prefabName.Contains("_tent");

        /// <returns>how wide a model is on the map, the larger of its two flat sides</returns>
        private static float GetModelWidth(GameEntity entity)
        {
            entity.RecomputeBoundingBox();
            entity.UpdateGlobalBounds();
            return Math.Max(entity.GlobalBoxMax.x - entity.GlobalBoxMin.x, entity.GlobalBoxMax.y - entity.GlobalBoxMin.y);
        }

        /// <summary>
        /// The width of a hideout icon as the map shows it. Makes one, measures it and removes it, once per map.
        /// Native ships the icon, so every total conversion has it.
        /// </summary>
        private static float GetHideoutIconWidth(Scene scene)
        {
            if (_hideoutIconWidth > 0f)
                return _hideoutIconWidth;

            GameEntity reference = GameEntity.Instantiate(scene, "map_icons_hideout_forest", false);
            if (reference == null)
                return 0f;
            ApplyVanillaHideoutProperties(reference);
            _hideoutIconWidth = GetModelWidth(reference);
            reference.Remove(0);
            IMFDiagnostics.Verbose($"MFHideout camp models are sized to a hideout icon, {_hideoutIconWidth:0.00} wide");
            return _hideoutIconWidth;
        }

        /// <summary>
        /// Scales a model evenly so it is the given width on the map. Leaves it alone when either width is unknown.
        /// </summary>
        private static void ScaleModelToWidth(GameEntity entity, float width)
        {
            float currentWidth = GetModelWidth(entity);
            if (width <= 0f || currentWidth <= 0f)
                return;

            MatrixFrame frame = entity.GetFrame();
            frame.rotation.ApplyScaleLocal(width / currentWidth);
            entity.SetFrame(ref frame);
        }

        // settlement id -> its camp model; scene name lookup misses models made at runtime
        private static readonly Dictionary<string, GameEntity> CreatedEntities = new Dictionary<string, GameEntity>();
        // a hideout icon's width on this map, 0 until measured (GetHideoutIconWidth)
        private static float _hideoutIconWidth;
        // prefab name -> its size along its x and y axes at scale 1 (GetPrefabSize)
        private static readonly Dictionary<string, Vec2> PrefabSizes = new Dictionary<string, Vec2>();
        // camp flag materials made before the map screen started, with the banner each gets once it has (MapScreenPaintCampFlagsPatch)
        internal static readonly List<(Material FlagMaterial, Banner Banner)> FlagsWaitingForBanner = new List<(Material, Banner)>();

        // the next campaign loads its map anew
        internal static void ForgetModels()
        {
            CreatedEntities.Clear();
            PrefabSizes.Clear();
            FlagsWaitingForBanner.Clear();
            _hideoutIconWidth = 0f;
        }

        /// <summary>
        /// Gives a camp model without a physics body (siege camps, tents) a sphere body around it.
        /// The map only lets you click models that have one, without it the camp can't be picked as a destination.
        /// </summary>
        private static void AddClickBodyIfMissing(GameEntity entity)
        {
            if (entity.HasPhysicsBody())
                return;

            MatrixFrame frame = entity.GetGlobalFrame();
            Vec3 boxMin = entity.GlobalBoxMin;
            Vec3 boxMax = entity.GlobalBoxMax;
            Vec3 localCenter = ToLocalPosition(frame, (boxMin + boxMax) * 0.5f);
            float globalRadius = Math.Max(boxMax.x - boxMin.x, Math.Max(boxMax.y - boxMin.y, boxMax.z - boxMin.z)) * 0.5f;
            // at least a party's size, so the smallest models can still be clicked
            float localRadius = Math.Max(globalRadius, 0.3f) / frame.rotation.u.Length;
            entity.AddSphereAsBody(localCenter, localRadius, BodyFlags.None);
            entity.RecomputeBoundingBox();
            entity.UpdateGlobalBounds();
        }

        /// <summary>
        /// Stands a camp model on the ground: leaned part of the way with the slope, and lowered until no edge within
        /// footprintRadius floats. Runs once when the model is made.
        /// </summary>
        private static void PositionHideoutEntity(Scene scene, GameEntity entity, CampaignVec2 position, float footprintRadius)
        {
            Vec3 origin = position.AsVec3();
            origin.z = scene.GetGroundHeightAtPosition(origin, out Vec3 groundNormal);
            Vec3 up = groundNormal.z > 0f
                ? Vec3.Lerp(Vec3.Up, groundNormal.NormalizedCopy(), GroundTiltShare).NormalizedCopy()
                : Vec3.Up;

            MatrixFrame frame = entity.GetFrame();
            float scale = frame.rotation.u.Length;
            Vec3 forward = frame.rotation.f - up * Vec3.DotProduct(frame.rotation.f, up);
            if (forward.LengthSquared < 0.0001f)
                forward = Vec3.CrossProduct(up, Vec3.Side);
            forward = forward.NormalizedCopy();
            frame.rotation.u = up * scale;
            frame.rotation.f = forward * scale;
            frame.rotation.s = Vec3.CrossProduct(forward, up).NormalizedCopy() * scale;

            origin.z -= GetSinkDepth(scene, origin, up, footprintRadius);
            frame.origin = origin;
            entity.SetFrame(ref frame);
            // The map finds what's under the mouse by bounds, those stay behind unless recomputed.
            entity.RecomputeBoundingBox();
            entity.UpdateGlobalBounds();
        }

        /// <summary>
        /// A model's base is the plane through its origin (on the ground) facing up. Checks the ground at 8 points around the origin
        /// and returns how far the model must go down so that no point of the base floats above lower ground.
        /// </summary>
        private static float GetSinkDepth(Scene scene, Vec3 origin, Vec3 up, float footprintRadius)
        {
            float sink = 0f;
            for (int i = 0; i < 8; i++)
            {
                double angle = Math.PI * i / 4.0;
                float offsetX = footprintRadius * (float)Math.Cos(angle);
                float offsetY = footprintRadius * (float)Math.Sin(angle);
                float baseHeight = origin.z - (up.x * offsetX + up.y * offsetY) / up.z;
                float groundHeight = scene.GetGroundHeightAtPosition(new Vec3(origin.x + offsetX, origin.y + offsetY, origin.z));
                sink = Math.Max(sink, baseHeight - groundHeight);
            }
            return sink;
        }
    }

    /// <summary>
    /// Paints the banners on camp flags made before the map screen started. Starting clears every banner texture
    /// (ThumbnailCacheManager.ForceClearAllCache in MapScreen.OnInitialize), so banners asked for earlier never arrive.
    /// </summary>
    [HarmonyPatch(typeof(MapScreen), "OnInitialize")]
    public class MapScreenPaintCampFlagsPatch
    {
        static void Postfix()
        {
            foreach ((Material flagMaterial, Banner banner) in SettlementVisualMFHideoutMapEntityPatch.FlagsWaitingForBanner)
                SettlementVisualMFHideoutMapEntityPatch.PaintBanner(flagMaterial, banner);
            SettlementVisualMFHideoutMapEntityPatch.FlagsWaitingForBanner.Clear();
        }
    }

    /// <summary>
    /// Gives camps made at load time a map level, without one they disappear at some zoom levels.
    /// </summary>
    [HarmonyPatch(typeof(SettlementVisual), "RefreshLevelMask")]
    public class MFHideoutLevelMaskPatch
    {
        private static readonly AccessTools.FieldRef<SettlementVisual, uint> CurrentLevelMask =
            AccessTools.FieldRefAccess<SettlementVisual, uint>("_currentLevelMask");
        private static readonly Action<SettlementVisual, uint> SetLevelMask =
            AccessTools.MethodDelegate<Action<SettlementVisual, uint>>(AccessTools.Method(typeof(SettlementVisual), "SetLevelMask"));

        static void Postfix(SettlementVisual __instance)
        {
            // reading the scene level is a native call
            try
            {
                if (!(__instance.MapEntity?.Settlement?.SettlementComponent is MinorFactionHideout))
                    return;
                uint level = Campaign.Current.MapSceneWrapper.GetSceneLevel("level_1");
                uint mask = CurrentLevelMask(__instance);
                if ((mask & level) != level)
                    SetLevelMask(__instance, mask | level);
            }
            catch (Exception ex)
            {
                IMFDiagnostics.Log("MFHideoutLevelMaskPatch failed:", ex);
            }
        }
    }
}
