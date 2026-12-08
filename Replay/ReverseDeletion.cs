using System.Collections.Generic;
using System.Text;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Routes;
using Game.Vehicles;
using Unity.Entities;

namespace UndoLastAction
{
    /// <summary>
    /// Deterministic entity order. An index alone is not a stable identity: the game reuses the index
    /// of a destroyed entity, so index plus version is the pair that identifies one entity, and ordering
    /// by both turns every hash-set walk into a repeatable sequence: the same selection produces the
    /// same plan, the same command buffer and the same interrupted remainder every time.
    /// </summary>
    internal static class EntityOrder
    {
        internal sealed class IndexComparer : IComparer<Entity>
        {
            public int Compare(Entity a, Entity b)
            {
                int byIndex = a.Index.CompareTo(b.Index);
                return byIndex != 0 ? byIndex : a.Version.CompareTo(b.Version);
            }
        }

        internal static readonly IComparer<Entity> ByIndex = new IndexComparer();

        internal static List<Entity> Sorted(IEnumerable<Entity> source)
        {
            var list = new List<Entity>();
            if (source == null)
            {
                return list;
            }

            foreach (Entity entity in source)
            {
                list.Add(entity);
            }

            list.Sort(ByIndex);
            return list;
        }
    }


    internal sealed class DeletionPlan
    {
        internal readonly HashSet<Entity> Roots;
        internal readonly HashSet<Entity> Submitted;
        internal readonly HashSet<Entity> Neighbors;
        internal readonly HashSet<Entity> Affected;
        internal readonly HashSet<Entity> StructuralAffected;

        // NOTE: only the five-argument constructor is defined on purpose.
        // Convenience overloads that defaulted Roots to Submitted were removed: they made
        // Roots == Submitted, which re-introduced the undo double-capture regression
        // (structural sub-nets captured both as top-level networks and under their owner).

        internal DeletionPlan(
            HashSet<Entity> roots,
            HashSet<Entity> submitted,
            HashSet<Entity> neighbors,
            HashSet<Entity> affected,
            HashSet<Entity> structuralAffected,
            Dictionary<Entity, Entity> generatedChildOwners = null)
        {
            Roots = roots ?? submitted;
            Submitted = submitted;
            Neighbors = neighbors;
            Affected = affected;
            StructuralAffected = structuralAffected;
        }

    }

    internal static class Cascade
    {
        internal static DeletionPlan Plan(EntityManager em, IReadOnlyList<Entity> roots)
        {
            // The game expands owned networks and lanes in PostTool and Modification.
            // The closure below is monotone, so the submitted set does not depend on the order the
            // roots arrive in; sorting keeps the command buffer order stable as well, which is what
            // makes two identically shaped selections yield the same demolition plan.
            List<Entity> orderedRoots = EntityOrder.Sorted(roots);
            var toDelete = new HashSet<Entity>();
            var queue = new Queue<Entity>();
            for (int i = 0; i < orderedRoots.Count; i++)
            {
                TryEnqueueInitialRoot(em, orderedRoots[i], toDelete, queue);
            }
            while (queue.Count > 0)
            {
                Entity vehicle = queue.Dequeue();
                if (!em.HasBuffer<LayoutElement>(vehicle)) continue;
                DynamicBuffer<LayoutElement> layout = em.GetBuffer<LayoutElement>(vehicle, true);
                for (int i = 0; i < layout.Length; i++)
                    EnqueueIfEligible(em, layout[i].m_Vehicle, toDelete, queue);
            }
            var selectedNodes = new List<Entity>();
            List<Entity> plannedOrder = EntityOrder.Sorted(toDelete);
            for (int i = 0; i < plannedOrder.Count; i++)
            {
                if (em.HasComponent<Game.Net.Node>(plannedOrder[i])) selectedNodes.Add(plannedOrder[i]);
            }
            foreach (Entity node in selectedNodes) toDelete.Remove(node);

            var affected = EstimateAffected(em, toDelete, selectedNodes, out HashSet<Entity> structuralAffected,
                out Dictionary<Entity, Entity> generatedChildOwners);
            var protectedNodes = new List<Entity>();
            for (int i = 0; i < selectedNodes.Count; i++)
            {
                Entity node = selectedNodes[i];
                if (affected.Contains(node)) toDelete.Add(node);
                else protectedNodes.Add(node);
            }
            var submitted = new HashSet<Entity>(toDelete);
            List<Entity> structuralOrder = EntityOrder.Sorted(structuralAffected);
            for (int i = 0; i < structuralOrder.Count; i++)
            {
                Entity entity = structuralOrder[i];
                if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Deleted>(entity))
                {
                    continue;
                }

                if (em.HasComponent<Route>(entity))
                {
                    continue;
                }

                submitted.Add(entity);
            }

