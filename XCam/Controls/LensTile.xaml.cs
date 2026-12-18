using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using XCam.Models;
using XCam.Services;
using XCam.UI;

namespace XCam.Controls;

public partial class LensTile : UserControl
{
    internal void SetCompact(bool compact)
    {
        compactGestures = compact;
        SelectButton.MinHeight = compact ? 36 : 42;
        SelectButton.Padding = compact ? new Thickness(12, 6, 12, 6) : new Thickness(12, 10, 12, 10);
        LensTypeText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        TileFooter.Margin = compact ? new Thickness(10, 0, 10, 0) : new Thickness(10, 5, 10, 5);
    }
    internal CameraDevice Camera { get; private set; } = null!;
    internal LiveStream? Stream { get; private set; }
    internal bool IsActive => Stream != null || stopping != null;
    internal bool IsLive { get; private set; }
    private bool preview;
    private AiOptions aiOptions = new();
    private bool updatingBoxToggles;
    private AiDiagnosticsWindow? aiDiagnostics;
    private readonly DispatcherTimer aiAgeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Task? stopping;
    internal event Action<LensTile>? Selected;
    internal event Action<LensTile>? FocusRequested;
    internal event Action<LensTile>? ToggleRequested;
    internal event Action<LensTile>? StateChanged;
    internal event Action<LensTile>? ControlsRequested;
    internal event Action<LensTile>? SettingsRequested;
    public LensTile()
    {
        InitializeComponent();
        InitializeGestures();
        aiAgeTimer.Tick += (_, _) => RefreshAiAge();
        Loaded += (_, _) => aiAgeTimer.Start(); Unloaded += (_, _) => aiAgeTimer.Stop();
        Surface.Clicked += () => Selected?.Invoke(this);
    }

    internal void Configure(CameraDevice camera, bool isPreview, int index)
    {
        Camera = camera; preview = isPreview; AiToggle.IsEnabled = AiSettingsButton.IsEnabled = !isPreview;
        PeopleCountButton.IsEnabled = !isPreview;
        aiOptions = isPreview ? new() : AiOptionsStore.Load(camera.LensKey);
        RefreshBoxToggles();
        Viewport.Reset();
        LensNameText.Text = camera.Name;
        LensNameText.ToolTip = camera.Name;
        LensTypeText.Text = camera.DisplayModel;
        SelectButton.ToolTip = camera.Name + " · " + camera.LensLabel;
        System.Windows.Automation.AutomationProperties.SetName(SelectButton, "Select " + camera.Name + " · " + camera.LensLabel);
        TileDetailText.Text = isPreview ? "ILLUSTRATED SAMPLE · " + (index + 1).ToString("00") : "LOCAL NETWORK";
        if (isPreview)
        {
            var art = new SceneArtwork { Width = 1000, Height = 660 };
            if (index % 2 == 1) { art.RenderTransformOrigin = new Point(0.5, 0.5); art.RenderTransform = new ScaleTransform(-1, 1); }
            SampleArt.Content = art;
            Viewport.Resize(PictureArea.RenderSize, new Size(1000, 660));
            SampleHost.Visibility = Visibility.Visible; Placeholder.Visibility = Visibility.Collapsed;
            LensStateText.Text = "PREVIEW"; LiveToggleButton.Visibility = Visibility.Collapsed;
        }
        else ResetPresentation();
        ApplyVideoView();
    }

    internal void SetSelected(bool selected)
    {
        TileBorder.SetResourceReference(Border.BorderBrushProperty, selected ? "Accent" : "Stroke");
        TileBorder.BorderThickness = new Thickness(2);
        SetGestureContext(selected, singleLensView);
    }

