using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Collections;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace UndoLastAction
{
    internal sealed class ConnectionRefreshCoordinator
    {
        private readonly World World;
        private EntityManager EntityManager => World.EntityManager;

        internal ConnectionRefreshCoordinator(World world)
        {
            World = world;
        }

        internal bool HasPending => m_UndoRefreshDelayFrames > 0 || m_UndoDiagDelayFrames > 0;

        internal void Advance(ToolOutputBarrier barrier)
        {
            if (m_UndoDiagDelayFrames > 0 && --m_UndoDiagDelayFrames == 0)
            {
                if (RefreshRestoredBuildingAccess(barrier))
                    m_UndoDiagDelayFrames = UndoAccessRefreshDelayFrames;
                else
                    LogUndoRefreshDiagnostics();
            }

            if (m_UndoRefreshDelayFrames > 0 && --m_UndoRefreshDelayFrames == 0)
                FlushUndoConnectionRefresh(barrier);
        }

        private int m_UndoRefreshDelayFrames;
        private readonly List<UndoBuildingRefreshTarget> m_UndoRefreshBuildingTargets = new List<UndoBuildingRefreshTarget>();
        private readonly List<UndoNetRefreshTarget> m_UndoRefreshNets = new List<UndoNetRefreshTarget>();
        private readonly List<float3> m_UndoRefreshNetPositions = new List<float3>();
        private const float UndoRoadGridCellSize = 64f;
        private const int UndoAccessRefreshDelayFrames = 4;
        private readonly Dictionary<Entity, bool> m_UndoAccessRefreshBuildings = new Dictionary<Entity, bool>();
        private readonly HashSet<Entity> m_UndoInternalSubNetRetryBuildings = new HashSet<Entity>();
        private int m_UndoDiagDelayFrames;
        private int m_UndoAccessPassesRemaining;
        private int m_UndoObservationPassesRemaining;
        private const int MaxUndoAccessRefreshPasses = 4;
        private int m_UndoDiagRestoredCount;
        private int m_UndoDiagNeighborCount;
        private int m_UndoDiagStreetsRefreshed;
        private int m_UndoDiagLocalConnectNodes;
        private readonly HashSet<Entity> m_UndoDiagBuildings = new HashSet<Entity>();
        private readonly HashSet<string> m_UndoDiagOperations = new HashSet<string>();

        internal void Schedule(SnapshotReplay snapshots, GlobalUndoManager history)
        {
            bool hasDelRefresh = snapshots.TryConsumeConnectionRefresh(m_UndoRefreshBuildingTargets, m_UndoRefreshNets);
            bool hasInPlaceRefresh = history.TryConsumeInPlaceNetRefresh(m_UndoRefreshNetPositions);
            if (hasDelRefresh || hasInPlaceRefresh)
            {
                m_UndoObservationPassesRemaining = MaxUndoAccessRefreshPasses;
                if (m_UndoRefreshDelayFrames == 0)
                    m_UndoRefreshDelayFrames = UndoAccessRefreshDelayFrames;
            }
        }

        private struct EntityBoundsEntry
        {
            public Entity Entity;
            public Bounds3 Bounds;
        }

        private struct AabbBoundsCollectIterator : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            public float MinX, MaxX, MinZ, MaxZ;
            public List<EntityBoundsEntry> Results;

            public bool Intersect(QuadTreeBoundsXZ bounds)
            {
                return bounds.m_Bounds.max.x >= MinX && bounds.m_Bounds.min.x <= MaxX &&
                       bounds.m_Bounds.max.z >= MinZ && bounds.m_Bounds.min.z <= MaxZ;
            }

            public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
            {
                if (Intersect(bounds))
                {
                    Results.Add(new EntityBoundsEntry { Entity = item, Bounds = bounds.m_Bounds });
                }
            }
        }

        private struct RestoredRoadCurve
        {
            public Bezier4x3 Curve;
            public Bounds3 Bounds;
        }

        private struct AabbEntityCollectIterator : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            public float MinX, MaxX, MinZ, MaxZ;
            public List<Entity> Results;

            public bool Intersect(QuadTreeBoundsXZ bounds)
            {
                return bounds.m_Bounds.max.x >= MinX && bounds.m_Bounds.min.x <= MaxX &&
                       bounds.m_Bounds.max.z >= MinZ && bounds.m_Bounds.min.z <= MaxZ;
            }

            public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
            {
                if (Intersect(bounds))
                {
                    Results.Add(item);
                }
            }
        }

        private static long RefreshCellKey(float x, float z, float cellSize)
        {
            int cx = (int)math.floor(x / cellSize);
            int cz = (int)math.floor(z / cellSize);
            return ((long)cx << 32) ^ (uint)cz;
        }

        private static long RefreshCellKeyInt(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;

        private bool IsLiveRefreshEntity(Entity entity) =>
            entity != Entity.Null && EntityManager.Exists(entity) &&
            !EntityManager.HasComponent<Deleted>(entity) &&
            !EntityManager.HasComponent<Temp>(entity);

        private void MarkEntityUpdated(EntityCommandBuffer ecb, HashSet<Entity> marked, Entity entity)
        {
            if (IsLiveRefreshEntity(entity) && marked.Add(entity))
            {
                ecb.AddComponent<Updated>(entity);
            }
        }

        private bool IsOwnedInternalNet(Entity entity)
        {
            if (entity == Entity.Null || !EntityManager.HasComponent<Owner>(entity))
            {
                return false;
            }

            if (EntityManager.HasComponent<PrefabRef>(entity))
            {
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                if (prefab != Entity.Null && EntityManager.Exists(prefab) && EntityManager.HasComponent<NetGeometryData>(prefab))
                {
                    if ((EntityManager.GetComponentData<NetGeometryData>(prefab).m_Flags & GeometryFlags.SubOwner) != 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private void CollectAndMarkBuildingSubNode(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity node,
            List<Entity> buildingLocalConnectNodes,
            HashSet<Entity> buildingLocalConnectSet)
        {
            if (node == Entity.Null || !EntityManager.Exists(node) ||
                EntityManager.HasComponent<Deleted>(node) ||
                EntityManager.HasComponent<Temp>(node) ||
                !EntityManager.HasComponent<Game.Net.Node>(node))
            {
                return;
            }

            bool hasLocalConnect = EntityManager.HasComponent<Game.Net.LocalConnect>(node);
            if (hasLocalConnect && buildingLocalConnectNodes != null && buildingLocalConnectSet != null &&
                buildingLocalConnectSet.Add(node))
            {
                buildingLocalConnectNodes.Add(node);
            }

            if (hasLocalConnect || !IsOwnedInternalNet(node))
            {
                MarkEntityUpdated(ecb, marked, node);
            }
        }

        private void MarkBuildingGraphUpdated(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity root,
            bool includeUpgrades,
            int depth = 0,
            List<Entity> buildingLocalConnectNodes = null,
            HashSet<Entity> buildingLocalConnectSet = null,
            List<Entity> directStreetEdges = null,
            HashSet<Entity> directStreetEdgeSet = null)
        {
            MarkEntityUpdated(ecb, marked, root);

            if (directStreetEdges != null && directStreetEdgeSet != null &&
                EntityManager.HasComponent<Game.Buildings.Building>(root))
            {
                Entity roadEdge = EntityManager.GetComponentData<Game.Buildings.Building>(root).m_RoadEdge;
                if (roadEdge != Entity.Null && EntityManager.Exists(roadEdge) &&
                    !EntityManager.HasComponent<Deleted>(roadEdge) &&
                    !EntityManager.HasComponent<Temp>(roadEdge) &&
                    EntityManager.HasComponent<Edge>(roadEdge) &&
                    !IsOwnedInternalNet(roadEdge) &&
                    directStreetEdgeSet.Add(roadEdge))
                {
                    directStreetEdges.Add(roadEdge);
                }
            }

            MarkBuildingSpawnLocationsUpdated(ecb, marked, root);

            if (EntityManager.HasBuffer<Game.Net.SubNet>(root))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity subNet = subNets[i].m_SubNet;
                    if (subNet == Entity.Null || !EntityManager.Exists(subNet) ||
                        EntityManager.HasComponent<Deleted>(subNet) ||
                        EntityManager.HasComponent<Temp>(subNet))
                    {
                        continue;
                    }

                    if (EntityManager.HasComponent<Edge>(subNet))
                    {
                        // Never mark owned internal SubNet edges Updated: GenerateEdgesSystem would run
                        // UpdateNodeConnections on internal footpaths/driveways and cross-wire/deform them.
                        if (!IsOwnedInternalNet(subNet))
                        {
                            MarkEntityUpdated(ecb, marked, subNet);
                        }
                        Edge subEdge = EntityManager.GetComponentData<Edge>(subNet);
                        CollectAndMarkBuildingSubNode(ecb, marked, subEdge.m_Start, buildingLocalConnectNodes, buildingLocalConnectSet);
                        CollectAndMarkBuildingSubNode(ecb, marked, subEdge.m_End, buildingLocalConnectNodes, buildingLocalConnectSet);
                    }
                    else if (EntityManager.HasComponent<Game.Net.Node>(subNet))
                    {
                        CollectAndMarkBuildingSubNode(ecb, marked, subNet, buildingLocalConnectNodes, buildingLocalConnectSet);
                    }
                }
            }

            if (EntityManager.HasBuffer<Game.Areas.SubArea>(root))
            {
                var subAreas = EntityManager.GetBuffer<Game.Areas.SubArea>(root, true);
                for (int i = 0; i < subAreas.Length; i++)
                {
                    MarkEntityUpdated(ecb, marked, subAreas[i].m_Area);
                }
            }

            if (depth < 3 && EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subObjs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    Entity subObj = subObjs[i].m_SubObject;
                    if (subObj == Entity.Null || subObj == root || !EntityManager.Exists(subObj) ||
                        EntityManager.HasComponent<Deleted>(subObj) ||
                        EntityManager.HasComponent<Temp>(subObj) ||
                        marked.Contains(subObj))
                    {
                        continue;
                    }
                    MarkBuildingGraphUpdated(ecb, marked, subObj, includeUpgrades: false, depth: depth + 1, buildingLocalConnectNodes, buildingLocalConnectSet, directStreetEdges, directStreetEdgeSet);
                }
            }

            if (includeUpgrades && EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (upg != Entity.Null && EntityManager.Exists(upg) && !EntityManager.HasComponent<Deleted>(upg))
                    {
                        MarkBuildingGraphUpdated(ecb, marked, upg, includeUpgrades: false, depth: depth + 1, buildingLocalConnectNodes, buildingLocalConnectSet, directStreetEdges, directStreetEdgeSet);
                    }
                }
            }
        }

        private void CollectStandaloneEdge(Entity entity, List<Entity> candidateEdges, HashSet<Entity> candidateEdgeSet)
        {
            if (entity == Entity.Null || !EntityManager.Exists(entity) ||
                EntityManager.HasComponent<Deleted>(entity) ||
                EntityManager.HasComponent<Temp>(entity) ||
                !EntityManager.HasComponent<Edge>(entity) ||
                !EntityManager.HasComponent<Curve>(entity) ||
                (!EntityManager.HasBuffer<Game.Net.ConnectedNode>(entity) && !EntityManager.HasComponent<Road>(entity)) ||
                IsOwnedInternalNet(entity))
            {
                return;
            }

            if (candidateEdgeSet.Add(entity))
            {
                candidateEdges.Add(entity);
            }
        }

        private void MarkConnectedBoundaryEdges(EntityCommandBuffer ecb, HashSet<Entity> marked, Entity node)
        {
            if (node == Entity.Null || !EntityManager.Exists(node) ||
                EntityManager.HasComponent<Deleted>(node) ||
                !EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return;
            }

            var connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity adj = connected[i].m_Edge;
                if (adj == Entity.Null || !EntityManager.Exists(adj) ||
                    EntityManager.HasComponent<Deleted>(adj) ||
                    EntityManager.HasComponent<Temp>(adj) ||
                    EntityManager.HasComponent<Owner>(adj))
                {
                    continue;
                }
                MarkEntityUpdated(ecb, marked, adj);
            }
        }

        private static void AddUndoRoadToGrid(Dictionary<long, List<int>> grid, Bounds3 bounds, float pad, int index)
        {
            int minX = (int)math.floor((bounds.min.x - pad) / UndoRoadGridCellSize);
            int maxX = (int)math.floor((bounds.max.x + pad) / UndoRoadGridCellSize);
            int minZ = (int)math.floor((bounds.min.z - pad) / UndoRoadGridCellSize);
            int maxZ = (int)math.floor((bounds.max.z + pad) / UndoRoadGridCellSize);
            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    long key = RefreshCellKeyInt(x, z);
                    if (!grid.TryGetValue(key, out var bucket)) grid[key] = bucket = new List<int>(4);
                    bucket.Add(index);
                }
            }
        }

        private bool MatchSubmittedUndoNets(
            Entity edge, Bezier4x3 curve, Bounds3 bounds, Dictionary<long, List<int>> grid,
            HashSet<int> tested, bool[] observed)
        {
            if (grid.Count == 0 || !EntityManager.HasComponent<PrefabRef>(edge)) return false;

            Entity prefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
            int minX = (int)math.floor(bounds.min.x / UndoRoadGridCellSize);
            int maxX = (int)math.floor(bounds.max.x / UndoRoadGridCellSize);
            int minZ = (int)math.floor(bounds.min.z / UndoRoadGridCellSize);
            int maxZ = (int)math.floor(bounds.max.z / UndoRoadGridCellSize);
            bool matched = false;
            tested.Clear();
            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    if (!grid.TryGetValue(RefreshCellKeyInt(x, z), out var bucket)) continue;
                    foreach (int index in bucket)
                    {
                        if (tested.Add(index) && m_UndoRefreshNets[index].Matches(prefab, curve))
                        {
                            observed[index] = true;
                            matched = true;
                        }
                    }
                }
            }

            return matched;
        }

        private void FlushUndoConnectionRefresh(ToolOutputBarrier barrier = null)
        {
            if (m_UndoRefreshBuildingTargets.Count == 0 && m_UndoRefreshNets.Count == 0 && m_UndoRefreshNetPositions.Count == 0)
            {
                return;
            }

            barrier ??= World.GetExistingSystemManaged<ToolOutputBarrier>();
            if (barrier == null)
            {
                m_UndoRefreshBuildingTargets.Clear();
                m_UndoRefreshNets.Clear();
                m_UndoRefreshNetPositions.Clear();
                return;
            }

            // Compute tight world AABB around restored positions and bucket targets spatially so
            // refresh runs in O(log N + K) over the undone block instead of scanning the entire city.
            float minX = float.MaxValue, maxX = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            const float bldCellSize = 32f;
            var bldGrid = new Dictionary<long, List<UndoBuildingRefreshTarget>>();
            var matchedBuildings = new Dictionary<UndoBuildingRefreshTarget, Entity>();
            for (int i = 0; i < m_UndoRefreshBuildingTargets.Count; i++)
            {
                UndoBuildingRefreshTarget target = m_UndoRefreshBuildingTargets[i];
                float3 p = target.Position;
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.z < minZ) minZ = p.z;
                if (p.z > maxZ) maxZ = p.z;
                long key = RefreshCellKey(p.x, p.z, bldCellSize);
                if (!bldGrid.TryGetValue(key, out var bucket)) bldGrid[key] = bucket = new List<UndoBuildingRefreshTarget>(4);
                bucket.Add(target);
            }

            const float netCellSize = 16f;
            var netGrid = new Dictionary<long, List<float3>>();
            for (int i = 0; i < m_UndoRefreshNetPositions.Count; i++)
            {
                float3 p = m_UndoRefreshNetPositions[i];
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.z < minZ) minZ = p.z;
                if (p.z > maxZ) maxZ = p.z;
                long key = RefreshCellKey(p.x, p.z, netCellSize);
                if (!netGrid.TryGetValue(key, out var bucket)) netGrid[key] = bucket = new List<float3>(4);
                bucket.Add(p);
            }

            var submittedNetGrid = new Dictionary<long, List<int>>();
            var observedNets = new bool[m_UndoRefreshNets.Count];
            var testedNets = new HashSet<int>();
            for (int i = 0; i < m_UndoRefreshNets.Count; i++)
            {
                Bounds3 bounds = MathUtils.Bounds(m_UndoRefreshNets[i].Curve);
                minX = math.min(minX, bounds.min.x);
                maxX = math.max(maxX, bounds.max.x);
                minZ = math.min(minZ, bounds.min.z);
                maxZ = math.max(maxZ, bounds.max.z);
                AddUndoRoadToGrid(submittedNetGrid, bounds, UndoNetRefreshTarget.HorizontalTolerance, i);
            }

            EntityCommandBuffer ecb = barrier.CreateCommandBuffer();
            var marked = new HashSet<Entity>(128);
            var candidateStandaloneEdges = new List<Entity>(128);
            var candidateStandaloneEdgeSet = new HashSet<Entity>(128);
            var directStreetEdges = new List<Entity>(32);
            var directStreetEdgeSet = new HashSet<Entity>(32);
            var buildingLocalConnectNodes = new List<Entity>(64);
            var buildingLocalConnectSet = new HashSet<Entity>(64);
            var restoredBuildingEntries = new List<RestoredBuildingEntry>(Math.Max(8, m_UndoRefreshBuildingTargets.Count));
            var netCandidates = new List<Entity>(128);
            var restoredRoadCurves = new List<RestoredRoadCurve>(Math.Max(16, m_UndoRefreshNets.Count + m_UndoRefreshNetPositions.Count));
            var roadCurveGrid = new Dictionary<long, List<int>>();
            float objMinX = minX, objMaxX = maxX, objMinZ = minZ, objMaxZ = maxZ;
            const float netSearchPad = 96f;
            float netSearchMinX = minX - netSearchPad;
            float netSearchMaxX = maxX + netSearchPad;
            float netSearchMinZ = minZ - netSearchPad;
            float netSearchMaxZ = maxZ + netSearchPad;

            // Stage 1: Resolve live restored road edges first and collect standalone street candidates
            // + exact live Bezier curves so Stage 2 can reconnect surviving roadside buildings and
            // Stage 3 can refresh external street edges adjacent to restored buildings.
            var netSearch = World.GetExistingSystemManaged<Game.Net.SearchSystem>();
            if (netSearch != null)
            {
                var tree = netSearch.GetNetSearchTree(true, out JobHandle deps);
                deps.Complete();
                var iter = new AabbEntityCollectIterator
                {
                    MinX = netSearchMinX,
                    MaxX = netSearchMaxX,
                    MinZ = netSearchMinZ,
                    MaxZ = netSearchMaxZ,
                    Results = netCandidates,
                };
                tree.Iterate(ref iter);
                netSearch.AddNetSearchTreeReader(default(JobHandle));

                for (int i = 0; i < netCandidates.Count; i++)
                {
                    Entity edge = netCandidates[i];
                    if (!EntityManager.Exists(edge) ||
                        EntityManager.HasComponent<Deleted>(edge) ||
                        EntityManager.HasComponent<Temp>(edge))
                    {
                        continue;
                    }

                    if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Curve>(edge))
                    {
                        continue;
                    }

                    CollectStandaloneEdge(edge, candidateStandaloneEdges, candidateStandaloneEdgeSet);

                    if ((submittedNetGrid.Count == 0 && netGrid.Count == 0) || IsOwnedInternalNet(edge))
                    {
                        continue;
                    }

                    Bezier4x3 c = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
                    if (!SnapshotReplay.IsBezierFinite(c)) continue;
                    Bounds3 roadBounds = MathUtils.Bounds(c);
                    bool matchedRestoredNet = MatchSubmittedUndoNets(edge, c, roadBounds, submittedNetGrid, testedNets, observedNets);

                    // In-place undo already knows the live positions and only queues their midpoints.
                    float3 mid = MathUtils.Position(c, 0.5f);
                    int ncx = (int)math.floor(mid.x / netCellSize);
                    int ncz = (int)math.floor(mid.z / netCellSize);
                    for (int dx = -1; dx <= 1 && !matchedRestoredNet && netGrid.Count > 0; dx++)
                    {
                        for (int dz = -1; dz <= 1 && !matchedRestoredNet; dz++)
                        {
                            if (!netGrid.TryGetValue(RefreshCellKeyInt(ncx + dx, ncz + dz), out var bucket)) continue;
                            for (int j = 0; j < bucket.Count; j++)
                            {
                                if (math.distancesq(mid, bucket[j]) <= 9.0f)
                                {
                                    matchedRestoredNet = true;
                                    break;
                                }
                            }
                        }
                    }

                    if (matchedRestoredNet)
                    {
                        MarkEntityUpdated(ecb, marked, edge);
                        Edge edgeComp = EntityManager.GetComponentData<Edge>(edge);
                        MarkEntityUpdated(ecb, marked, edgeComp.m_Start);
                        MarkEntityUpdated(ecb, marked, edgeComp.m_End);
                        MarkConnectedBoundaryEdges(ecb, marked, edgeComp.m_Start);
                        MarkConnectedBoundaryEdges(ecb, marked, edgeComp.m_End);

                        int curveIdx = restoredRoadCurves.Count;
                        restoredRoadCurves.Add(new RestoredRoadCurve { Curve = c, Bounds = roadBounds });
                        if (roadBounds.min.x < objMinX) objMinX = roadBounds.min.x;
                        if (roadBounds.max.x > objMaxX) objMaxX = roadBounds.max.x;
                        if (roadBounds.min.z < objMinZ) objMinZ = roadBounds.min.z;
                        if (roadBounds.max.z > objMaxZ) objMaxZ = roadBounds.max.z;

                        AddUndoRoadToGrid(roadCurveGrid, roadBounds, UndoRefreshLogic.RoadNeighborCenterRadius, curveIdx);
                    }
                }
            }

            // Stage 2: Refresh ALL restored buildings AND all surviving buildings/SubNet hosts adjacent
            // to restored roads (marking buildings, SpawnLocations, and LocalConnect SubNet nodes Updated,
            // while never marking owned internal SubNet edges Updated).
            m_UndoDiagRestoredCount = 0;
            m_UndoDiagNeighborCount = 0;

            if (m_UndoRefreshBuildingTargets.Count > 0 || restoredRoadCurves.Count > 0)
            {
                var objSearch = World.GetExistingSystemManaged<Game.Objects.SearchSystem>();
                if (objSearch != null)
                {
                    var objCandidates = new List<EntityBoundsEntry>(128);
                    float objPad = restoredRoadCurves.Count > 0 ? UndoRefreshLogic.RoadNeighborCenterRadius : 4f;
                    var tree = objSearch.GetStaticSearchTree(true, out JobHandle deps);
                    deps.Complete();
                    var iter = new AabbBoundsCollectIterator
                    {
                        MinX = objMinX - objPad,
                        MaxX = objMaxX + objPad,
                        MinZ = objMinZ - objPad,
                        MaxZ = objMaxZ + objPad,
                        Results = objCandidates,
                    };
                    tree.Iterate(ref iter);
                    objSearch.AddStaticSearchTreeReader(default(JobHandle));

                    foreach (EntityBoundsEntry entry in objCandidates)
                    {
                        Entity candidate = entry.Entity;
                        if (!IsLiveRefreshEntity(candidate) ||
                            !EntityManager.HasComponent<Game.Buildings.Building>(candidate) ||
                            !EntityManager.HasComponent<PrefabRef>(candidate) ||
                            !EntityManager.HasComponent<Game.Objects.Transform>(candidate))
                            continue;

                        var transform = EntityManager.GetComponentData<Game.Objects.Transform>(candidate);
                        Entity prefab = EntityManager.GetComponentData<PrefabRef>(candidate).m_Prefab;
                        int cx = (int)math.floor(transform.m_Position.x / bldCellSize);
                        int cz = (int)math.floor(transform.m_Position.z / bldCellSize);
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            for (int dz = -1; dz <= 1; dz++)
                            {
                                if (!bldGrid.TryGetValue(RefreshCellKeyInt(cx + dx, cz + dz), out var bucket)) continue;
                                foreach (UndoBuildingRefreshTarget target in bucket)
                                {
                                    if (target.Prefab != prefab ||
                                        math.distancesq(target.Position, transform.m_Position) > 1f ||
                                        math.abs(math.dot(target.Rotation.value, transform.m_Rotation.value)) < 0.9999f)
                                        continue;

                                    if (!matchedBuildings.TryGetValue(target, out Entity previous))
                                        matchedBuildings.Add(target, candidate);
                                    else if (previous != candidate)
                                        matchedBuildings[target] = Entity.Null;
                                }
                            }
                        }
                    }

                    var confirmedBuildings = new Dictionary<Entity, UndoBuildingRefreshTarget>();
                    foreach (var match in matchedBuildings)
                    {
                        if (match.Value == Entity.Null) continue;
                        confirmedBuildings[match.Value] = match.Key;
                        Entity originalRoad = match.Key.OriginalRoadEdge;
                        if (IsLiveRefreshEntity(originalRoad) && EntityManager.HasComponent<Road>(originalRoad) &&
                            EntityManager.HasComponent<Edge>(originalRoad) && !IsOwnedInternalNet(originalRoad) &&
                            directStreetEdgeSet.Add(originalRoad))
                        {
                            directStreetEdges.Add(originalRoad);
                        }
                        m_UndoDiagOperations.Add(match.Key.OperationId ?? "native");
                    }
                    var testedRoadIndices = new HashSet<int>();
                    for (int i = 0; i < objCandidates.Count; i++)
                    {
                        EntityBoundsEntry entry = objCandidates[i];
                        Entity entity = entry.Entity;
                        if (!EntityManager.Exists(entity) ||
                            EntityManager.HasComponent<Deleted>(entity) ||
                            EntityManager.HasComponent<Temp>(entity) ||
                            !EntityManager.HasComponent<Game.Objects.Transform>(entity))
                        {
                            continue;
                        }

                        bool isBuilding = EntityManager.HasComponent<Game.Buildings.Building>(entity);
                        bool isRootHost = !EntityManager.HasComponent<Owner>(entity) &&
                                          (EntityManager.HasBuffer<Game.Net.SubNet>(entity) ||
                                           EntityManager.HasComponent<Game.Objects.SpawnLocation>(entity));
                        if (!isBuilding && !isRootHost)
                        {
                            continue;
                        }

                        float3 pos = EntityManager.GetComponentData<Game.Objects.Transform>(entity).m_Position;
                        bool matchedRestored = confirmedBuildings.TryGetValue(entity, out UndoBuildingRefreshTarget target);

                        bool matchedRoadNeighbor = false;
                        if (!matchedRestored && restoredRoadCurves.Count > 0)
                        {
                            bool hasNoRoadEdge = isBuilding && !HasLiveBuildingRoad(entity);
                            int rcx = (int)math.floor(pos.x / UndoRoadGridCellSize);
                            int rcz = (int)math.floor(pos.z / UndoRoadGridCellSize);
                            int bMinX = (int)math.floor(entry.Bounds.min.x / UndoRoadGridCellSize);
                            int bMaxX = (int)math.floor(entry.Bounds.max.x / UndoRoadGridCellSize);
                            int bMinZ = (int)math.floor(entry.Bounds.min.z / UndoRoadGridCellSize);
                            int bMaxZ = (int)math.floor(entry.Bounds.max.z / UndoRoadGridCellSize);
                            int cellMinX = Math.Min(rcx, bMinX);
                            int cellMaxX = Math.Max(rcx, bMaxX);
                            int cellMinZ = Math.Min(rcz, bMinZ);
                            int cellMaxZ = Math.Max(rcz, bMaxZ);

                            testedRoadIndices.Clear();
                            for (int gx = cellMinX; gx <= cellMaxX && !matchedRoadNeighbor; gx++)
                            {
                                for (int gz = cellMinZ; gz <= cellMaxZ && !matchedRoadNeighbor; gz++)
                                {
                                    if (!roadCurveGrid.TryGetValue(RefreshCellKeyInt(gx, gz), out var rBucket)) continue;
                                    for (int r = 0; r < rBucket.Count; r++)
                                    {
                                        int curveIdx = rBucket[r];
                                        if (!testedRoadIndices.Add(curveIdx)) continue;
                                        RestoredRoadCurve rc = restoredRoadCurves[curveIdx];
                                        if (!UndoRefreshLogic.BoundsOverlapXZ(
                                                entry.Bounds.min.x, entry.Bounds.max.x, entry.Bounds.min.z, entry.Bounds.max.z,
                                                rc.Bounds.min.x, rc.Bounds.max.x, rc.Bounds.min.z, rc.Bounds.max.z,
                                                UndoRefreshLogic.RoadNeighborCenterRadius))
                                        {
                                            continue;
                                        }

                                        float centerDist = MathUtils.Distance(rc.Curve.xz, pos.xz, out float tCenter);
                                        float3 closestOnRoad = MathUtils.Position(rc.Curve, tCenter);
                                        float2 clampedBounds = math.clamp(closestOnRoad.xz, entry.Bounds.min.xz, entry.Bounds.max.xz);
                                        float boundsDist = MathUtils.Distance(rc.Curve.xz, clampedBounds, out _);
                                        if (UndoRefreshLogic.IsBuildingAdjacentToRoad(centerDist, boundsDist, hasNoRoadEdge))
                                        {
                                            matchedRoadNeighbor = true;
                                            break;
                                        }
                                    }
                                }
                            }
                        }

                        if (matchedRestored || matchedRoadNeighbor)
                        {
                            MarkBuildingGraphUpdated(
                                ecb,
                                marked,
                                entity,
                                includeUpgrades: true,
                                depth: 0,
                                buildingLocalConnectNodes,
                                buildingLocalConnectSet,
                                directStreetEdges,
                                directStreetEdgeSet);
                            if (isBuilding)
                            {
                                m_UndoDiagBuildings.Add(entity);
                                if (matchedRestored)
                                {
                                    m_UndoAccessRefreshBuildings[entity] = target.ExpectsRoad(EntityManager);
                                    m_UndoAccessPassesRemaining = MaxUndoAccessRefreshPasses;
                                    m_UndoDiagRestoredCount++;
                                    restoredBuildingEntries.Add(new RestoredBuildingEntry
                                    {
                                        Position = pos,
                                        Bounds = entry.Bounds,
                                        HasNoRoadEdge = !HasLiveBuildingRoad(entity),
                                    });
                                }
                                else
                                {
                                    if (!m_UndoAccessRefreshBuildings.ContainsKey(entity))
                                        m_UndoAccessRefreshBuildings.Add(entity, true);
                                    m_UndoAccessPassesRemaining = MaxUndoAccessRefreshPasses;
                                    m_UndoDiagNeighborCount++;
                                    bool neighborNoRoad = !HasLiveBuildingRoad(entity);
                                    if (neighborNoRoad || HasUnlinkedSpawnLocation(entity))
                                    {
                                        restoredBuildingEntries.Add(new RestoredBuildingEntry
                                        {
                                            Position = pos,
                                            Bounds = entry.Bounds,
                                            HasNoRoadEdge = neighborNoRoad,
                                        });
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // Stage 3: Mark external standalone street edges adjacent to restored buildings / SubNet
            // LocalConnect nodes Updated so vanilla GenerateEdgesSystem::UpdateNodeConnections,
            // ReferencesSystem::RationalizeConnectedNodesJob, LaneSystem, and ConnectionWarningSystem
            // reconnect pedestrian/vehicle entrances using vanilla validation without deforming internals.
            if (netSearch != null && (buildingLocalConnectNodes.Count > 0 || restoredBuildingEntries.Count > 0))
            {
                bool hasOverflow = false;
                float ovMinX = float.MaxValue, ovMaxX = float.MinValue;
                float ovMinZ = float.MaxValue, ovMaxZ = float.MinValue;
                const float extraMargin = 32f;

                for (int i = 0; i < buildingLocalConnectNodes.Count; i++)
                {
                    Entity n = buildingLocalConnectNodes[i];
                    if (!EntityManager.HasComponent<Game.Net.Node>(n)) continue;
                    float3 np = EntityManager.GetComponentData<Game.Net.Node>(n).m_Position;
                    if (np.x - extraMargin < netSearchMinX || np.x + extraMargin > netSearchMaxX ||
                        np.z - extraMargin < netSearchMinZ || np.z + extraMargin > netSearchMaxZ)
                    {
                        hasOverflow = true;
                        if (np.x - extraMargin < ovMinX) ovMinX = np.x - extraMargin;
                        if (np.x + extraMargin > ovMaxX) ovMaxX = np.x + extraMargin;
                        if (np.z - extraMargin < ovMinZ) ovMinZ = np.z - extraMargin;
                        if (np.z + extraMargin > ovMaxZ) ovMaxZ = np.z + extraMargin;
                    }
                }
                for (int i = 0; i < restoredBuildingEntries.Count; i++)
                {
                    Bounds3 b = restoredBuildingEntries[i].Bounds;
                    if (b.min.x - extraMargin < netSearchMinX || b.max.x + extraMargin > netSearchMaxX ||
                        b.min.z - extraMargin < netSearchMinZ || b.max.z + extraMargin > netSearchMaxZ)
                    {
                        hasOverflow = true;
                        if (b.min.x - extraMargin < ovMinX) ovMinX = b.min.x - extraMargin;
                        if (b.max.x + extraMargin > ovMaxX) ovMaxX = b.max.x + extraMargin;
                        if (b.min.z - extraMargin < ovMinZ) ovMinZ = b.min.z - extraMargin;
                        if (b.max.z + extraMargin > ovMaxZ) ovMaxZ = b.max.z + extraMargin;
                    }
                }

                if (hasOverflow)
                {
                    netCandidates.Clear();
                    var tree = netSearch.GetNetSearchTree(true, out JobHandle deps);
                    deps.Complete();
                    var iter = new AabbEntityCollectIterator
                    {
                        MinX = ovMinX,
                        MaxX = ovMaxX,
                        MinZ = ovMinZ,
                        MaxZ = ovMaxZ,
                        Results = netCandidates,
                    };
                    tree.Iterate(ref iter);
                    netSearch.AddNetSearchTreeReader(default(JobHandle));
                    for (int i = 0; i < netCandidates.Count; i++)
                    {
                        CollectStandaloneEdge(netCandidates[i], candidateStandaloneEdges, candidateStandaloneEdgeSet);
                    }
                }
            }

            m_UndoDiagLocalConnectNodes = buildingLocalConnectNodes.Count;
            m_UndoDiagStreetsRefreshed = MarkAdjacentStandaloneStreetsUpdated(
                ecb,
                marked,
                directStreetEdges,
                buildingLocalConnectNodes,
                restoredBuildingEntries,
                candidateStandaloneEdges);

            if (m_UndoDiagBuildings.Count > 0)
            {
                m_UndoDiagDelayFrames = UndoAccessRefreshDelayFrames;
            }

            m_UndoRefreshBuildingTargets.RemoveAll(target =>
                matchedBuildings.TryGetValue(target, out Entity entity) && entity != Entity.Null);
            m_UndoRefreshNetPositions.Clear();
            int pendingNets = 0;
            for (int i = 0; i < observedNets.Length; i++)
            {
                if (!observedNets[i])
                    m_UndoRefreshNets[pendingNets++] = m_UndoRefreshNets[i];
            }
            m_UndoRefreshNets.RemoveRange(pendingNets, m_UndoRefreshNets.Count - pendingNets);

            if (m_UndoRefreshBuildingTargets.Count == 0 && pendingNets == 0) return;
            if (--m_UndoObservationPassesRemaining > 0)
            {
                m_UndoRefreshDelayFrames = UndoAccessRefreshDelayFrames;
                return;
            }

            if (m_UndoRefreshBuildingTargets.Count > 0)
            {
                string operations = string.Join(", ", m_UndoRefreshBuildingTargets.Select(target => target.OperationId ?? "native").Distinct());
                StatusLogger.Write($"[State: undo-buildings-unconfirmed, Operations: {operations}, Count: {m_UndoRefreshBuildingTargets.Count}]");
                m_UndoRefreshBuildingTargets.Clear();
            }
            if (pendingNets > 0)
            {
                StatusLogger.Write($"[State: undo-roads-unconfirmed, Count: {pendingNets}]");
                m_UndoRefreshNets.Clear();
            }
        }

        private struct RestoredBuildingEntry
        {
            public float3 Position;
            public Bounds3 Bounds;
            public bool HasNoRoadEdge;
        }

        private struct LocalConnectCandidate
        {
            public Entity Entity;
            public float3 Position;
            public float Radius;
            public Bounds1 HeightRange;
            public Bounds3 Bounds;
            public int ConnectLayers;
            public int LocalConnectLayers;
            public bool IsStandalone;
        }

        private int MarkAdjacentStandaloneStreetsUpdated(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            List<Entity> directStreetEdges,
            List<Entity> buildingLocalConnectNodes,
            List<RestoredBuildingEntry> restoredBuildingEntries,
            List<Entity> candidateStandaloneEdges)
        {
            int refreshed = 0;

            for (int i = 0; i < directStreetEdges.Count; i++)
            {
                Entity street = directStreetEdges[i];
                if (!EntityManager.Exists(street) ||
                    EntityManager.HasComponent<Deleted>(street) ||
                    EntityManager.HasComponent<Temp>(street) ||
                    !EntityManager.HasComponent<Edge>(street) ||
                    IsOwnedInternalNet(street))
                {
                    continue;
                }

                Edge edgeComp = EntityManager.GetComponentData<Edge>(street);
                bool added = marked.Contains(street) ? false : true;
                MarkEntityUpdated(ecb, marked, street);
                MarkEntityUpdated(ecb, marked, edgeComp.m_Start);
                MarkEntityUpdated(ecb, marked, edgeComp.m_End);
                if (added) refreshed++;
            }

            if (candidateStandaloneEdges.Count == 0 ||
                (buildingLocalConnectNodes.Count == 0 && restoredBuildingEntries.Count == 0))
            {
                return refreshed;
            }

            var nodes = new List<LocalConnectCandidate>(buildingLocalConnectNodes.Count);
            for (int i = 0; i < buildingLocalConnectNodes.Count; i++)
            {
                Entity n = buildingLocalConnectNodes[i];
                if (!EntityManager.Exists(n) ||
                    EntityManager.HasComponent<Deleted>(n) ||
                    EntityManager.HasComponent<Temp>(n) ||
                    !EntityManager.HasComponent<Game.Net.Node>(n) ||
                    !EntityManager.HasComponent<Game.Net.LocalConnect>(n) ||
                    !EntityManager.HasComponent<PrefabRef>(n))
                {
                    continue;
                }

                Entity prefab = EntityManager.GetComponentData<PrefabRef>(n).m_Prefab;
                if (prefab == Entity.Null ||
                    !EntityManager.Exists(prefab) ||
                    !EntityManager.HasComponent<LocalConnectData>(prefab) ||
                    !EntityManager.HasComponent<NetData>(prefab) ||
                    !EntityManager.HasComponent<NetGeometryData>(prefab))
                {
                    continue;
                }

                LocalConnectData lcData = EntityManager.GetComponentData<LocalConnectData>(prefab);
                NetData netData = EntityManager.GetComponentData<NetData>(prefab);
                NetGeometryData netGeo = EntityManager.GetComponentData<NetGeometryData>(prefab);
                float3 pos = EntityManager.GetComponentData<Game.Net.Node>(n).m_Position;
                float radius = UndoRefreshLogic.ComputeLocalConnectRadius(netGeo.m_DefaultWidth, lcData.m_SearchDistance);
                bool isStandalone = !EntityManager.HasComponent<Owner>(n) ||
                                    lcData.m_SearchDistance == 0f ||
                                    (netGeo.m_Flags & GeometryFlags.SubOwner) != 0;
                Bounds3 bounds = new Bounds3(pos - radius, pos + radius);
                bounds.y = pos.y + lcData.m_HeightRange;

                nodes.Add(new LocalConnectCandidate
                {
                    Entity = n,
                    Position = pos,
                    Radius = radius,
                    HeightRange = lcData.m_HeightRange,
                    Bounds = bounds,
                    ConnectLayers = (int)netData.m_ConnectLayers,
                    LocalConnectLayers = (int)lcData.m_Layers,
                    IsStandalone = isStandalone,
                });
            }

            for (int i = 0; i < candidateStandaloneEdges.Count; i++)
            {
                Entity e = candidateStandaloneEdges[i];
                if (marked.Contains(e)) continue;
                if (!EntityManager.Exists(e) ||
                    EntityManager.HasComponent<Deleted>(e) ||
                    EntityManager.HasComponent<Temp>(e) ||
                    !EntityManager.HasComponent<Edge>(e) ||
                    !EntityManager.HasComponent<Curve>(e) ||
                    !EntityManager.HasComponent<PrefabRef>(e) ||
                    (!EntityManager.HasBuffer<Game.Net.ConnectedNode>(e) && !EntityManager.HasComponent<Road>(e)) ||
                    IsOwnedInternalNet(e))
                {
                    continue;
                }

                Entity prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                if (prefab == Entity.Null ||
                    !EntityManager.Exists(prefab) ||
                    !EntityManager.HasComponent<NetData>(prefab) ||
                    !EntityManager.HasComponent<NetGeometryData>(prefab))
                {
                    continue;
                }

                Edge edgeComp = EntityManager.GetComponentData<Edge>(e);
                Bezier4x3 bezier = EntityManager.GetComponentData<Curve>(e).m_Bezier;
                Bounds3 curveBounds = MathUtils.Bounds(bezier);
                NetData eNetData = EntityManager.GetComponentData<NetData>(prefab);
                NetGeometryData eNetGeo = EntityManager.GetComponentData<NetGeometryData>(prefab);
                bool isRoad = EntityManager.HasComponent<RoadData>(prefab);
                bool edgeIsZoneable = isRoad &&
                                      (EntityManager.GetComponentData<RoadData>(prefab).m_Flags & Game.Prefabs.RoadFlags.EnableZoning) != 0;

                bool matchedStreet = false;

                if (nodes.Count > 0)
                {
                    float expand = eNetGeo.m_DefaultWidth * 0.5f + (edgeIsZoneable ? UndoRefreshLogic.ZoneableLocalConnectMargin : 0f);
                    Bounds3 edgeBounds = MathUtils.Expand(curveBounds, new float3(expand));

                    float3 startPos = float3.zero;
                    float startRoundaboutRadius = 0f;
                    if (edgeComp.m_Start != Entity.Null &&
                        EntityManager.HasComponent<Game.Net.Roundabout>(edgeComp.m_Start) &&
                        EntityManager.HasComponent<Game.Net.Node>(edgeComp.m_Start))
                    {
                        startRoundaboutRadius = EntityManager.GetComponentData<Game.Net.Roundabout>(edgeComp.m_Start).m_Radius;
                        if (startRoundaboutRadius > 0f)
                        {
                            startPos = EntityManager.GetComponentData<Game.Net.Node>(edgeComp.m_Start).m_Position;
                            edgeBounds |= new Bounds3(startPos - startRoundaboutRadius, startPos + startRoundaboutRadius);
                        }
                    }

                    float3 endPos = float3.zero;
                    float endRoundaboutRadius = 0f;
                    if (edgeComp.m_End != Entity.Null &&
                        EntityManager.HasComponent<Game.Net.Roundabout>(edgeComp.m_End) &&
                        EntityManager.HasComponent<Game.Net.Node>(edgeComp.m_End))
                    {
                        endRoundaboutRadius = EntityManager.GetComponentData<Game.Net.Roundabout>(edgeComp.m_End).m_Radius;
                        if (endRoundaboutRadius > 0f)
                        {
                            endPos = EntityManager.GetComponentData<Game.Net.Node>(edgeComp.m_End).m_Position;
                            edgeBounds |= new Bounds3(endPos - endRoundaboutRadius, endPos + endRoundaboutRadius);
                        }
                    }

                    bool noEdgeConnection = (eNetGeo.m_Flags & GeometryFlags.NoEdgeConnection) != 0;
                    int edgeConnectLayers = (int)eNetData.m_ConnectLayers;
                    int edgeLocalConnectLayers = (int)eNetData.m_LocalConnectLayers;

                    for (int j = 0; j < nodes.Count; j++)
                    {
                        LocalConnectCandidate n = nodes[j];
                        if (edgeComp.m_Start == n.Entity || edgeComp.m_End == n.Entity) continue;
                        if ((n.LocalConnectLayers & edgeConnectLayers) == 0 ||
                            (n.ConnectLayers & edgeLocalConnectLayers) == 0)
                        {
                            continue;
                        }
                        if (!MathUtils.Intersect(edgeBounds, n.Bounds)) continue;

                        float rawDistXZ;
                        float t;
                        if (noEdgeConnection)
                        {
                            float dStart = math.distance(bezier.a.xz, n.Position.xz);
                            float dEnd = math.distance(bezier.d.xz, n.Position.xz);
                            if (dEnd < dStart)
                            {
                                rawDistXZ = dEnd;
                                t = 1f;
                            }
                            else
                            {
                                rawDistXZ = dStart;
                                t = 0f;
                            }
                        }
                        else
                        {
                            rawDistXZ = MathUtils.Distance(bezier.xz, n.Position.xz, out t);
                        }

                        float minRoundaboutDist = float.MaxValue;
                        if (startRoundaboutRadius > 0f)
                        {
                            float rDist = math.distance(startPos.xz, n.Position.xz) - startRoundaboutRadius;
                            if (rDist < rawDistXZ - eNetGeo.m_DefaultWidth * 0.5f && rDist < minRoundaboutDist)
                            {
                                minRoundaboutDist = rDist;
                                t = 0f;
                            }
                        }
                        if (endRoundaboutRadius > 0f)
                        {
                            float rDist = math.distance(endPos.xz, n.Position.xz) - endRoundaboutRadius;
                            if (rDist < rawDistXZ - eNetGeo.m_DefaultWidth * 0.5f && rDist < minRoundaboutDist)
                            {
                                minRoundaboutDist = rDist;
                                t = 1f;
                            }
                        }

                        float diffY = MathUtils.Position(bezier, t).y - n.Position.y;
                        if (UndoRefreshLogic.IsLocalConnectMatch(
                                n.ConnectLayers,
                                n.LocalConnectLayers,
                                edgeConnectLayers,
                                edgeLocalConnectLayers,
                                rawDistXZ,
                                eNetGeo.m_DefaultWidth,
                                minRoundaboutDist,
                                n.IsStandalone,
                                edgeIsStandalone: true,
                                edgeIsZoneable,
                                n.Radius,
                                diffY,
                                n.HeightRange.min,
                                n.HeightRange.max))
                        {
                            matchedStreet = true;
                            break;
                        }
                    }
                }

                bool isPathway = !isRoad && (eNetData.m_ConnectLayers & Layer.Pathway) != 0;
                if (!matchedStreet && (isRoad || isPathway) && restoredBuildingEntries.Count > 0)
                {
                    float pad = isRoad ? UndoRefreshLogic.RoadNeighborCenterRadius : UndoRefreshLogic.PathwayNeighborLotMargin;
                    for (int b = 0; b < restoredBuildingEntries.Count; b++)
                    {
                        RestoredBuildingEntry rb = restoredBuildingEntries[b];
                        if (!UndoRefreshLogic.BoundsOverlapXZ(
                                rb.Bounds.min.x, rb.Bounds.max.x, rb.Bounds.min.z, rb.Bounds.max.z,
                                curveBounds.min.x, curveBounds.max.x, curveBounds.min.z, curveBounds.max.z,
                                pad))
                        {
                            continue;
                        }

                        float centerDist = MathUtils.Distance(bezier.xz, rb.Position.xz, out float tCenter);
                        float3 closestOnRoad = MathUtils.Position(bezier, tCenter);
                        float2 clampedBounds = math.clamp(closestOnRoad.xz, rb.Bounds.min.xz, rb.Bounds.max.xz);
                        float boundsDist = MathUtils.Distance(bezier.xz, clampedBounds, out _);
                        float diffY = closestOnRoad.y - rb.Position.y;
                        bool candidate = isRoad
                            ? UndoRefreshLogic.IsRestoredBuildingRoadCandidate(centerDist, boundsDist, rb.HasNoRoadEdge, diffY)
                            : UndoRefreshLogic.IsRestoredBuildingPathwayCandidate(boundsDist, diffY);
                        if (candidate)
                        {
                            matchedStreet = true;
                            break;
                        }
                    }
                }

                if (matchedStreet)
                {
                    MarkEntityUpdated(ecb, marked, e);
                    MarkEntityUpdated(ecb, marked, edgeComp.m_Start);
                    MarkEntityUpdated(ecb, marked, edgeComp.m_End);
                    refreshed++;
                }
            }

            return refreshed;
        }

        private int CountBuildingExternalLocalLinks(Entity root, HashSet<Entity> seenNodes, int depth = 0)
        {
            int links = 0;
            if (EntityManager.HasBuffer<Game.Net.SubNet>(root))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity subNet = subNets[i].m_SubNet;
                    if (subNet == Entity.Null || !EntityManager.Exists(subNet) || EntityManager.HasComponent<Deleted>(subNet)) continue;
                    if (EntityManager.HasComponent<Edge>(subNet))
                    {
                        Edge edge = EntityManager.GetComponentData<Edge>(subNet);
                        links += CountNodeExternalEdgeLinks(edge.m_Start, seenNodes);
                        links += CountNodeExternalEdgeLinks(edge.m_End, seenNodes);
                    }
                    else if (EntityManager.HasComponent<Game.Net.Node>(subNet))
                    {
                        links += CountNodeExternalEdgeLinks(subNet, seenNodes);
                    }
                }
            }
            if (depth == 0 && EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (upg != Entity.Null && EntityManager.Exists(upg) && !EntityManager.HasComponent<Deleted>(upg))
                    {
                        links += CountBuildingExternalLocalLinks(upg, seenNodes, depth + 1);
                    }
                }
            }
            return links;
        }

        private int CountNodeExternalEdgeLinks(Entity node, HashSet<Entity> seenNodes)
        {
            if (node == Entity.Null || !EntityManager.Exists(node) ||
                EntityManager.HasComponent<Deleted>(node) ||
                !EntityManager.HasComponent<Game.Net.LocalConnect>(node) ||
                !seenNodes.Add(node) ||
                !EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return 0;
            }

            int links = 0;
            var connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity ce = connected[i].m_Edge;
                if (ce != Entity.Null && EntityManager.Exists(ce) &&
                    !EntityManager.HasComponent<Deleted>(ce) &&
                    !EntityManager.HasComponent<Temp>(ce) &&
                    !IsOwnedInternalNet(ce))
                {
                    links++;
                }
            }
            return links;
        }

        private bool RefreshRestoredBuildingAccess(ToolOutputBarrier barrier)
        {
            if (m_UndoAccessRefreshBuildings.Count == 0) return false;
            if (!Compatibility.CanReplay)
            {
                m_UndoAccessRefreshBuildings.Clear();
                m_UndoInternalSubNetRetryBuildings.Clear();
                return false;
            }

            // Pass 1 refreshes owned internal SubNet edges in a node-free frame so DeadEnd and
            // DisconnectedStart/End clear without cross-wiring; Pass 2+ refreshes spawns and
            // retries warned buildings' LocalConnect links before one final internal SubNet pass.
            m_UndoAccessPassesRemaining--;
            bool firstPass = m_UndoAccessPassesRemaining == MaxUndoAccessRefreshPasses - 1;
            bool allowLocalConnectRetry = m_UndoAccessPassesRemaining == MaxUndoAccessRefreshPasses - 2;
            bool flushInternalRetry = m_UndoAccessPassesRemaining == MaxUndoAccessRefreshPasses - 3 &&
                                      m_UndoInternalSubNetRetryBuildings.Count > 0;
            TryGetTrafficWarningPrefabs(out Entity carWarnPrefab, out Entity pedWarnPrefab, out Entity roadWarnPrefab);

            var marked = new HashSet<Entity>();
            List<Entity> reconnectBuildings = null;
            EntityCommandBuffer ecb = barrier.CreateCommandBuffer();
            foreach (var entry in m_UndoAccessRefreshBuildings)
            {
                Entity building = entry.Key;
                if (!IsLiveRefreshEntity(building) || !EntityManager.HasComponent<Game.Buildings.Building>(building))
                    continue;

                bool warned = HasBuildingConnectionWarning(building, carWarnPrefab, pedWarnPrefab, roadWarnPrefab);
                bool unlinked = (entry.Value && !HasLiveBuildingRoad(building)) || HasUnlinkedSpawnLocation(building) || warned;
                bool refreshInternal = firstPass || (flushInternalRetry && m_UndoInternalSubNetRetryBuildings.Contains(building));
                if (refreshInternal)
                    MarkBuildingInternalSubNetEdgesUpdated(ecb, marked, building, includeUpgrades: true);
                else if (allowLocalConnectRetry && warned)
                    (reconnectBuildings ??= new List<Entity>(8)).Add(building);

                if (unlinked || refreshInternal)
                {
                    MarkEntityUpdated(ecb, marked, building);
                    MarkBuildingSpawnLocationsUpdated(ecb, marked, building);
                }

                RefreshUpgradeSpawnLocations(ecb, marked, building, firstPass);
            }

            if (flushInternalRetry) m_UndoInternalSubNetRetryBuildings.Clear();
            if (reconnectBuildings != null)
                TryReconnectWarnedBuildingLocalConnects(ecb, marked, reconnectBuildings);

            if (m_UndoAccessPassesRemaining == 0)
            {
                m_UndoAccessRefreshBuildings.Clear();
                m_UndoInternalSubNetRetryBuildings.Clear();
            }
            return m_UndoAccessPassesRemaining > 0;
        }

        private void RefreshUpgradeSpawnLocations(EntityCommandBuffer ecb, HashSet<Entity> marked, Entity building, bool force)
        {
            if (!EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(building)) return;
            var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(building, true);
            for (int i = 0; i < upgrades.Length; i++)
            {
                Entity upgrade = upgrades[i].m_Upgrade;
                if (IsLiveRefreshEntity(upgrade) && (force || HasUnlinkedSpawnLocation(upgrade)))
                {
                    MarkBuildingSpawnLocationsUpdated(ecb, marked, upgrade);
                }
            }
        }

        private void MarkBuildingInternalSubNetEdgesUpdated(
            EntityCommandBuffer ecb, HashSet<Entity> marked, Entity root, bool includeUpgrades, HashSet<Entity> visited = null)
        {
            visited ??= new HashSet<Entity>();
            if (!IsLiveRefreshEntity(root) || !visited.Add(root)) return;
            if (EntityManager.HasBuffer<Game.Net.SubNet>(root))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity subNet = subNets[i].m_SubNet;
                    if (IsLiveRefreshEntity(subNet) && EntityManager.HasComponent<Edge>(subNet) &&
                        IsOwnedInternalNet(subNet))
                    {
                        MarkEntityUpdated(ecb, marked, subNet);
                    }
                }
            }

            if (EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subObjs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    Entity subObj = subObjs[i].m_SubObject;
                    if (subObj != root && IsLiveRefreshEntity(subObj))
                    {
                        MarkBuildingInternalSubNetEdgesUpdated(ecb, marked, subObj, includeUpgrades: false, visited: visited);
                    }
                }
            }

            if (includeUpgrades && EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (IsLiveRefreshEntity(upg))
                    {
                        MarkBuildingInternalSubNetEdgesUpdated(ecb, marked, upg, includeUpgrades: false, visited: visited);
                    }
                }
            }
        }

        private void TryReconnectWarnedBuildingLocalConnects(
            EntityCommandBuffer ecb, HashSet<Entity> marked, List<Entity> warnedBuildings)
        {
            var localNodes = new List<Entity>(16);
            var localNodeSet = new HashSet<Entity>(16);
            var directStreets = new List<Entity>(8);
            var directStreetSet = new HashSet<Entity>(8);
            var buildingEntries = new List<RestoredBuildingEntry>(warnedBuildings.Count);

            float minX = float.MaxValue, maxX = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            for (int i = 0; i < warnedBuildings.Count; i++)
            {
                Entity building = warnedBuildings[i];
                if (!EntityManager.HasComponent<Game.Objects.Transform>(building)) continue;
                int beforeNodes = localNodes.Count;
                MarkBuildingGraphUpdated(
                    ecb, marked, building, includeUpgrades: true, depth: 0,
                    localNodes, localNodeSet, directStreets, directStreetSet);
                if (localNodes.Count == beforeNodes && directStreets.Count == 0) continue;

                m_UndoInternalSubNetRetryBuildings.Add(building);
                float3 pos = EntityManager.GetComponentData<Game.Objects.Transform>(building).m_Position;
                Bounds3 bounds = new Bounds3(pos - 16f, pos + 16f);
                buildingEntries.Add(new RestoredBuildingEntry
                {
                    Position = pos,
                    Bounds = bounds,
                    HasNoRoadEdge = !HasLiveBuildingRoad(building),
                });
                if (pos.x < minX) minX = pos.x;
                if (pos.x > maxX) maxX = pos.x;
                if (pos.z < minZ) minZ = pos.z;
                if (pos.z > maxZ) maxZ = pos.z;
            }

            if (buildingEntries.Count == 0) return;

            var candidateEdges = new List<Entity>(32);
            var candidateEdgeSet = new HashSet<Entity>(32);
            var netSearch = World.GetExistingSystemManaged<Game.Net.SearchSystem>();
            if (netSearch != null)
            {
                var netCandidates = new List<Entity>(64);
                var tree = netSearch.GetNetSearchTree(true, out JobHandle deps);
                deps.Complete();
                const float pad = 48f;
                var iter = new AabbEntityCollectIterator
                {
                    MinX = minX - pad,
                    MaxX = maxX + pad,
                    MinZ = minZ - pad,
                    MaxZ = maxZ + pad,
                    Results = netCandidates,
                };
                tree.Iterate(ref iter);
                netSearch.AddNetSearchTreeReader(default(JobHandle));
                for (int i = 0; i < netCandidates.Count; i++)
                {
                    CollectStandaloneEdge(netCandidates[i], candidateEdges, candidateEdgeSet);
                }
            }

            MarkAdjacentStandaloneStreetsUpdated(
                ecb, marked, directStreets, localNodes, buildingEntries, candidateEdges);
        }

        private void TryGetTrafficWarningPrefabs(out Entity carWarnPrefab, out Entity pedWarnPrefab, out Entity roadWarnPrefab)
        {
            carWarnPrefab = Entity.Null;
            pedWarnPrefab = Entity.Null;
            roadWarnPrefab = Entity.Null;
            using (var cfgQ = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.TrafficConfigurationData>()))
            {
                if (!cfgQ.IsEmptyIgnoreFilter)
                {
                    var cfg = cfgQ.GetSingleton<Game.Prefabs.TrafficConfigurationData>();
                    carWarnPrefab = cfg.m_CarConnectionNotification;
                    pedWarnPrefab = cfg.m_PedestrianConnectionNotification;
                    roadWarnPrefab = cfg.m_RoadConnectionNotification;
                }
            }
        }

        private bool HasBuildingConnectionWarning(
            Entity building, Entity carWarnPrefab, Entity pedWarnPrefab, Entity roadWarnPrefab)
        {
            if (carWarnPrefab == Entity.Null && pedWarnPrefab == Entity.Null && roadWarnPrefab == Entity.Null)
                return false;

            int carWarns = 0, pedWarns = 0, roadWarns = 0;
            CountConnectionIcons(building, carWarnPrefab, pedWarnPrefab, roadWarnPrefab, ref carWarns, ref pedWarns, ref roadWarns);
            return carWarns > 0 || pedWarns > 0 || roadWarns > 0;
        }

        private bool HasLiveBuildingRoad(Entity building)
        {
            Entity road = EntityManager.GetComponentData<Game.Buildings.Building>(building).m_RoadEdge;
            return IsLiveRefreshEntity(road) && EntityManager.HasComponent<Edge>(road);
        }

        private bool HasUnlinkedSpawnLocation(Entity building)
        {
            if (!EntityManager.HasBuffer<Game.Buildings.SpawnLocationElement>(building)) return false;
            var spawns = EntityManager.GetBuffer<Game.Buildings.SpawnLocationElement>(building, true);
            for (int i = 0; i < spawns.Length; i++)
            {
                Entity spawn = spawns[i].m_SpawnLocation;
                if (!IsLiveRefreshEntity(spawn) || !EntityManager.HasComponent<Game.Objects.SpawnLocation>(spawn) ||
                    !IsLiveRefreshEntity(EntityManager.GetComponentData<Game.Objects.SpawnLocation>(spawn).m_ConnectedLane1))
                    return true;
            }
            return false;
        }

        private void MarkBuildingSpawnLocationsUpdated(EntityCommandBuffer ecb, HashSet<Entity> marked, Entity building)
        {
            if (!EntityManager.HasBuffer<Game.Buildings.SpawnLocationElement>(building)) return;

            var spawns = EntityManager.GetBuffer<Game.Buildings.SpawnLocationElement>(building, true);
            for (int i = 0; i < spawns.Length; i++)
            {
                MarkEntityUpdated(ecb, marked, spawns[i].m_SpawnLocation);
            }
        }

        private void LogUndoRefreshDiagnostics()
        {
            if (m_UndoDiagBuildings.Count == 0) return;

            try
            {
                TryGetTrafficWarningPrefabs(out Entity carWarnPrefab, out Entity pedWarnPrefab, out Entity roadWarnPrefab);

                int matchedBuildings = 0;
                int noRoadEdge = 0;
                int unlinkedSpawns = 0;
                int connectedLinks = 0;
                int carWarns = 0;
                int pedWarns = 0;
                int roadWarns = 0;
                var seenLinkNodes = new HashSet<Entity>(32);

                foreach (Entity entity in m_UndoDiagBuildings)
                {
                    if (!IsLiveRefreshEntity(entity) || !EntityManager.HasComponent<Game.Buildings.Building>(entity))
                        continue;

                    matchedBuildings++;
                    if (!HasLiveBuildingRoad(entity)) noRoadEdge++;
                    if (EntityManager.HasBuffer<Game.Buildings.SpawnLocationElement>(entity))
                    {
                        var spawns = EntityManager.GetBuffer<Game.Buildings.SpawnLocationElement>(entity, true);
                        for (int s = 0; s < spawns.Length; s++)
                        {
                            Entity sl = spawns[s].m_SpawnLocation;
                            if (!IsLiveRefreshEntity(sl) || !EntityManager.HasComponent<Game.Objects.SpawnLocation>(sl))
                            {
                                unlinkedSpawns++;
                                continue;
                            }

                            Entity lane = EntityManager.GetComponentData<Game.Objects.SpawnLocation>(sl).m_ConnectedLane1;
                            if (!IsLiveRefreshEntity(lane))
                                unlinkedSpawns++;
                        }
                    }
                    connectedLinks += CountBuildingExternalLocalLinks(entity, seenLinkNodes);
                    CountConnectionIcons(entity, carWarnPrefab, pedWarnPrefab, roadWarnPrefab, ref carWarns, ref pedWarns, ref roadWarns);
                }

                StatusLogger.Write(
                    $"[State: undo-refresh-check, Operations: {string.Join(", ", m_UndoDiagOperations)}, Buildings: {matchedBuildings}, RestoredBld: {m_UndoDiagRestoredCount}, NeighborBld: {m_UndoDiagNeighborCount}, " +
                    $"StreetsRefreshed: {m_UndoDiagStreetsRefreshed}, LocalConnectNodes: {m_UndoDiagLocalConnectNodes}, ConnectedLinks: {connectedLinks}, " +
                    $"NoRoadEdge: {noRoadEdge}, UnlinkedSpawns: {unlinkedSpawns}, CarWarn: {carWarns}, PedWarn: {pedWarns}, RoadWarn: {roadWarns}]");
            }
            catch (Exception ex)
            {
                StatusLogger.Write($"[State: undo-refresh-check-error, Message: {ex.Message}]");
            }
            finally
            {
                m_UndoDiagBuildings.Clear();
                m_UndoDiagOperations.Clear();
            }
        }

        private void CountConnectionIcons(
            Entity root,
            Entity carWarnPrefab,
            Entity pedWarnPrefab,
            Entity roadWarnPrefab,
            ref int carWarns,
            ref int pedWarns,
            ref int roadWarns,
            int depth = 0)
        {
            if (EntityManager.HasBuffer<Game.Notifications.IconElement>(root))
            {
                var icons = EntityManager.GetBuffer<Game.Notifications.IconElement>(root, true);
                for (int i = 0; i < icons.Length; i++)
                {
                    Entity icon = icons[i].m_Icon;
                    if (icon == Entity.Null || !EntityManager.Exists(icon) || !EntityManager.HasComponent<PrefabRef>(icon)) continue;
                    Entity p = EntityManager.GetComponentData<PrefabRef>(icon).m_Prefab;
                    if (p == carWarnPrefab) carWarns++;
                    else if (p == pedWarnPrefab) pedWarns++;
                    else if (p == roadWarnPrefab) roadWarns++;
                }
            }
            if (EntityManager.HasBuffer<Game.Net.SubNet>(root))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity sn = subNets[i].m_SubNet;
                    if (sn == Entity.Null || !EntityManager.Exists(sn) || !EntityManager.HasBuffer<Game.Notifications.IconElement>(sn)) continue;
                    var icons = EntityManager.GetBuffer<Game.Notifications.IconElement>(sn, true);
                    for (int k = 0; k < icons.Length; k++)
                    {
                        Entity icon = icons[k].m_Icon;
                        if (icon == Entity.Null || !EntityManager.Exists(icon) || !EntityManager.HasComponent<PrefabRef>(icon)) continue;
                        Entity p = EntityManager.GetComponentData<PrefabRef>(icon).m_Prefab;
                        if (p == carWarnPrefab) carWarns++;
                        else if (p == pedWarnPrefab) pedWarns++;
                        else if (p == roadWarnPrefab) roadWarns++;
                    }
                }
            }
            if (depth == 0 && EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (IsLiveRefreshEntity(upg))
                    {
                        CountConnectionIcons(upg, carWarnPrefab, pedWarnPrefab, roadWarnPrefab, ref carWarns, ref pedWarns, ref roadWarns, depth + 1);
                    }
                }
            }
        }
    }

}
