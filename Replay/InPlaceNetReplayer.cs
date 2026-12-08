using System;
using System.Collections.Generic;
using Colossal.Collections;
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
using Game.Zones;
using ZoneCell = Game.Zones.Cell;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private static void RecordInPlacePatch(EntityManager em, GlobalUndoTransaction tx, in InPlaceNetRecord patch)
        {
            tx.InPlaceNetPatches[patch.Entity] = patch;
            if (!TryBuildNetRecord(em, patch.Entity, out InPlaceNetRecord after)) return;

            Entity node = patch.MoveNodeEntity != Entity.Null ? patch.MoveNodeEntity : after.IsNode ? patch.Entity : Entity.Null;
            var expected = new InPlaceNetExpectedState { EntityState = after, Neighbors = ReadLiveNeighborEdges(em, node) };
            if (patch.MoveNodeEntity != Entity.Null)
                TryBuildNetRecord(em, patch.MoveNodeEntity, out expected.MovedNodeState);
            tx.InPlaceNetExpected[patch.Entity] = expected;
        }

        private static Entity[] ReadLiveNeighborEdges(EntityManager em, Entity node)
        {
            if (!IsAlivePermanent(em, node) || !em.HasBuffer<ConnectedEdge>(node)) return null;
            DynamicBuffer<ConnectedEdge> buffer = em.GetBuffer<ConnectedEdge>(node, isReadOnly: true);
            var edges = new HashSet<Entity>();
            for (int i = 0; i < buffer.Length; i++)
            {
                Entity edge = buffer[i].m_Edge;
                if (IsAlivePermanent(em, edge)) edges.Add(edge);
            }
            return EntityOrder.Sorted(edges).ToArray();
        }

        private static bool MatchesRoadState(EntityManager em, Entity entity, in InPlaceNetRecord expected)
        {
            return IsAlivePermanent(em, entity) && em.HasComponent<PrefabRef>(entity) &&
                   em.HasComponent<Edge>(entity) == expected.HasEdge &&
                   em.HasComponent<NetNode>(entity) == expected.IsNode &&
                   em.HasComponent<Curve>(entity) == expected.HasCurve &&
                   HasSameOwner(em, expected, entity) &&
                   !HasNetMutatedInPlace(em, entity, expected);
        }

        private static bool ValidateInPlacePatches(EntityManager em, GlobalUndoTransaction tx, bool beforeFirstWrite)
        {
            foreach (var entry in tx.InPlaceNetPatches)
            {
                InPlaceNetRecord patch = entry.Value;
                if (!tx.InPlaceNetExpected.TryGetValue(entry.Key, out InPlaceNetExpectedState expected) ||
                    !MatchesRoadState(em, entry.Key, expected.EntityState) ||
                    (patch.MoveNodeEntity != Entity.Null &&
                     !MatchesRoadState(em, patch.MoveNodeEntity, expected.MovedNodeState)))
                    return false;

                Entity node = patch.MoveNodeEntity != Entity.Null ? patch.MoveNodeEntity : patch.IsNode ? entry.Key : Entity.Null;
                if (node == Entity.Null) continue;

                Entity[] current = ReadLiveNeighborEdges(em, node);
                if (current == null || expected.Neighbors == null)
                {
                    if (current != expected.Neighbors || patch.RequireSingleConnectedEdge) return false;
                    continue;
                }
                var allowed = new HashSet<Entity>(expected.Neighbors);
                if (!allowed.IsSupersetOf(current)) return false;
                if (beforeFirstWrite && !allowed.SetEquals(current)) return false;
            }
            return true;
        }

        private static bool IsHardProtected(EntityManager em, Entity entity)
        {
            return em.HasComponent<MapTile>(entity) ||
                   em.HasComponent<District>(entity) ||
                   em.HasComponent<OverlayDistrict>(entity) ||
                   em.HasComponent<Game.Objects.OutsideConnection>(entity) ||
                   em.HasComponent<Game.Net.OutsideConnection>(entity) ||
                   em.HasComponent<Game.Objects.ElectricityOutsideConnection>(entity) ||
                   em.HasComponent<Game.Objects.WaterPipeOutsideConnection>(entity);
        }

        private static void ExecuteDeleteCreatedPhase(
            EntityManager em,
            EntityCommandBuffer ecb,
            GlobalUndoTransaction tx,
            EntityRemapTable remaps,
            List<Entity> awaitingDeletion,
            List<float3> refreshNetPositions,
            out int submitted,
            out int skipped)
        {
            submitted = 0;
            skipped = 0;
            var liveRoots = new List<Entity>(tx.CreatedEntities.Count);
            var parentOwnersToRefresh = new HashSet<Entity>();
            for (int i = 0; i < tx.CreatedEntities.Count; i++)
            {
                CreatedEntityRecord rec = tx.CreatedEntities[i];
                Entity target = remaps.Resolve(em, rec.Entity, rec.Prefab);
                if (target == Entity.Null || !em.Exists(target) || em.HasComponent<Deleted>(target) ||
                    em.HasComponent<Temp>(target) || IsHardProtected(em, target))
                {
                    // A lookalike in the same location may belong to a different operation.
                    skipped++;
                    continue;
                }

                Entity expectedOwner = remaps.Resolve(em, rec.OwnerEntity, Entity.Null);
                bool hasOwner = em.HasComponent<Owner>(target);
                if (hasOwner != rec.HasOwner ||
                    (hasOwner && em.GetComponentData<Owner>(target).m_Owner != expectedOwner) ||
                    (rec.Prefab != Entity.Null && (!em.HasComponent<PrefabRef>(target) ||
                        em.GetComponentData<PrefabRef>(target).m_Prefab != rec.Prefab)))
                {
                    skipped++;
                    continue;
                }

                liveRoots.Add(target);
                if (rec.HasOwner && expectedOwner != Entity.Null &&
                    em.Exists(expectedOwner) && !em.HasComponent<Deleted>(expectedOwner))
                {
                    parentOwnersToRefresh.Add(expectedOwner);
                }
            }

            if (liveRoots.Count == 0)
            {
                return;
            }

            DeletionPlan plan = Cascade.Plan(em, liveRoots);
            Cascade.Submit(em, ecb, plan, out _);
            awaitingDeletion.AddRange(plan.Submitted);

            foreach (Entity owner in parentOwnersToRefresh)
            {
                if (!plan.Submitted.Contains(owner) && !plan.Neighbors.Contains(owner) &&
                    !em.HasComponent<Deleted>(owner) && !em.HasComponent<Updated>(owner))
                {
                    ecb.AddComponent<Updated>(owner);
                }
            }

            if (tx.PreservedSplitRefreshTargets != null && tx.PreservedSplitRefreshTargets.Count > 0)
            {
                var refreshed = new HashSet<Entity>();
                for (int i = 0; i < tx.PreservedSplitRefreshTargets.Count; i++)
                {
                    Entity target = tx.PreservedSplitRefreshTargets[i];
                    if (target == Entity.Null || !refreshed.Add(target) ||
                        !em.Exists(target) || em.HasComponent<Deleted>(target) ||
                        plan.Submitted.Contains(target))
                    {
                        continue;
                    }

                    if (!plan.Neighbors.Contains(target) && !em.HasComponent<Updated>(target))
                    {
                        ecb.AddComponent<Updated>(target);
                    }

                    if (refreshNetPositions != null &&
                        em.HasComponent<Curve>(target) && em.HasComponent<Edge>(target) &&
                        !em.HasComponent<Owner>(target))
                    {
                        Bezier4x3 c = em.GetComponentData<Curve>(target).m_Bezier;
                        float3 mid = 0.125f * c.a + 0.375f * c.b + 0.375f * c.c + 0.125f * c.d;
                        refreshNetPositions.Add(mid);
                    }
                }
            }

            foreach (Entity root in liveRoots)
            {
                if (plan.Submitted.Contains(root)) submitted++;
                else skipped++;
            }
        }

        private static void ExecuteInPlaceNetsPhase(
            EntityManager em,
            EntityCommandBuffer ecb,
            GlobalUndoTransaction tx,
            List<float3> restoredRoadMidpoints,
            out int restored,
            out int skipped)
        {
            restored = 0;
            skipped = 0;
            var toUpdate = new HashSet<Entity>();

            foreach (var kv in tx.InPlaceNetPatches)
            {
                InPlaceNetRecord rec = kv.Value;
                Entity e = rec.Entity;
                if (e == Entity.Null || !em.Exists(e) || em.HasComponent<Deleted>(e) ||
                    rec.Prefab == Entity.Null || !em.Exists(rec.Prefab) || em.HasComponent<Deleted>(rec.Prefab))
                {
                    skipped++;
                    continue;
                }

                // Combine-shrink topology safety check & far-end node relocation
                if (rec.MoveNodeEntity != Entity.Null)
                {
                    Entity moveNode = rec.MoveNodeEntity;
                    if (!em.Exists(moveNode) || em.HasComponent<Deleted>(moveNode) || !em.HasComponent<NetNode>(moveNode))
                    {
                        skipped++;
                        continue;
                    }

                    if (rec.HasEdge)
                    {
                        if (!em.HasComponent<Edge>(e))
                        {
                            skipped++;
                            continue;
                        }
                        Edge combineLiveEdge = em.GetComponentData<Edge>(e);
                        bool sameEndpoints =
                            (combineLiveEdge.m_Start == rec.EdgeStart && combineLiveEdge.m_End == rec.EdgeEnd) ||
                            GlobalUndoPolicy.ShouldRestoreReversedEdgeEndpoints(
                                rec.EdgeStart.Index, rec.EdgeStart.Version,
                                rec.EdgeEnd.Index, rec.EdgeEnd.Version,
                                combineLiveEdge.m_Start.Index, combineLiveEdge.m_Start.Version,
                                combineLiveEdge.m_End.Index, combineLiveEdge.m_End.Version);
                        if (!sameEndpoints)
                        {
                            skipped++;
                            continue;
                        }
                    }

                    if (rec.RequireSingleConnectedEdge)
                    {
                        if (!em.HasBuffer<ConnectedEdge>(moveNode))
                        {
                            skipped++;
                            continue;
                        }

                        DynamicBuffer<ConnectedEdge> conn = em.GetBuffer<ConnectedEdge>(moveNode, isReadOnly: true);
                        bool hasForeignLiveEdge = false;
                        int liveEdgeCount = 0;
                        for (int c = 0; c < conn.Length; c++)
                        {
                            Entity ce = conn[c].m_Edge;
                            if (ce == Entity.Null || !em.Exists(ce) || em.HasComponent<Deleted>(ce) || em.HasComponent<Temp>(ce))
                            {
                                continue;
                            }
                            liveEdgeCount++;
                            if (ce != e)
                            {
                                hasForeignLiveEdge = true;
                                break;
                            }
                        }

                        if (hasForeignLiveEdge || liveEdgeCount != 1)
                        {
                            skipped++;
                            continue;
                        }
                    }

                    ecb.SetComponent(moveNode, new NetNode
                    {
                        m_Position = rec.TargetNodePosition,
                        m_Rotation = rec.TargetNodeRotation,
                    });

                    if (rec.TargetNodePrefab != Entity.Null &&
                        em.Exists(rec.TargetNodePrefab) && !em.HasComponent<Deleted>(rec.TargetNodePrefab) &&
                        em.HasComponent<PrefabRef>(moveNode))
                    {
                        ecb.SetComponent(moveNode, new PrefabRef { m_Prefab = rec.TargetNodePrefab });
                    }

                    if (rec.TargetNodeHasUpgraded)
                    {
                        if (em.HasComponent<Upgraded>(moveNode))
                        {
                            ecb.SetComponent(moveNode, new Upgraded { m_Flags = rec.TargetNodeUpgradedFlags });
                        }
                        else
                        {
                            ecb.AddComponent(moveNode, new Upgraded { m_Flags = rec.TargetNodeUpgradedFlags });
                        }
                    }
                    else if (em.HasComponent<Upgraded>(moveNode))
                    {
                        ecb.RemoveComponent<Upgraded>(moveNode);
                    }

                    if (rec.TargetNodeHasElevation)
                    {
                        if (em.HasComponent<NetElevation>(moveNode))
                        {
                            ecb.SetComponent(moveNode, new NetElevation { m_Elevation = rec.TargetNodeElevation });
                        }
                        else
                        {
                            ecb.AddComponent(moveNode, new NetElevation { m_Elevation = rec.TargetNodeElevation });
                        }
                    }
                    else if (em.HasComponent<NetElevation>(moveNode))
                    {
                        ecb.RemoveComponent<NetElevation>(moveNode);
                    }

                    toUpdate.Add(moveNode);
                }

                if (em.HasComponent<PrefabRef>(e))
                {
                    ecb.SetComponent(e, new PrefabRef { m_Prefab = rec.Prefab });
                }

                if (rec.HasUpgraded)
                {
                    if (em.HasComponent<Upgraded>(e))
                    {
                        ecb.SetComponent(e, new Upgraded { m_Flags = rec.UpgradedFlags });
                    }
                    else
                    {
                        ecb.AddComponent(e, new Upgraded { m_Flags = rec.UpgradedFlags });
                    }
                }
                else if (em.HasComponent<Upgraded>(e))
                {
                    ecb.RemoveComponent<Upgraded>(e);
                }

                if (rec.HasCustomColor)
                {
                    if (em.HasComponent<NetCustomColorVariation>(e))
                    {
                        ecb.SetComponent(e, new NetCustomColorVariation { m_ColorSet = rec.CustomColor });
                    }
                    else
                    {
                        ecb.AddComponent(e, new NetCustomColorVariation { m_ColorSet = rec.CustomColor });
                    }
                }
                else if (em.HasComponent<NetCustomColorVariation>(e))
                {
                    ecb.RemoveComponent<NetCustomColorVariation>(e);
                }

                if (rec.HasElevation)
                {
                    if (em.HasComponent<NetElevation>(e))
                    {
                        ecb.SetComponent(e, new NetElevation { m_Elevation = rec.Elevation });
                    }
                    else
                    {
                        ecb.AddComponent(e, new NetElevation { m_Elevation = rec.Elevation });
                    }
                }
                else if (em.HasComponent<NetElevation>(e))
                {
                    ecb.RemoveComponent<NetElevation>(e);
                }

                if (rec.HasCurve && em.HasComponent<Curve>(e))
                {
                    ecb.SetComponent(e, new Curve { m_Bezier = rec.Curve, m_Length = rec.CurveLength });
                }

                if (rec.HasEdge && em.HasComponent<Edge>(e))
                {
                    Edge liveEdge = em.GetComponentData<Edge>(e);
                    if (rec.EdgeStart != Entity.Null && rec.EdgeEnd != Entity.Null && rec.EdgeStart != rec.EdgeEnd &&
                        em.Exists(rec.EdgeStart) && !em.HasComponent<Deleted>(rec.EdgeStart) &&
                        em.Exists(rec.EdgeEnd) && !em.HasComponent<Deleted>(rec.EdgeEnd) &&
                        GlobalUndoPolicy.ShouldRestoreReversedEdgeEndpoints(
                            rec.EdgeStart.Index, rec.EdgeStart.Version,
                            rec.EdgeEnd.Index, rec.EdgeEnd.Version,
                            liveEdge.m_Start.Index, liveEdge.m_Start.Version,
                            liveEdge.m_End.Index, liveEdge.m_End.Version))
                    {
                        ecb.SetComponent(e, new Edge { m_Start = rec.EdgeStart, m_End = rec.EdgeEnd });
                    }
                    if (liveEdge.m_Start != Entity.Null) toUpdate.Add(liveEdge.m_Start);
                    if (liveEdge.m_End != Entity.Null) toUpdate.Add(liveEdge.m_End);
                    if (rec.EdgeStart != Entity.Null) toUpdate.Add(rec.EdgeStart);
                    if (rec.EdgeEnd != Entity.Null) toUpdate.Add(rec.EdgeEnd);
                }

                if (rec.IsNode && em.HasComponent<NetNode>(e))
                {
                    ecb.SetComponent(e, new NetNode { m_Position = rec.NodePosition, m_Rotation = rec.NodeRotation });
                    if (em.HasBuffer<ConnectedEdge>(e))
                    {
                        DynamicBuffer<ConnectedEdge> connEdges = em.GetBuffer<ConnectedEdge>(e, isReadOnly: true);
                        for (int c = 0; c < connEdges.Length; c++)
                        {
                            Entity adj = connEdges[c].m_Edge;
                            if (adj == Entity.Null || !em.Exists(adj) || em.HasComponent<Deleted>(adj) || em.HasComponent<Temp>(adj))
                            {
                                continue;
                            }
                            toUpdate.Add(adj);
                            if (em.HasComponent<Edge>(adj))
                            {
                                Edge adjEdge = em.GetComponentData<Edge>(adj);
                                if (adjEdge.m_Start != Entity.Null) toUpdate.Add(adjEdge.m_Start);
                                if (adjEdge.m_End != Entity.Null) toUpdate.Add(adjEdge.m_End);
                            }
                        }
                    }
                }

                if (rec.HasSubReplacements)
                {
                    DynamicBuffer<SubReplacement> dstBuf = em.HasBuffer<SubReplacement>(e)
                        ? ecb.SetBuffer<SubReplacement>(e)
                        : ecb.AddBuffer<SubReplacement>(e);
                    if (rec.SubReplacements != null)
                    {
                        for (int s = 0; s < rec.SubReplacements.Length; s++)
                        {
                            dstBuf.Add(rec.SubReplacements[s]);
                        }
                    }
                }
                else if (em.HasBuffer<SubReplacement>(e))
                {
                    ecb.RemoveComponent<SubReplacement>(e);
                }

                toUpdate.Add(e);
                if (restoredRoadMidpoints != null && rec.HasCurve && rec.HasEdge && !em.HasComponent<Owner>(e))
                {
                    float3 mid = 0.125f * rec.Curve.a + 0.375f * rec.Curve.b + 0.375f * rec.Curve.c + 0.125f * rec.Curve.d;
                    restoredRoadMidpoints.Add(mid);
                }
                restored++;
            }

            foreach (Entity u in toUpdate)
            {
                if (u != Entity.Null && em.Exists(u) && !em.HasComponent<Deleted>(u) && !em.HasComponent<Updated>(u))
                {
                    ecb.AddComponent<Updated>(u);
                }
            }
        }
    }

}
