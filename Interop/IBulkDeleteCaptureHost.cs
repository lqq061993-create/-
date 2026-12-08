using System;
using System.Collections.Generic;
using Unity.Entities;

namespace UndoLastAction
{
    internal interface IBulkDeleteCaptureHost
    {
        (bool canRecord, bool isBusy, bool isPaused, string unavailableReason) QueryStatus(World world);
        (bool isPartial, int capturedEst, int uncapturedEst, int[] uncapturedByCat6, string reason) Preflight(
            World world, EntityManager manager, string operation, int revision, IReadOnlyCollection<Entity> selectionRoots,
            IReadOnlyCollection<Entity> plannedSubmitted, IReadOnlyCollection<Entity> plannedAffected, bool underground);
        (bool ok, string ticketId, bool isPartial, int captured, int uncaptured, string error) BeginCapture(
            World world, EntityManager manager, string operation, int revision, IReadOnlyCollection<Entity> plannedSubmitted,
            IReadOnlyCollection<Entity> plannedAffected, bool underground);
        void RecordBatch(World world, string ticketId, int batchSequence, IReadOnlyCollection<Entity> submitted);
        (bool pushedHistory, int capturedTotal, int uncapturedTotal) FinalizeCapture(
            World world, string ticketId, int batchCount, string reason);
        void NotifyReset(World world, string ticketId, string reason);
        void SetExternalBusyQuery(Func<World, bool> query);
    }
}
