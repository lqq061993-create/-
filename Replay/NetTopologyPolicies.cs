using System;
using System.Collections.Generic;
using Unity.Entities;

namespace UndoLastAction
{
    internal enum OwnerMatchStatus
    {
        Unique,
        Ambiguous,
        NotFound,
        OccupiedBefore,
    }

    internal struct OwnerCandidate
    {
        internal int Slot;
        internal float X;
        internal float Y;
        internal float Z;
        internal float QX;
        internal float QY;
        internal float QZ;
        internal float QW;
        internal bool PreExisting;
    }

    /// <summary>
    /// Resolves the host an undo should attach sub-objects to. Attachment is only allowed when the
    /// pose resolves to exactly one entity that this undo created: several matches (a same-prefab
    /// building standing on the same spot) and a pose that was already occupied before the undo
    /// step both refuse, because attaching there would graft upgrades onto somebody else's building.
    /// </summary>
    internal static class OwnerMatchPolicy
    {
        internal const float PositionTolerance = 0.05f;
        internal const float RotationTolerance = 0.9995f;

        internal static OwnerMatchStatus Resolve(
            OwnerCandidate[] candidates,
            int count,
            float x,
            float y,
            float z,
            float qx,
            float qy,
            float qz,
            float qw,
            out int slot,
            out int matches)
        {
            slot = -1;
            matches = 0;
            if (candidates == null || count <= 0)
            {
                return OwnerMatchStatus.NotFound;
            }

            int limit = count < candidates.Length ? count : candidates.Length;
            int firstMatch = -1;
            for (int i = 0; i < limit; i++)
            {
                OwnerCandidate candidate = candidates[i];
                float dx = candidate.X - x;
                float dy = candidate.Y - y;
                float dz = candidate.Z - z;
                if (dx * dx + dy * dy + dz * dz > PositionTolerance * PositionTolerance)
                {
                    continue;
                }

                float dot = candidate.QX * qx + candidate.QY * qy + candidate.QZ * qz + candidate.QW * qw;
                if (dot < 0f) dot = -dot;
                if (dot < RotationTolerance)
                {
                    continue;
                }

                matches++;
                if (firstMatch < 0)
                {
                    firstMatch = i;
                }
            }

            if (matches == 0)
            {
                return OwnerMatchStatus.NotFound;
            }

            if (matches > 1)
            {
                return OwnerMatchStatus.Ambiguous;
            }

            if (candidates[firstMatch].PreExisting)
            {
                return OwnerMatchStatus.OccupiedBefore;
            }

            // The slot is an index into the (already compacted) candidate array this method was given,
            // so the caller can dereference it directly. OwnerCandidate.Slot is the candidate's index in
            // the unfiltered source list and is only its own payload, never a position here.
            slot = firstMatch;
            return OwnerMatchStatus.Unique;
        }
    }

    /// <summary>Whether a rebuilt network segment still joins the junctions it was captured on.</summary>
    internal enum NetLinkStatus
    {
        Reconnected,
        ReconnectedReversed,
        Moved,
        ForeignSplice,

        /// <summary>The junction's edge identities were never recorded, or cannot be read now.</summary>
        IdentityUnknown,

        /// <summary>An edge that was not recorded now meets the junction, or an edge changed version.</summary>
        IdentityChanged,
    }

    /// <summary>
    /// Verifies a restored segment against the endpoints recorded before the demolition. A segment
    /// that ends somewhere else, or that picked up a neighbour the original did not have, is
    /// reported instead of being counted as a clean reconnect.
    /// </summary>
    internal static class NetConnectivityPolicy
    {
        internal const float EndpointTolerance = 0.5f;

        internal static NetLinkStatus Evaluate(
            float recordedStartX,
            float recordedStartZ,
            float recordedEndX,
            float recordedEndZ,
            float actualStartX,
            float actualStartZ,
            float actualEndX,
            float actualEndZ,
            int recordedAdjacentEdges,
            int actualAdjacentEdges,
            float tolerance)
        {
            if (tolerance <= 0f) tolerance = EndpointTolerance;

            bool forward = Near(recordedStartX, recordedStartZ, actualStartX, actualStartZ, tolerance) &&
                           Near(recordedEndX, recordedEndZ, actualEndX, actualEndZ, tolerance);
            bool reversed = Near(recordedStartX, recordedStartZ, actualEndX, actualEndZ, tolerance) &&
                            Near(recordedEndX, recordedEndZ, actualStartX, actualStartZ, tolerance);

            if (!forward && !reversed)
            {
                return NetLinkStatus.Moved;
            }

            // The shape is right but the junction gained a neighbour that the capture did not have:
            // the segment was spliced into a road that changed while it was gone.
            if (actualAdjacentEdges > recordedAdjacentEdges)
            {
                return NetLinkStatus.ForeignSplice;
            }

            return reversed ? NetLinkStatus.ReconnectedReversed : NetLinkStatus.Reconnected;
        }

