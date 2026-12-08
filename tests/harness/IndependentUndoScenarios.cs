using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game.Common;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using UndoLastAction;

internal static partial class HarnessProgram
{
    private static Entity MakeStaticObject(EntityManager em, int id, Entity prefab, float3 position, bool building = false)
    {
        Entity entity = em.Make(id);
        em.AddComponentData(entity, new Game.Prefabs.PrefabRef { m_Prefab = prefab });
        em.AddComponentData(entity, new Game.Objects.Object());
        em.AddComponentData(entity, new Game.Objects.Transform { m_Position = position, m_Rotation = quaternion.identity });
        if (building) em.AddComponentData(entity, new Game.Buildings.Building());
        return entity;
    }

    private static void ScenarioBridgeCapture()
    {
        var world = new World();
        var foreign = new World();
        var em = world.EntityManager;
        var history = new GlobalUndoManager();
        bool busy = false, paused = false;
        IBulkDeleteCaptureHost bridge = new BulkDeleteCaptureHost(world, history, () => true, () => busy, () => paused);
        UndoBridgePublisher.Publish((BulkDeleteCaptureHost)bridge);
        try
        {
            var table = (Dictionary<string, Delegate>)AppDomain.CurrentDomain.GetData(UndoBridgePublisher.Key);
            Check(table.Count == 8 && ((Func<int>)table["version"])() == 1, "scenario 54: exact v1 contract published");
            Entity prefab = MakeObjectPrefab(em, 7000);
            Entity first = MakeStaticObject(em, 7001, prefab, new float3(0, 0, 0));
            Entity second = MakeStaticObject(em, 7002, prefab, new float3(10, 0, 0));
            Entity third = MakeStaticObject(em, 7003, prefab, new float3(20, 0, 0));
            var all = new[] { first, second, third };
            var preflight = (Func<World, EntityManager, string, int, IReadOnlyCollection<Entity>,
                IReadOnlyCollection<Entity>, IReadOnlyCollection<Entity>, bool, (bool, int, int, int[], string)>)table["preflight"];
            Check(preflight(world, em, "fixture", 1, all, all, all, false).Item2 == 3, "scenario 54: preflight roots counted");
            var start = bridge.BeginCapture(world, em, "fixture", 1, all, all, false);
            Check(start.ok && start.captured == 3, "scenario 54: capture freezes before first write");
            Check(((BulkDeleteCaptureHost)bridge).IsSubmitting && ((BulkDeleteCaptureHost)bridge).BlocksReplay,
                "scenario 54: explicit capture suppresses native recording and replay");
            Check(!bridge.QueryStatus(foreign).canRecord && !bridge.FinalizeCapture(foreign, start.ticketId, 1, "foreign").pushedHistory,
                "scenario 54: a different world cannot settle this ticket");
            bridge.RecordBatch(world, start.ticketId, 0, new[] { first });
            bridge.RecordBatch(world, start.ticketId, 0, new[] { second });
            bridge.RecordBatch(world, start.ticketId, 1, new[] { third });
            var finalized = bridge.FinalizeCapture(world, start.ticketId, 2, "paused");
            Check(finalized.pushedHistory && finalized.capturedTotal == 2 && history.HistoryDepth == 1,
                "scenario 54: duplicate batch sequence and unsubmitted items do not enter history");

            start = bridge.BeginCapture(world, em, "fixture", 2, new[] { second }, new[] { second }, false);
            bridge.RecordBatch(world, start.ticketId, 0, new[] { second });
            Check(bridge.FinalizeCapture(world, start.ticketId, 1, "complete").pushedHistory && history.HistoryDepth == 2,
                "scenario 54: resuming a demolition settles a separate step");
            start = bridge.BeginCapture(world, em, "fixture", 3, all, all, false);
            Check(!bridge.FinalizeCapture(world, start.ticketId, 0, "empty").pushedHistory && history.HistoryDepth == 2,
                "scenario 54: empty tickets do not create a step");

            paused = true;
            Check(bridge.QueryStatus(world).isPaused && !bridge.BeginCapture(world, em, "fixture", 4, all, all, false).ok,
                "scenario 54: paused replay blocks bridge capture");
            paused = false;
            busy = true;
            Check(bridge.QueryStatus(world).isBusy && !bridge.BeginCapture(world, em, "fixture", 4, all, all, false).ok,
                "scenario 54: active replay blocks bridge capture");
            busy = false;
            bridge.SetExternalBusyQuery(_ => true);
            Check(((BulkDeleteCaptureHost)bridge).BlocksReplay, "scenario 54: external busy probe blocks replay");
        }
        finally
        {
            UndoBridgePublisher.Unpublish((BulkDeleteCaptureHost)bridge);
        }
        Check(AppDomain.CurrentDomain.GetData(UndoBridgePublisher.Key) == null && !bridge.QueryStatus(world).canRecord,
            "scenario 54: unloading invalidates the table and cached delegates");
    }

