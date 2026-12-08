using System;
using System.Collections.Generic;
using Game;
using Unity.Entities;
using Unity.Mathematics;
using UndoLastAction;

internal static partial class HarnessProgram
{
    private static void ScenarioPackagedBridgePartialCapture()
    {
        var world = new World();
        var em = world.EntityManager;
        var history = new GlobalUndoManager();
        var host = new BulkDeleteCaptureHost(world, history, () => true, () => false, () => false);
        UndoBridgePublisher.Publish(host);
        try
        {
            Entity prefab = MakeObjectPrefab(em, 10000);
            int limit = SnapshotReplay.MaxEntitiesPerSnapshot;
            var plannedSubmitted = new Entity[limit + 2];
            for (int i = 0; i < plannedSubmitted.Length - 1; i++)
                plannedSubmitted[i] = MakeStaticObject(em, 10001 + i, prefab, float3.zero);
            var child = MakeStaticObject(em, 29999, prefab, float3.zero);
            em.AddComponentData(child, new Game.Common.Owner { m_Owner = plannedSubmitted[0] });
            plannedSubmitted[limit + 1] = child;
            var affectedOnly = MakeStaticObject(em, 30000, prefab, float3.zero);
            var plannedAffected = new List<Entity>(plannedSubmitted) { affectedOnly };

            var table = (Dictionary<string, Delegate>)AppDomain.CurrentDomain.GetData(UndoBridgePublisher.Key);
            var preflight = (Func<World, EntityManager, string, int, IReadOnlyCollection<Entity>, IReadOnlyCollection<Entity>,
                IReadOnlyCollection<Entity>, bool, (bool, int, int, int[], string)>)table["preflight"];
            var begin = (Func<World, EntityManager, string, int, IReadOnlyCollection<Entity>, IReadOnlyCollection<Entity>,
                bool, (bool ok, string ticket, bool partial, int captured, int uncaptured, string error)>)table["beginCapture"];
            var estimate = preflight(world, em, "estimate", 17, new[] { plannedSubmitted[0] }, plannedSubmitted, plannedAffected, false);
            Check(estimate.Item1 && estimate.Item2 == limit && estimate.Item3 == 1 && estimate.Item4[5] == 1,
                "scenario 62: preflight excludes affected-only assets and owned child records at the coverage limit");

            var ground = begin(world, em, "ground", 17, plannedSubmitted, plannedAffected, false);
            Check(ground.ok && ground.partial && ground.captured == limit && ground.uncaptured == 1,
                "scenario 62: packaged ground call can freeze a partial ticket");
            host.RecordBatch(world, ground.ticket, 0, plannedAffected);
            var result = host.FinalizeCapture(world, ground.ticket, 1, "confirmed");
            Check(result.pushedHistory && result.capturedTotal == limit && result.uncapturedTotal == 1,
                "scenario 62: confirmation settles the original ticket and excludes the affected-only asset");

            var underground = begin(world, em, "underground", 18, plannedSubmitted, plannedAffected, true);
            Check(underground.ok && underground.partial && underground.captured == ground.captured &&
                underground.uncaptured == ground.uncaptured, "scenario 62: underground flag has no effect on approval");
            host.NotifyReset(world, underground.ticket, "cancelled");
            Check(!host.BlocksReplay && !host.FinalizeCapture(world, underground.ticket, 0, "cancelled").pushedHistory &&
                history.HistoryDepth == 1, "scenario 62: cancellation discards a partial ticket without altering history");
        }
        finally
        {
            UndoBridgePublisher.Unpublish(host);
        }
    }

    private static void ScenarioUiUnavailableReset()
    {
        var world = new World();
        var replay = world.GetOrCreateSystemManaged<UndoReplaySystem>();
        var ui = world.GetOrCreateSystemManaged<UndoUISystem>();
        replay.CreateForTest();
        ui.CreateForTest();
        try
        {
            replay.Tools.actionMode = GameMode.Game;
            var em = world.EntityManager;
            Entity prefab = MakeObjectPrefab(em, 30100);
            Entity prop = MakeStaticObject(em, 30101, prefab, float3.zero);
            replay.History.PushBulkDelete(replay.Snapshots.CaptureDetachedSnapshot(em, Cascade.Plan(em, new[] { prop })));
            ui.UpdateForTest();
            ((Colossal.UI.Binding.TriggerBinding)ui.Bindings["toggleGlobalUndoPanel"]).Invoke();
            ((Colossal.UI.Binding.TriggerBinding<bool>)ui.Bindings["setInputBlocked"]).Invoke(true);
            Check(ui.Value<bool>("canUndo") && ui.Value<bool>("globalUndoPanelOpen") &&
                ui.Value<string>("globalUndoHistoryJson") != "[]" && replay.InputBlocked,
                "scenario 63: live city publishes history, controls and focus");

            replay.Tools.actionMode = GameMode.None;
            ui.UpdateForTest();
            Check(!ui.Value<bool>("canUse") && !ui.Value<bool>("canUndo") && !ui.Value<bool>("globalUndoPanelOpen"),
                "scenario 63: leaving the city closes the panel and disables controls");
            Check(ui.Value<string>("globalUndoHistoryJson") == "[]" && ui.Value<int>("undoHistoryDepth") == 0 &&
                ui.Value<int>("undoNextCount") == 0 && !replay.InputBlocked,
                "scenario 63: leaving the city clears the published history and focus state");
        }
        finally
        {
            replay.DestroyForTest();
        }
    }
}
