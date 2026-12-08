using System;
using System.Collections.Generic;

namespace UndoLastAction
{
    public enum AssetCategory
    {
        None = 0,
        Building = 1,
        Tree = 2,
        Prop = 3,
        Decal = 4,
        Moving = 5,
        Network = 6,
        Area = 7,
    }

    public static class UndoMath
    {
        public const byte TreeStateTeen = 1;
        public const byte TreeStateAdult = 2;
        public const byte TreeStateElderly = 4;
        public const byte TreeStateDead = 8;
        public const byte TreeStateStump = 16;
        public const byte TreeStateCollected = 32;

        /// <summary>
        /// Inverts Game.Objects.ObjectUtils.InitializeTreeState(float age) so restored trees
        /// preserve their exact growth stage and byte progress.
        /// </summary>
        public static float TreeToDefinitionAge(byte stateMask, byte growth)
        {
            float g = growth + 0.5f;
            if ((stateMask & (TreeStateDead | TreeStateStump | TreeStateCollected)) != 0)
            {
                return 0.95f + Math.Min(0.04999f, g / 5120f);
            }
            if ((stateMask & TreeStateElderly) != 0)
            {
                return 0.60f + Math.Min(0.3499f, g / 731.4286f);
            }
            if ((stateMask & TreeStateAdult) != 0)
            {
                return 0.25f + Math.Min(0.3499f, g / 731.4286f);
            }
            if ((stateMask & TreeStateTeen) != 0)
            {
                return 0.10f + Math.Min(0.1499f, g / 1706.6666f);
            }
            return Math.Min(0.0999f, g / 2560f);
        }
    }
}