            var toUpdate = new HashSet<Entity>(protectedNodes);
            var nodesToScan = new HashSet<Entity>(protectedNodes);
            List<Entity> submittedOrder = EntityOrder.Sorted(submitted);
            for (int i = 0; i < submittedOrder.Count; i++)
            {
                Entity entity = submittedOrder[i];
                if (em.HasComponent<Edge>(entity))
                {
                    Edge edge = em.GetComponentData<Edge>(entity);
                    toUpdate.Add(edge.m_Start);
                    toUpdate.Add(edge.m_End);
                    nodesToScan.Add(edge.m_Start);
                    nodesToScan.Add(edge.m_End);
                }
                if (em.HasComponent<Game.Net.Node>(entity))
                {
                    // Node-only SubNets or LocalConnect nodes may be referenced by a surviving
                    // passing road's ConnectedNode buffer even when none of that road's edges
                    // are in submitted. Walk ConnectedEdge so the surviving road gets Updated.
                    nodesToScan.Add(entity);
                }
                if (em.HasComponent<Attached>(entity))
                    toUpdate.Add(em.GetComponentData<Attached>(entity).m_Parent);
                if (em.HasComponent<Game.Areas.Area>(entity) && em.HasComponent<Owner>(entity))
                {
                    Entity areaOwner = em.GetComponentData<Owner>(entity).m_Owner;
                    if (areaOwner != Entity.Null && em.Exists(areaOwner) &&
                        !em.HasComponent<Deleted>(areaOwner) && !submitted.Contains(areaOwner))
                    {
                        toUpdate.Add(areaOwner);
                    }
                }
            }
            var neighbors = EntityOrder.Sorted(nodesToScan);
            foreach (Entity node in neighbors)
            {
                if (node == Entity.Null || !em.Exists(node) || !em.HasBuffer<ConnectedEdge>(node)) continue;
                DynamicBuffer<ConnectedEdge> edges = em.GetBuffer<ConnectedEdge>(node, true);
                for (int i = 0; i < edges.Length; i++)
                {
                    Entity adjacent = edges[i].m_Edge;
                    if (adjacent != Entity.Null && em.Exists(adjacent) && !em.HasComponent<Deleted>(adjacent) && !submitted.Contains(adjacent))
                        toUpdate.Add(adjacent);
                }
            }

            return new DeletionPlan(toDelete, submitted, toUpdate, affected, structuralAffected, generatedChildOwners);
        }

        internal static void Submit(EntityManager em, EntityCommandBuffer commands, DeletionPlan plan, out int updatedCount)
        {
            List<Entity> submittedOrder = EntityOrder.Sorted(plan.Submitted);
            for (int i = 0; i < submittedOrder.Count; i++)
            {
                Entity entity = submittedOrder[i];
                if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Deleted>(entity))
                {
                    continue;
                }
                commands.RemoveComponent<Applied>(entity);
                commands.RemoveComponent<Created>(entity);
                commands.RemoveComponent<Updated>(entity);
                commands.AddComponent<Deleted>(entity);
            }

