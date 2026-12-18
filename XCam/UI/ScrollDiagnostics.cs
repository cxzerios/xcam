using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using XCam.Controls;
using XCam.Interop;

namespace XCam.UI;

internal static class ScrollDiagnostics
{
    internal static async Task<List<DiagnosticResult>> RunAsync(MainWindow window)
    {
        var results = new List<DiagnosticResult>();
        async Task Check(string name, Func<Task> action)
        {
            try { await action(); results.Add(new(name, true, "Passed")); }
            catch (Exception ex) { results.Add(new(name, false, ex.Message)); }
        }
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static async Task Settle(FrameworkElement element)
        {
            element.UpdateLayout();
            await element.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }

        await Check("Two lenses fit after resizing and returning from monitor/fullscreen", async () => {
            window.EnterPreview("Two lenses"); window.Width = 1460; window.Height = 900;
            foreach (double height in new[] { 900d, window.MinHeight, 900d })
            {
                window.Height = height; await Settle(window);
                window.ToggleFocusView(); await Settle(window);
                window.ToggleFullScreen(); await Settle(window);
                window.ToggleFullScreen(); await Settle(window);
                window.ToggleFocusView(); await Settle(window);
                Require(window.LensBoard.WallScroll.ScrollableHeight < 1,
                    $"The pair retained a stale height after returning to Studio at height {height}: {window.LensBoard.WallScroll.ScrollableHeight:N1} DIPs of unnecessary scrolling.");
            }
        });

        await Check("Scrolled quick controls stay inside the viewport and recover when visible", async () => {
            window.EnterPreview("Worst case"); window.Activate();
            if (window.LibraryPanel.Visibility == Visibility.Visible) window.ToggleFocusView();
            await Settle(window);
            var scroll = window.LensBoard.WallScroll;
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Visible;
            await Settle(window);
            // Exercise partial and fully hidden selected tiles without camera/network I/O.
            foreach (var row in window.LensBoard.TilesGrid.RowDefinitions) row.MinHeight = 700;
            window.LensBoard.TilesGrid.Height = 700 * window.LensBoard.TilesGrid.RowDefinitions.Count;
            await Settle(window);
            scroll.ScrollToVerticalOffset(220); await Settle(window);
            Require(window.QuickControlsPopup.IsOpen, $"The visible selected tile lost its quick controls. Active={window.IsActive}, picture={window.LensBoard.SelectedTile!.PictureArea.RenderSize}, visible={ViewportClipping.VisibleBounds(window.LensBoard.SelectedTile!.PictureArea)}, viewport={scroll.ViewportHeight}, offset={scroll.VerticalOffset}, content={window.LensBoard.TilesGrid.ActualHeight}");
            var presenter = FindPresenter(scroll);
            Point top = window.QuickPanel.PointToScreen(new Point());
            Point bottom = window.QuickPanel.PointToScreen(new Point(window.QuickPanel.ActualWidth, window.QuickPanel.ActualHeight));
            Point viewportTop = presenter.PointToScreen(new Point()), viewportBottom = presenter.PointToScreen(new Point(presenter.ActualWidth, presenter.ActualHeight));
            Require(top.Y >= viewportTop.Y && bottom.Y <= viewportBottom.Y + 1 && top.X >= viewportTop.X && bottom.X <= viewportBottom.X + 1,
                "The quick-control popup extends beyond the visible camera wall.");
            scroll.ScrollToEnd(); await Settle(window);
            Require(!window.QuickControlsPopup.IsOpen, "Controls remain over the header/footer after their selected tile scrolls out of view.");
            scroll.ScrollToTop(); await Settle(window);
            Require(window.QuickControlsPopup.IsOpen, "Scrolling back did not restore the selected tile's controls.");
            window.LensBoard.SetLayout("auto"); await Settle(window);
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            if (window.LibraryPanel.Visibility != Visibility.Visible) window.ToggleFocusView();
        });

        var content = new Grid { Height = 1200 };
        var surface = new VideoSurface { Height = 680, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 160, 12, 0) };
        content.Children.Add(surface);
        var viewer = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false, ClipToBounds = true };
        var root = new Grid { Background = Brushes.Black };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(60) });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(60) });
        root.Children.Add(new TextBlock { Text = "Camera controls stay above the video", Foreground = Brushes.White });
        Grid.SetRow(viewer, 1); root.Children.Add(viewer);
        var fixture = new Window { Owner = window, Title = "XCam offline scrolling diagnostic", Width = 640, Height = 500,
            ShowInTaskbar = false, Content = root };
        IntPtr renderer = IntPtr.Zero;
        try
        {
            fixture.Show(); await Settle(fixture);
            IntPtr handle = surface.WindowHandle;
            renderer = VideoNative.Create(handle);
            await Check("Native video clips at both scroll boundaries without covering controls", async () => {
                foreach (double offset in new[] { 0d, 320d, 600d })
                {
                    viewer.ScrollToVerticalOffset(offset); await Settle(fixture);
                    CheckNativeClip(surface, FindPresenter(viewer));
                    Require(VideoNative.xcv_test_pattern(renderer) == 0, VideoNative.Error(renderer));
                }
            });
            await Check("Fully scrolled-out native video is hidden and its GPU surface survives", async () => {
                viewer.ScrollToEnd(); await Settle(fixture);
                CheckNativeClip(surface, FindPresenter(viewer));
                viewer.ScrollToTop(); await Settle(fixture);
                CheckNativeClip(surface, FindPresenter(viewer));
                fixture.Height += 80; await Settle(fixture);
                CheckNativeClip(surface, FindPresenter(viewer));
                Require(surface.WindowHandle == handle && VideoNative.xcv_test_pattern(renderer) == 0,
                    "Scrolling or resizing replaced the native video window or stopped GPU presentation.");
            });
            await Check("Mouse wheel over native video scrolls the surrounding camera wall", async () => {
                viewer.ScrollToTop(); await Settle(fixture);
                SendMessage(handle, 0x020A, new IntPtr((long)unchecked((ushort)-120) << 16), IntPtr.Zero);
                await Settle(fixture);
                Require(viewer.VerticalOffset > 0, "Mouse-wheel input was consumed by the native video window.");
                CheckNativeClip(surface, FindPresenter(viewer));
            });
        }
        catch (Exception ex) { results.Add(new("Scrolling diagnostic fixture", false, ex.Message)); }
        finally
        {
            if (renderer != IntPtr.Zero) VideoNative.xcv_destroy(renderer);
            fixture.Close(); window.Activate();
            window.LensBoard.WallScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            window.EnterPreview("Two lenses"); await Settle(window);
        }
        return results;
    }

    private static ScrollContentPresenter FindPresenter(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollContentPresenter presenter) return presenter;
            if (FindPresenterOrNull(child) is { } nested) return nested;
        }
        throw new InvalidOperationException("No scrolling viewport was realized.");
    }
    private static ScrollContentPresenter? FindPresenterOrNull(DependencyObject root)
    {
        if (root is ScrollContentPresenter presenter) return presenter;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindPresenterOrNull(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }

    private static void CheckNativeClip(VideoSurface surface, ScrollContentPresenter viewport)
    {
        GetWindowRect(surface.WindowHandle, out var native);
        Point top = viewport.PointToScreen(new Point()), bottom = viewport.PointToScreen(new Point(viewport.ActualWidth, viewport.ActualHeight));
        Rect expected = Rect.Intersect(new Rect(native.Left, native.Top, native.Right - native.Left, native.Bottom - native.Top), new Rect(top, bottom));
        IntPtr region = CreateRectRgn(0, 0, 0, 0);
        try
        {
            int kind = GetWindowRgn(surface.WindowHandle, region);
            if (kind == 0) throw new InvalidOperationException("Native video has no viewport clipping region; it can cover the Studio controls.");
            if (expected.IsEmpty || expected.Width < 1 || expected.Height < 1)
            {
                if (kind != 1) throw new InvalidOperationException("A fully offscreen video window still has a visible region.");
                return;
            }
            GetRgnBox(region, out var actual);
            if (Math.Abs(actual.Left - (expected.Left - native.Left)) > 1 || Math.Abs(actual.Top - (expected.Top - native.Top)) > 1 ||
                Math.Abs(actual.Right - (expected.Right - native.Left)) > 1 || Math.Abs(actual.Bottom - (expected.Bottom - native.Top)) > 1)
                throw new InvalidOperationException($"The native clipping region does not match the visible viewport at the current DPI. Actual: {actual.Left},{actual.Top},{actual.Right},{actual.Bottom}; expected: {expected} in screen pixels.");
            int headerY = (int)Math.Floor(top.Y) - 1 - native.Top;
            if (PtInRegion(region, actual.Left, headerY)) throw new InvalidOperationException("Video pixels can spill above the scrolling viewport.");
        }
        finally { DeleteObject(region); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct PixelRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr window, IntPtr region);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out PixelRect rectangle);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int GetRgnBox(IntPtr region, out PixelRect rectangle);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PtInRegion(IntPtr region, int x, int y);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr value);
}

