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
        private static void CaptureZonePreApply(EntityManager em, EntityQuery zoneTempQuery, GlobalUndoTransaction tx)
        {
            using (NativeArray<Entity> temps = zoneTempQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity tempEntity in temps)
                {
                    if (!em.Exists(tempEntity) || !em.HasComponent<Temp>(tempEntity) || !em.HasBuffer<ZoneCell>(tempEntity))
                    {
                        continue;
                    }

                    Temp temp = em.GetComponentData<Temp>(tempEntity);
                    Entity original = temp.m_Original;
                    if ((temp.m_Flags & TempFlags.Cancel) != 0 || original == Entity.Null ||
                        !em.Exists(original) || em.HasComponent<Deleted>(original) ||
                        !em.HasComponent<Block>(original) || !em.HasBuffer<ZoneCell>(original))
                    {
                        continue;
                    }

                    int2 size = em.GetComponentData<Block>(original).m_Size;
                    DynamicBuffer<ZoneCell> proposed = em.GetBuffer<ZoneCell>(tempEntity, isReadOnly: true);
                    DynamicBuffer<ZoneCell> live = em.GetBuffer<ZoneCell>(original, isReadOnly: true);
                    if (ZoneBlockValidationLogic.ValidateRestore(true, size.x, size.y, size.x, size.y,
                            proposed.Length, live.Length) != ZoneRestoreVerdict.Valid)
                    {
                        continue;
                    }

                    for (int i = 0; i < live.Length; i++)
                    {
                        ZoneCell before = live[i];
                        ZoneCell after = proposed[i];
                        if (before.m_Zone.m_Index == after.m_Zone.m_Index) continue;

                        if (!tx.PendingZoneChanges.TryGetValue(original, out ZoneBlockSnapshot pending))
                        {
                            pending = new ZoneBlockSnapshot { Size = size };
                            tx.PendingZoneChanges.Add(original, pending);
                        }
                        pending.Cells[i] = new ZoneCellChange { Before = before, After = after };
                    }
                }
            }
        }

        private static void ConfirmZoneChanges(EntityManager em, GlobalUndoTransaction tx)
        {
            foreach (var block in tx.PendingZoneChanges)
            {
                if (!TryReadZoneBlock(em, block.Key, block.Value, out DynamicBuffer<ZoneCell> live)) continue;

                foreach (var cell in block.Value.Cells)
                {
                    ZoneCellChange change = cell.Value;
                    if (live[cell.Key].m_Zone.m_Index != change.After.m_Zone.m_Index) continue;

                    if (!tx.ZoneChanges.TryGetValue(block.Key, out ZoneBlockSnapshot committed) ||
                        committed.Size.x != block.Value.Size.x || committed.Size.y != block.Value.Size.y)
                    {
                        committed = new ZoneBlockSnapshot { Size = block.Value.Size };
                        tx.ZoneChanges[block.Key] = committed;
                    }

                    if (committed.Cells.TryGetValue(cell.Key, out ZoneCellChange earlier) &&
                        earlier.After.m_Zone.m_Index == change.Before.m_Zone.m_Index)
                    {
                        change.Before = earlier.Before;
                    }

                    if (change.Before.m_Zone.m_Index == change.After.m_Zone.m_Index)
                        committed.Cells.Remove(cell.Key);
                    else
                        committed.Cells[cell.Key] = change;
                }

                if (tx.ZoneChanges.TryGetValue(block.Key, out ZoneBlockSnapshot result) && result.Cells.Count == 0)
                    tx.ZoneChanges.Remove(block.Key);
            }
            tx.PendingZoneChanges.Clear();
        }

        private static bool TryReadZoneBlock(EntityManager em, Entity entity, ZoneBlockSnapshot snapshot,
            out DynamicBuffer<ZoneCell> cells, bool readOnly = true)
        {
            cells = default;
            if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Deleted>(entity) ||
                !em.HasComponent<Block>(entity) || !em.HasBuffer<ZoneCell>(entity))
            {
                return false;
            }

            int2 size = em.GetComponentData<Block>(entity).m_Size;
            cells = em.GetBuffer<ZoneCell>(entity, isReadOnly: readOnly);
            return ZoneBlockValidationLogic.ValidateRestore(true, snapshot.Size.x, snapshot.Size.y,
                size.x, size.y, snapshot.Size.x * snapshot.Size.y, cells.Length) == ZoneRestoreVerdict.Valid;
        }
    }

}
