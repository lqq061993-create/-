using System;
using System.Collections.Generic;
using Unity.Entities;

namespace UndoLastAction
{
    internal sealed class BulkDeleteCaptureHost : IBulkDeleteCaptureHost
    {
        private readonly World m_World;
        private readonly ulong m_Sequence;
        private readonly GlobalUndoManager m_History;
        private readonly SnapshotReplay m_Capture = new SnapshotReplay();
        private readonly Func<bool> m_CanRecord;
        private readonly Func<bool> m_ReplayBusy;
        private readonly Func<bool> m_ReplayPaused;
        private readonly HashSet<int> m_Batches = new HashSet<int>();
        private HashSet<Entity> m_PlannedSubmitted;
        private string m_Ticket;
        private string m_Operation;
        private Func<World, bool> m_ExternalBusy;
        private bool m_Disposed;
        private int m_LastSubmissionFrame = -1;

        internal BulkDeleteCaptureHost(World world, GlobalUndoManager history,
            Func<bool> canRecord, Func<bool> replayBusy, Func<bool> replayPaused)
        {
            m_World = world;
            m_Sequence = world.SequenceNumber;
            m_History = history;
            m_CanRecord = canRecord;
            m_ReplayBusy = replayBusy;
            m_ReplayPaused = replayPaused;
        }

        private bool IsCurrent(World world) => !m_Disposed && world != null && world.IsCreated &&
                                               ReferenceEquals(world, m_World) && world.SequenceNumber == m_Sequence;

        internal bool BlocksReplay => m_Ticket != null || ExternalBusy();
        internal bool IsSubmitting => BlocksReplay || m_LastSubmissionFrame == UnityEngine.Time.frameCount;

        public (bool canRecord, bool isBusy, bool isPaused, string unavailableReason) QueryStatus(World world)
        {
            if (!IsCurrent(world)) return (false, false, false, "UndoWrongWorld");
            bool paused = m_ReplayPaused();
            bool busy = m_ReplayBusy() || paused || m_Ticket != null;
            bool available = m_CanRecord() && !busy;
            return (available, busy, paused, available ? string.Empty : busy ? "UndoBusy" : "UndoUnavailable");
        }

        public (bool isPartial, int capturedEst, int uncapturedEst, int[] uncapturedByCat6, string reason) Preflight(
            World world, EntityManager manager, string operation, int revision, IReadOnlyCollection<Entity> selectionRoots,
            IReadOnlyCollection<Entity> plannedSubmitted, IReadOnlyCollection<Entity> plannedAffected, bool underground)
        {
            var status = QueryStatus(world);
            if (!status.canRecord) return (false, 0, 0, new int[6], status.unavailableReason);
            if (!world.EntityManager.Equals(manager) || plannedSubmitted == null || plannedSubmitted.Count == 0)
                return (false, 0, 0, new int[6], "UndoInvalidCapture");
            var estimate = new SnapshotReplay();
            bool partial = estimate.PrepareBatchedCapture(manager, CreatePlan(null, plannedSubmitted, plannedAffected));
            var coverage = estimate.GetPreparedCoverage();
            UndoCategoryCounts missed = coverage.uncaptured;
            return (partial || missed.Total > 0, coverage.captured, missed.Total,
                new[] { missed.Buildings, missed.Networks, missed.Areas, missed.Trees, missed.Props, missed.Decals }, string.Empty);
        }

