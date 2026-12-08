using System;

namespace Game.Modding
{
    public interface IMod { }
}

namespace Game.Input
{
    public enum ActionType { Button }
    public enum BindingKeyboard { Z }
    public struct ProxyBinding { public int TestKey; }
}

namespace Game.Settings
{
    using Game.Input;
    using Game.Modding;

    public class ModSetting
    {
        public ModSetting(IMod mod) { }
        public virtual void Apply() { }
        public virtual void SetDefaults() { }
        public void ApplyAndSave() => Apply();
    }

    public sealed class SettingsUITabOrderAttribute : Attribute { public SettingsUITabOrderAttribute(params string[] tabs) { } }
    public sealed class SettingsUIGroupOrderAttribute : Attribute { public SettingsUIGroupOrderAttribute(params string[] groups) { } }
    public sealed class SettingsUIShowGroupNameAttribute : Attribute { public SettingsUIShowGroupNameAttribute(params string[] groups) { } }
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public sealed class SettingsUIKeyboardActionAttribute : Attribute
    {
        public SettingsUIKeyboardActionAttribute(string name, ActionType kind, bool canBeEmpty) { }
    }
    public sealed class SettingsUIKeyboardBindingAttribute : Attribute
    {
        public SettingsUIKeyboardBindingAttribute(BindingKeyboard key, string name, bool ctrl) { }
        public SettingsUIKeyboardBindingAttribute(string name) { }
    }
    public sealed class SettingsUIHiddenAttribute : Attribute { }
    public sealed class SettingsUISectionAttribute : Attribute { public SettingsUISectionAttribute(string tab, string group) { } }
    public sealed class SettingsUISliderAttribute : Attribute
    {
        public float min { get; set; }
        public float max { get; set; }
        public float step { get; set; }
    }
}

namespace Colossal.IO.AssetDatabase
{
    public sealed class FileLocationAttribute : Attribute { public FileLocationAttribute(string name) { } }
    public sealed class AssetDatabase
    {
        public static readonly AssetDatabase global = new AssetDatabase();
        public void LoadSettings(string name, object settings, object defaults) { }
    }
}

namespace UndoLastAction
{
    internal static class Mod
    {
        internal static Settings Settings { get; set; }
        internal static void ApplyInterfaceLanguage(Settings settings) { }
    }
}
