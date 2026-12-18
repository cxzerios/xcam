using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;
using XCam.Services;

namespace XCam;

public partial class MainWindow
{
    private readonly ViewingPreferencesStore preferencesStore = new();
    private ViewingPreferences preferences = new();
    private bool syncingPreferences, fullScreen, monitorBeforeFullScreen;
    private WindowState stateBeforeFullScreen;
    private Rect boundsBeforeFullScreen;

    private void InitializeViewingPreferences()
    {
        // Diagnostics and offline previews never read or write the owner's settings.
        if (!diagnostics && !designPreview) preferences = preferencesStore.Load();
        syncingPreferences = true;
        RememberInput.IsChecked = AutoSignInInput.IsChecked = preferences.AutoSignIn;
        ReopenViewsInput.IsChecked = SelectionAutoLiveInput.IsChecked = preferences.AutoPlaySelected;
        LayoutInput.ItemsSource = new[] { new LayoutOption("auto", "Auto layout"), new LayoutOption("two", "Two columns"), new LayoutOption("three", "Three columns") };
        LayoutInput.SelectedItem = LayoutInput.Items.Cast<LayoutOption>().First(option => option.Code == preferences.Layout);
        var quality = QualityInput.Items.Cast<Models.QualityOption>().FirstOrDefault(option => option.Code == preferences.Quality);
        if (quality != null) QualityInput.SelectedItem = quality;
        syncingPreferences = false;
        UpdateStartupOptions();
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        HelpPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
        new AppSettingsWindow(preferences.AutoSignIn, preferences.AutoPlaySelected, (signIn, play, theme) => {
            syncingPreferences = true;
            RememberInput.IsChecked = AutoSignInInput.IsChecked = signIn;
            ReopenViewsInput.IsChecked = SelectionAutoLiveInput.IsChecked = play;
            syncingPreferences = false;
            StartupOption_Changed(AutoSignInInput, new RoutedEventArgs());
            XCam.UI.ThemeManager.Apply(theme, !preview && !diagnostics && !designPreview);
            RefreshThemePresentation();
        }) { Owner = this }.ShowDialog();
        RefreshThemePresentation();
    }