    internal void Start(AccountSession account, string quality)
    {
        if (preview || IsActive) return;
        Surface.Visibility = Visibility.Visible;
        Placeholder.Visibility = SampleHost.Visibility = Visibility.Collapsed;
        UpdateLayout();
        if (Surface.WindowHandle == IntPtr.Zero) throw new InvalidOperationException("The video surface is not ready.");
        var stream = new LiveStream(account, Camera, quality, Surface.WindowHandle);
        stream.SetVideoView(Viewport.View);
        stream.Ai.Configure(aiOptions);
        stream.Ai.PeopleCounting.Initialize(Camera.LensKey);
        stream.AiRecorder.Changed += () => Dispatcher.BeginInvoke(new Action(() => { if (Stream == stream) AiRecordingText.Text = stream.AiRecorder.Status; }));
        Stream = stream; IsLive = false;
        stream.Ai.Changed += message => {
            int version = stream.Ai.Version;
            Dispatcher.BeginInvoke(new Action(() => {
            if (Stream == stream && AiToggle.IsChecked == true && version == stream.Ai.Version) { AiStatusText.Text = message; RefreshAiAge(); }
        })); };
        stream.Ai.SetEnabled(AiToggle.IsChecked == true);
        stream.MediaChanged += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => { if (Stream == stream) StateChanged?.Invoke(this); }));
        LensStateText.Text = "CONNECTING"; LiveToggleButton.Content = "Cancel";
        TileDetailText.Text = "CONNECTING…";
        stream.StatusChanged += status => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => {
            if (Stream != stream) return;
            if (status.IsLive)
            {
                IsLive = true; LensStateText.Text = "LIVE";
                Viewport.Resize(PictureArea.RenderSize, new Size(status.Width, status.Height)); ApplyVideoView();
                LensStateText.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Accent");
                TileDetailText.Text = status.Detail.Replace("  ·  GPU decoding", "");
                LiveToggleButton.Content = "End live";
            }
            if (status.HasEnded) _ = FinishAsync(stream, status.Message);
            StateChanged?.Invoke(this);
        }));
        stream.Start(); StateChanged?.Invoke(this);
    }

    private async Task FinishAsync(LiveStream current, string message)
    {
        if (Stream != current) return;
        await StopAsync();
        if (!IsActive)
        {
            TileMessageText.Text = message == "Stopped" ? "Ready for a closer look." : message;
            TileMessageText.ToolTip = message;
            LensStateText.Text = message == "Stopped" ? "STANDBY" : "RETRY";
            StateChanged?.Invoke(this);
        }
    }

    internal Task StopAsync()
    {
        if (stopping != null) return stopping;
        if (Stream == null) return Task.CompletedTask;
        CancelGestures(disarm: true);
        var previous = Stream;
        previous.Ai.SetEnabled(false);
        AiStatusText.Text = AiToggle.IsChecked == true ? "AI on · waiting for video" : "AI off";
        Stream = null; IsLive = false; AiRecordingText.Text = "";
        stopping = StopCoreAsync(previous);
        return stopping;
    }

    private async Task StopCoreAsync(LiveStream previous)
    {
        try { await previous.StopAsync(); }
        finally
        {
            ResetPresentation(); stopping = null; StateChanged?.Invoke(this);
        }
    }

    private void ResetPresentation()
    {
        CancelGestures(disarm: true); Viewport.Reset(); ApplyVideoView();
        Surface.Visibility = Visibility.Collapsed;
        Placeholder.Visibility = Visibility.Visible;
        LensStateText.Text = "STANDBY"; LensStateText.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Muted");
        TileMessageText.Text = "Ready for a closer look.";
        LiveToggleButton.Content = "Go live"; TileDetailText.Text = "LOCAL NETWORK";
    }

    internal IntPtr PrepareDiagnostic()
    {
        Placeholder.Visibility = SampleHost.Visibility = Visibility.Collapsed;
        Surface.Visibility = Visibility.Visible; UpdateLayout();
        return Surface.WindowHandle;
    }

    internal void SetControlsEnabled(bool enabled)
    {
        LiveToggleButton.IsEnabled = enabled && !preview && stopping == null;
        gestureControlsEnabled = enabled;
        if (!enabled) CancelGestures(disarm: true);
        UpdateGestureTools();
    }
    private void AiToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool enabled = AiToggle.IsChecked == true && !preview;
        if (BoxToggles != null) BoxToggles.IsEnabled = enabled;
        Stream?.Ai.SetEnabled(enabled);
        if (!enabled) Stream?.AiRecorder.Cancel();
        if (AiAgeText != null) AiAgeText.Visibility = Visibility.Collapsed;
        if (AiStatusText != null) AiStatusText.Text = enabled ? "AI on · waiting for video" : "AI off";
    }
    private void AiSettings_Click(object sender, RoutedEventArgs e)
    {
        if (preview) return;
        new AiSettingsWindow(Camera.LensKey, Camera.Name + " · " + Camera.LensLabel, aiOptions, value => {
            aiOptions = value; Stream?.Ai.Configure(value); RefreshBoxToggles();
            if (!value.AutoRecord) Stream?.AiRecorder.Cancel();
        }) { Owner = Window.GetWindow(this) }.ShowDialog();
    }
    private void RefreshAiAge() {
        RefreshPeopleCount();
        var analysis = Stream?.Ai.LatestAnalysis;
        bool show = Stream?.Ai.Enabled == true && analysis != null;
        AiAgeText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        long seconds = Math.Max(0, (Environment.TickCount64 - analysis!.CapturedAt) / 1000);
        bool stale = seconds > Math.Max(10, aiOptions.IntervalSeconds * 2 + 4);
        AiAgeText.Text = stale ? $"Result delayed · frame {seconds}s ago" : $"Analyzed frame · {seconds}s old";
        AiAgeText.SetResourceReference(TextBlock.ForegroundProperty, stale ? "Danger" : "Muted");
    }
    private void PeopleCounting_Click(object sender, RoutedEventArgs e) {
        if (preview) return;
        new PeopleCountingWindow(Camera.LensKey, Camera.Name + " · " + Camera.LensLabel, aiOptions, value => {
            aiOptions = value; Stream?.Ai.Configure(value); RefreshPeopleCount();
        }, () => Stream?.Ai) { Owner = Window.GetWindow(this) }.ShowDialog();
    }
    private void RefreshPeopleCount() {
        if (Camera == null || preview || PeopleCountText == null) return;
        PeopleCountText.Visibility = aiOptions.CountingEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (!aiOptions.CountingEnabled) return;
        try {
            var today = new PeopleCountStore(Camera.LensKey).Read().FirstOrDefault(r => r.Date == DateOnly.FromDateTime(DateTime.Now));
            string state = Stream?.Ai.Enabled == true ? "" : " · paused";
            PeopleCountText.Text = $"Today · IN {today?.In ?? 0:N0} · OUT {today?.Out ?? 0:N0}{state}";
            if (!string.IsNullOrEmpty(Stream?.Ai.PeopleCounting.Error)) PeopleCountText.Text = Stream.Ai.PeopleCounting.Error;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
            PeopleCountText.Text = "Counting history unavailable: " + ex.Message;
        }
    }
    private void RefreshBoxToggles() {
        updatingBoxToggles = true;
        PeopleBoxes.IsChecked = aiOptions.ShowPeopleBoxes;
        AnimalBoxes.IsChecked = aiOptions.ShowAnimalBoxes;
        VehicleBoxes.IsChecked = aiOptions.ShowVehicleBoxes;
        BoxToggles.IsEnabled = AiToggle.IsChecked == true && !preview;
        updatingBoxToggles = false;
    }
    private void Boxes_Click(object sender, RoutedEventArgs e) {
        BoxToggles.ContextMenu.PlacementTarget = BoxToggles;
        BoxToggles.ContextMenu.IsOpen = true;
    }
    private void BoxToggle_Changed(object sender, RoutedEventArgs e) {
        if (updatingBoxToggles || Camera == null || preview || VehicleBoxes == null) return;
        aiOptions = aiOptions with { ShowPeopleBoxes = PeopleBoxes.IsChecked == true, ShowAnimalBoxes = AnimalBoxes.IsChecked == true, ShowVehicleBoxes = VehicleBoxes.IsChecked == true };
        Stream?.Ai.Configure(aiOptions);
        try { AiOptionsStore.Save(Camera.LensKey, aiOptions); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) {
            AiRecordingText.Text = "Box preference could not be saved: " + ex.Message;
        }
    }
    private void InspectAi_Click(object sender, RoutedEventArgs e) {
        if (aiDiagnostics != null) { aiDiagnostics.Activate(); return; }
        aiDiagnostics = new AiDiagnosticsWindow(Camera.Name, () => Stream?.Ai) { Owner = Window.GetWindow(this) };
        aiDiagnostics.Closed += (_, _) => aiDiagnostics = null; aiDiagnostics.Show();
    }
    private void Select_Click(object sender, RoutedEventArgs e) => Selected?.Invoke(this);
    private void Tile_MouseDown(object sender, MouseButtonEventArgs e) => Selected?.Invoke(this);
    private void Focus_Click(object sender, RoutedEventArgs e) { Selected?.Invoke(this); FocusRequested?.Invoke(this); }
    private void Toggle_Click(object sender, RoutedEventArgs e) { Selected?.Invoke(this); ToggleRequested?.Invoke(this); }
    private void Controls_Click(object sender, RoutedEventArgs e) { Selected?.Invoke(this); ControlsRequested?.Invoke(this); }
    private void Settings_Click(object sender, RoutedEventArgs e) { Selected?.Invoke(this); SettingsRequested?.Invoke(this); }
}








