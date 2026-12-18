using System.Windows;
using XCam.UI;
namespace XCam;
public partial class MainWindow
{
    private EventsWindow? eventsWindow;
    private bool? inspectorVisible;
    private void Inspector_Click(object sender, RoutedEventArgs e) {
        inspectorVisible = InspectorPanel.Visibility != Visibility.Visible;
        ApplyViewingMode();
    }
    private void Events_Click(object sender, RoutedEventArgs e) {
        if (eventsWindow != null) { eventsWindow.Activate(); return; }
        eventsWindow = new EventsWindow(preview || diagnostics || designPreview) { Owner = this };
        eventsWindow.Closed += (_, _) => eventsWindow = null; eventsWindow.Show();
    }
    private void LiveNavigation_Click(object sender, RoutedEventArgs e) { eventsWindow?.Close(); Activate(); }
    private void Theme_Click(object sender, RoutedEventArgs e) {
        try { ThemeManager.Apply(ThemeManager.Mode == "dark" ? "light" : "dark", !preview && !diagnostics && !designPreview); }
        catch (Exception ex) { SetStatus("Could not save appearance: " + ex.Message, true); }
        RefreshThemePresentation();
    }
    private void RefreshThemePresentation() {
        ThemeButton.Content = ThemeManager.Mode == "dark" ? "Light mode" : "Dark mode";
        renderedQuickState = null; UpdateQuickControls();
    }
}

