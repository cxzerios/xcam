using System.Windows;
using System.Windows.Controls;
using XCam.UI;
namespace XCam;
public partial class AppSettingsWindow : Window
{
    private readonly string originalTheme = ThemeManager.Mode;
    private readonly Action<bool, bool, string> apply;
    private bool saved;
    internal AppSettingsWindow(bool autoSignIn, bool autoPlay, Action<bool, bool, string> onSave) {
        InitializeComponent(); apply = onSave;
        SignInInput.IsChecked = autoSignIn; PlayInput.IsChecked = autoPlay;
        PlayInput.IsEnabled = autoSignIn;
        SignInInput.Checked += (_, _) => PlayInput.IsEnabled = true;
        SignInInput.Unchecked += (_, _) => PlayInput.IsEnabled = false;
        ThemeInput.SelectedIndex = originalTheme == "light" ? 1 : 0;
        Closed += (_, _) => { if (!saved) ThemeManager.Apply(originalTheme); };
    }
    private void Theme_Changed(object sender, SelectionChangedEventArgs e) {
        if (ThemeInput.SelectedItem is ComboBoxItem item) ThemeManager.Apply((string)item.Tag);
    }
    private void Save_Click(object sender, RoutedEventArgs e) {
        try { apply(SignInInput.IsChecked == true, PlayInput.IsChecked == true, ThemeManager.Mode); saved = true; Close(); }
        catch (Exception ex) { ErrorText.Text = ex.Message; }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
