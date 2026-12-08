using System;
using System.Collections.Generic;
using System.Text;

namespace UndoLastAction
{
    public interface IGlobalUndoHistoryItem
    {
        long TerrainBytes { get; }
        bool HasNonTerrainPayload { get; }
        void EvictTerrain();
    }

    /// <summary>
    /// Unified LIFO undo stack enforcing both step depth (1..20) and total terrain memory budget (32 MB).
    /// </summary>
    public sealed class GlobalUndoHistoryStack<T> where T : class, IGlobalUndoHistoryItem
    {
        private readonly List<T> m_Items = new List<T>();
        private int m_MaxDepth;
        private readonly long m_TerrainBudgetBytes;

        public GlobalUndoHistoryStack(
            int maxDepth = GlobalUndoPolicy.DefaultHistoryDepth,
            long terrainBudgetBytes = TerrainTileLogic.DefaultMemoryBudgetBytes)
        {
            m_MaxDepth = GlobalUndoPolicy.ClampHistoryDepth(maxDepth);
            m_TerrainBudgetBytes = terrainBudgetBytes > 0 ? terrainBudgetBytes : TerrainTileLogic.DefaultMemoryBudgetBytes;
        }

        public int Count => m_Items.Count;
        public int MaxDepth => m_MaxDepth;
        public long TerrainBudgetBytes => m_TerrainBudgetBytes;

        public long TotalTerrainBytes
        {
            get
            {
                long total = 0;
                for (int i = 0; i < m_Items.Count; i++)
                {
                    total += m_Items[i].TerrainBytes;
                }
                return total;
            }
        }

        public void SetMaxDepth(int depth)
        {
            m_MaxDepth = GlobalUndoPolicy.ClampHistoryDepth(depth);
            TrimToDepth();
        }

        public int Push(T item)
        {
            if (item == null) return 0;
            m_Items.Add(item);
            TrimToDepth();
            return EnforceTerrainBudget();
        }

        public T Peek() => m_Items.Count > 0 ? m_Items[m_Items.Count - 1] : null;

        public T Pop()
        {
            if (m_Items.Count == 0) return null;
            int idx = m_Items.Count - 1;
            T item = m_Items[idx];
            m_Items.RemoveAt(idx);
            return item;
        }

        public T GetNewestAt(int offsetFromTop)
        {
            int idx = m_Items.Count - 1 - offsetFromTop;
            return idx >= 0 && idx < m_Items.Count ? m_Items[idx] : null;
        }

        public void Clear()
        {
            m_Items.Clear();
        }

        private void TrimToDepth()
        {
            while (m_Items.Count > m_MaxDepth)
            {
                m_Items.RemoveAt(0);
            }
        }

        private int EnforceTerrainBudget()
        {
            int evictedCount = 0;
            long total = TotalTerrainBytes;
            int i = 0;
            while (total > m_TerrainBudgetBytes && i < m_Items.Count)
            {
                T candidate = m_Items[i];
                long bytes = candidate.TerrainBytes;
                if (bytes <= 0)
                {
                    i++;
                    continue;
                }

                // Never evict the sole newest transaction unless it alone exceeds budget;
                // even then, if there are older transactions we always evict oldest first.
                candidate.EvictTerrain();
                total -= bytes;
                evictedCount++;

                if (!candidate.HasNonTerrainPayload)
                {
                    m_Items.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }
            return evictedCount;
        }
    }
}
