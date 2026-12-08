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
        private static bool IsDeletedOrMissing(EntityManager em, Entity e)
        {
            return e == Entity.Null || !em.Exists(e) || em.HasComponent<Deleted>(e);
        }

        private static bool IsAlivePermanent(EntityManager em, Entity e)
        {
            return e != Entity.Null && em.Exists(e) && !em.HasComponent<Deleted>(e) && !em.HasComponent<Temp>(e);
        }

        private static bool HasSameOwner(EntityManager em, in InPlaceNetRecord oldMeta, Entity newEnt)
        {
            bool newHasOwner = em.HasComponent<Owner>(newEnt);
            Entity newOwner = newHasOwner ? em.GetComponentData<Owner>(newEnt).m_Owner : Entity.Null;
            if (oldMeta.HasOwner != newHasOwner)
            {
                return false;
            }
            return !oldMeta.HasOwner || oldMeta.OwnerEntity == newOwner;
        }

        private static bool IsSemanticNetMutation(EntityManager em, Entity entity, in InPlaceNetRecord before, string toolId)
        {
            if (GlobalUndoPolicy.IsUpgradeToolId(toolId))
            {
                return true;
            }

            if (em.HasComponent<PrefabRef>(entity) && em.GetComponentData<PrefabRef>(entity).m_Prefab != before.Prefab)
            {
                return true;
            }

            bool liveHasUpgraded = em.HasComponent<Upgraded>(entity);
            if (liveHasUpgraded != before.HasUpgraded)
            {
                return true;
            }
            if (liveHasUpgraded)
            {
                CompositionFlags liveFlags = em.GetComponentData<Upgraded>(entity).m_Flags;
                if (liveFlags.m_General != before.UpgradedFlags.m_General ||
                    liveFlags.m_Left != before.UpgradedFlags.m_Left ||
                    liveFlags.m_Right != before.UpgradedFlags.m_Right)
                {
                    return true;
                }
            }

            bool liveHasCustomColor = em.HasComponent<NetCustomColorVariation>(entity);
            if (liveHasCustomColor != before.HasCustomColor ||
                (liveHasCustomColor && em.GetComponentData<NetCustomColorVariation>(entity).m_ColorSet != before.CustomColor))
            {
                return true;
            }

            bool liveHasSubRep = em.HasBuffer<SubReplacement>(entity);
            if (liveHasSubRep != before.HasSubReplacements)
            {
                return true;
            }
            if (liveHasSubRep)
            {
                DynamicBuffer<SubReplacement> liveBuf = em.GetBuffer<SubReplacement>(entity, isReadOnly: true);
                int beforeLen = before.SubReplacements != null ? before.SubReplacements.Length : 0;
                if (liveBuf.Length != beforeLen)
                {
                    return true;
                }
                for (int i = 0; i < beforeLen; i++)
                {
                    if (!liveBuf[i].Equals(before.SubReplacements[i]))
                    {
                        return true;
                    }
                }
            }

            if (before.HasEdge && em.HasComponent<Edge>(entity))
            {
                Edge liveEdge = em.GetComponentData<Edge>(entity);
                if (GlobalUndoPolicy.ShouldRestoreReversedEdgeEndpoints(
                        before.EdgeStart.Index, before.EdgeStart.Version,
                        before.EdgeEnd.Index, before.EdgeEnd.Version,
                        liveEdge.m_Start.Index, liveEdge.m_Start.Version,
                        liveEdge.m_End.Index, liveEdge.m_End.Version))
                {
                    return true;
                }
            }

            return false;
        }

        private static void ReconcileRoadBuildPostApply(
            EntityManager em,
            GlobalUndoTransaction tx,
            List<Entity> createdList,
            out HashSet<Entity> reconciledSkipCreated,
            out HashSet<Entity> reconciledOriginals,
            out Dictionary<Entity, Entity> replacedNodeMap)
        {
            reconciledSkipCreated = new HashSet<Entity>();
            reconciledOriginals = new HashSet<Entity>();
            replacedNodeMap = new Dictionary<Entity, Entity>();

            if (GlobalUndoPolicy.IsBulldozeToolId(tx.SourceToolId))
            {
                return;
            }

            Dictionary<Entity, TempNetLineage> lineageMap = tx.PendingTempLineage;
            Dictionary<Entity, InPlaceNetRecord> origMetaMap = tx.PendingOriginalNetMeta;
            if (origMetaMap == null || origMetaMap.Count == 0)
            {
                return;
            }

            Dictionary<Entity, Entity> nodeMap = replacedNodeMap;
            Entity MapNode(Entity n) => nodeMap.TryGetValue(n, out Entity mapped) ? mapped : n;

            // Step 1: Build replacedNodeMap (N_old -> N_new via TempFlags.Replace on NetNode)
            if (lineageMap != null && lineageMap.Count > 0)
            {
                foreach (var kv in lineageMap)
                {
                    TempNetLineage lin = kv.Value;
                    if (!lin.IsNode || (lin.Flags & TempFlags.Replace) == 0 || lin.Original == Entity.Null)
                    {
                        continue;
                    }
                    if (!IsDeletedOrMissing(em, lin.Original) || !IsAlivePermanent(em, lin.TempEntity) ||
                        !em.HasComponent<NetNode>(lin.TempEntity) || !em.HasComponent<PrefabRef>(lin.TempEntity))
                    {
                        continue;
                    }
                    if (!origMetaMap.TryGetValue(lin.Original, out InPlaceNetRecord oldNodeMeta) || !oldNodeMeta.IsNode)
                    {
                        continue;
                    }

                    replacedNodeMap[lin.Original] = lin.TempEntity;
                    reconciledOriginals.Add(lin.Original);
                    reconciledSkipCreated.Add(lin.TempEntity);

                    InPlaceNetRecord patch = oldNodeMeta;
                    patch.Entity = lin.TempEntity;
                    bool isSemantic = IsSemanticNetMutation(em, lin.TempEntity, in oldNodeMeta, tx.SourceToolId) ||
                                      (lin.Flags & TempFlags.Upgrade) != 0;
                    if (isSemantic)
                    {
                        tx.HasSemanticUpgradeOrReplace = true;
                        patch.IsIncidentalBuildAdjustment = false;
                    }
                    else
                    {
                        tx.HasRoadBuildReconciliation = true;
                        patch.IsIncidentalBuildAdjustment = true;
                    }

                    if (HasNetMutatedInPlace(em, lin.TempEntity, in patch) && !tx.InPlaceNetPatches.ContainsKey(lin.TempEntity))
                    {
                        RecordInPlacePatch(em, tx, patch);
                    }
                }

                // Step 2: Case B — Edge TempFlags.Replace reconciliation (same Prefab & Owner, matching endpoints)
                foreach (var kv in lineageMap)
                {
                    TempNetLineage lin = kv.Value;
                    if (!lin.IsEdge || (lin.Flags & TempFlags.Replace) == 0 || (lin.Flags & TempFlags.Combine) != 0 ||
                        lin.Original == Entity.Null || reconciledOriginals.Contains(lin.Original))
                    {
                        continue;
                    }
                    if (!IsDeletedOrMissing(em, lin.Original) || !IsAlivePermanent(em, lin.TempEntity) ||
                        !em.HasComponent<Edge>(lin.TempEntity) || !em.HasComponent<PrefabRef>(lin.TempEntity))
                    {
                        continue;
                    }
                    if (!origMetaMap.TryGetValue(lin.Original, out InPlaceNetRecord oldEdgeMeta) || !oldEdgeMeta.HasEdge)
                    {
                        continue;
                    }
                    if (em.GetComponentData<PrefabRef>(lin.TempEntity).m_Prefab != oldEdgeMeta.Prefab ||
                        !HasSameOwner(em, in oldEdgeMeta, lin.TempEntity))
                    {
                        continue;
                    }

                    Entity expectedStart = MapNode(oldEdgeMeta.EdgeStart);
                    Entity expectedEnd = MapNode(oldEdgeMeta.EdgeEnd);
                    Edge newEdge = em.GetComponentData<Edge>(lin.TempEntity);
                    bool forwardMatch = newEdge.m_Start == expectedStart && newEdge.m_End == expectedEnd;
                    bool reverseMatch = newEdge.m_Start == expectedEnd && newEdge.m_End == expectedStart;
                    if (!forwardMatch && !reverseMatch)
                    {
                        continue;
                    }

                    reconciledSkipCreated.Add(lin.TempEntity);
                    reconciledOriginals.Add(lin.Original);

                    InPlaceNetRecord patch = oldEdgeMeta;
                    patch.Entity = lin.TempEntity;
                    patch.EdgeStart = expectedStart;
                    patch.EdgeEnd = expectedEnd;

                    bool isSemantic = reverseMatch ||
                                      (lin.Flags & TempFlags.Upgrade) != 0 ||
                                      IsSemanticNetMutation(em, lin.TempEntity, in patch, tx.SourceToolId);
                    if (isSemantic)
                    {
                        tx.HasSemanticUpgradeOrReplace = true;
                        patch.IsIncidentalBuildAdjustment = false;
                    }
                    else
                    {
                        tx.HasRoadBuildReconciliation = true;
                        patch.IsIncidentalBuildAdjustment = true;
                    }

                    if (HasNetMutatedInPlace(em, lin.TempEntity, in patch) && !tx.InPlaceNetPatches.ContainsKey(lin.TempEntity))
                    {
                        RecordInPlacePatch(em, tx, patch);
                    }
                }

                // Step 3: Case A — Edge TempFlags.Combine reconciliation (straight extension merge)
                foreach (var kv in lineageMap)
                {
                    TempNetLineage lin = kv.Value;
                    if (!lin.IsEdge || (lin.Flags & TempFlags.Combine) == 0 ||
                        lin.Original == Entity.Null || reconciledOriginals.Contains(lin.Original))
                    {
                        continue;
                    }
                    if (!IsDeletedOrMissing(em, lin.Original) || !IsAlivePermanent(em, lin.TempEntity) ||
                        !em.HasComponent<Edge>(lin.TempEntity) || !em.HasComponent<PrefabRef>(lin.TempEntity))
                    {
                        continue;
                    }
                    if (!origMetaMap.TryGetValue(lin.Original, out InPlaceNetRecord oldEdgeMeta) || !oldEdgeMeta.HasEdge)
                    {
                        continue;
                    }
                    if (em.GetComponentData<PrefabRef>(lin.TempEntity).m_Prefab != oldEdgeMeta.Prefab ||
                        !HasSameOwner(em, in oldEdgeMeta, lin.TempEntity))
                    {
                        continue;
                    }

                    Entity mappedOldStart = MapNode(oldEdgeMeta.EdgeStart);
                    Entity mappedOldEnd = MapNode(oldEdgeMeta.EdgeEnd);
                    Edge newEdge = em.GetComponentData<Edge>(lin.TempEntity);

                    Entity keepNode = Entity.Null;
                    Entity oldEndNode = Entity.Null;
                    Entity newFarNode = Entity.Null;
                    Entity restoredStart = Entity.Null;
                    Entity restoredEnd = Entity.Null;

                    bool startSurvived = IsAlivePermanent(em, mappedOldStart) &&
                                         (newEdge.m_Start == mappedOldStart || newEdge.m_End == mappedOldStart);
                    bool endSurvived = IsAlivePermanent(em, mappedOldEnd) &&
                                       (newEdge.m_Start == mappedOldEnd || newEdge.m_End == mappedOldEnd);

                    if (startSurvived && !endSurvived && IsDeletedOrMissing(em, oldEdgeMeta.EdgeEnd))
                    {
                        keepNode = mappedOldStart;
                        oldEndNode = oldEdgeMeta.EdgeEnd;
                        newFarNode = newEdge.m_Start == mappedOldStart ? newEdge.m_End : newEdge.m_Start;
                        restoredStart = keepNode;
                        restoredEnd = newFarNode;
                    }
                    else if (endSurvived && !startSurvived && IsDeletedOrMissing(em, oldEdgeMeta.EdgeStart))
                    {
                        keepNode = mappedOldEnd;
                        oldEndNode = oldEdgeMeta.EdgeStart;
                        newFarNode = newEdge.m_End == mappedOldEnd ? newEdge.m_Start : newEdge.m_End;
                        restoredStart = newFarNode;
                        restoredEnd = keepNode;
                    }
                    else
                    {
                        continue;
                    }

                    // Safety guard: newFarNode MUST be newly created in this stroke (not a pre-existing intersection)
                    if (newFarNode == Entity.Null || newFarNode == keepNode ||
                        tx.PendingNewTempNodes == null || !tx.PendingNewTempNodes.Contains(newFarNode) ||
                        !IsAlivePermanent(em, newFarNode) || !em.HasComponent<NetNode>(newFarNode))
                    {
                        continue;
                    }

                    if (!origMetaMap.TryGetValue(oldEndNode, out InPlaceNetRecord oldEndNodeMeta) || !oldEndNodeMeta.IsNode)
                    {
                        continue;
                    }

                    reconciledSkipCreated.Add(lin.TempEntity);
                    reconciledOriginals.Add(lin.Original);
                    reconciledOriginals.Add(oldEndNode);

                    InPlaceNetRecord patch = oldEdgeMeta;
                    patch.Entity = lin.TempEntity;
                    patch.EdgeStart = restoredStart;
                    patch.EdgeEnd = restoredEnd;
                    patch.MoveNodeEntity = newFarNode;
                    patch.TargetNodePosition = oldEndNodeMeta.NodePosition;
                    patch.TargetNodeRotation = oldEndNodeMeta.NodeRotation;
                    patch.TargetNodeHasElevation = oldEndNodeMeta.HasElevation;
                    patch.TargetNodeElevation = oldEndNodeMeta.Elevation;
                    patch.TargetNodeHasUpgraded = oldEndNodeMeta.HasUpgraded;
                    patch.TargetNodeUpgradedFlags = oldEndNodeMeta.UpgradedFlags;
                    patch.TargetNodePrefab = oldEndNodeMeta.Prefab;
                    patch.RequireSingleConnectedEdge = true;
                    bool isSemantic = (lin.Flags & TempFlags.Upgrade) != 0 ||
                                      IsSemanticNetMutation(em, lin.TempEntity, in patch, tx.SourceToolId);
                    if (isSemantic)
                    {
                        tx.HasSemanticUpgradeOrReplace = true;
                        patch.IsIncidentalBuildAdjustment = false;
                    }
                    else
                    {
                        tx.HasRoadBuildReconciliation = true;
                        patch.IsIncidentalBuildAdjustment = true;
                    }

                    if (!tx.InPlaceNetPatches.ContainsKey(lin.TempEntity))
                    {
                        RecordInPlacePatch(em, tx, patch);
                    }
                }
            }

            // Step 4: Case C — SplitEdge collinear chain reconciliation (keep split halves, delete only new branch)
            if (createdList == null || createdList.Count < 2)
            {
                return;
            }

            var candidateEdges = new List<Entity>();
            var entityToId = new Dictionary<Entity, int> { [Entity.Null] = 0 };
            var idToEntity = new List<Entity> { Entity.Null };

            int GetOrAssignId(Entity e)
            {
                if (!entityToId.TryGetValue(e, out int id))
                {
                    id = idToEntity.Count;
                    entityToId[e] = id;
                    idToEntity.Add(e);
                }
                return id;
            }

            var allCandidates = new List<SplitChainCandidate>();
            for (int i = 0; i < createdList.Count; i++)
            {
                Entity e = createdList[i];
                if (reconciledSkipCreated.Contains(e) || !IsAlivePermanent(em, e) ||
                    !em.HasComponent<Edge>(e) || !em.HasComponent<Curve>(e) || !em.HasComponent<PrefabRef>(e))
                {
                    continue;
                }

                Edge edge = em.GetComponentData<Edge>(e);
                Curve curve = em.GetComponentData<Curve>(e);
                Bezier4x3 b = curve.m_Bezier;
                float3 mid = 0.125f * b.a + 0.375f * b.b + 0.375f * b.c + 0.125f * b.d;
                float3 startPos = em.HasComponent<NetNode>(edge.m_Start) ? em.GetComponentData<NetNode>(edge.m_Start).m_Position : b.a;
                float3 endPos = em.HasComponent<NetNode>(edge.m_End) ? em.GetComponentData<NetNode>(edge.m_End).m_Position : b.d;
                Entity prefab = em.GetComponentData<PrefabRef>(e).m_Prefab;
                Entity owner = em.HasComponent<Owner>(e) ? em.GetComponentData<Owner>(e).m_Owner : Entity.Null;

                candidateEdges.Add(e);
                allCandidates.Add(new SplitChainCandidate
                {
                    EdgeId = GetOrAssignId(e),
                    StartNodeId = GetOrAssignId(edge.m_Start),
                    EndNodeId = GetOrAssignId(edge.m_End),
                    PrefabId = GetOrAssignId(prefab),
                    OwnerId = GetOrAssignId(owner),
                    StartPos = ToNetPoint3(startPos),
                    MidPos = ToNetPoint3(mid),
                    EndPos = ToNetPoint3(endPos),
                    Length = curve.m_Length,
                });
            }

            if (allCandidates.Count < 2)
            {
                return;
            }

            // Gather all unreconciled deleted edge originals from deferred delete & modified fallbacks
            var deletedOldEdges = new List<Entity>();
            var deletedOldSeen = new HashSet<Entity>();
            if (tx.PendingDeletedNetFallbacks != null)
            {
                foreach (Entity orig in tx.PendingDeletedNetFallbacks.Keys)
                {
                    if (!reconciledOriginals.Contains(orig) && deletedOldSeen.Add(orig))
                    {
                        deletedOldEdges.Add(orig);
                    }
                }
            }
            if (tx.PendingModifiedDeleteFallbacks != null)
            {
                foreach (Entity orig in tx.PendingModifiedDeleteFallbacks.Keys)
                {
                    if (!reconciledOriginals.Contains(orig) && deletedOldSeen.Add(orig))
                    {
                        deletedOldEdges.Add(orig);
                    }
                }
            }

            var usedCandidateIndices = new HashSet<int>();
            var matchedIndices = new List<int>(4);
            var matchedMidNodeIds = new List<int>(4);
            var refreshTargetSet = new HashSet<Entity>(tx.PreservedSplitRefreshTargets);

            for (int i = 0; i < deletedOldEdges.Count; i++)
            {
                Entity oldEdgeEnt = deletedOldEdges[i];
                if (!IsDeletedOrMissing(em, oldEdgeEnt))
                {
                    continue;
                }
                if (!origMetaMap.TryGetValue(oldEdgeEnt, out InPlaceNetRecord oldMeta) ||
                    !oldMeta.HasEdge || !oldMeta.HasCurve)
                {
                    continue;
                }

                Entity mappedStart = MapNode(oldMeta.EdgeStart);
                Entity mappedEnd = MapNode(oldMeta.EdgeEnd);
                if (!entityToId.TryGetValue(mappedStart, out int startId) ||
                    !entityToId.TryGetValue(mappedEnd, out int endId))
                {
                    continue;
                }
                if (!entityToId.TryGetValue(oldMeta.Prefab, out int prefabId))
                {
                    continue;
                }
                Entity oldOwner = oldMeta.HasOwner ? oldMeta.OwnerEntity : Entity.Null;
                if (!entityToId.TryGetValue(oldOwner, out int ownerId))
                {
                    continue;
                }

                // Filter out candidates already claimed by an earlier split match
                var available = new List<SplitChainCandidate>(allCandidates.Count);
                var availToAll = new List<int>(allCandidates.Count);
                for (int c = 0; c < allCandidates.Count; c++)
                {
                    if (!usedCandidateIndices.Contains(c))
                    {
                        available.Add(allCandidates[c]);
                        availToAll.Add(c);
                    }
                }

                NetBezier3 oldBezier = ToNetBezier3(oldMeta.Curve);
                if (!GlobalUndoPolicy.TryFindCollinearSplitChain(
                        in oldBezier,
                        oldMeta.CurveLength,
                        startId,
                        endId,
                        prefabId,
                        ownerId,
                        available,
                        matchedIndices,
                        matchedMidNodeIds))
                {
                    continue;
                }

                reconciledOriginals.Add(oldEdgeEnt);
                tx.HasRoadBuildReconciliation = true;

                for (int m = 0; m < matchedIndices.Count; m++)
                {
                    int allIdx = availToAll[matchedIndices[m]];
                    usedCandidateIndices.Add(allIdx);
                    Entity partEdge = candidateEdges[allIdx];
                    reconciledSkipCreated.Add(partEdge);
                    if (refreshTargetSet.Add(partEdge))
                    {
                        tx.PreservedSplitRefreshTargets.Add(partEdge);
                    }
                }

                for (int m = 0; m < matchedMidNodeIds.Count; m++)
                {
                    int nodeId = matchedMidNodeIds[m];
                    if (nodeId > 0 && nodeId < idToEntity.Count)
                    {
                        Entity midNode = idToEntity[nodeId];
                        if (midNode != Entity.Null && refreshTargetSet.Add(midNode))
                        {
                            tx.PreservedSplitRefreshTargets.Add(midNode);
                        }
                    }
                }
            }
        }

        private static NetPoint3 ToNetPoint3(float3 p) => new NetPoint3(p.x, p.y, p.z);

        private static NetBezier3 ToNetBezier3(Bezier4x3 b) => new NetBezier3(
            ToNetPoint3(b.a),
            ToNetPoint3(b.b),
            ToNetPoint3(b.c),
            ToNetPoint3(b.d));

        private static void ResolvePendingModifiedOriginals(
            EntityManager em,
            GlobalUndoTransaction tx,
            GlobalUndoTrackOptions opts,
            HashSet<Entity> reconciledOriginals,
            Dictionary<Entity, Entity> replacedNodeMap)
        {
            if (tx.PendingDeletedNetFallbacks != null && tx.PendingDeletedNetFallbacks.Count > 0)
            {
                foreach (var kv in tx.PendingDeletedNetFallbacks)
                {
                    Entity orig = kv.Key;
                    if (reconciledOriginals != null && reconciledOriginals.Contains(orig))
                    {
                        continue;
                    }
                    bool wasDeleted = IsDeletedOrMissing(em, orig);
                    if (wasDeleted && tx.CapturedDeletedOriginals.Add(orig))
                    {
                        MergeSnapshotInto(tx, kv.Value);
                    }
                }
                tx.PendingDeletedNetFallbacks.Clear();
            }

            if (tx.PendingModifiedDeleteFallbacks != null && tx.PendingModifiedDeleteFallbacks.Count > 0)
            {
                foreach (var kv in tx.PendingModifiedDeleteFallbacks)
                {
                    Entity orig = kv.Key;
                    if (reconciledOriginals != null && reconciledOriginals.Contains(orig))
                    {
                        continue;
                    }
                    bool wasDeleted = IsDeletedOrMissing(em, orig);
                    if (wasDeleted && tx.CapturedDeletedOriginals.Add(orig))
                    {
                        MergeSnapshotInto(tx, kv.Value);
                    }
                }
                tx.PendingModifiedDeleteFallbacks.Clear();
            }

            if (tx.PendingModifiedInPlace != null && tx.PendingModifiedInPlace.Count > 0)
            {
                foreach (var kv in tx.PendingModifiedInPlace)
                {
                    Entity orig = kv.Key;
                    InPlaceNetRecord before = kv.Value;
                    if ((reconciledOriginals != null && reconciledOriginals.Contains(orig)) ||
                        tx.CapturedDeletedOriginals.Contains(orig) ||
                        tx.InPlaceNetPatches.ContainsKey(orig))
                    {
                        continue;
                    }
                    if (!em.Exists(orig) || em.HasComponent<Deleted>(orig) || !em.HasComponent<PrefabRef>(orig))
                    {
                        continue;
                    }

                    if (before.HasEdge && replacedNodeMap != null && replacedNodeMap.Count > 0)
                    {
                        if (replacedNodeMap.TryGetValue(before.EdgeStart, out Entity mappedStart))
                        {
                            before.EdgeStart = mappedStart;
                        }
                        if (replacedNodeMap.TryGetValue(before.EdgeEnd, out Entity mappedEnd))
                        {
                            before.EdgeEnd = mappedEnd;
                        }
                    }

                    if (HasNetMutatedInPlace(em, orig, in before))
                    {
                        bool isSemantic = IsSemanticNetMutation(em, orig, in before, tx.SourceToolId);
                        if (isSemantic)
                        {
                            tx.HasSemanticUpgradeOrReplace = true;
                            before.IsIncidentalBuildAdjustment = false;
                        }
                        else
                        {
                            before.IsIncidentalBuildAdjustment = true;
                        }
                        RecordInPlacePatch(em, tx, before);
                    }
                }
                tx.PendingModifiedInPlace.Clear();
            }
        }

        private static bool HasNetMutatedInPlace(EntityManager em, Entity entity, in InPlaceNetRecord before)
        {
            Entity livePrefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (livePrefab != before.Prefab)
            {
                return true;
            }

            bool liveHasUpgraded = em.HasComponent<Upgraded>(entity);
            if (liveHasUpgraded != before.HasUpgraded)
            {
                return true;
            }
            if (liveHasUpgraded)
            {
                CompositionFlags liveFlags = em.GetComponentData<Upgraded>(entity).m_Flags;
                if (liveFlags.m_General != before.UpgradedFlags.m_General ||
                    liveFlags.m_Left != before.UpgradedFlags.m_Left ||
                    liveFlags.m_Right != before.UpgradedFlags.m_Right)
                {
                    return true;
                }
            }

            bool liveHasCustomColor = em.HasComponent<NetCustomColorVariation>(entity);
            if (liveHasCustomColor != before.HasCustomColor ||
                (liveHasCustomColor && em.GetComponentData<NetCustomColorVariation>(entity).m_ColorSet != before.CustomColor))
            {
                return true;
            }

            bool liveHasElev = em.HasComponent<NetElevation>(entity);
            if (liveHasElev != before.HasElevation)
            {
                return true;
            }
            if (liveHasElev)
            {
                float2 liveElev = em.GetComponentData<NetElevation>(entity).m_Elevation;
                if (math.distancesq(liveElev, before.Elevation) > 1e-4f)
                {
                    return true;
                }
            }

            if (before.HasEdge && em.HasComponent<Edge>(entity))
            {
                Edge liveEdge = em.GetComponentData<Edge>(entity);
                if (liveEdge.m_Start != before.EdgeStart || liveEdge.m_End != before.EdgeEnd)
                {
                    return true;
                }
            }

            if (before.HasCurve && em.HasComponent<Curve>(entity))
            {
                Curve live = em.GetComponentData<Curve>(entity);
                Bezier4x3 liveCurve = live.m_Bezier;
                if (math.abs(live.m_Length - before.CurveLength) > 0.01f ||
                    math.distancesq(liveCurve.a, before.Curve.a) > 1e-4f ||
                    math.distancesq(liveCurve.b, before.Curve.b) > 1e-4f ||
                    math.distancesq(liveCurve.c, before.Curve.c) > 1e-4f ||
                    math.distancesq(liveCurve.d, before.Curve.d) > 1e-4f)
                {
                    return true;
                }
            }

            if (before.IsNode && em.HasComponent<NetNode>(entity))
            {
                NetNode liveNode = em.GetComponentData<NetNode>(entity);
                if (math.distancesq(liveNode.m_Position, before.NodePosition) > 1e-4f ||
                    math.abs(math.dot(liveNode.m_Rotation.value, before.NodeRotation.value)) < 0.9999f)
                {
                    return true;
                }
            }

            bool liveHasSubRep = em.HasBuffer<SubReplacement>(entity);
            if (liveHasSubRep != before.HasSubReplacements)
            {
                return true;
            }
            if (liveHasSubRep)
            {
                DynamicBuffer<SubReplacement> liveBuf = em.GetBuffer<SubReplacement>(entity, isReadOnly: true);
                int beforeLen = before.SubReplacements != null ? before.SubReplacements.Length : 0;
                if (liveBuf.Length != beforeLen)
                {
                    return true;
                }
                for (int i = 0; i < beforeLen; i++)
                {
                    if (!liveBuf[i].Equals(before.SubReplacements[i]))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void MergeSnapshotInto(GlobalUndoTransaction tx, SnapshotReplay.DetachedSnapshot src)
        {
            tx.DeletedSnapshot = SnapshotReplay.MergeDetachedSnapshots(tx.DeletedSnapshot, src);
        }

        private static void CaptureCreatedEntitiesPostApply(
            EntityManager em,
            List<Entity> created,
            GlobalUndoTransaction tx,
            HashSet<Entity> reconciledSkipCreated)
        {
            if (created == null || created.Count == 0)
            {
                return;
            }

            var batchSet = new HashSet<Entity>(created.Count);
            for (int i = 0; i < created.Count; i++)
            {
                batchSet.Add(created[i]);
            }

            for (int i = 0; i < created.Count; i++)
            {
                Entity e = created[i];
                if (e == Entity.Null || !em.Exists(e) || em.HasComponent<Deleted>(e) || em.HasComponent<Temp>(e))
                {
                    continue;
                }

                if (reconciledSkipCreated != null && reconciledSkipCreated.Contains(e))
                {
                    continue;
                }

                if (tx.CreatedEntitySet.Contains(e))
                {
                    continue;
                }

                // Exclude volatile/simulation entities, lanes, standalone net nodes (Cascade handles nodes),
                // and protected map tiles/districts.
                if (em.HasComponent<Vehicle>(e) || em.HasComponent<Creature>(e) || em.HasComponent<Moving>(e) ||
                    em.HasComponent<Lane>(e) || em.HasComponent<MapTile>(e) || em.HasComponent<District>(e) ||
                    em.HasComponent<OverlayDistrict>(e) ||
                    em.HasComponent<Block>(e) || em.HasComponent<Game.Tools.Brush>(e))
                {
                    continue;
                }

                if (em.HasComponent<NetNode>(e) && !em.HasComponent<Edge>(e))
                {
                    continue;
                }

                // Must be a recognized static buildable entity
                bool isStaticBuildable =
                    em.HasComponent<Edge>(e) ||
                    em.HasComponent<Building>(e) ||
                    em.HasComponent<Area>(e) ||
                    em.HasComponent<GameObject>(e) ||
                    em.HasComponent<Game.Buildings.ServiceUpgrade>(e);
                if (!isStaticBuildable)
                {
                    continue;
                }

                // Skip sub-elements whose owner was ALSO created in the same stroke (Cascade deletes them with root).
                // Keep newly added building upgrades whose Owner is an existing pre-built building!
                bool hasOwner = em.HasComponent<Owner>(e);
                Entity ownerEntity = Entity.Null;
                if (hasOwner)
                {
                    ownerEntity = em.GetComponentData<Owner>(e).m_Owner;
                    if (ownerEntity != Entity.Null &&
                        (batchSet.Contains(ownerEntity) || tx.CreatedEntitySet.Contains(ownerEntity)))
                    {
                        continue;
                    }
                    // Non-upgrade owned child (e.g. auto-spawned sub-net/sub-area/sub-object of an existing building)
                    // is only tracked if it's an InstalledUpgrade or ServiceUpgrade.
                    if (!em.HasComponent<Game.Buildings.ServiceUpgrade>(e))
                    {
                        continue;
                    }
                }

                if (tx.CreatedEntities.Count >= SnapshotReplay.MaxEntitiesPerSnapshot)
                {
                    break;
                }

                Entity prefab = em.HasComponent<PrefabRef>(e) ? em.GetComponentData<PrefabRef>(e).m_Prefab : Entity.Null;
                tx.CreatedEntitySet.Add(e);
                tx.CreatedEntities.Add(new CreatedEntityRecord
                {
                    Entity = e,
                    Prefab = prefab,
                    HasOwner = hasOwner,
                    OwnerEntity = ownerEntity,
                });
            }
        }
    }

}
