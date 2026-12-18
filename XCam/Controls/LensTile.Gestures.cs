using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace XCam.Controls;

public partial class LensTile
{
    internal VideoViewport Viewport { get; } = new();
    internal bool CameraPanMode { get; private set; }
    private CameraDragGesture cameraDrag = null!;
    private bool selectedForInput, singleLensView, gestureControlsEnabled = true, viewDragging;
    private Point dragPoint;
    private bool compactGestures;
    internal event Action? MinimumHeightChanged;
    internal double MinimumWallHeight => SelectButton.MinHeight + PictureArea.MinHeight + Math.Max(40, TileFooter.DesiredSize.Height) + 6 +
        (preview || IsLive ? Math.Max(26, GestureToolbar.DesiredSize.Height) + 5 : 0);
    private (bool Selected, bool Single, bool Enabled, bool Available, bool Live, bool Pan, double Zoom)? renderedGestureTools;

    private void InitializeGestures()
    {
        cameraDrag = new CameraDragGesture(direction => {
            if (CameraPanMode && selectedForInput && IsLive && gestureControlsEnabled) Stream?.Pan(direction, true);
            else CancelGestures(disarm: true);
        }, () => Stream?.ReleasePan(cancelPending: true));
        Surface.WheelInput += ZoomFromWheel;
        Surface.PointerPressed += BeginPictureDrag;
        Surface.PointerMoved += MovePictureDrag;
        Surface.PointerReleased += EndPictureDrag;
        GestureToolbar.SizeChanged += (_, e) => { if (e.HeightChanged) MinimumHeightChanged?.Invoke(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) CancelGestures(disarm: true); };
        Unloaded += (_, _) => CancelGestures(disarm: true);
    }

