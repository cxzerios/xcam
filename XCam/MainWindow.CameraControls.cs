using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using XCam.Controls;
using XCam.Models;
using XCam.Services;
using XCam.UI;

namespace XCam;

public partial class MainWindow
{
    private readonly Dictionary<string, CameraSettingsClient> cameraSettings = [];
    private bool quickControlsRequested = true;
    private CameraSettingsClient? renderedQuickClient;
    private int? renderedNightValue;
    private CameraSettingsWindow? cameraSettingsWindow;
    private QuickControlState? renderedQuickState;
    private QuickPosition? lastQuickPosition;
    private bool quickPositionQueued, forceQuickPosition, quickViewportHidden;
    private sealed record QuickControlState(LensTile Tile, CameraSettingsClient Client, LiveStream? Stream,
        bool Preview, bool Busy, bool Live, bool Loading, int ReadRevision, bool Siren, bool Light, int? Night,
        bool RecordRequested, bool Recording, bool Listening, bool Audio, long RecordedSecond,
        string Error, string MediaError, string RecordingPath);
    private sealed record QuickPosition(FrameworkElement Target, Point ScreenOrigin, Rect VisiblePicture,
        Size PanelSize, double WindowHeight);
    internal int QuickPositionUpdates { get; private set; }

    private CameraSettingsClient ClientFor(CameraDevice camera)
    {
        string key = (preview ? "preview" : account?.UserId ?? "") + ":" + camera.Id;
        if (cameraSettings.TryGetValue(key, out var client)) return client;
        var physical = devices.FirstOrDefault(item => item.Id == camera.Id && (item.Channel == "" || item.Channel == "0")) ?? camera;
        client = preview ? CameraSettingsPreview.Create(physical) :
            account != null ? new CameraSettingsClient(account, physical) : throw new InvalidOperationException("Sign in to configure your camera.");
        cameraSettings[key] = client;
        client.Changed += () => { if (!closing) UpdateQuickControls(); };
        return client;
    }

    private async Task ReadQuickControlsAsync(CameraDevice camera)
    {
        try
        {
            var client = ClientFor(camera);
            if (!client.Loaded && !client.Busy && client.Profile != null) await client.RefreshAsync();
        }
        catch { /* The quick panel offers an explicit refresh and shows the error. */ }
        UpdateQuickControls();
    }