    private void StartupOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || syncingPreferences || AutoSignInInput == null || ReopenViewsInput == null) return;
        bool automatic = (ReferenceEquals(sender, RememberInput) ? RememberInput : AutoSignInInput).IsChecked == true;
        syncingPreferences = true;
        RememberInput.IsChecked = AutoSignInInput.IsChecked = automatic;
        bool autoPlay = ReferenceEquals(sender, SelectionAutoLiveInput) ? SelectionAutoLiveInput.IsChecked == true : ReopenViewsInput.IsChecked == true;
        ReopenViewsInput.IsChecked = SelectionAutoLiveInput.IsChecked = autoPlay;
        syncingPreferences = false;
        preferences.AutoSignIn = automatic;
        preferences.AutoPlaySelected = autoPlay;
        UpdateStartupOptions();
        if (!diagnostics && !designPreview && !preview)
        {
            try
            {
                if (!automatic) sessions.Delete();
                else if (account != null) sessions.Save(account);
            }
            catch (Exception ex) { SetStatus($"The sign-in preference could not be saved: {ex.Message}", true); }
        }
        SaveViewingPreferences();
    }

    private void UpdateStartupOptions()
    {
        ReopenViewsInput.IsEnabled = preferences.AutoSignIn;
        SelectionAutoLiveInput.IsEnabled = preferences.AutoSignIn;
        StartupNote.Text = preferences.AutoSignIn
            ? "Your session is encrypted for this Windows account. Xiaomi may occasionally ask you to sign in again."
            : "You will sign in each time you open XCam. Your password is never saved.";
    }

    private void SaveViewingPreferences()
    {
        if (diagnostics || designPreview || preview) return;
        try { preferencesStore.Save(preferences); }
        catch (Exception ex) { SetStatus($"Your viewing preferences could not be saved: {ex.Message}", true); }
    }

    private void Layout_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LayoutInput.SelectedItem is not LayoutOption option || LensBoard == null) return;
        LensBoard.SetLayout(option.Code);
        if (syncingPreferences) return;
        preferences.Layout = option.Code;
        SaveViewingPreferences();
    }

    private void ApplyViewingMode()
    {
        bool inspector = !focusMode && (inspectorVisible ?? ActualWidth >= 1200);
        LibraryPanel.Visibility = focusMode ? Visibility.Collapsed : Visibility.Visible;
        InspectorPanel.Visibility = inspector ? Visibility.Visible : Visibility.Collapsed;
        LibraryColumn.Width = new GridLength(focusMode ? 0 : 220);
        InspectorColumn.Width = new GridLength(inspector ? 252 : 0);
        LibraryGap.Width = new GridLength(focusMode ? 0 : 16);
        InspectorGap.Width = new GridLength(inspector ? 16 : 0);
        InspectorToggleButton.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, inspector ? "Accent" : "Muted");
        MainHeader.Visibility = focusMode ? Visibility.Collapsed : Visibility.Visible;
        HeaderRow.Height = new GridLength(focusMode ? 0 : 72);
        StudioHeading.Visibility = WallViewSelector.Visibility = PlaybackBar.Visibility = focusMode ? Visibility.Collapsed : Visibility.Visible;
        MonitorToolbar.Visibility = focusMode ? Visibility.Visible : Visibility.Collapsed;
        PreviewTools.Visibility = !focusMode && preview && designPreview ? Visibility.Visible : Visibility.Collapsed;
        StudioPage.Margin = focusMode ? new Thickness(8, 0, 8, 6) : new Thickness(24, 0, 24, 12);
        StatusBar.Padding = focusMode ? new Thickness(14, 5, 14, 5) : new Thickness(30, 13, 30, 13);
        FocusButtonText.Text = "Monitor";
        LensBoard.SetCompact(focusMode);
        Dispatcher.InvokeAsync(UpdateQuickControls, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();
    internal void ToggleFullScreen()
    {
        if (StudioPage.Visibility != Visibility.Visible) return;
        if (!fullScreen)
        {
            stateBeforeFullScreen = WindowState;
            boundsBeforeFullScreen = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            monitorBeforeFullScreen = focusMode;
            focusMode = true;
            fullScreen = true;
            WindowState = WindowState.Normal;
            WindowChrome.SetWindowChrome(this, null);
            ResizeMode = ResizeMode.NoResize;
            CaptionRow.Height = new GridLength(0);
            CaptionBar.Visibility = Visibility.Collapsed;
            WindowState = WindowState.Maximized;
        }
        else
        {
            fullScreen = false;
            WindowState = WindowState.Normal;
            WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 38, ResizeBorderThickness = new Thickness(7), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(12), UseAeroCaptionButtons = false });
            ResizeMode = ResizeMode.CanResize;
            CaptionRow.Height = new GridLength(38);
            CaptionBar.Visibility = Visibility.Visible;
            Left = boundsBeforeFullScreen.Left; Top = boundsBeforeFullScreen.Top;
            Width = boundsBeforeFullScreen.Width; Height = boundsBeforeFullScreen.Height;
            WindowState = stateBeforeFullScreen;
            focusMode = monitorBeforeFullScreen;
        }
        FullscreenButton.Content = fullScreen ? "Exit fullscreen" : "Fullscreen";
        ApplyViewingMode();
    }

    private void BackToStudio_Click(object sender, RoutedEventArgs e)
    {
        if (fullScreen) ToggleFullScreen();
        focusMode = false; ApplyViewingMode();
        preferences.MonitorMode = false; SaveViewingPreferences();
    }

    private void RememberViewingState()
    {
        if (account == null || preview || diagnostics || designPreview) return;
        preferences.Quality = ((Models.QualityOption)QualityInput.SelectedItem).Code;
        SaveViewingPreferences();
    }

    private sealed record LayoutOption(string Code, string Name)
    {
        public override string ToString() => Name;
    }
}