        public (bool ok, string ticketId, bool isPartial, int captured, int uncaptured, string error) BeginCapture(
            World world, EntityManager manager, string operation, int revision, IReadOnlyCollection<Entity> plannedSubmitted,
            IReadOnlyCollection<Entity> plannedAffected, bool underground)
        {
            var status = QueryStatus(world);
            if (!status.canRecord) return (false, null, false, 0, 0, status.unavailableReason);
            if (!world.EntityManager.Equals(manager) || plannedSubmitted == null || plannedSubmitted.Count == 0)
                return (false, null, false, 0, 0, "UndoInvalidCapture");

            // City2.UndoBridge.v1 carries the view in its last argument. BulkDelete decides
            // whether to submit or release this frozen ticket after seeing partial coverage.
            DeletionPlan plan = CreatePlan(null, plannedSubmitted, plannedAffected);
            bool partial = m_Capture.PrepareBatchedCapture(manager, plan);
            var coverage = m_Capture.GetPreparedCoverage();
            partial |= coverage.uncaptured.Total > 0;

            m_History.FlushOpenStroke();
            m_PlannedSubmitted = plan.Submitted;
            m_Operation = string.IsNullOrEmpty(operation) ? "Bulk Delete" : operation;
            m_Ticket = Guid.NewGuid().ToString("N");
            return (true, m_Ticket, partial, coverage.captured, coverage.uncaptured.Total, string.Empty);
        }

        public void RecordBatch(World world, string ticketId, int batchSequence, IReadOnlyCollection<Entity> submitted)
        {
            if (!Matches(world, ticketId) || submitted == null || submitted.Count == 0 ||
                batchSequence < 0 || !m_Batches.Add(batchSequence)) return;

            m_LastSubmissionFrame = UnityEngine.Time.frameCount;
            var confirmed = new HashSet<Entity>(submitted);
            var roots = new HashSet<Entity>(confirmed);
            roots.IntersectWith(m_PlannedSubmitted);
            m_Capture.RecordSubmittedBatch(world.EntityManager, CreatePlan(roots, confirmed, null), frozenOnly: true);
        }

        public (bool pushedHistory, int capturedTotal, int uncapturedTotal) FinalizeCapture(
            World world, string ticketId, int batchCount, string reason)
        {
            if (!Matches(world, ticketId)) return default;
            SnapshotReplay.DetachedSnapshot snapshot = m_Capture.FinalizeDeferredCaptureDetached();
            string operation = m_Operation;
            ClearTicket();
            if (snapshot == null) return default;
            snapshot.OperationId = ticketId;
            m_History.PushBulkDelete(snapshot, operation);
            return (snapshot.TotalCount > 0, snapshot.TotalCount, snapshot.NotCaptured.Total);
        }

        public void NotifyReset(World world, string ticketId, string reason)
        {
            if (IsCurrent(world) && (string.IsNullOrEmpty(ticketId) || Matches(world, ticketId))) ClearTicket();
        }

        public void SetExternalBusyQuery(Func<World, bool> query)
        {
            if (!m_Disposed) m_ExternalBusy = query;
        }

        internal void Reset()
        {
            ClearTicket();
            m_LastSubmissionFrame = -1;
        }

        internal void Dispose()
        {
            Reset();
            m_ExternalBusy = null;
            m_Disposed = true;
        }

        private bool Matches(World world, string ticketId) =>
            IsCurrent(world) && m_Ticket != null && string.Equals(ticketId, m_Ticket, StringComparison.Ordinal);

        private bool ExternalBusy()
        {
            try { return m_ExternalBusy?.Invoke(m_World) == true; }
            catch (Exception) { return true; }
        }

        private void ClearTicket()
        {
            m_Ticket = null;
            m_Operation = null;
            m_PlannedSubmitted = null;
            m_Batches.Clear();
            m_Capture.DiscardPreparedCapture();
        }

        private static DeletionPlan CreatePlan(IEnumerable<Entity> roots, IEnumerable<Entity> submitted, IEnumerable<Entity> affected)
        {
            var confirmed = submitted == null ? new HashSet<Entity>() : new HashSet<Entity>(submitted);
            var approvedRoots = roots == null ? new HashSet<Entity>(confirmed) : new HashSet<Entity>(roots);
            var touched = affected == null ? confirmed : new HashSet<Entity>(affected);
            return new DeletionPlan(approvedRoots, confirmed, new HashSet<Entity>(), touched, touched);
        }
    }
}