    private void UpdateQuickControls()
    {
        if (!IsInitialized || QuickControlsPopup == null) return;
        var tile = LensBoard.SelectedTile;
        AttachQuickPanel();
        bool show = !closing && quickControlsRequested && (IsActive || !focusMode) && WindowState != WindowState.Minimized &&
            StudioPage.Visibility == Visibility.Visible && tile?.Visibility == Visibility.Visible &&
            (preview || tile.IsActive) && (cameraSettingsWindow == null || !focusMode);
        if (!show || tile == null) { quickViewportHidden = false; QuickControlsPopup.IsOpen = false; QuickPanel.Visibility = Visibility.Collapsed; return; }
        Rect visible = ViewportClipping.VisibleBounds(tile.PictureArea);
        if (focusMode && (visible.IsEmpty || visible.Width < 190 || visible.Height < 166))
        {
            quickViewportHidden = true; ReleasePanInput(); QuickControlsPopup.IsOpen = false; return;
        }
        quickViewportHidden = false;
        var client = ClientFor(tile.Camera);
        var stream = tile.Stream;
        var state = new QuickControlState(tile, client, stream, preview, busy, tile.IsLive, client.Busy, client.ReadRevision,
            client.Boolean("hl-audible-alarm"), client.Boolean("hl-filllight-switch"), client.Number("night-shot"),
            stream?.RecordingRequested == true, stream?.RecordingActive == true, stream?.Listening == true,
            stream?.AudioAvailable == true, (stream?.RecordedMilliseconds ?? 0) / 1000, client.Error,
            stream?.MediaError ?? "", stream?.RecordingPath ?? "");
        bool opening = QuickPanel.Visibility != Visibility.Visible || (focusMode && !QuickControlsPopup.IsOpen);
        QuickPanel.Visibility = Visibility.Visible;
        if (state == renderedQuickState)
        {
            if (opening && focusMode) { QuickControlsPopup.IsOpen = true; RequestQuickPosition(true); }
            return;
        }
        renderedQuickState = state;
        QuickControlsPopup.PlacementTarget = tile.PictureArea;
        QuickCameraName.Text = tile.Camera.Name;
        QuickCameraName.ToolTip = tile.Camera.Name;
        bool live = !preview && tile.IsLive && !busy;
        QuickPtzPanel.Visibility = tile.Camera.SupportsPtz ? Visibility.Visible : Visibility.Collapsed;
        QuickPtzPanel.IsEnabled = live;
        QuickSettingsButton.IsEnabled = (account != null || preview) && !busy;
        QuickRecordButton.IsEnabled = live && stream != null && (!stream.RecordingActive || stream.RecordingRequested);
        QuickRecordButton.Content = stream?.RecordingRequested == true ? "Stop record" : "Record";
        QuickRecordButton.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, stream?.RecordingRequested == true ? "Danger" : "Ink");
        QuickRecordButton.ToolTip = stream?.RecordingPath.Length > 0 ? stream.RecordingPath : "Record this lens to Videos\\XCam";
        QuickListenButton.IsEnabled = live && stream?.AudioAvailable == true;
        QuickListenButton.Content = stream?.Listening == true ? "Mute" : "Listen";
        QuickListenButton.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, stream?.Listening == true ? "AccentWash" : "Raised");
        QuickListenButton.ToolTip = stream?.AudioAvailable == true ? "Listen to this camera. Only one lens plays audio at a time." : "Waiting for this camera to send audio.";
        QuickMediaText.Text = stream == null ? "" : stream.MediaError.Length > 0 ? stream.MediaError :
            stream.RecordingActive ? $"● Recording · {TimeSpan.FromMilliseconds(stream.RecordedMilliseconds):mm\\:ss}" :
            stream.RecordingRequested ? "Waiting for a keyframe…" : "";
        QuickMediaText.Visibility = QuickMediaText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        QuickMediaText.ToolTip = QuickMediaText.Text;
        bool editable = live && client.Loaded && !client.Busy && client.Error.Length == 0;
        QuickSirenButton.Visibility = client.Supports("hl-audible-alarm") ? Visibility.Visible : Visibility.Collapsed;
        QuickLightButton.Visibility = client.Supports("hl-filllight-switch") ? Visibility.Visible : Visibility.Collapsed;
        QuickSirenButton.IsEnabled = QuickLightButton.IsEnabled = editable;
        QuickSirenButton.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, client.Boolean("hl-audible-alarm") ? "AccentWash" : "Raised");
        QuickLightButton.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, client.Boolean("hl-filllight-switch") ? "AccentWash" : "Raised");
        var night = client.Profile?.Properties.FirstOrDefault(property => property.Key == "night-shot");
        QuickNightPanel.Visibility = client.Supports("night-shot") ? Visibility.Visible : Visibility.Collapsed;
        QuickNightPanel.IsEnabled = editable;
        int? nightValue = client.Number("night-shot");
        if (client != renderedQuickClient || nightValue != renderedNightValue)
        {
            QuickNightChoices.Children.Clear();
            foreach (var option in night?.Options ?? [])
            {
                var button = new Button { Content = option.Name, Tag = option.Value, Style = (Style)FindResource("Quiet"), FontSize = 10,
                    Padding = new Thickness(7, 4, 7, 4), MinHeight = 26, Margin = new Thickness(0, 0, 2, 0) };
                if (option.Value == nightValue) { button.SetResourceReference(Button.BackgroundProperty, "AccentWash"); button.SetResourceReference(Button.ForegroundProperty, "Accent"); }
                button.Click += QuickNight_Click; QuickNightChoices.Children.Add(button);
            }
            renderedQuickClient = client; renderedNightValue = nightValue;
        }
        QuickStateText.Text = preview ? "Preview · controls disabled" : client.Busy ? "Reading camera settings…" : client.Error.Length > 0 ? client.Error : client.Profile == null ? "Settings unavailable for this model." : !client.Loaded ? "Open settings to load camera controls." : "";
        QuickStateText.Visibility = QuickStateText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        QuickControlsPopup.IsOpen = focusMode;
        if (focusMode) RequestQuickPosition(opening);
    }

    private void AttachQuickPanel() {
        if (focusMode) {
            if (QuickPanelDock.Content == QuickPanel) { QuickPanelDock.Content = null; QuickControlsPopup.Child = QuickPanel; renderedQuickState = null; }
        } else {
            if (QuickControlsPopup.Child == QuickPanel) { QuickControlsPopup.IsOpen = false; QuickControlsPopup.Child = null; QuickPanelDock.Content = QuickPanel; renderedQuickState = null; }
            QuickPanel.Width = double.NaN; QuickPanel.MaxHeight = double.PositiveInfinity;
            QuickPtzColumn.Width = new GridLength(0); QuickPtzGap.Width = new GridLength(0);
            Grid.SetColumn(QuickPtzPanel, 2); Grid.SetRow(QuickActions, 1);
            QuickPtzPanel.HorizontalAlignment = HorizontalAlignment.Center; QuickPtzPanel.Margin = new Thickness(0, 6, 0, 14);
        }
    }
    private void RequestQuickPosition(bool force = false)
    {
        forceQuickPosition |= force;
        if (quickPositionQueued || closing) return;
        quickPositionQueued = true;
        Dispatcher.InvokeAsync(() => {
            quickPositionQueued = false;
            bool refresh = forceQuickPosition; forceQuickPosition = false;
            if (quickViewportHidden && !QuickControlsPopup.IsOpen) UpdateQuickControls();
            PositionQuickControls(refresh);
        }, DispatcherPriority.Loaded);
    }

    private void PositionQuickControls(bool force)
    {
        if (!QuickControlsPopup.IsOpen || LensBoard.SelectedTile is not { } tile) return;
        Rect visible = ViewportClipping.VisibleBounds(tile.PictureArea);
        if (focusMode && (visible.IsEmpty || visible.Width < 190 || visible.Height < 166))
        {
            quickViewportHidden = true; ReleasePanInput(); QuickControlsPopup.IsOpen = false; return;
        }
        bool arrows = tile.Camera.SupportsPtz;
        bool wide = arrows && visible.Width >= 292;
        QuickPanel.Width = wide ? 276 : 174;
        QuickPtzColumn.Width = new GridLength(wide ? 96 : 0);
        QuickPtzGap.Width = new GridLength(wide ? 10 : 0);
        Grid.SetColumn(QuickPtzPanel, wide ? 0 : 2);
        Grid.SetRow(QuickActions, arrows && !wide ? 1 : 0);
        QuickPtzPanel.Margin = new Thickness(0, 0, 0, arrows && !wide ? 4 : 0);
        QuickPanel.MaxHeight = Math.Max(150, Math.Min(ActualHeight - 110, visible.Height - 16));
        QuickPanel.Measure(new Size(QuickPanel.Width, double.PositiveInfinity));
        var position = new QuickPosition(tile.PictureArea, tile.PictureArea.PointToScreen(new Point()),
            visible, QuickPanel.DesiredSize, ActualHeight);
        if (!force && position == lastQuickPosition) return;
        lastQuickPosition = position; QuickPositionUpdates++;
        QuickControlsPopup.HorizontalOffset = visible.Left + 8;
        QuickControlsPopup.VerticalOffset = Math.Max(visible.Top + 8, visible.Bottom - QuickPanel.DesiredSize.Height - 8);
        // Popup positions do not follow owner-window moves automatically.
        double offset = QuickControlsPopup.HorizontalOffset;
        QuickControlsPopup.HorizontalOffset = offset + 0.01; QuickControlsPopup.HorizontalOffset = offset;
    }

    private void CloseQuickControls_Click(object sender, RoutedEventArgs e) { ReleasePanInput(); quickControlsRequested = false; QuickControlsPopup.IsOpen = false; }
    private async void RefreshQuickControls_Click(object sender, RoutedEventArgs e)
    {
        if (LensBoard.SelectedTile is not { } tile) return;
        try { var client = ClientFor(tile.Camera); if (!client.Busy) await client.RefreshAsync(); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }
    private async void QuickToggle_Click(object sender, RoutedEventArgs e)
    {
        if (preview || LensBoard.SelectedTile is not { IsLive: true } tile || sender is not FrameworkElement { Tag: string key }) return;
        var client = ClientFor(tile.Camera);
        try { if (!client.Busy) await client.WriteAsync(key, !client.Boolean(key)); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }
    private async void QuickNight_Click(object sender, RoutedEventArgs e)
    {
        if (preview || LensBoard.SelectedTile is not { IsLive: true } tile || sender is not Button { Tag: int value }) return;
        try { var client = ClientFor(tile.Camera); if (!client.Busy) await client.WriteAsync("night-shot", value); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }
    private void CameraSettings_Click(object sender, RoutedEventArgs e)
    {
        if (LensBoard.SelectedTile is not { } tile || cameraSettingsWindow != null || busy || closing) return;
        ReleasePanInput();
        QuickControlsPopup.IsOpen = false;
        cameraSettingsWindow = new CameraSettingsWindow(devices, tile.Camera, ClientFor, preview) { Owner = this };
        try { cameraSettingsWindow.ShowDialog(); }
        finally { cameraSettingsWindow = null; UpdateQuickControls(); }
    }

    private void QuickRecord_Click(object sender, RoutedEventArgs e)
    {
        if (preview || LensBoard.SelectedTile is not { IsLive: true, Stream: { } stream }) return;
        stream.ToggleRecording(); UpdateQuickControls();
    }
    private void QuickListen_Click(object sender, RoutedEventArgs e)
    {
        if (preview || LensBoard.SelectedTile is not { IsLive: true, Stream: { } stream }) return;
        bool listen = !stream.Listening;
        if (listen) foreach (var other in LensBoard.VisibleTiles.Where(tile => tile.Stream != stream)) other.Stream?.SetListening(false);
        stream.SetListening(listen); UpdateQuickControls();
    }

    private void InitializeCameraControls()
    {
        Activated += (_, _) => { UpdateQuickControls(); };
        Deactivated += (_, _) => { ReleasePanInput(); LensBoard.CancelGestures(); QuickControlsPopup.IsOpen = false; };
        LocationChanged += (_, _) => RequestQuickPosition();
        SizeChanged += (_, _) => { if (inspectorVisible == null) ApplyViewingMode(); RequestQuickPosition(); };
        StateChanged += (_, _) => UpdateQuickControls();
        LensBoard.SizeChanged += (_, _) => RequestQuickPosition();
        LensBoard.WallScroll.ScrollChanged += (_, _) => RequestQuickPosition();
        QuickPanel.SizeChanged += (_, _) => RequestQuickPosition();
        LensBoard.ControlsRequested += tile => {
            quickControlsRequested = true;
            if (!focusMode) { inspectorVisible = true; ApplyViewingMode(); }
            UpdateQuickControls(); _ = ReadQuickControlsAsync(tile.Camera);
        };
        LensBoard.SettingsRequested += tile => CameraSettings_Click(this, new());
    }
}


