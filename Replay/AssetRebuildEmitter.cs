using System;
using System.Collections.Generic;
using System.Diagnostics;
using Colossal.Mathematics;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using NetSubLane = Game.Net.SubLane;
using ObjElevation = Game.Objects.Elevation;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal sealed partial class SnapshotReplay
    {
        private static bool IsFinite(float3 v) => math.all(math.isfinite(v));
        private static bool IsFinite(float2 v) => math.all(math.isfinite(v));
        private static bool IsFinite(quaternion q) => math.all(math.isfinite(q.value));

        internal static bool IsBezierFinite(Bezier4x3 b) =>
            IsFinite(b.a) && IsFinite(b.b) && IsFinite(b.c) && IsFinite(b.d);

        private bool EmitNetRecord(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoNetRecord rec,
            bool hasOwner,
            Entity ownerEntity,
            float liveNodeTolerance,
            out NetCourse submitted,
            UndoSnapshot snapshot = null)
        {
            submitted = default;
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab))
            {
                return false;
            }

            if (rec.IsNodeOnly)
            {
                if (!IsFinite(rec.StartPos) || !IsFinite(rec.StartRot)) return false;
                CoursePosFlags nodeFlags = CoursePosFlags.IsFirst | CoursePosFlags.IsLast;
                if (!hasOwner && HasSignificantElevation(rec.StartElevation, rec.EdgeElevation)) nodeFlags |= CoursePosFlags.FreeHeight;

                var nodeCourse = new NetCourse
                {
                    m_StartPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = rec.StartPos,
                        m_Rotation = rec.StartRot,
                        m_Elevation = rec.StartElevation,
                        m_CourseDelta = 0f,
                        m_SplitPosition = 0f,
                        m_Flags = nodeFlags,
                        m_ParentMesh = rec.StartParentMesh,
                    },
                    m_EndPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = rec.StartPos,
                        m_Rotation = rec.StartRot,
                        m_Elevation = rec.StartElevation,
                        m_CourseDelta = 1f,
                        m_SplitPosition = 0f,
                        m_Flags = nodeFlags,
                        m_ParentMesh = rec.EndParentMesh,
                    },
                    m_Curve = new Bezier4x3(rec.StartPos, rec.StartPos, rec.StartPos, rec.StartPos),
                    m_Elevation = rec.EdgeElevation,
                    m_Length = 0f,
                    m_FixedIndex = -1,
                };

                Entity nodeCarrier = OrphanCarrierCleanup.CreateCarrier(ecb);
                ecb.AddComponent(nodeCarrier, new CreationDefinition
                {
                    m_Prefab = rec.Prefab,
                    m_Owner = hasOwner ? ownerEntity : Entity.Null,
                    m_Flags = CreationFlags.Permanent,
                    m_RandomSeed = rec.Seed,
                });
                ecb.AddComponent(nodeCarrier, nodeCourse);
                if (rec.HasUpgraded) ecb.AddComponent(nodeCarrier, new Upgraded { m_Flags = rec.UpgradedFlags });
                ecb.AddComponent<Updated>(nodeCarrier);
                ecb.AddComponent<Deleted>(nodeCarrier);
                submitted = nodeCourse;
                return true;
            }

            Entity startEntity = Entity.Null;
            if (!hasOwner || !rec.StartNodeOwnedByParent)
            {
                if (rec.StartNode != Entity.Null && em.Exists(rec.StartNode) && !em.HasComponent<Deleted>(rec.StartNode))
                {
                    startEntity = rec.StartNode;
                }
                else if (TryFindLiveNetNodeNear(em, rec.StartPos, rec.EndPos, liveNodeTolerance, out Entity liveStart))
                {
                    startEntity = liveStart;
                }
            }

            Entity endEntity = Entity.Null;
            if (!hasOwner || !rec.EndNodeOwnedByParent)
            {
                if (rec.EndNode != Entity.Null && em.Exists(rec.EndNode) && !em.HasComponent<Deleted>(rec.EndNode))
                {
                    endEntity = rec.EndNode;
                }
                else if (TryFindLiveNetNodeNear(em, rec.EndPos, rec.StartPos, liveNodeTolerance, out Entity liveEnd))
                {
                    endEntity = liveEnd;
                }
            }

            // Check the exact junctions this command would reuse, including changes since a resume.
            if (snapshot != null && !hasOwner && !LiveNetLinksIntact(em, rec, startEntity, endEntity, snapshot))
            {
                m_NetIdentityRejected++;
                return false;
            }

            if (startEntity != Entity.Null && startEntity == endEntity)
            {
                endEntity = Entity.Null;
            }

            float3 startPos = rec.StartPos;
            float3 endPos = rec.EndPos;
            Bezier4x3 curve = rec.Curve;
            float length = rec.Length;
            bool curveAdjusted = false;

            if (startEntity != Entity.Null && em.HasComponent<NetNode>(startEntity))
            {
                float3 livePos = em.GetComponentData<NetNode>(startEntity).m_Position;
                if (IsFinite(livePos) && math.distancesq(livePos, startPos) > 1e-6f)
                {
                    float3 delta = livePos - startPos;
                    startPos = livePos;
                    curve.a += delta;
                    curve.b += delta;
                    curveAdjusted = true;
                }
            }

            if (endEntity != Entity.Null && em.HasComponent<NetNode>(endEntity))
            {
                float3 livePos = em.GetComponentData<NetNode>(endEntity).m_Position;
                if (IsFinite(livePos) && math.distancesq(livePos, endPos) > 1e-6f)
                {
                    float3 delta = livePos - endPos;
                    endPos = livePos;
                    curve.d += delta;
                    curve.c += delta;
                    curveAdjusted = true;
                }
            }

            if (curveAdjusted)
            {
                float recomputed = MathUtils.Length(curve);
                if (math.isfinite(recomputed) && recomputed > 0.01f)
                {
                    length = recomputed;
                }
            }

            CoursePosFlags startFlags = CoursePosFlags.IsFirst;
            CoursePosFlags endFlags = CoursePosFlags.IsLast;
            if (!hasOwner)
            {
                if (HasSignificantElevation(rec.StartElevation, rec.EdgeElevation))
                {
                    startFlags |= CoursePosFlags.FreeHeight;
                }
                if (HasSignificantElevation(rec.EndElevation, rec.EdgeElevation))
                {
                    endFlags |= CoursePosFlags.FreeHeight;
                }
            }

            var course = new NetCourse
            {
                m_StartPosition = new CoursePos
                {
                    m_Entity = startEntity,
                    m_Position = startPos,
                    m_Rotation = rec.StartRot,
                    m_Elevation = rec.StartElevation,
                    m_CourseDelta = 0f,
                    m_SplitPosition = 0f,
                    m_Flags = startFlags,
                    m_ParentMesh = rec.IsNodeOnly ? rec.StartParentMesh : (hasOwner ? rec.StartParentMesh : -1),
                },
                m_EndPosition = new CoursePos
                {
                    m_Entity = endEntity,
                    m_Position = endPos,
                    m_Rotation = rec.EndRot,
                    m_Elevation = rec.EndElevation,
                    m_CourseDelta = 1f,
                    m_SplitPosition = 0f,
                    m_Flags = endFlags,
                    m_ParentMesh = rec.IsNodeOnly ? rec.EndParentMesh : (hasOwner ? rec.EndParentMesh : -1),
                },
                m_Curve = curve,
                m_Elevation = rec.EdgeElevation,
                m_Length = length,
                m_FixedIndex = -1,
            };

            Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Owner = hasOwner ? ownerEntity : Entity.Null,
                m_Flags = CreationFlags.Permanent,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, course);
            if (rec.HasUpgraded)
            {
                ecb.AddComponent(carrier, new Upgraded { m_Flags = rec.UpgradedFlags });
            }
            if (rec.HasCustomColor)
            {
                ecb.AddComponent(carrier, new NetCustomColorVariation { m_ColorSet = rec.CustomColor });
            }
            ecb.AddComponent<Updated>(carrier);
            ecb.AddComponent<Deleted>(carrier);
            submitted = course;
            return true;
        }

        private bool EmitSubNetWithOwnerDef(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoNetRecord rec,
            in OwnerDefinition ownerDef)
        {
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab) || !em.HasComponent<Game.Prefabs.NetData>(rec.Prefab))
            {
                return false;
            }

            if (rec.IsNodeOnly)
            {
                if (!IsFinite(rec.StartPos) || !IsFinite(rec.StartRot)) return false;
                CoursePosFlags flags = CoursePosFlags.IsFirst | CoursePosFlags.IsLast;

                var nodeCourse = new NetCourse
                {
                    m_StartPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = rec.StartPos,
                        m_Rotation = rec.StartRot,
                        m_Elevation = rec.StartElevation,
                        m_CourseDelta = 0f,
                        m_SplitPosition = 0f,
                        m_Flags = flags,
                        m_ParentMesh = rec.StartParentMesh,
                    },
                    m_EndPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = rec.StartPos,
                        m_Rotation = rec.StartRot,
                        m_Elevation = rec.StartElevation,
                        m_CourseDelta = 1f,
                        m_SplitPosition = 0f,
                        m_Flags = flags,
                        m_ParentMesh = rec.EndParentMesh,
                    },
                    m_Curve = new Bezier4x3(rec.StartPos, rec.StartPos, rec.StartPos, rec.StartPos),
                    m_Elevation = rec.EdgeElevation,
                    m_Length = 0f,
                    m_FixedIndex = -1,
                };

                Entity nodeCarrier = OrphanCarrierCleanup.CreateCarrier(ecb);
                ecb.AddComponent(nodeCarrier, new CreationDefinition
                {
                    m_Prefab = rec.Prefab,
                    m_Owner = Entity.Null,
                    m_Flags = CreationFlags.Permanent,
                    m_RandomSeed = rec.Seed,
                });
                ecb.AddComponent(nodeCarrier, ownerDef);
                ecb.AddComponent(nodeCarrier, nodeCourse);
                if (rec.HasUpgraded) ecb.AddComponent(nodeCarrier, new Upgraded { m_Flags = rec.UpgradedFlags });
                ecb.AddComponent<Updated>(nodeCarrier);
                ecb.AddComponent<Deleted>(nodeCarrier);
                return true;
            }

            if (!IsBezierFinite(rec.Curve)) return false;

            Entity startEntity = Entity.Null;
            if (!rec.StartNodeOwnedByParent)
            {
                if (rec.StartNode != Entity.Null && em.Exists(rec.StartNode) && !em.HasComponent<Deleted>(rec.StartNode) &&
                    PositionAllowsRebuild(em, rec.StartNode, rec.StartPos, RecordedNodeDriftTolerance, out _))
                {
                    startEntity = rec.StartNode;
                }
                else if (TryFindLiveNetNodeNear(em, rec.StartPos, rec.EndPos, 2.0f, out Entity liveStart))
                {
                    startEntity = liveStart;
                }
            }

            Entity endEntity = Entity.Null;
            if (!rec.EndNodeOwnedByParent)
            {
                if (rec.EndNode != Entity.Null && em.Exists(rec.EndNode) && !em.HasComponent<Deleted>(rec.EndNode) &&
                    PositionAllowsRebuild(em, rec.EndNode, rec.EndPos, RecordedNodeDriftTolerance, out _))
                {
                    endEntity = rec.EndNode;
                }
                else if (TryFindLiveNetNodeNear(em, rec.EndPos, rec.StartPos, 2.0f, out Entity liveEnd))
                {
                    endEntity = liveEnd;
                }
            }

            CoursePosFlags startFlags = CoursePosFlags.IsFirst;
            CoursePosFlags endFlags = CoursePosFlags.IsLast;

            float3 startPos = rec.StartPos;
            float3 endPos = rec.EndPos;
            Bezier4x3 curve = rec.Curve;
            float length = rec.Length;
            bool curveAdjusted = false;

            if (startEntity != Entity.Null && em.HasComponent<NetNode>(startEntity))
            {
                float3 livePos = em.GetComponentData<NetNode>(startEntity).m_Position;
                if (IsFinite(livePos) && math.distancesq(livePos, startPos) > 1e-6f)
                {
                    float3 delta = livePos - startPos;
                    startPos = livePos;
                    curve.a += delta;
                    curve.b += delta;
                    curveAdjusted = true;
                }
            }

            if (endEntity != Entity.Null && em.HasComponent<NetNode>(endEntity))
            {
                float3 livePos = em.GetComponentData<NetNode>(endEntity).m_Position;
                if (IsFinite(livePos) && math.distancesq(livePos, endPos) > 1e-6f)
                {
                    float3 delta = livePos - endPos;
                    endPos = livePos;
                    curve.d += delta;
                    curve.c += delta;
                    curveAdjusted = true;
                }
            }

            if (curveAdjusted)
            {
                float recomputed = MathUtils.Length(curve);
                if (math.isfinite(recomputed) && recomputed > 0.01f)
                {
                    length = recomputed;
                }
            }

            var course = new NetCourse
            {
                m_StartPosition = new CoursePos
                {
                    m_Entity = startEntity,
                    m_Position = startPos,
                    m_Rotation = rec.StartRot,
                    m_Elevation = rec.StartElevation,
                    m_CourseDelta = 0f,
                    m_SplitPosition = 0f,
                    m_Flags = startFlags,
                    m_ParentMesh = rec.StartParentMesh,
                },
                m_EndPosition = new CoursePos
                {
                    m_Entity = endEntity,
                    m_Position = endPos,
                    m_Rotation = rec.EndRot,
                    m_Elevation = rec.EndElevation,
                    m_CourseDelta = 1f,
                    m_SplitPosition = 0f,
                    m_Flags = endFlags,
                    m_ParentMesh = rec.EndParentMesh,
                },
                m_Curve = curve,
                m_Elevation = rec.EdgeElevation,
                m_Length = length,
                m_FixedIndex = -1,
            };

            Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Owner = Entity.Null,
                m_Flags = CreationFlags.Permanent,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, ownerDef);
            ecb.AddComponent(carrier, course);
            if (rec.HasUpgraded) ecb.AddComponent(carrier, new Upgraded { m_Flags = rec.UpgradedFlags });
            if (rec.HasCustomColor) ecb.AddComponent(carrier, new NetCustomColorVariation { m_ColorSet = rec.CustomColor });
            ecb.AddComponent<Updated>(carrier);
            ecb.AddComponent<Deleted>(carrier);
            return true;
        }

        private static bool EmitAreaRecordWithOwnerDef(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoAreaRecord rec,
            in OwnerDefinition ownerDef)
        {
            if (!ValidPrefab<Game.Prefabs.AreaData>(em, rec.Prefab) || rec.Nodes == null || rec.Nodes.Length < 3)
            {
                return false;
            }

            Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Owner = Entity.Null,
                m_Flags = CreationFlags.Permanent,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, ownerDef);
            if (rec.HasSurfaceLayer)
            {
                ecb.AddComponent(carrier, new SurfaceLayerData(rec.SurfaceLayer));
            }
            DynamicBuffer<Game.Areas.Node> nodes = ecb.AddBuffer<Game.Areas.Node>(carrier);
            for (int i = 0; i < rec.Nodes.Length; i++)
            {
                nodes.Add(rec.Nodes[i]);
            }
            ecb.AddComponent<Updated>(carrier);
            ecb.AddComponent<Deleted>(carrier);
            return true;
        }

        private static bool EmitUpgradeWithOwnerDef(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoUpgradeRecord upg,
            in UndoBuildingRecord parentBld,
            in OwnerDefinition ownerDef)
        {
            if (!ValidObject(em, upg.Prefab, upg.Position, upg.Rotation))
            {
                return false;
            }

            CreationFlags upgFlags = CreationFlags.Permanent | CreationFlags.Upgrade;
            if (upg.HasElevation && (upg.ElevationFlags & ElevationFlags.Lowered) != 0)
            {
                upgFlags |= CreationFlags.Lowered;
            }

            quaternion inverse = math.inverse(parentBld.Rotation);
            Entity upgCarrier = OrphanCarrierCleanup.CreateCarrier(ecb);
            ecb.AddComponent(upgCarrier, new CreationDefinition
            {
                m_Prefab = upg.Prefab,
                m_Owner = Entity.Null,
                m_Flags = upgFlags,
                m_RandomSeed = upg.Seed,
            });
            ecb.AddComponent(upgCarrier, ownerDef);
            ecb.AddComponent(upgCarrier, new ObjectDefinition
            {
                m_Position = upg.Position,
                m_Rotation = upg.Rotation,
                m_LocalPosition = math.rotate(inverse, upg.Position - parentBld.Position),
                m_LocalRotation = math.mul(inverse, upg.Rotation),
                m_Scale = new float3(1f, 1f, 1f),
                m_Elevation = upg.HasElevation ? upg.Elevation : 0f,
                m_Intensity = 1f,
                m_ParentMesh = upg.ParentMesh,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
            });
            ecb.AddComponent<Updated>(upgCarrier);
            ecb.AddComponent<Deleted>(upgCarrier);
            return true;
        }

        private static int CountInlineBuildingUnitItems(in UndoBuildingRecord building)
        {
            int count = 1;
            if (building.SubAreas != null) count += building.SubAreas.Count;
            count += building.PrefabSubNetCount > 0 ? building.PrefabSubNetCount : (building.SubNets?.Count ?? 0);
            if (building.Upgrades != null && building.HasOwnerSubBuffer)
            {
                for (int i = 0; i < building.Upgrades.Count; i++)
                {
                    UndoUpgradeRecord upg = building.Upgrades[i];
                    if (!upg.IsPhysical) continue;
                    count++;
                    if (upg.SubAreas != null) count += upg.SubAreas.Count;
                    count += upg.PrefabSubNetCount > 0 ? upg.PrefabSubNetCount : (upg.SubNets?.Count ?? 0);
                }
            }
            return count;
        }

        private static int CountSubObjectUnitItems(in UndoSubObjectSubs sub)
        {
            int count = sub.SubAreas != null ? sub.SubAreas.Count : 0;
            count += sub.PrefabSubNetCount > 0 ? sub.PrefabSubNetCount : (sub.SubNets?.Count ?? 0);
            return count;
        }

        private static void EmitPrefabSubNets(
            EntityManager em,
            EntityCommandBuffer ecb,
            Entity ownerPrefab,
            Game.Objects.Transform ownerTransform,
            in OwnerDefinition ownerDef,
            Entity liveOwnerEntity,
            int baseSeed,
            int expectedCount,
            ref PrefabSubNetEnv env,
            out int emittedCount,
            out int skippedCount)
        {
            emittedCount = 0;
            skippedCount = 0;
            if (ownerPrefab == Entity.Null || !em.Exists(ownerPrefab) || !em.HasBuffer<Game.Prefabs.SubNet>(ownerPrefab) ||
                !IsFinite(ownerTransform.m_Position) || !IsFinite(ownerTransform.m_Rotation))
            {
                skippedCount = expectedCount;
                return;
            }

            DynamicBuffer<Game.Prefabs.SubNet> prefabSubNets = em.GetBuffer<Game.Prefabs.SubNet>(ownerPrefab, true);
            if (prefabSubNets.Length == 0)
            {
                skippedCount = expectedCount;
                return;
            }

            if (!env.TerrainAttempted)
            {
                env.TerrainAttempted = true;
                if (env.TerrainSystem != null)
                {
                    env.TerrainData = env.TerrainSystem.GetHeightData(waitForPending: true);
                    env.TerrainAcquired = true;
                    env.HasTerrain = env.TerrainData.isCreated;
                }
            }

            // Normalize the shared endpoints before projecting them onto terrain. Leaving the
            // node at its prefab height after adjusting the curve can put an entrance below grade.
            var nodePositions = new Dictionary<int, float4>();
            var fixedHeightNodes = new HashSet<int>();
            for (int i = 0; i < prefabSubNets.Length; i++)
            {
                Game.Prefabs.SubNet subnet = prefabSubNets[i];
                if (!ValidPrefab<Game.Prefabs.NetData>(em, subnet.m_Prefab) ||
                    !IsBezierFinite(subnet.m_Curve))
                    continue;

                bool flattenTerrain = em.HasComponent<NetGeometryData>(subnet.m_Prefab) &&
                    (em.GetComponentData<NetGeometryData>(subnet.m_Prefab).m_Flags & Game.Net.GeometryFlags.FlattenTerrain) != 0;
                AddPrefabNodePosition(nodePositions, fixedHeightNodes, subnet.m_NodeIndex.x,
                    subnet.m_Curve.a, flattenTerrain || subnet.m_ParentMesh.x >= 0);
                AddPrefabNodePosition(nodePositions, fixedHeightNodes, subnet.m_NodeIndex.y,
                    subnet.m_Curve.d, flattenTerrain || subnet.m_ParentMesh.y >= 0);
            }

            // Pass 2: replicate NetUtils.GetSubNet + CreateSubNet per prefab SubNet entry.
            for (int i = 0; i < prefabSubNets.Length; i++)
            {
                Game.Prefabs.SubNet sn = prefabSubNets[i];
                if (!ValidPrefab<Game.Prefabs.NetData>(em, sn.m_Prefab))
                {
                    skippedCount++;
                    continue;
                }

                bool hasNetGeo = em.HasComponent<NetGeometryData>(sn.m_Prefab);
                NetGeometryData netGeo = hasNetGeo ? em.GetComponentData<NetGeometryData>(sn.m_Prefab) : default;

                if (NetUtils.ShouldInvert(sn.m_InvertMode, env.IsLeftHandTraffic))
                {
                    if (hasNetGeo && (netGeo.m_Flags & Game.Net.GeometryFlags.FlipTrafficHandedness) != 0)
                    {
                        sn.m_Curve = MathUtils.Invert(sn.m_Curve);
                        sn.m_NodeIndex = sn.m_NodeIndex.yx;
                        sn.m_ParentMesh = sn.m_ParentMesh.yx;
                        NetUtils.FixInvertedUpgradeTrafficHandedness(ref sn.m_Upgrades);
                    }
                    else
                    {
                        NetUtils.FlipUpgradeTrafficHandedness(ref sn.m_Upgrades);
                    }
                }

                Bezier4x3 localCurve = sn.m_Curve;
                if (!IsBezierFinite(localCurve))
                {
                    skippedCount++;
                    continue;
                }

                if (nodePositions.TryGetValue(sn.m_NodeIndex.x, out float4 sharedStart))
                {
                    float3 delta = sharedStart.xyz / sharedStart.w - localCurve.a;
                    localCurve.a += delta;
                    localCurve.b += delta;
                }
                if (nodePositions.TryGetValue(sn.m_NodeIndex.y, out float4 sharedEnd))
                {
                    float3 delta = sharedEnd.xyz / sharedEnd.w - localCurve.d;
                    localCurve.d += delta;
                    localCurve.c += delta;
                }

                bool onWater = hasNetGeo && (netGeo.m_Flags & Game.Net.GeometryFlags.OnWater) != 0;
                bool flattenTerrain = hasNetGeo && (netGeo.m_Flags & Game.Net.GeometryFlags.FlattenTerrain) != 0;
                bool startFixed = sn.m_ParentMesh.x >= 0 || fixedHeightNodes.Contains(sn.m_NodeIndex.x);
                bool endFixed = sn.m_ParentMesh.y >= 0 || fixedHeightNodes.Contains(sn.m_NodeIndex.y);
                Bezier4x3 worldCurve = ObjectUtils.LocalToWorld(ownerTransform.m_Position, ownerTransform.m_Rotation, localCurve);
                if (onWater)
                {
                    if (!env.WaterAttempted)
                    {
                        env.WaterAttempted = true;
                        if (env.WaterSystem != null)
                        {
                            env.WaterData = env.WaterSystem.GetSurfaceData(out JobHandle waterDeps);
                            waterDeps.Complete();
                            env.WaterAcquired = true;
                            env.HasWater = env.WaterData.isCreated;
                        }
                    }

                    if (env.HasTerrain && env.HasWater)
                    {
                        localCurve.y = default(Bezier4x1);
                        worldCurve = ObjectUtils.LocalToWorld(ownerTransform.m_Position, ownerTransform.m_Rotation, localCurve);
                        worldCurve = NetUtils.AdjustPosition(
                            new Game.Net.Curve { m_Bezier = worldCurve },
                            false, false, false,
                            ref env.TerrainData, ref env.WaterData).m_Bezier;
                        float startY = WaterUtils.SampleHeight(ref env.WaterData, ref env.TerrainData, worldCurve.a);
                        float endY = WaterUtils.SampleHeight(ref env.WaterData, ref env.TerrainData, worldCurve.d);
                        worldCurve.b.y += startY - worldCurve.a.y;
                        worldCurve.c.y += endY - worldCurve.d.y;
                        worldCurve.a.y = startY;
                        worldCurve.d.y = endY;
                    }
                }
                else if (!flattenTerrain && env.HasTerrain && (!startFixed || !endFixed))
                {
                    worldCurve = NetUtils.AdjustPosition(
                        new Game.Net.Curve { m_Bezier = worldCurve },
                        startFixed, startFixed || endFixed, endFixed,
                        ref env.TerrainData).m_Bezier;

                    // AdjustPosition keeps fixed world endpoints and interpolates the inner
                    // controls when one end is fixed. That interpolation already includes
                    // the fixed endpoint's local height offset.
                    float fixedStartOffset = startFixed ? localCurve.a.y : 0f;
                    float fixedEndOffset = endFixed ? localCurve.d.y : 0f;
                    if (!startFixed) worldCurve.a.y += localCurve.a.y;
                    if (!endFixed) worldCurve.d.y += localCurve.d.y;
                    worldCurve.b.y += localCurve.b.y - math.lerp(fixedStartOffset, fixedEndOffset, 1f / 3f);
                    worldCurve.c.y += localCurve.c.y - math.lerp(fixedStartOffset, fixedEndOffset, 2f / 3f);
                }

                if (!IsBezierFinite(worldCurve))
                {
                    skippedCount++;
                    continue;
                }

                float3 startPos = worldCurve.a;
                float3 endPos = worldCurve.d;
                CoursePosFlags startFlags = CoursePosFlags.IsFirst;
                CoursePosFlags endFlags = CoursePosFlags.IsLast;
                if (startPos.Equals(endPos))
                {
                    startFlags |= CoursePosFlags.IsLast;
                    endFlags |= CoursePosFlags.IsFirst;
                }

                int seed = unchecked((baseSeed * 397) ^ (i + 1) ^ sn.m_Prefab.Index);
                if (seed == 0) seed = i + 1;

                Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
                ecb.AddComponent(carrier, new CreationDefinition
                {
                    m_Prefab = sn.m_Prefab,
                    m_Owner = liveOwnerEntity,
                    m_Flags = CreationFlags.Permanent,
                    m_RandomSeed = seed,
                });
                if (liveOwnerEntity == Entity.Null)
                {
                    ecb.AddComponent(carrier, ownerDef);
                }
                ecb.AddComponent(carrier, new NetCourse
                {
                    m_StartPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = startPos,
                        m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(worldCurve), ownerTransform.m_Rotation),
                        m_Elevation = new float2(localCurve.a.y),
                        m_CourseDelta = 0f,
                        m_SplitPosition = 0f,
                        m_Flags = startFlags,
                        m_ParentMesh = sn.m_ParentMesh.x,
                    },
                    m_EndPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = endPos,
                        m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(worldCurve), ownerTransform.m_Rotation),
                        m_Elevation = new float2(localCurve.d.y),
                        m_CourseDelta = 1f,
                        m_SplitPosition = 0f,
                        m_Flags = endFlags,
                        m_ParentMesh = sn.m_ParentMesh.y,
                    },
                    m_Curve = worldCurve,
                    m_Elevation = float2.zero,
                    m_Length = MathUtils.Length(worldCurve),
                    m_FixedIndex = -1,
                });
                if (sn.m_Upgrades != default(CompositionFlags))
                {
                    ecb.AddComponent(carrier, new Upgraded { m_Flags = sn.m_Upgrades });
                }
                ecb.AddComponent<Updated>(carrier);
                ecb.AddComponent<Deleted>(carrier);
                emittedCount++;
            }

            if (emittedCount + skippedCount < expectedCount)
            {
                skippedCount += expectedCount - (emittedCount + skippedCount);
            }
        }

        private static void AddPrefabNodePosition(Dictionary<int, float4> positions, HashSet<int> fixedNodes,
            int index, float3 position, bool fixedHeight)
        {
            if (index < 0) return;

            // For a shared node with a building-mesh or flattening anchor, discard the
            // terrain-following contributions and let the anchored side set the height.
            if (fixedHeight && fixedNodes.Add(index))
                positions.Remove(index);
            if (!fixedHeight && fixedNodes.Contains(index))
                return;

            positions.TryGetValue(index, out float4 total);
            positions[index] = total + new float4(position, 1f);
        }

        private bool EmitSubObjectUnit(
            EntityManager em,
            EntityCommandBuffer ecb,
            UndoSnapshot snap,
            in UndoSubObjectSubs sub,
            Entity liveOwner,
            ref PrefabSubNetEnv env,
            out bool emittedSubNets)
        {
            emittedSubNets = false;
            int restored = 0;
            int skipped = 0;

            if (sub.SubAreas != null)
            {
                for (int i = 0; i < sub.SubAreas.Count; i++)
                {
                    UndoAreaRecord area = sub.SubAreas[i];
                    if (ValidPrefab<Game.Prefabs.AreaData>(em, area.Prefab) && area.Nodes != null && area.Nodes.Length >= 3)
                    {
                        EmitAreaRecord(em, ecb, area, true, liveOwner);
                        restored++;
                    }
                    else
                    {
                        skipped++;
                    }
                }
            }

            if (sub.PrefabSubNetCount > 0)
            {
                int seed = sub.Seed != 0 ? sub.Seed : 1;
                Game.Objects.Transform ownerTr = new Game.Objects.Transform
                {
                    m_Position = sub.OwnerDef.m_Position,
                    m_Rotation = sub.OwnerDef.m_Rotation,
                };
                if (liveOwner != Entity.Null && em.Exists(liveOwner) && em.HasComponent<Game.Objects.Transform>(liveOwner))
                {
                    Game.Objects.Transform liveTr = em.GetComponentData<Game.Objects.Transform>(liveOwner);
                    if (IsFinite(liveTr.m_Position) && IsFinite(liveTr.m_Rotation))
                    {
                        ownerTr = liveTr;
                    }
                }
                EmitPrefabSubNets(
                    em,
                    ecb,
                    sub.OwnerDef.m_Prefab,
                    ownerTr,
                    default(OwnerDefinition),
                    liveOwner,
                    seed,
                    sub.PrefabSubNetCount,
                    ref env,
                    out int subRestored,
                    out int subSkipped);
                restored += subRestored;
                skipped += subSkipped;
                if (subRestored > 0) emittedSubNets = true;
            }
            else if (sub.SubNets != null)
            {
                for (int i = 0; i < sub.SubNets.Count; i++)
                {
                    UndoNetRecord net = sub.SubNets[i];
                    if (ValidPrefab<Game.Prefabs.NetData>(em, net.Prefab) &&
                        (net.IsNodeOnly || IsBezierFinite(net.Curve)) &&
                        EmitNetRecord(em, ecb, net, true, liveOwner, 2.0f, out _))
                    {
                        restored++;
                        emittedSubNets = true;
                    }
                    else
                    {
                        skipped++;
                    }
                }
            }

            snap.RestoredCount += restored;
            snap.SkippedCount += skipped;
            return restored > 0;
        }

        private bool EmitBuildingUnit(
            EntityManager em,
            EntityCommandBuffer ecb,
            UndoSnapshot snap,
            in UndoBuildingRecord building,
            ref PrefabSubNetEnv env,
            out bool emittedSubNets)
        {
            emittedSubNets = false;
            int unitTotal = CountInlineBuildingUnitItems(building);
            bool rootValid = ValidObject(em, building.Prefab, building.Position, building.Rotation) &&
                             !OccupiedBeforeRestore(building.Prefab, building.Position) &&
                             EmitBuildingRoot(em, ecb, snap, building);
            if (!rootValid)
            {
                snap.SkippedCount += unitTotal;
                m_FailedOwners.Add(new OwnerDefinition { m_Prefab = building.Prefab, m_Position = building.Position, m_Rotation = building.Rotation });
                return false;
            }

            int restored = 1;
            int skipped = 0;

            var bldOwnerDef = new OwnerDefinition { m_Prefab = building.Prefab, m_Position = building.Position, m_Rotation = building.Rotation };
            if (building.SubAreas != null)
            {
                for (int i = 0; i < building.SubAreas.Count; i++)
                {
                    if (EmitAreaRecordWithOwnerDef(em, ecb, building.SubAreas[i], bldOwnerDef)) restored++;
                    else skipped++;
                }
            }
            if (building.PrefabSubNetCount > 0)
            {
                var bldTr = new Game.Objects.Transform { m_Position = building.Position, m_Rotation = building.Rotation };
                EmitPrefabSubNets(
                    em,
                    ecb,
                    building.Prefab,
                    bldTr,
                    bldOwnerDef,
                    Entity.Null,
                    building.Seed,
                    building.PrefabSubNetCount,
                    ref env,
                    out int subRestored,
                    out int subSkipped);
                restored += subRestored;
                skipped += subSkipped;
                if (subRestored > 0) emittedSubNets = true;
            }
            else if (building.SubNets != null)
            {
                for (int i = 0; i < building.SubNets.Count; i++)
                {
                    if (EmitSubNetWithOwnerDef(em, ecb, building.SubNets[i], bldOwnerDef))
                    {
                        restored++;
                        emittedSubNets = true;
                    }
                    else skipped++;
                }
            }
            if (building.Upgrades != null && building.HasOwnerSubBuffer)
            {
                for (int u = 0; u < building.Upgrades.Count; u++)
                {
                    UndoUpgradeRecord upg = building.Upgrades[u];
                    if (!upg.IsPhysical) continue;
                    if (!EmitUpgradeWithOwnerDef(em, ecb, upg, building, bldOwnerDef))
                    {
                        skipped += 1 + (upg.SubAreas != null ? upg.SubAreas.Count : 0) +
                                   (upg.PrefabSubNetCount > 0 ? upg.PrefabSubNetCount : (upg.SubNets != null ? upg.SubNets.Count : 0));
                        continue;
                    }

                    restored++;
                    var upgOwnerDef = new OwnerDefinition { m_Prefab = upg.Prefab, m_Position = upg.Position, m_Rotation = upg.Rotation };
                    if (upg.SubAreas != null)
                    {
                        for (int i = 0; i < upg.SubAreas.Count; i++)
                        {
                            if (EmitAreaRecordWithOwnerDef(em, ecb, upg.SubAreas[i], upgOwnerDef)) restored++;
                            else skipped++;
                        }
                    }
                    if (upg.PrefabSubNetCount > 0)
                    {
                        var upgTr = new Game.Objects.Transform { m_Position = upg.Position, m_Rotation = upg.Rotation };
                        EmitPrefabSubNets(
                            em,
                            ecb,
                            upg.Prefab,
                            upgTr,
                            upgOwnerDef,
                            Entity.Null,
                            upg.Seed,
                            upg.PrefabSubNetCount,
                            ref env,
                            out int upgRestored,
                            out int upgSkipped);
                        restored += upgRestored;
                        skipped += upgSkipped;
                        if (upgRestored > 0) emittedSubNets = true;
                    }
                    else if (upg.SubNets != null)
                    {
                        for (int i = 0; i < upg.SubNets.Count; i++)
                        {
                            if (EmitSubNetWithOwnerDef(em, ecb, upg.SubNets[i], upgOwnerDef))
                            {
                                restored++;
                                emittedSubNets = true;
                            }
                            else skipped++;
                        }
                    }
                }
            }

            snap.RestoredCount += restored;
            snap.SkippedCount += skipped;
            return true;
        }

        private static bool EmitAreaRecord(
            EntityManager em,
            EntityCommandBuffer ecb,
            in UndoAreaRecord rec,
            bool hasOwner,
            Entity ownerEntity)
        {
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab) || rec.Nodes == null || rec.Nodes.Length < 3)
            {
                return false;
            }

            Entity effectiveOwner = hasOwner ? ownerEntity : Entity.Null;
            if (!hasOwner && rec.LiveOwner != Entity.Null)
            {
                if (!em.Exists(rec.LiveOwner) || em.HasComponent<Deleted>(rec.LiveOwner) ||
                    em.HasComponent<Temp>(rec.LiveOwner)) return false;
                effectiveOwner = rec.LiveOwner;
            }

            Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Owner = effectiveOwner,
                m_Flags = CreationFlags.Permanent,
                m_RandomSeed = rec.Seed,
            });
            if (rec.HasSurfaceLayer)
            {
                ecb.AddComponent(carrier, new SurfaceLayerData(rec.SurfaceLayer));
            }
            DynamicBuffer<Game.Areas.Node> nodes = ecb.AddBuffer<Game.Areas.Node>(carrier);
            for (int i = 0; i < rec.Nodes.Length; i++)
            {
                nodes.Add(rec.Nodes[i]);
            }
            ecb.AddComponent<Updated>(carrier);
            ecb.AddComponent<Deleted>(carrier);
            return true;
        }

        private bool EmitBuildingRoot(EntityManager em, EntityCommandBuffer ecb, UndoSnapshot snapshot, in UndoBuildingRecord rec)
        {
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab))
            {
                return false;
            }

            CreationFlags flags = CreationFlags.Permanent;
            if (rec.HasElevation && (rec.ElevationFlags & ElevationFlags.Lowered) != 0)
            {
                flags |= CreationFlags.Lowered;
            }

            Entity attached = ResolveAttachedParent(em, rec.AttachedInfo, rec.AttachedParent);
            if (attached == Entity.Null && rec.AttachedParent != Entity.Null) return false;
            if (attached != Entity.Null)
            {
                flags |= CreationFlags.Attach;
            }

            Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Attached = attached,
                m_Flags = flags,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, new ObjectDefinition
            {
                m_Position = rec.Position,
                m_Rotation = rec.Rotation,
                m_LocalPosition = rec.Position,
                m_LocalRotation = rec.Rotation,
                m_Scale = new float3(1f, 1f, 1f),
                m_Elevation = rec.HasElevation ? rec.Elevation : 0f,
                m_Intensity = 1f,
                m_ParentMesh = -1,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
                m_ColorVariationNumber = rec.HasColorVariation ? rec.ColorVariationNumber : (byte)0,
            });
            ecb.AddComponent<Updated>(carrier);
            ecb.AddComponent<Deleted>(carrier);
            Remaps?.ExpectObject(rec.Original, rec.Prefab, rec.Seed, rec.Position, rec.Rotation);
            snapshot.SubmittedBuildings.Add(new UndoBuildingRefreshTarget(rec.Prefab, rec.Position, rec.Rotation, snapshot.OperationId, rec.OriginalRoadEdge));
            return true;
        }

        private static void EmitUpgrade(EntityManager em, EntityCommandBuffer ecb, in UndoUpgradeRecord upg, Entity owner)
        {
            CreationFlags upgFlags = CreationFlags.Permanent | CreationFlags.Upgrade;
            if (upg.HasElevation && (upg.ElevationFlags & ElevationFlags.Lowered) != 0)
            {
                upgFlags |= CreationFlags.Lowered;
            }

            var parent = em.GetComponentData<Game.Objects.Transform>(owner);
            float3 pos = upg.IsPhysical ? upg.Position : parent.m_Position;
            quaternion rot = upg.IsPhysical ? upg.Rotation : parent.m_Rotation;
            float3 localPos;
            quaternion localRot;
            if (upg.IsPhysical)
            {
                quaternion inverse = math.inverse(parent.m_Rotation);
                localPos = math.rotate(inverse, upg.Position - parent.m_Position);
                localRot = math.mul(inverse, upg.Rotation);
            }
            else
            {
                localPos = float3.zero;
                localRot = quaternion.identity;
            }

            Entity upgCarrier = OrphanCarrierCleanup.CreateCarrier(ecb);
            ecb.AddComponent(upgCarrier, new CreationDefinition
            {
                m_Prefab = upg.Prefab,
                m_Owner = owner,
                m_Flags = upgFlags,
                m_RandomSeed = upg.Seed,
            });
            ecb.AddComponent(upgCarrier, new ObjectDefinition
            {
                m_Position = pos,
                m_Rotation = rot,
                m_LocalPosition = localPos,
                m_LocalRotation = localRot,
                m_Scale = new float3(1f, 1f, 1f),
                m_Elevation = upg.HasElevation ? upg.Elevation : 0f,
                m_Intensity = 1f,
                m_ParentMesh = upg.IsPhysical ? upg.ParentMesh : 0,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
            });
            ecb.AddComponent<Updated>(upgCarrier);
            ecb.AddComponent<Deleted>(upgCarrier);

        }

        private bool EmitObjectRecord(EntityManager em, EntityCommandBuffer ecb, in UndoObjectRecord rec)
        {
            if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab))
            {
                return false;
            }

            CreationFlags flags = CreationFlags.Permanent;
            if (rec.HasElevation && (rec.ElevationFlags & ElevationFlags.Lowered) != 0)
            {
                flags |= CreationFlags.Lowered;
            }

            Entity attached = ResolveAttachedParent(em, rec.AttachedInfo, rec.AttachedParent);
            if (attached == Entity.Null && rec.AttachedParent != Entity.Null) return false;
            if (attached != Entity.Null)
            {
                flags |= CreationFlags.Attach;
            }

            float age = rec.IsTree
                ? UndoMath.TreeToDefinitionAge((byte)rec.TreeState, rec.TreeGrowth)
                : 0f;

            Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
            ecb.AddComponent(carrier, new CreationDefinition
            {
                m_Prefab = rec.Prefab,
                m_Attached = attached,
                m_Flags = flags,
                m_RandomSeed = rec.Seed,
            });
            ecb.AddComponent(carrier, new ObjectDefinition
            {
                m_Position = rec.Position,
                m_Rotation = rec.Rotation,
                m_LocalPosition = rec.Position,
                m_LocalRotation = rec.Rotation,
                m_Scale = new float3(1f, 1f, 1f),
                m_Elevation = rec.HasElevation ? rec.Elevation : 0f,
                m_Intensity = 1f,
                m_Age = age,
                m_IsDecoration = rec.IsDecoration,
                m_ParentMesh = -1,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
                m_ColorVariationNumber = rec.HasColorVariation ? rec.ColorVariationNumber : (byte)0,
            });
            ecb.AddComponent<Updated>(carrier);
            ecb.AddComponent<Deleted>(carrier);
            Remaps?.ExpectObject(rec.Original, rec.Prefab, rec.Seed, rec.Position, rec.Rotation);
            return true;
        }
    }

}