    internal void SetGestureContext(bool selected, bool singleView)
    {
        if (selectedForInput && !selected) CancelGestures(disarm: true);
        selectedForInput = selected; singleLensView = singleView;
        UpdateGestureTools();
    }
    private void UpdateGestureTools()
    {
        if (!IsInitialized || Camera == null) return;
        bool available = preview || IsLive;
        var state = (selectedForInput, singleLensView, gestureControlsEnabled, available, IsLive, CameraPanMode, Viewport.View.Zoom);
        if (renderedGestureTools == state) return;
        renderedGestureTools = state;
        GestureToolbar.Visibility = !available ? Visibility.Collapsed : selectedForInput ? Visibility.Visible : Visibility.Hidden;
        GestureToolbar.IsEnabled = gestureControlsEnabled;
        CameraPanButton.Visibility = Camera.SupportsPtz ? Visibility.Visible : Visibility.Collapsed;
        CameraPanButton.IsEnabled = !preview && IsLive && gestureControlsEnabled;
        CameraPanButton.Content = CameraPanMode ? "● Pan on" : "Camera pan";
        CameraPanButton.SetResourceReference(BackgroundProperty, CameraPanMode ? "AccentWash" : "Canvas");
        CameraPanButton.SetResourceReference(ForegroundProperty, CameraPanMode ? "Accent" : "Muted");
        AutomationProperties.SetHelpText(CameraPanButton, CameraPanMode ? "Camera pan is on. Drag in the desired direction; release to end movement. Esc turns it off." : "Camera pan is off. This mode physically turns a supported live camera.");
        string label = Viewport.View.Zoom.ToString("0.##", CultureInfo.InvariantCulture) + "×";
        ResetZoomButton.Content = Viewport.View.Zoom > 1.001 ? label + " · Reset" : label;
        ZoomBadge.Text = label;
        ZoomBadge.Visibility = Viewport.View.Zoom > 1.001 ? Visibility.Visible : Visibility.Collapsed;
        ZoomOutButton.IsEnabled = Viewport.View.Zoom > 1.001;
        ZoomInButton.IsEnabled = Viewport.View.Zoom < VideoViewport.MaximumZoom;
        string hint = CameraPanMode ? "CAMERA PAN · Hold and drag toward the direction to turn. Release to end movement. Esc exits." :
            Viewport.View.Zoom > 1.001 ? "DIGITAL ZOOM · Drag to explore the picture. Use Reset to show the full view." :
            singleLensView ? "Wheel to zoom toward the pointer. Drag a zoomed picture to explore it." : "Ctrl + wheel to zoom this selected lens. Wheel scrolls the camera wall.";
        PictureArea.ToolTip = hint;
        PictureArea.Cursor = CameraPanMode ? Cursors.SizeAll : Viewport.View.Zoom > 1.001 ? Cursors.Hand : Cursors.Arrow;
        Surface.SetGestureCursor(selectedForInput && available && (CameraPanMode || Viewport.View.Zoom > 1.001), CameraPanMode);
    }
    private void ApplyVideoView()
    {
        Stream?.SetVideoView(Viewport.View);
        if (preview && SampleArt.Content != null)
        {
            Rect bounds = Viewport.ImageBounds;
            SampleArt.RenderTransform = new MatrixTransform(bounds.Width / 1000, 0, 0, bounds.Height / 660, bounds.Left, bounds.Top);
        }
        UpdateGestureTools();
    }
    private void Picture_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Viewport.Resize(e.NewSize);
        ApplyVideoView();
    }
    internal bool ZoomFromWheel(Point point, int delta, bool control)
    {
        if (!selectedForInput || !gestureControlsEnabled || (!preview && !IsLive) || (!singleLensView && !control) || delta == 0) return false;
        CancelGestures(disarm: true);
        Viewport.ZoomAt(point, delta / 120.0); ApplyVideoView();
        return true;
    }
    private void Picture_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ZoomFromWheel(e.GetPosition(PictureArea), e.Delta, Keyboard.Modifiers.HasFlag(ModifierKeys.Control))) e.Handled = true;
    }
    internal bool BeginPictureDrag(Point point)
    {
        if (!selectedForInput || !gestureControlsEnabled || (!preview && !IsLive)) return false;
        if (CameraPanMode && Camera.SupportsPtz && IsLive)
        {
            cameraDrag.Begin(point); return true;
        }
        if (Viewport.View.Zoom <= 1.001) return false;
        viewDragging = true; dragPoint = point; return true;
    }
    internal void MovePictureDrag(Point point)
    {
        if (cameraDrag.IsDragging) cameraDrag.Move(point);
        if (!viewDragging) return;
        Viewport.Drag(point - dragPoint); dragPoint = point; ApplyVideoView();
    }
    internal void EndPictureDrag()
    {
        cameraDrag.End(); viewDragging = false;
    }
    internal bool CancelGestures(bool disarm = false)
    {
        bool wasActive = viewDragging || cameraDrag?.IsDragging == true || CameraPanMode;
        cameraDrag?.End(); viewDragging = false;
        Surface.CancelPointer();
        if (PictureArea.IsMouseCaptured) PictureArea.ReleaseMouseCapture();
        if (disarm && CameraPanMode) { CameraPanMode = false; UpdateGestureTools(); }
        return wasActive;
    }
    private void Picture_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (BeginPictureDrag(e.GetPosition(PictureArea))) { PictureArea.CaptureMouse(); e.Handled = true; }
    }
    private void Picture_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { EndPictureDrag(); return; }
        MovePictureDrag(e.GetPosition(PictureArea));
    }
    private void Picture_MouseUp(object sender, MouseButtonEventArgs e)
    { EndPictureDrag(); if (PictureArea.IsMouseCaptured) { PictureArea.ReleaseMouseCapture(); e.Handled = true; } }
    private void Picture_CaptureLost(object sender, MouseEventArgs e) => EndPictureDrag();
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ChangeZoom(1);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ChangeZoom(-1);
    private void ChangeZoom(double steps)
    {
        CancelGestures(disarm: true);
        Viewport.ZoomAt(new Point(PictureArea.ActualWidth / 2, PictureArea.ActualHeight / 2), steps); ApplyVideoView();
    }
    private void ResetZoom_Click(object sender, RoutedEventArgs e)
    { CancelGestures(disarm: true); Viewport.Reset(); ApplyVideoView(); }
    private void CameraPan_Click(object sender, RoutedEventArgs e)
    {
        if (preview || !IsLive || !Camera.SupportsPtz || !selectedForInput || !gestureControlsEnabled) return;
        bool enable = !CameraPanMode;
        CancelGestures(disarm: true); Viewport.Reset(); CameraPanMode = enable; ApplyVideoView();
    }
}

