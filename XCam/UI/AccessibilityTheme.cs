using System.Windows;
using System.Windows.Media;

namespace XCam.UI;

internal static class AccessibilityTheme
{
    internal static void Apply(ResourceDictionary resources)
    {
        if (!SystemParameters.HighContrast)
        {
            ThemeManager.Palette(resources);
            return;
        }
        foreach (string key in new[] { "Canvas", "Panel", "Raised", "AccentWash" }) resources[key] = SystemColors.WindowBrush;
        resources["Hover"] = SystemColors.ControlBrush;
        foreach (string key in new[] { "Ink", "Muted", "Faint", "Stroke" }) resources[key] = SystemColors.WindowTextBrush;
        resources["Accent"] = SystemColors.HighlightBrush;
        resources["AccentInk"] = SystemColors.HighlightTextBrush;
        resources["Danger"] = SystemColors.WindowTextBrush;
    }
}