            updatedCount = 0;
            List<Entity> neighborOrder = EntityOrder.Sorted(plan.Neighbors);
            for (int i = 0; i < neighborOrder.Count; i++)
            {
                Entity entity = neighborOrder[i];
                if (entity == Entity.Null || !em.Exists(entity) || plan.Submitted.Contains(entity)
                    || em.HasComponent<Deleted>(entity) || em.HasComponent<Updated>(entity))
                    continue;

                commands.AddComponent<Updated>(entity);
                updatedCount++;
            }
        }

        private static HashSet<Entity> EstimateAffected(
            EntityManager em,
            HashSet<Entity> submitted,
            List<Entity> selectedNodes,
            out HashSet<Entity> structuralAffected,
            out Dictionary<Entity, Entity> generatedChildOwners)
        {
            generatedChildOwners = null;
            var toDelete = new HashSet<Entity>(submitted);
            var nodeCandidates = new Dictionary<Entity, bool>(selectedNodes.Count);
            foreach (Entity node in selectedNodes) nodeCandidates.Add(node, true);
            structuralAffected = new HashSet<Entity>();
            var queue = new Queue<(Entity Entity, bool Structural)>(submitted.Count);
            List<Entity> seedOrder = EntityOrder.Sorted(submitted);
            for (int i = 0; i < seedOrder.Count; i++)
            {
                Entity root = seedOrder[i];
                bool structural = !em.HasComponent<Moving>(root) && !em.HasComponent<Vehicle>(root) &&
                                  !em.HasComponent<Creature>(root);
                if (structural) structuralAffected.Add(root);
                queue.Enqueue((root, structural));
            }

            while (queue.Count > 0 || AdmitDisconnectedNodes(em, nodeCandidates, toDelete, structuralAffected, queue))
            {
                var entry = queue.Dequeue();
                Entity current = entry.Entity;
                bool isStructural = entry.Structural;
                if (current == Entity.Null || !em.Exists(current))
                {
                    continue;
                }

                if (em.HasBuffer<LayoutElement>(current))
                {
                    DynamicBuffer<LayoutElement> layout = em.GetBuffer<LayoutElement>(current, true);
                    for (int i = 0; i < layout.Length; i++)
                    {
                        EnqueueAffected(em, layout[i].m_Vehicle, isStructural, toDelete, structuralAffected, queue);
                    }
                }

                // SubElementDeleteSystem also deletes the owner's routes and vehicles.
                // Track them for total impact count, but mark them volatile so unpaused traffic churn
                // does not repeatedly invalidate pending confirmation.
                if (em.HasBuffer<SubRoute>(current))
                {
                    var routes = em.GetBuffer<SubRoute>(current, true);
                    for (int i = 0; i < routes.Length; i++)
                        EnqueueAffected(em, routes[i].m_Route, false, toDelete, structuralAffected, queue);
                }
                if (em.HasBuffer<OwnedVehicle>(current))
                {
                    var vehicles = em.GetBuffer<OwnedVehicle>(current, true);
                    for (int i = 0; i < vehicles.Length; i++)
                        EnqueueAffected(em, vehicles[i].m_Vehicle, false, toDelete, structuralAffected, queue);
                }

                if (em.HasBuffer<InstalledUpgrade>(current))
                {
                    DynamicBuffer<InstalledUpgrade> upgrades = em.GetBuffer<InstalledUpgrade>(current, true);
                    for (int i = 0; i < upgrades.Length; i++)
                    {
                        EnqueueAffected(em, upgrades[i].m_Upgrade, isStructural, toDelete, structuralAffected, queue);
                    }
                }

                if (em.HasBuffer<SubObject>(current))
                {
                    DynamicBuffer<SubObject> subObjects = em.GetBuffer<SubObject>(current, true);
                    bool isNetworkOwner = isStructural &&
                        (em.HasComponent<Edge>(current) || em.HasComponent<Game.Net.Node>(current));
                    bool isBuildingOrGeneratedOwner = isStructural &&
                        (em.HasComponent<Building>(current) || em.HasComponent<ServiceUpgrade>(current) ||
                         em.HasComponent<Extension>(current) ||
                         (generatedChildOwners != null && generatedChildOwners.ContainsKey(current)));
                    for (int i = 0; i < subObjects.Length; i++)
                    {
                        Entity child = subObjects[i].m_SubObject;
                        EnqueueAffected(em, child, isStructural, toDelete, structuralAffected, queue);
                        if (!toDelete.Contains(child)) continue;

                        if ((isNetworkOwner && em.HasComponent<Secondary>(child)) ||
                            (isBuildingOrGeneratedOwner && IsGeneratedBuildingSubObject(em, child)))
                        {
                            RecordGeneratedOwner(em, child, current, ref generatedChildOwners);
                        }
                    }
                }

                if (em.HasBuffer<SubArea>(current))
                {
                    DynamicBuffer<SubArea> subAreas = em.GetBuffer<SubArea>(current, true);
                    for (int i = 0; i < subAreas.Length; i++)
                    {
                        EnqueueAffected(em, subAreas[i].m_Area, isStructural, toDelete, structuralAffected, queue);
                    }
                }

                if (em.HasBuffer<SubLane>(current))
                {
                    DynamicBuffer<SubLane> subLanes = em.GetBuffer<SubLane>(current, true);
                    for (int i = 0; i < subLanes.Length; i++)
                    {
                        Entity lane = subLanes[i].m_SubLane;
                        EnqueueAffected(em, lane, isStructural, toDelete, structuralAffected, queue);
                        if (isStructural && toDelete.Contains(lane) && em.HasComponent<Lane>(lane))
                        {
                            RecordGeneratedOwner(em, lane, current, ref generatedChildOwners);
                        }
                    }
                }

                if (em.HasBuffer<SubNet>(current))
                {
                    DynamicBuffer<SubNet> subNets = em.GetBuffer<SubNet>(current, true);
                    for (int i = 0; i < subNets.Length; i++)
                    {
                        Entity subNet = subNets[i].m_SubNet;
                        if (subNet == Entity.Null || !em.Exists(subNet) || em.HasComponent<Deleted>(subNet))
                        {
                            continue;
                        }

                        if (em.HasComponent<Game.Net.Node>(subNet))
                        {
                            nodeCandidates.TryGetValue(subNet, out bool alreadyStructural);
                            nodeCandidates[subNet] = alreadyStructural || isStructural;
                        }
                        else
                        {
                            EnqueueAffected(em, subNet, isStructural, toDelete, structuralAffected, queue);
                        }
                    }
                }

            }

            return toDelete;
        }

        // Check nodes after the affected edges for this pass are known. An admitted node can add
        // another dependency, so repeat only if admitting a node added work.
        private static bool AdmitDisconnectedNodes(
            EntityManager em,
            Dictionary<Entity, bool> candidates,
            HashSet<Entity> affected,
            HashSet<Entity> structuralAffected,
            Queue<(Entity Entity, bool Structural)> queue)
        {
            // Sorted so an admission that changes what the next node may pull in cannot depend on
            // dictionary order: the same graph always admits the same nodes in the same order.
            var order = new List<Entity>(candidates.Count);
            foreach (var candidate in candidates) order.Add(candidate.Key);
            order.Sort(EntityOrder.ByIndex);
            for (int i = 0; i < order.Count; i++)
            {
                Entity node = order[i];
                bool structural = candidates[node];
                if ((!affected.Contains(node) || (structural && !structuralAffected.Contains(node))) &&
                    CanSafelyDeleteNode(em, node, affected))
                {
                    EnqueueAffected(em, node, structural, affected, structuralAffected, queue);
                }
            }
            return queue.Count > 0;
        }

        private static bool IsGeneratedBuildingSubObject(EntityManager em, Entity child) =>
            !em.HasComponent<Edge>(child) &&
            !em.HasComponent<Game.Net.Node>(child) &&
            !em.HasComponent<Game.Areas.Area>(child) &&
            !em.HasComponent<Building>(child) &&
            !em.HasComponent<ServiceUpgrade>(child) &&
            !em.HasComponent<Extension>(child) &&
            !em.HasComponent<Game.Objects.UniqueObject>(child) &&
            !em.HasComponent<Game.Objects.OutsideConnection>(child) &&
            !em.HasComponent<Game.Net.OutsideConnection>(child) &&
            !em.HasComponent<Game.Objects.ElectricityOutsideConnection>(child) &&
            !em.HasComponent<Game.Objects.WaterPipeOutsideConnection>(child);

        private static void RecordGeneratedOwner(EntityManager em, Entity child, Entity owner,
            ref Dictionary<Entity, Entity> generatedChildOwners)
        {
            if (child != owner && em.HasComponent<Owner>(child) &&
                em.GetComponentData<Owner>(child).m_Owner == owner)
            {
                (generatedChildOwners ??= new Dictionary<Entity, Entity>())[child] = owner;
            }
        }

        private static void EnqueueAffected(
            EntityManager em,
            Entity entity,
            bool structural,
            HashSet<Entity> toDelete,
            HashSet<Entity> structuralAffected,
            Queue<(Entity Entity, bool Structural)> queue)
        {
            if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Deleted>(entity))
            {
                return;
            }

            bool addedToDelete = toDelete.Add(entity);
            bool promotedToStructural = structural && structuralAffected.Add(entity);
            if (addedToDelete || promotedToStructural)
            {
                queue.Enqueue((entity, structural));
            }
        }

        private static Entity ResolveController(EntityManager em, Entity root)
        {
            if (root != Entity.Null && em.Exists(root) && em.HasComponent<Controller>(root))
            {
                Entity controller = em.GetComponentData<Controller>(root).m_Controller;
                if (controller != Entity.Null && em.Exists(controller) && !em.HasComponent<Deleted>(controller)) return controller;
            }
            return root;
        }

        private static void TryEnqueueInitialRoot(
            EntityManager em,
            Entity root,
            HashSet<Entity> toDelete,
            Queue<Entity> queue)
        {
            if (root == Entity.Null || !em.Exists(root) || em.HasComponent<Deleted>(root))
            {
                return;
            }

            root = ResolveController(em, root);

            if (toDelete.Add(root))
            {
                queue.Enqueue(root);
            }
        }

        private static void EnqueueIfEligible(
            EntityManager em,
            Entity entity,
            HashSet<Entity> toDelete,
            Queue<Entity> queue)
        {
            if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Deleted>(entity))
            {
                return;
            }

            if (toDelete.Add(entity))
            {
                queue.Enqueue(entity);
            }
        }

        private static bool CanSafelyDeleteNode(
            EntityManager em,
            Entity node,
            HashSet<Entity> toDelete)
        {
            if (!em.HasBuffer<ConnectedEdge>(node))
            {
                return true;
            }

            DynamicBuffer<ConnectedEdge> edges = em.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < edges.Length; i++)
            {
                Entity edge = edges[i].m_Edge;
                if (edge == Entity.Null || !em.Exists(edge))
                {
                    continue;
                }

                if (em.HasComponent<Deleted>(edge) || toDelete.Contains(edge))
                {
                    continue;
                }

                if (em.HasComponent<Edge>(edge))
                {
                    Edge edgeComp = em.GetComponentData<Edge>(edge);
                    if (edgeComp.m_Start == node || edgeComp.m_End == node)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

    }
}
