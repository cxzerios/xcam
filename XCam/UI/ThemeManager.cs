using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace XCam.UI;

internal static class ThemeManager
{
    public static event Action? Changed;
    public static string Mode { get; private set; } = "dark";
    private static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XCam", "appearance.json");
    public static void Load(bool preview) {
        string mode = "dark";
        if (!preview) try { mode = JsonSerializer.Deserialize<string>(File.ReadAllText(SettingsPath)) ?? "dark"; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        Apply(mode);
    }
    public static void Apply(string mode, bool save = false) {
        Mode = mode == "light" ? "light" : "dark";
        AccessibilityTheme.Apply(Application.Current.Resources);
        Changed?.Invoke();
        if (save) { Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!); File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Mode)); }
    }
    internal static void Palette(ResourceDictionary resources) {
        string[] keys = { "Canvas", "Panel", "Raised", "Hover", "Stroke", "Ink", "Muted", "Faint", "Accent", "AccentInk", "AccentWash", "Danger" };
        string[] dark = { "#0D1420", "#141F30", "#1D2B40", "#293B54", "#34455D", "#F0F5FC", "#B2C0D4", "#94A6BF", "#7EB8FF", "#091B32", "#203C60", "#FFAFAD" };
        string[] light = { "#EDF2F8", "#FFFFFF", "#E5ECF5", "#D7E3F2", "#BCCADC", "#18283F", "#455B78", "#526984", "#165FB8", "#FFFFFF", "#D8E9FF", "#AE263A" };
        var colors = Mode == "light" ? light : dark;
        for (int i = 0; i < keys.Length; i++) resources[keys[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
    }
}

