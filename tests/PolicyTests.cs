using System;
using System.IO;
using Game.Input;
using UndoLastAction;

internal static class PolicyTests
{
    private sealed class HistoryItem : IGlobalUndoHistoryItem
    {
        public long TerrainBytes => 0;
        public bool HasNonTerrainPayload => true;
        public void EvictTerrain() { }
    }

    private static int s_Assertions;

    public static int Main()
    {
        VerifyHistory();
        VerifyCaptureAndKeys();
        VerifySettings();
        VerifyUi();
        Console.WriteLine($"UndoLastAction: {s_Assertions} assertions passed.");
        return 0;
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        s_Assertions++;
    }

    private static void VerifyHistory()
    {
        var history = new GlobalUndoHistoryStack<HistoryItem>(10, 0);
        var first = new HistoryItem();
        var second = new HistoryItem();
        history.Push(first);
        history.Push(second);
        Check(history.Peek() == second, "History is last-in, first-out.");
        history.SetMaxDepth(0);
        Check(history.Count == 1 && history.Pop() == second, "History shrinks from the oldest end and has a minimum of one.");
        history.SetMaxDepth(200);
        Check(history.MaxDepth == 20, "History maximum is twenty.");
        history.Push(first);
        history.Clear();
        Check(history.Peek() == null, "Clearing history removes all steps.");
    }

    private static void VerifyCaptureAndKeys()
    {
        var options = GlobalUndoTrackOptions.AllEnabled;
        Check(GlobalUndoPolicy.ShouldCaptureForTool(options, "Bulldoze Tool", "", false), "Vanilla capture.");
        Check(!GlobalUndoPolicy.ShouldCaptureForTool(options, "Bulldoze Tool", "", true), "Ignore replay callbacks.");
        Check(!GlobalUndoPolicy.ShouldCaptureForTool(options, "Marquee Delete", "", false), "Ignore explicit-tool callbacks.");
        Check(!GlobalUndoPolicy.ShouldCaptureForTool(options, "Move It", "", false), "Ignore external undo tools.");
        Check(GlobalUndoPolicy.ShouldYieldCtrlZ("Move It", ""), "Move It receives its own shortcut.");
        Check(!GlobalUndoPolicy.CanUseHotkeys(true, true, false, false), "Text input receives its shortcut.");
        Check(!GlobalUndoPolicy.CanUseHotkeys(true, false, true, false), "An active dialog receives its shortcut.");
        Check(!GlobalUndoPolicy.CanUseHotkeys(true, false, false, true), "External tools receive their shortcut.");
        Check(GlobalUndoPolicy.CanUseHotkeys(true, false, false, false), "Undo is enabled in the normal focused state.");
        Check(Compatibility.Classify(true, false) == CompatibilityTier.PreviewOnly &&
            Compatibility.Classify(false, true) == CompatibilityTier.Unavailable &&
            Compatibility.Classify(true, true) == CompatibilityTier.Verified, "Compatibility requires matching symbols and MVID.");
    }

    private static void VerifySettings()
    {
        var from = new Settings(null) { UndoTrackTerrain = true, UndoTrackBuild = false, UndoBuildings = false,
            EnableUndoProgressFx = true, MaxUndoHistorySteps = 30, UndoBinding = new ProxyBinding { TestKey = 7 },
            TogglePauseUndoBinding = new ProxyBinding { TestKey = 8 }, StopUndoBinding = new ProxyBinding { TestKey = 9 },
            Language = InterfaceLanguage.English };
        var to = new Settings(null);
        LegacySettingsMigrator.CopyPreferences(from, to);
        Check(to.LegacyImportComplete && !to.UndoTrackBuild && !to.UndoBuildings && to.EnableUndoProgressFx,
            "Imports the undo preferences and records migration.");
        Check(!to.UndoTrackTerrain && to.MaxUndoHistorySteps == 20 && to.Language == InterfaceLanguage.FollowGame,
            "Terrain stays disabled, the history cap applies, and unrelated preferences are skipped.");
        Check(to.UndoBinding.TestKey == 7 && to.TogglePauseUndoBinding.TestKey == 8 && to.StopUndoBinding.TestKey == 9,
            "All three bindings migrate.");
        to.MaxUndoHistorySteps = 4;
        LegacySettingsMigrator.CopyPreferences(from, to);
        Check(to.MaxUndoHistorySteps == 4, "Second migration preserves edits.");
    }

    private static void VerifyUi()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        string bindings = File.ReadAllText(Path.Combine(root, "ui/src/mods/bindings.ts"));
        string entry = File.ReadAllText(Path.Combine(root, "ui/src/index.tsx"));
        string ui = File.ReadAllText(Path.Combine(root, "ui/src/mods/undo-ui.tsx"));
        Check(bindings.Contains("GROUP = \"undolastaction\"") && !bindings.Contains("marqueedelete") &&
            !bindings.Contains("filterBuildings") && !bindings.Contains("colorPalette"), "Bindings are isolated to this mod.");
        Check(entry.Contains("append(\"GameTopLeft\"") && entry.Contains("append(\"Game\"") &&
            !entry.Contains("extend("), "UI mounts only the independent HUD.");
        Check(ui.Contains("Creation requests submitted") && ui.Contains("UndoStalled") &&
            ui.Contains("UndoRoadConflict") && ui.Contains("Not captured") && ui.Contains("Skipped"),
            "The UI distinguishes submission, missing records, skipped records, conflicts and timeouts.");
    }
}

namespace UndoLastAction
{
    internal static class StatusLogger
    {
        internal static void Write(string message) { }
    }
}
