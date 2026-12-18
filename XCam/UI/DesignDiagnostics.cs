using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace XCam.UI;

internal static class DesignDiagnostics
{
    internal static async Task<List<DiagnosticResult>> RunAsync(MainWindow window, string? captureDirectory)
    {
        var results = new List<DiagnosticResult>();
        void Check(string name, Action check)
        {
            try { check(); results.Add(new(name, true, "Passed")); }
            catch (Exception ex) { results.Add(new(name, false, ex.Message)); }
        }
        static void Require(bool value, string error) { if (!value) throw new InvalidOperationException(error); }
        async Task Settle() { window.UpdateLayout(); await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); }
        void Capture(string name)
        {
            if (captureDirectory == null) return;
            Directory.CreateDirectory(captureDirectory);
            var root = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 2), (int)Math.Ceiling(root.ActualHeight * 2), 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(captureDirectory, name + ".png")); encoder.Save(output);
        }
        Check("Welcome screen and credential validation", () => Require(window.WelcomePage.Visibility == Visibility.Visible && !window.LoginButton.IsEnabled, "Welcome form is not the initial state or accepts empty credentials."));
        await Settle(); Capture("01-welcome");
        var appSettings = new AppSettingsWindow(true, true, (_, _, _) => { }) { Owner = window };
        appSettings.Show(); await Settle();
        Check("Automatic sign-in and selected-lens playback have synchronized controls", () => {
            Require(appSettings.IsVisible && window.AutoSignInInput.IsChecked == true && window.ReopenViewsInput.IsChecked == true && window.SelectionAutoLiveInput.IsChecked == true, "Selected-lens startup controls disagree.");
            window.RememberInput.IsChecked = false;
            Require(window.AutoSignInInput.IsChecked == false && !window.ReopenViewsInput.IsEnabled, "Welcome and preferences disagree about automatic sign-in.");
            window.AutoSignInInput.IsChecked = true;
            Require(window.RememberInput.IsChecked == true && window.ReopenViewsInput.IsEnabled, "The welcome option did not follow the startup preference.");
            window.SelectionAutoLiveInput.IsChecked = false;
            Require(window.ReopenViewsInput.IsChecked == false, "The library playback option did not update Preferences.");
            window.ReopenViewsInput.IsChecked = true;
            Require(window.SelectionAutoLiveInput.IsChecked == true, "The playback option did not update the library.");
        });
        appSettings.Close();
        window.EnterPreview("Demo data"); await Settle();
        Check("Offline preview keeps camera commands disabled", () => Require(window.PreviewBadge.Visibility == Visibility.Visible && !window.PtzPanel.IsEnabled && window.VideoHost.Visibility == Visibility.Collapsed && window.DeviceList.Items.Count == 4, "Preview state is not isolated or incorrectly labelled."));
        Capture("02-studio");
        Check("Dual lenses have independent tiles and a common camera", () => {
            var tiles = window.LensBoard.VisibleTiles;
            Require(tiles.Count == 4 && tiles[0].Camera.Id == tiles[1].Camera.Id && tiles[0].Camera.LensKey != tiles[1].Camera.LensKey && !tiles[1].Camera.SupportsPtz, "Dual-lens identity or fixed-lens control rules are incorrect.");
        });
        var pair = window.LensBoard.VisibleTiles.Take(2).Select(tile => tile.Camera).ToArray();
        foreach (var camera in pair) camera.IsChosen = true;
        window.CameraSearchInput.Text = "FRONT";
        Check("Checked lenses survive searching and row selection", () => {
            Require(window.DeviceList.Items.Count == 1 && pair.All(camera => camera.IsChosen) && window.SelectionCountText.Text == "2 lenses selected", "Search cleared a checked lens or changed the selection count.");
            window.DeviceList.SelectedIndex = 0;
            Require(pair.All(camera => camera.IsChosen), "Selecting a row changed which lenses are checked.");
        });
        window.CameraSearchInput.Clear();
        await window.ShowChosenLensesAsync(); await Settle(); Capture("11-selected-lens-pair");
        Check("View selected shows exactly the checked main and fixed lenses", () => {
            Require(window.LensBoard.IsSelectionView && window.LensBoard.VisibleTiles.Count == 2 && window.LensBoard.TotalCount == 2 && window.LensBoard.VisibleTiles.All(tile => tile.Camera.IsChosen), "Unselected lenses still occupy the selected wall.");
            Require(Grid.GetRow(window.LensBoard.VisibleTiles[0]) == Grid.GetRow(window.LensBoard.VisibleTiles[1]), "The selected pair did not fit side by side.");
        });
        window.ToggleFocusView(); await Settle(); Capture("12-selected-monitor-pair");
        window.ToggleFocusView();
        await window.LensBoard.ApplySelectionAsync(null);
        window.LensBoard.ShowSelected(); await Settle();
        Check("Selected lens can expand and return to all lenses", () => {
            Require(window.LensBoard.VisibleTiles.Count(tile => tile.Visibility == Visibility.Visible) == 1, "Single-lens focus did not hide other tiles.");
            window.LensBoard.ShowAll();
            Require(window.LensBoard.VisibleTiles.All(tile => tile.Visibility == Visibility.Visible), "The lens grid did not restore its tiles.");
        });
        window.CameraSearchInput.Text = "FRONT";
        Check("Camera search ignores case", () => Require(window.DeviceList.Items.Count == 1, "Case-insensitive search did not find the front entrance."));
        window.CameraSearchInput.Text = "not a camera in this collection";
        Check("Empty search result has a useful recovery state", () => Require(window.DeviceList.Items.Count == 0 && window.NoDevicesText.Visibility == Visibility.Visible, "No-results state is missing."));
        window.EnterPreview("One camera");
        Check("Single camera uses singular count", () => Require(window.DeviceCountText.Text == "1 camera view", "Singular camera label is incorrect."));
        window.EnterPreview("Worst case"); await Settle(); Capture("03-long-names");
        window.CameraSearchInput.Text = "客厅";
        Check("Camera search handles non-Latin names", () => Require(window.DeviceList.Items.Count == 1, "Non-Latin camera search failed."));
        window.EnterPreview("Empty"); await Settle();
        Check("Empty account has a visible next step", () => Require(window.NoDevicesText.Visibility == Visibility.Visible && window.DeviceList.Items.Count == 0, "Empty camera list has no recovery guidance."));
        Capture("04-empty");
        window.EnterPreview("1,000 cameras"); await Settle();
        Check("Large lens wall bounds the visible page", () => Require(window.LensBoard.TotalCount == 1000 && window.LensBoard.VisibleTiles.Count == 9, "Large accounts did not use bounded lens pages."));
        var distantCamera = (XCam.Models.CameraDevice)window.DeviceList.Items[19];
        await window.LensBoard.SelectAsync(distantCamera);
        Check("Selecting a lens on another page opens the correct tile", () => Require(window.LensBoard.SelectedTile?.Camera.LensKey == distantCamera.LensKey, "Lens page selection targeted the wrong camera."));
        Check("Large camera list virtualizes rendered rows", () => {
            int realized = Enumerable.Range(0, 1000).Count(index => window.DeviceList.ItemContainerGenerator.ContainerFromIndex(index) != null);
            Require(window.DeviceList.Items.Count == 1000 && realized > 0 && realized < 100, $"Realized {realized} rows for 1,000 cameras; expected a bounded viewport.");
        });
        var firstCamera = (XCam.Models.CameraDevice)window.DeviceList.Items[0];
        await window.LensBoard.ApplySelectionAsync([firstCamera.LensKey, distantCamera.LensKey]); await Settle();
        Check("Selection combines lenses from different pages into one wall", () => Require(window.LensBoard.TotalCount == 2 && window.LensBoard.VisibleTiles.Count == 2 && window.LensBoard.VisibleTiles.Any(tile => tile.Camera.LensKey == distantCamera.LensKey), "The selected wall only filtered the previous page instead of the full account."));
        window.EnterPreview("Demo data");
        await Settle(); Capture("06-all-lenses");
        Check("A dual-lens camera stays together across page boundaries", () => {
            var fixtures = Enumerable.Range(0, 8).Select(index => new XCam.Models.CameraDevice("page-" + index, "Lens " + index, "isa.camera.hlc8a", "", "")).ToList();
            fixtures.Add(new("dual-page", "Pair / main", "isa.camera.500dh", "", ""));
            fixtures.Add(new("dual-page", "Pair / fixed", "isa.camera.500dh", "", "", "1"));
            window.LensBoard.SetCameras(fixtures, true);
            Require(window.LensBoard.VisibleTiles.Count == 8, "A lens pair was split by the nine-tile page limit.");
        });
        window.EnterPreview("Demo data"); await Settle();
        Check("Four lens tiles fit inside the default viewport", () => Require(window.LensBoard.TilesGrid.ActualHeight <= window.LensBoard.WallScroll.ViewportHeight + 2, "The four-lens view should fit without vertical scrolling at the default window size."));
        window.ToggleFocusView(); await Settle();
        Check("Focus view expands the canvas and restores controls", () => {
            Require(window.LibraryColumn.Width.Value == 0 && window.InspectorColumn.Width.Value == 0, "Focus view did not reclaim the side panels.");
            window.ToggleFocusView();
            Require(window.LibraryColumn.Width.Value > 0 && window.InspectorPanel.Visibility == Visibility.Visible, "Focus view did not restore the controls.");
        });
        window.EnterPreview("Two lenses"); await Settle();
        double studioPictureArea = window.LensBoard.VisibleTiles.Sum(tile => tile.PictureArea.ActualWidth * tile.PictureArea.ActualHeight);
        window.ToggleFocusView(); await Settle(); Capture("07-monitor-two-lenses");
        Check("Monitor mode gives two lenses a larger side-by-side canvas", () => {
            var tiles = window.LensBoard.VisibleTiles;
            double monitorArea = tiles.Sum(tile => tile.PictureArea.ActualWidth * tile.PictureArea.ActualHeight);
            Require(tiles.Count == 2 && Grid.GetRow(tiles[0]) == Grid.GetRow(tiles[1]) && Grid.GetColumn(tiles[0]) != Grid.GetColumn(tiles[1]), "Two lenses were not arranged side by side.");
            Require(window.MonitorToolbar.Visibility == Visibility.Visible && window.StudioHeading.Visibility == Visibility.Collapsed && monitorArea > studioPictureArea * 1.5, $"Monitor mode reclaimed {monitorArea:N0} square DIPs from {studioPictureArea:N0}; expected at least 1.5 times the studio area.");
        });
        window.ToggleFullScreen(); await Settle(); Capture("08-monitor-fullscreen");
        Check("Fullscreen has a visible exit and restores the monitor layout", () => {
            Require(window.CaptionBar.Visibility == Visibility.Collapsed && window.FullscreenButton.Content.ToString() == "Exit fullscreen", "Fullscreen has no exit affordance.");
            window.ToggleFullScreen();
            Require(window.CaptionBar.Visibility == Visibility.Visible && window.MonitorToolbar.Visibility == Visibility.Visible, "Fullscreen did not restore monitor mode.");
        });
        window.ToggleFocusView();
        window.EnterPreview("Worst case"); await Settle();
        window.ToggleFocusView();
        window.LayoutInput.SelectedIndex = 2; await Settle();
        Check("Three-column layout keeps all six lens tiles", () => Require(window.LensBoard.TilesGrid.ColumnDefinitions.Count == 3 && window.LensBoard.VisibleTiles.Count == 6, "Explicit grid layout lost a tile or ignored its column count."));
        window.LayoutInput.SelectedIndex = 0;
        window.ToggleFocusView();
        window.Width = window.MinWidth; window.Height = window.MinHeight;
        await Settle(); Capture("05-compact");
        window.ToggleFocusView(); await Settle();
        window.MonitorStopButton.Visibility = Visibility.Visible;
        window.MonitorPlayButton.Content = "Start all";
        await Settle(); Capture("10-monitor-compact");
        Check("Compact monitor toolbar keeps its actions inside the window", () => {
            var exit = window.FullscreenButton;
            double right = exit.TranslatePoint(new Point(exit.ActualWidth, 0), window.MonitorToolbar).X;
            double layoutRight = window.MonitorSingleButton.TranslatePoint(new Point(window.MonitorSingleButton.ActualWidth, 0), window.MonitorToolbar).X;
            double startLeft = window.MonitorPlayButton.TranslatePoint(new Point(0, 0), window.MonitorToolbar).X;
            Require(right < window.MonitorToolbar.ActualWidth && layoutRight <= startLeft, "Monitor toolbar actions overlap or extend past the window.");
        });
        window.ToggleFocusView();
        return results;
    }
}
