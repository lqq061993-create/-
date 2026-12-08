using Game;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Game.Vehicles;
using Unity.Entities;

namespace UndoLastAction
{
    public sealed class UndoPostApplySystem : GameSystemBase
    {
        private EntityQuery m_Created;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Created = GetEntityQuery(ComponentType.ReadOnly<Applied>(), ComponentType.ReadOnly<Created>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>(),
                ComponentType.Exclude<Vehicle>(), ComponentType.Exclude<Creature>(),
                ComponentType.Exclude<Moving>(), ComponentType.Exclude<Lane>());
        }

        protected override void OnUpdate()
        {
            UndoReplaySystem replay = World.GetExistingSystemManaged<UndoReplaySystem>();
            if (replay == null || !replay.CanUse) return;

            Dependency.Complete();
            replay.History.Remaps.Observe(EntityManager, m_Created, UnityEngine.Time.frameCount);
            if (!replay.SuppressCapture)
                replay.History.OnPostApply(EntityManager, m_Created);
        }
    }
}