    private static void ScenarioCrossStepReplacement()
    {
        var world = new World();
        var em = world.EntityManager;
        var history = new GlobalUndoManager();
        var snapshots = new SnapshotReplay();
        var tool = new ToolSystem { activeTool = new ToolBaseSystem { toolID = "Object Tool" } };
        CreateGlobalUndoQueries(em, out var temps, out var zones, out _, out var created);
        Entity prefab = MakeObjectPrefab(em, 7020);
        Entity original = MakeStaticObject(em, 7021, prefab, new float3(4, 0, 3), building: true);
        em.AddComponentData(original, new Temp { m_Flags = TempFlags.Create });

        UnityEngine.Time.frameCount += 10;
        history.OnPreApply(em, tool, snapshots, temps, zones);
        history.OnPreApply(em, tool, snapshots, temps, zones);
        em.RemoveComponent<Temp>(original);
        em.AddComponentData(original, new Created());
        em.AddComponentData(original, new Applied());
        em.AddComponentData(original, new PseudoRandomSeed { m_Seed = 42 });
        history.OnPostApply(em, created);
        history.OnPostApply(em, created);
        history.FlushOpenStroke();
        Check(history.HistoryDepth == 1 && history.PeekTopTransaction().CreatedEntities.Count == 1, "scenario 55: duplicate callbacks coalesce");

        var bridge = new BulkDeleteCaptureHost(world, history, () => true, () => false, () => false);
        var roots = new[] { original };
        var ticket = bridge.BeginCapture(world, em, "fixture", 1, roots, roots, false);
        bridge.RecordBatch(world, ticket.ticketId, 0, roots);
        bridge.FinalizeCapture(world, ticket.ticketId, 1, "complete");
        em.DestroyEntity(original);
        Check(history.StartOrResumeUndo(UndoAssetMask.All, snapshots), "scenario 55: bulk delete undo begins");
        var requests = new List<CreationDefinition>();
        ReplayGlobalUndoToCompletion(em, history, snapshots, null, requests);
        Check(requests.Count == 1 && requests[0].m_RandomSeed == 42, "scenario 55: rebuilding retains seed and enters observation");
        Entity rebuilt = MakeStaticObject(em, 7022, prefab, new float3(4, 0, 3), building: true);
        em.AddComponentData(rebuilt, new PseudoRandomSeed { m_Seed = 42 });
        em.AddComponentData(rebuilt, new Created());
        em.AddComponentData(rebuilt, new Applied());
        history.Remaps.Observe(em, created, UnityEngine.Time.frameCount);
        UnityEngine.Time.frameCount += 4;
        history.Remaps.Observe(em, created, UnityEngine.Time.frameCount);

        Entity similar = MakeStaticObject(em, 7023, prefab, new float3(4.01f, 0, 3), building: true);
        Check(history.StartOrResumeUndo(UndoAssetMask.All, snapshots), "scenario 55: older build undo begins");
        ReplayGlobalUndoToCompletion(em, history, snapshots, null);
        Check(em.HasComponent<Deleted>(rebuilt) && !em.HasComponent<Deleted>(similar),
            "scenario 55: delete only the confirmed replacement, even with a similar entity nearby");
    }

