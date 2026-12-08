using Colossal.IO.AssetDatabase;
using Game.Modding;

namespace UndoLastAction
{
    internal static class LegacySettingsMigrator
    {
        internal static void ImportOnce(IMod mod, Settings current)
        {
            current.UndoTrackTerrain = false;
            if (current.LegacyImportComplete) return;

            // Use the game's settings decoder to deserialize the legacy .coc by property name.
            var legacy = new Settings(mod) { MaxUndoHistorySteps = -1 };
            var defaults = new Settings(mod) { MaxUndoHistorySteps = -1 };
            AssetDatabase.global.LoadSettings("MarqueeDelete", legacy, defaults);
            if (legacy.MaxUndoHistorySteps >= 0) CopyPreferences(legacy, current);
            else current.LegacyImportComplete = true;
            current.ApplyAndSave();
        }

        internal static void CopyPreferences(Settings legacy, Settings current)
        {
            if (current.LegacyImportComplete) return;
            current.EnableGlobalUndo = legacy.EnableGlobalUndo;
            current.UndoTrackBuild = legacy.UndoTrackBuild;
            current.UndoTrackBulldoze = legacy.UndoTrackBulldoze;
            current.UndoTrackUpgrade = legacy.UndoTrackUpgrade;
            current.UndoTrackZone = legacy.UndoTrackZone;
            current.UndoTrackTerrain = false;
            current.MaxUndoHistorySteps = GlobalUndoPolicy.ClampHistoryDepth(legacy.MaxUndoHistorySteps);
            current.EnableUndoProgressFx = legacy.EnableUndoProgressFx;
            current.UndoBuildings = legacy.UndoBuildings;
            current.UndoNetworks = legacy.UndoNetworks;
            current.UndoAreas = legacy.UndoAreas;
            current.UndoTrees = legacy.UndoTrees;
            current.UndoProps = legacy.UndoProps;
            current.UndoDecals = legacy.UndoDecals;
            current.UndoBinding = legacy.UndoBinding;
            current.TogglePauseUndoBinding = legacy.TogglePauseUndoBinding;
            current.StopUndoBinding = legacy.StopUndoBinding;
            current.LegacyImportComplete = true;
        }
    }
}