        /// <summary>
        /// Checks one endpoint on its own, for a segment that is being rebuilt after its own edge was
        /// removed. Because the capture count still included that edge, a junction that is back at or
        /// above its recorded count has been re-linked by something else, and rebuilding this segment
        /// would double the connection.
        /// </summary>
        internal static NetLinkStatus EvaluateEndpoint(
            float recordedX,
            float recordedZ,
            float actualX,
            float actualZ,
            int recordedAdjacentEdges,
            int actualAdjacentEdges,
            float tolerance)
        {
            if (tolerance <= 0f) tolerance = EndpointTolerance;

            if (!Near(recordedX, recordedZ, actualX, actualZ, tolerance))
            {
                return NetLinkStatus.Moved;
            }

            if (recordedAdjacentEdges >= 0 && actualAdjacentEdges >= recordedAdjacentEdges)
            {
                return NetLinkStatus.ForeignSplice;
            }

            return NetLinkStatus.Reconnected;
        }

        /// <summary>
        /// The same endpoint check, against the identities of the edges that met the junction. A count
        /// cannot tell a junction nobody touched from one that lost its edges and was re-linked by
        /// something else: two edges meeting a node are two edges meeting a node, whatever they are.
        /// So when the capture recorded which edges met the node, the junction is accepted only if
        /// every edge meeting it now is one of those, by index and version.
        ///
        /// A recorded edge that is merely gone is not held against the segment: siblings deleted in
        /// the same demolition are gone by design, and their absence splices nothing. An unrecorded
        /// newcomer is refused, because a road attached there after the capture is exactly the case
        /// this check exists for.
        /// </summary>
        internal static NetLinkStatus EvaluateEndpoint(
            float recordedX,
            float recordedZ,
            float actualX,
            float actualZ,
            Entity[] recordedLinkIds,
            Entity[] actualLinkIds,
            int recordedAdjacentEdges,
            int actualAdjacentEdges,
            float tolerance)
        {
            if (tolerance <= 0f) tolerance = EndpointTolerance;

            if (!Near(recordedX, recordedZ, actualX, actualZ, tolerance))
            {
                return NetLinkStatus.Moved;
            }

            // Nothing to compare against: the capture could not read the junction, or it cannot be
            // read now. Either way this endpoint is unproven and is not counted as reconnected.
            if (recordedLinkIds == null || actualLinkIds == null)
            {
                return NetLinkStatus.IdentityUnknown;
            }

            // Reject on counts before walking identities: more edges than the capture included the
            // segment's own one means at least one newcomer, whatever its identity turns out to be.
            if (recordedAdjacentEdges >= 0 && actualAdjacentEdges > recordedAdjacentEdges)
            {
                return NetLinkStatus.IdentityChanged;
            }

            for (int i = 0; i < actualLinkIds.Length; i++)
            {
                if (!ContainsLink(recordedLinkIds, actualLinkIds[i]))
                {
                    return NetLinkStatus.IdentityChanged;
                }
            }

            return NetLinkStatus.Reconnected;
        }

