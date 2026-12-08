using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Simulation;
using Game.Tools;
using Game.Zones;
using Unity.Entities;

namespace UndoLastAction
{
    [UpdateBefore(typeof(ApplyObjectsSystem))]
    [UpdateBefore(typeof(ApplyNetSystem))]
    [UpdateBefore(typeof(ApplyAreasSystem))]
    [UpdateBefore(typeof(ApplyZonesSystem))]
    public sealed class UndoPreApplySystem : GameSystemBase
    {
        private ToolSystem m_Tools;
        private EntityQuery m_Temp;
        private EntityQuery m_Zones;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Tools = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Temp = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
            m_Zones = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Block>(),
                ComponentType.ReadOnly<Cell>(), ComponentType.Exclude<Deleted>());
        }

        protected override void OnUpdate()
        {
            UndoReplaySystem replay = World.GetExistingSystemManaged<UndoReplaySystem>();
            if (replay == null || replay.SuppressCapture || !replay.CanUse || m_Tools.activeTool == null ||
                (m_Tools.applyMode != ApplyMode.Apply && m_Tools.activeTool.applyMode != ApplyMode.Apply)) return;

            Dependency.Complete();
            replay.History.OnPreApply(EntityManager, m_Tools, replay.Snapshots, m_Temp, m_Zones);
        }
    }
}