    private static void ScenarioCompatibilityBeforeWrites()
    {
        var em = new EntityManager();
        var history = new GlobalUndoManager();
        var snapshots = new SnapshotReplay();
        Entity prefab = MakeObjectPrefab(em, 7030);
        Entity prop = MakeStaticObject(em, 7031, prefab, new float3(0, 0, 0));
        history.PushBulkDelete(snapshots.CaptureDetachedSnapshot(em, Cascade.Plan(em, new[] { prop })));
        var tiers = (CompatibilityTier[])typeof(Compatibility).GetField("s_Tiers", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        var barrier = new ToolOutputBarrier();
        try
        {
            Check(history.StartOrResumeUndo(UndoAssetMask.All, snapshots), "scenario 56: start on verified game");
            tiers[(int)CompatibilityGroup.ReverseDelete] = CompatibilityTier.PreviewOnly;
            history.TickReplay(em, barrier, null, null, null, null, snapshots, out bool completed);
            Check(completed && barrier.CurrentBuffer == null && history.HistoryDepth == 1, "scenario 56: downgrade cannot issue commands or consume history");
            Check(!history.StartOrResumeUndo(UndoAssetMask.All, snapshots), "scenario 56: start is hard-blocked");
        }
        finally
        {
            tiers[(int)CompatibilityGroup.ReverseDelete] = CompatibilityTier.Verified;
        }
    }

    private static void ScenarioNodeFreeRefresh()
    {
        var world = new World();
        var em = world.EntityManager;
        var refresh = new ConnectionRefreshCoordinator(world);
        var barrier = new ToolOutputBarrier();
        Entity prefab = MakeObjectPrefab(em, 7040);
        Entity building = MakeStaticObject(em, 7041, prefab, float3.zero, building: true);
        Entity nested = MakeStaticObject(em, 7042, prefab, float3.zero, building: true);
        em.AddBuffer<Game.Objects.SubObject>(building).Add(new Game.Objects.SubObject { m_SubObject = nested });
        em.AddBuffer<Game.Objects.SubObject>(nested).Add(new Game.Objects.SubObject { m_SubObject = building });
        Entity start = em.Make(7043);
        em.AddComponentData(start, new Game.Net.Node());
        em.AddComponentData(start, new Game.Net.LocalConnect());
        Entity edge = em.Make(7044);
        em.AddComponentData(edge, new Game.Net.Edge { m_Start = start });
        em.AddComponentData(edge, new Owner { m_Owner = nested });
        em.AddBuffer<Game.Net.SubNet>(nested).Add(new Game.Net.SubNet { m_SubNet = edge });

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var buildings = (Dictionary<Entity, bool>)typeof(ConnectionRefreshCoordinator)
            .GetField("m_UndoAccessRefreshBuildings", flags).GetValue(refresh);
        buildings.Add(building, false);
        typeof(ConnectionRefreshCoordinator).GetField("m_UndoAccessPassesRemaining", flags).SetValue(refresh, 4);
        typeof(ConnectionRefreshCoordinator).GetField("m_UndoDiagDelayFrames", flags).SetValue(refresh, 1);
        refresh.Advance(barrier);
        Check(barrier.CurrentBuffer.Commands.Any(c => c.Entity == edge && c.Type == typeof(Updated)),
            "scenario 57: first pass finds an owned edge through a nested, cyclic graph");
        Check(!barrier.CurrentBuffer.Commands.Any(c => c.Entity == start), "scenario 57: first pass does not update local connection nodes");
        for (int frame = 0; frame < 12; frame++) refresh.Advance(barrier);
        Check(!refresh.HasPending && buildings.Count == 0, "scenario 57: observation finishes after four passes");
    }

    private static void ScenarioAttachmentConflicts()
    {
        foreach (int candidateCount in new[] { 0, 2 })
        {
            var em = new EntityManager();
            var history = new GlobalUndoManager();
            var snapshots = new SnapshotReplay();
            Entity hostPrefab = MakeObjectPrefab(em, 7050);
            Entity childPrefab = MakeObjectPrefab(em, 7051);
            Entity host = MakeStaticObject(em, 7052, hostPrefab, float3.zero);
            Entity child = MakeStaticObject(em, 7053, childPrefab, new float3(2, 0, 0));
            em.AddComponentData(child, new Game.Objects.Attached { m_Parent = host });
            var roots = new HashSet<Entity> { child };
            history.PushBulkDelete(snapshots.CaptureDetachedSnapshot(em,
                new DeletionPlan(roots, roots, new HashSet<Entity>(), roots, roots)));
            em.DestroyEntity(child);
            em.DestroyEntity(host);
            for (int i = 0; i < candidateCount; i++) MakeStaticObject(em, 7054 + i, hostPrefab, float3.zero);
            Check(history.StartOrResumeUndo(UndoAssetMask.All, snapshots), "scenario 58: restore begins");
            var creations = new List<CreationDefinition>();
            ReplayGlobalUndoToCompletion(em, history, snapshots, null, creations);
            Check(creations.Count == 0 && history.GetSelectiveUiSnapshot(UndoAssetMask.All, snapshots).FinishedSkippedCount == 1,
                "scenario 58: missing or ambiguous host is skipped");
        }
    }

    private static void ScenarioOccupiedSite()
    {
        var em = new EntityManager();
        var history = new GlobalUndoManager();
        var snapshots = new SnapshotReplay();
        Entity originalPrefab = MakeObjectPrefab(em, 7060);
        Entity newPrefab = MakeObjectPrefab(em, 7061);
        Entity original = MakeStaticObject(em, 7062, originalPrefab, float3.zero, building: true);
        history.PushBulkDelete(snapshots.CaptureDetachedSnapshot(em, Cascade.Plan(em, new[] { original })));
        em.DestroyEntity(original);
        Entity occupant = MakeStaticObject(em, 7063, newPrefab, float3.zero, building: true);
        Check(history.StartOrResumeUndo(UndoAssetMask.All, snapshots), "scenario 59: restore begins");
        var creations = new List<CreationDefinition>();
        ReplayGlobalUndoToCompletion(em, history, snapshots, null, creations);
        Check(creations.Count == 0 && !em.HasComponent<Deleted>(occupant), "scenario 59: a different building on the lot is preserved");
    }

    private static void ScenarioReplayControls()
    {
        var em = new EntityManager();
        var history = new GlobalUndoManager();
        var snapshots = new SnapshotReplay();
        Entity prefab = MakeObjectPrefab(em, 7070);
        Entity prop = MakeStaticObject(em, 7071, prefab, float3.zero);
        em.AddComponentData(prop, new Game.Objects.Surface());
        Entity tree = MakeStaticObject(em, 7072, prefab, new float3(8, 0, 0));
        em.AddComponentData(tree, new Game.Objects.Tree());
        history.PushBulkDelete(snapshots.CaptureDetachedSnapshot(em, Cascade.Plan(em, new[] { prop, tree })));
        em.DestroyEntity(prop);
        em.DestroyEntity(tree);
        Check(!history.StartOrResumeUndo(UndoAssetMask.Decals, snapshots) && history.HistoryDepth == 1,
            "scenario 60: selection with zero matches preserves history");
        Check(history.StartOrResumeUndo(UndoAssetMask.Props, snapshots) && history.PauseActiveUndo(snapshots),
            "scenario 60: matching scope can pause");
        Check(history.StartOrResumeUndo(UndoAssetMask.Trees, snapshots) &&
            !history.StartOrResumeUndo(UndoAssetMask.Trees, snapshots), "scenario 60: duplicate resume is ignored");
        Check(history.GetSelectiveUiSnapshot(UndoAssetMask.Trees, snapshots).EffectiveMask == UndoAssetMask.Props,
            "scenario 60: paused operation retains its original scope");
        Check(history.StopActiveUndo(snapshots), "scenario 60: stop succeeds");
        var barrier = new ToolOutputBarrier();
        Check(!history.TickReplay(em, barrier, null, null, null, null, snapshots, out _) && barrier.CurrentBuffer == null,
            "scenario 60: stopped operation issues no later commands");
    }
    private static void ScenarioReplayBarrierTimeout()
    {
        var em = new EntityManager();
        var history = new GlobalUndoManager();
        var snapshots = new SnapshotReplay();
        var tools = new ToolSystem { activeTool = new ToolBaseSystem { toolID = "Object Tool" } };
        CreateGlobalUndoQueries(em, out var temp, out var zones, out _, out var created);
        Entity prefab = MakeObjectPrefab(em, 7080);
        Entity addition = MakeStaticObject(em, 7081, prefab, float3.zero);
        em.AddComponentData(addition, new Temp { m_Flags = TempFlags.Create });
        UnityEngine.Time.frameCount += 10;
        history.OnPreApply(em, tools, snapshots, temp, zones);
        em.RemoveComponent<Temp>(addition);
        em.AddComponentData(addition, new Applied());
        em.AddComponentData(addition, new Created());
        history.OnPostApply(em, created);
        Check(history.StartOrResumeUndo(UndoAssetMask.All, snapshots), "scenario 61: reverse deletion begins");
        var barrier = new ToolOutputBarrier();
        history.TickReplay(em, barrier, null, null, null, null, snapshots, out _);
        var pending = barrier.CurrentBuffer;
        barrier.ClearBuffer();

        for (int frame = 0; frame < 125 && !history.IsPaused; frame++)
        {
            UnityEngine.Time.frameCount++;
            history.TickReplay(em, barrier, null, null, null, null, snapshots, out _);
        }
        var result = history.GetSelectiveUiSnapshot(UndoAssetMask.All, snapshots);
        Check(history.IsPaused && result.Notice == "UndoBarrierTimeout" && barrier.CurrentBuffer == null,
            "scenario 61: timeout leaves current step paused with no new commands");

        ApplyGlobalUndoEcb(em, pending);
        Check(history.StartOrResumeUndo(UndoAssetMask.All, snapshots), "scenario 61: an observed commit may resume");
        ReplayGlobalUndoToCompletion(em, history, snapshots, null);
        Check(!history.HasActiveUndo && em.HasComponent<Deleted>(addition), "scenario 61: resume observes acknowledgment");
    }

}