        /// <summary>
        /// Compares index and version explicitly instead of relying on <c>Entity.Equals</c>: entity
        /// identity is both halves, and a caller that compares only one would accept a recycled slot.
        /// </summary>
        private static bool ContainsLink(Entity[] links, Entity candidate)
        {
            for (int i = 0; i < links.Length; i++)
            {
                if (links[i].Index == candidate.Index && links[i].Version == candidate.Version)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool Near(float ax, float az, float bx, float bz, float tolerance)
        {
            float dx = ax - bx;
            float dz = az - bz;
            return dx * dx + dz * dz <= tolerance * tolerance;
        }
    }

    /// <summary>
    /// Junction verdicts taken once, before an undo emits anything, and reused for every later batch of
    /// the same snapshot. Re-reading the junctions per batch would make a segment's own siblings - edges
    /// this same undo has just rebuilt - look like unrecorded newcomers, so a network restored over
    /// several batches would lose every segment after the first one in each batch.
    ///
    /// The verdict keeps the four outcomes the rebuild has to tell apart: reusable (Reconnected /
    /// ReconnectedReversed), identity unknown, identity changed, and junction moved.
    /// </summary>
    internal sealed class NetVerdictCache
    {
        private readonly NetLinkStatus[] m_Start;
        private readonly NetLinkStatus[] m_End;

        internal NetVerdictCache(int count)
        {
            if (count < 0) count = 0;
            m_Start = new NetLinkStatus[count];
            m_End = new NetLinkStatus[count];
            for (int i = 0; i < count; i++)
            {
                // An entry that was never written must not read as "reusable": unfilled means unproven.
                m_Start[i] = NetLinkStatus.IdentityUnknown;
                m_End[i] = NetLinkStatus.IdentityUnknown;
            }
        }

        internal int Count => m_Start.Length;

        internal void Set(int index, NetLinkStatus start, NetLinkStatus end)
        {
            if (index < 0 || index >= m_Start.Length) return;
            m_Start[index] = start;
            m_End[index] = end;
        }

        internal bool TryGet(int index, out NetLinkStatus start, out NetLinkStatus end)
        {
            start = NetLinkStatus.IdentityUnknown;
            end = NetLinkStatus.IdentityUnknown;
            if (index < 0 || index >= m_Start.Length) return false;
            start = m_Start[index];
            end = m_End[index];
            return true;
        }

        internal static bool AllowsRebuild(NetLinkStatus status) =>
            status == NetLinkStatus.Reconnected || status == NetLinkStatus.ReconnectedReversed;

        /// <summary>True when the refusal is about which edges meet the junction, not about where it is.</summary>
        internal static bool IsIdentityRefusal(NetLinkStatus status) =>
            status == NetLinkStatus.IdentityUnknown || status == NetLinkStatus.IdentityChanged || status == NetLinkStatus.ForeignSplice;
    }

    /// <summary>
    /// Whether the lanes of a road may be treated as coming back with that road.
    ///
    /// The game keeps no lane identity: a lane is an entity whose reference lives in the road's
    /// <c>SubLane</c> buffer and dies with the road, so the entity that comes back is a new one and
    /// there is nothing to compare it against. What can be read is the ownership relation, where a lane
    /// names a road as its <c>Owner</c>, and that is only recorded for some networks. So this never
    /// claims to recognise a lane: it refuses a segment one of whose lanes names another road, refuses
    /// one whose counts could not be read, and otherwise leaves the decision to the junction evidence
    /// <see cref="NetConnectivityPolicy"/> already requires. Lanes that name nobody are not treated as
    /// evidence against the road, because that would refuse every network the game leaves unowned.
    /// </summary>
    internal enum LaneOwnershipStatus
    {
        /// <summary>Every captured lane named this road as its owner: rebuild and let lanes regenerate.</summary>
        RegeneratesWithRoad = 0,

        /// <summary>The lane counts could not be read, so nothing about the lanes can be asserted.</summary>
        MissingEvidence = 1,

        /// <summary>A captured lane says it belongs to another road: rebuilding would take it over.</summary>
        UnconfirmedOwnership = 2,

        /// <summary>
        /// The lanes carry no owner at all, which is what the game does for most networks. There is
        /// therefore nothing to confirm or contradict, and the junction evidence alone decides.
        /// </summary>
        NoOwnershipRecorded = 3,
    }

    internal static class LaneOwnershipPolicy
    {
        internal const int UnknownLaneCount = -1;

        /// <summary>
        /// <paramref name="laneCount"/> is how many lanes the road had at capture
        /// (<see cref="UnknownLaneCount"/> when it could not be read), <paramref name="laneOwned"/>
        /// how many named this road as their owner, and <paramref name="laneForeign"/> how many named
        /// some other road. Only a positive claim of another owner refuses the rebuild: a lane that
        /// names nobody is not evidence against this road.
        /// </summary>
        internal static LaneOwnershipStatus Decide(int laneCount, int laneOwned, int laneForeign)
        {
            if (laneCount < 0 || laneOwned < 0 || laneForeign < 0)
            {
                return LaneOwnershipStatus.MissingEvidence;
            }

            if (laneForeign > 0)
            {
                return LaneOwnershipStatus.UnconfirmedOwnership;
            }

            // A path with no lanes is a complete answer, not a missing one.
            if (laneCount == 0 || laneOwned >= laneCount)
            {
                return LaneOwnershipStatus.RegeneratesWithRoad;
            }

            return LaneOwnershipStatus.NoOwnershipRecorded;
        }

        /// <summary>
        /// Whether the road may be rebuilt. Unreadable counts and a lane that belongs elsewhere both
        /// refuse; lanes that name nobody fall back to the junction evidence, which the caller has
        /// already required, because refusing them would remove every road the game keeps no owner for.
        /// </summary>
        internal static bool AllowsRebuild(int laneCount, int laneOwned, int laneForeign)
        {
            LaneOwnershipStatus status = Decide(laneCount, laneOwned, laneForeign);
            return status == LaneOwnershipStatus.RegeneratesWithRoad ||
                   status == LaneOwnershipStatus.NoOwnershipRecorded;
        }
    }

    /// <summary>
    /// Refuses a restore whose lot is already taken by something else, so an undo never stacks a
    /// building on top of a replacement that grew back in the meantime.
    /// </summary>
    internal static class OccupancyPolicy
    {
        internal const float OverlapRadius = 2f;

        /// <summary>
        /// Returns the index of the first occupant that overlaps the planned position, or -1.
        /// </summary>
        internal static int FirstConflict(
            float x,
            float z,
            float radius,
            float[] xs,
            float[] zs,
            int count,
            int skipIndex)
        {
            if (xs == null || zs == null || count <= 0)
            {
                return -1;
            }

            if (radius <= 0f) radius = OverlapRadius;
            float limit = radius * radius;
            int max = count;
            if (max > xs.Length) max = xs.Length;
            if (max > zs.Length) max = zs.Length;
            for (int i = 0; i < max; i++)
            {
                if (i == skipIndex) continue;
                float dx = xs[i] - x;
                float dz = zs[i] - z;
                if (dx * dx + dz * dz <= limit)
                {
                    return i;
                }
            }

            return -1;
        }
    }
}
