using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XCam.Controls;
using XCam.Interop;
using XCam.Services;

namespace XCam.UI;

internal static class GestureDiagnostics
{
    internal static async Task<List<DiagnosticResult>> RunAsync(MainWindow window, string? captures)
    {
        var results = new List<DiagnosticResult>();
        async Task Check(string name, Func<Task> action)
        {
            try { await action(); results.Add(new(name, true, "Passed")); }
            catch (Exception ex) { results.Add(new(name, false, ex.Message)); }
        }
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static async Task Settle(FrameworkElement element)
        { element.UpdateLayout(); await element.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); }
        void Capture(string name)
        {
            if (captures == null) return;
            Directory.CreateDirectory(captures);
            var root = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 2), (int)Math.Ceiling(root.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
            bitmap.Render(root); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(captures, name + ".png")); encoder.Save(file);
        }

        await Check("Digital zoom anchors the pointer and clamps to 1–8x", () => {
            var view = new VideoViewport(); view.Resize(new Size(1000, 600), new Size(1920, 1080));
            Point pointer = new(750, 300); Rect before = view.ImageBounds;
            double u = (pointer.X - before.Left) / before.Width, v = (pointer.Y - before.Top) / before.Height;
            view.ZoomAt(pointer, 2); Rect after = view.ImageBounds;
            Require(Math.Abs((pointer.X - after.Left) / after.Width - u) < 0.000001 && Math.Abs((pointer.Y - after.Top) / after.Height - v) < 0.000001,
                "Zoom moved the image point under the pointer.");
            view.ZoomAt(pointer, 100); Require(view.View.Zoom == 8, "Zoom exceeded the 8x limit.");
            view.ZoomAt(pointer, double.NaN); Require(view.View.Zoom == 8, "Non-finite input corrupted the view.");
            view.ZoomAt(pointer, -100); Require(view.View == new XCam.Models.VideoView(), "Zooming out did not restore the full centered image.");
            return Task.CompletedTask;
        });
        await Check("Dragging a zoomed image stays bounded across wide and portrait resizes", () => {
            var view = new VideoViewport(); view.Resize(new Size(1000, 600), new Size(1920, 1080));
            view.ZoomAt(new Point(500, 300), 5); double original = view.View.CenterX;
            view.Drag(new Vector(60, 0)); Require(view.View.CenterX < original, "Dragging does not move the picture with the pointer.");
            foreach (Size size in new[] { new Size(1000, 600), new Size(280, 900), new Size(1600, 300) })
            {
                view.Resize(size);
                foreach (Vector distance in new[] { new Vector(-100000, -100000), new Vector(100000, 100000) })
                {
                    view.Drag(distance); Rect bounds = view.ImageBounds;
                    Require(bounds.Width < size.Width ? Math.Abs(bounds.Left - (size.Width - bounds.Width) / 2) < 0.001 : bounds.Left <= 0.001 && bounds.Right >= size.Width - 0.001,
                        "Horizontal dragging exposed empty space beyond the image.");
                    Require(bounds.Height < size.Height ? Math.Abs(bounds.Top - (size.Height - bounds.Height) / 2) < 0.001 : bounds.Top <= 0.001 && bounds.Bottom >= size.Height - 0.001,
                        "Vertical dragging exposed empty space beyond the image.");
                }
            }
            return Task.CompletedTask;
        });
        await Check("Grid zoom requires Ctrl and the selected lens; One lens supports plain wheel", async () => {
            window.Width = 1460; window.Height = 900; window.EnterPreview("Two lenses"); window.Activate(); await Settle(window);
            var main = window.LensBoard.VisibleTiles[0]; var fixedLens = window.LensBoard.VisibleTiles[1];
            var point = new Point(main.PictureArea.ActualWidth / 2, main.PictureArea.ActualHeight / 2);
            Require(!main.ZoomFromWheel(point, 120, false) && main.Viewport.View.Zoom == 1, "Ordinary grid scrolling zooms the lens.");
            Require(!fixedLens.ZoomFromWheel(point, 120, true), "A wheel gesture zoomed an unselected lens.");
            Require(main.ZoomFromWheel(point, 120, true) && main.Viewport.View.Zoom > 1, "Ctrl+wheel did not zoom the selected lens.");
            Require(!main.CameraPanMode && main.GestureToolbar.Visibility == Visibility.Visible, "Zoom armed physical camera movement or has no controls.");
            double zoom = main.Viewport.View.Zoom;
            await window.LensBoard.SelectAsync(fixedLens.Camera); await Settle(window);
            Require(main.Viewport.View.Zoom == zoom && fixedLens.Viewport.View.Zoom == 1 && fixedLens.CameraPanButton.Visibility == Visibility.Collapsed,
                "Changing lenses shared their digital view or exposed pan on a fixed lens.");
            window.LensBoard.ShowSelected(); await Settle(window);
            Require(fixedLens.ZoomFromWheel(new Point(300, 200), 120, false), "Plain wheel failed in One lens view.");
            Require(!fixedLens.CameraPanMode && !main.CameraPanButton.IsEnabled, "Preview permits physical motor control.");
            await Settle(window); Capture("16-digital-zoom");
            fixedLens.ResetZoomButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(fixedLens.Viewport.View.Zoom == 1, "Reset did not return to the full image.");
            window.LensBoard.ShowAll(); await Settle(window);
        });
        await Check("Native wheel and drag input preserve lens identity, view state and HWNDs", async () => {
            window.EnterPreview("Two lenses"); window.Activate(); await Settle(window);
            var tile = window.LensBoard.VisibleTiles[0]; IntPtr handle = tile.PrepareDiagnostic(); await Settle(window);
            Point screen = tile.Surface.PointToScreen(new Point(tile.Surface.ActualWidth / 2, tile.Surface.ActualHeight / 2));
            SendMessage(handle, 0x020A, new IntPtr((120L << 16) | 8), Pack((int)screen.X, (int)screen.Y)); await Settle(window);
            Require(tile.Viewport.View.Zoom > 1 && window.LensBoard.SelectedTile == tile, "Native Ctrl+wheel did not reach the selected lens.");
            // Add room to drag so the pointer-anchor test is away from a bound.
            tile.ZoomFromWheel(new Point(tile.PictureArea.ActualWidth / 2, tile.PictureArea.ActualHeight / 2), 480, true);
            var before = tile.Viewport.View;
            SendMessage(handle, 0x0201, new IntPtr(1), Pack(100, 100));
            SendMessage(handle, 0x0200, new IntPtr(1), Pack(150, 100));
            SendMessage(handle, 0x0202, IntPtr.Zero, Pack(150, 100));
            Require(tile.Viewport.View.CenterX < before.CenterX, "Dragging the native image did not move its digital viewport.");
            var released = tile.Viewport.View;
            SendMessage(handle, 0x0200, new IntPtr(1), Pack(200, 100));
            Require(tile.Viewport.View == released, "Dragging continued after releasing the pointer.");
            window.LensBoard.ShowSelected(); await Settle(window);
            window.ToggleFocusView(); await Settle(window); window.ToggleFocusView(); await Settle(window);
            window.LensBoard.ShowAll(); await Settle(window);
            Require(tile.Surface.WindowHandle == handle && tile.Viewport.View.Zoom == released.Zoom, "Mode switching replaced the native window or reset its zoom.");
            await window.LensBoard.SelectAsync(window.LensBoard.VisibleTiles[1].Camera); await Settle(window);
            Require(tile.Surface.WindowHandle == handle && tile.Viewport.View.Zoom == released.Zoom, "Selecting another lens discarded the original zoom or HWND.");
        });
        await Check("Zoom controls wrap within small grid tiles without overlapping video or footers", async () => {
            window.EnterPreview("1,000 cameras"); window.Width = window.MinWidth; window.Height = window.MinHeight;
            window.LayoutInput.SelectedIndex = 2; await Settle(window);
            var tile = window.LensBoard.SelectedTile!;
            tile.ZoomFromWheel(new Point(50, 50), 12000, true); await Settle(window);
            foreach (var item in window.LensBoard.VisibleTiles)
            {
                double bottom = item.TileFooter.TranslatePoint(new Point(0, item.TileFooter.ActualHeight), item).Y;
                Require(bottom <= item.ActualHeight + 1, "A small tile's video/footer extends into the next row.");
            }
            double right = tile.ZoomInButton.TranslatePoint(new Point(tile.ZoomInButton.ActualWidth, 0), tile.GestureToolbar).X;
            Require(right <= tile.GestureToolbar.ActualWidth + 1 && window.LensBoard.VisibleTiles.Count == 9,
                "Zoom controls extend beyond a small grid tile or changed pagination.");
            Capture("17-compact-zoom-controls");
            window.LayoutInput.SelectedIndex = 0; window.Width = 1460; window.Height = 900;
            window.EnterPreview("Two lenses"); await Settle(window);
        });
        await Check("Camera drag uses a dead zone and dominant-axis directions without a camera", async () => {
            var commands = new List<string>(); int releases = 0;
            var drag = new CameraDragGesture(commands.Add, () => releases++);
            try
            {
                drag.Begin(new Point(100, 100)); drag.Move(new Point(105, 108));
                Require(commands.Count == 0, "A click or hand tremor moved the motor.");
                foreach (Point point in new[] { new Point(140, 103), new Point(70, 100), new Point(100, 60), new Point(100, 140) }) drag.Move(point);
                Require(commands.SequenceEqual(["right", "left", "up", "down"]), "Dragging uses unexpected camera directions.");
                drag.Move(new Point(133, 132));
                Require(drag.Direction == "down", "Small pointer jitter near a diagonal changed motor axes.");
                drag.Move(new Point(100, 100)); Require(drag.Direction == null && releases == 1, "Returning to the dead zone did not cancel movement.");
                drag.Move(new Point(140, 100)); await Task.Delay(190);
                Require(commands.Count > 6, "Holding a drag did not renew its movement lease.");
                drag.End(); int after = commands.Count; await Task.Delay(210);
                Require(!drag.IsDragging && drag.Direction == null && commands.Count == after && releases == 2, "Movement continued after drag release.");
            }
            finally { drag.End(); }
        });
        await Check("Ending camera drag drops queued directions behind a slow mock command", async () => {
            using var started = new ManualResetEventSlim(); using var finish = new ManualResetEventSlim();
            var commands = new ConcurrentQueue<string>();
            using var worker = new PanTiltController(direction => { commands.Enqueue(direction); started.Set(); finish.Wait(2000); }, _ => { });
            var drag = new CameraDragGesture(direction => worker.Press(direction, true), () => worker.Release(cancelPending: true));
            try
            {
                drag.Begin(new Point()); drag.Move(new Point(50, 0));
                Require(started.Wait(1000), "Initial mock movement did not run.");
                drag.Move(new Point(-50, 0)); drag.End(); finish.Set();
                await worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
                Require(commands.SequenceEqual(["right"]), "A stale drag direction was sent after release.");
            }
            finally { drag.End(); finish.Set(); }
        });

        var surface = new VideoSurface();
        var fixture = new Window { Owner = window, Content = surface, Width = 660, Height = 420, ShowInTaskbar = false,
            Title = "XCam offline gesture diagnostic" };
        IntPtr renderer = IntPtr.Zero;
        try
        {
            fixture.Show(); await Settle(fixture); renderer = VideoNative.Create(surface.WindowHandle);
            await Check("GPU digital zoom changes real output pixels and Reset restores the image", () => {
                GetClientRect(surface.WindowHandle, out var client);
                int x = client.Right / 2 + 7, y = client.Bottom / 2;
                int Pixel()
                {
                    Require(VideoNative.xcv_test_pattern(renderer) == 0, VideoNative.Error(renderer));
                    Require(VideoNative.xcv_test_pixel(renderer, x, y, out uint color) == 0, "GPU readback failed.");
                    return (int)(color & 255);
                }
                VideoNative.xcv_set_view(renderer, 1, 0.5, 0.5); int original = Pixel();
                VideoNative.xcv_set_view(renderer, 2, 0.75, 0.5); int right = Pixel();
                VideoNative.xcv_set_view(renderer, 2, 0.25, 0.5); int left = Pixel();
                Require(right > original + 40 && left < original - 40, $"GPU source cropping did not follow zoom/pan: left={left}, center={original}, right={right}.");
                Require(VideoNative.xcv_set_view(renderer, double.NaN, 0.5, 0.5) < 0, "Non-finite GPU view was accepted.");
                VideoNative.xcv_set_view(renderer, 1, 0.5, 0.5); int reset = Pixel();
                Require(Math.Abs(reset - original) <= 2, "Reset changed the full image.");
                return Task.CompletedTask;
            });
            await Check("Native drag capture loss cancels movement and does not repeat", async () => {
                int moves = 0, releases = 0;
                var drag = new CameraDragGesture(_ => moves++, () => releases++);
                surface.PointerPressed += point => { drag.Begin(point); return true; };
                surface.PointerMoved += drag.Move; surface.PointerReleased += drag.End;
                try
                {
                    SendMessage(surface.WindowHandle, 0x0201, new IntPtr(1), Pack(100, 100));
                    SendMessage(surface.WindowHandle, 0x0200, new IntPtr(1), Pack(150, 100));
                    Require(moves == 1, "Native drag did not dispatch its direction.");
                    SendMessage(surface.WindowHandle, 0x0215, IntPtr.Zero, IntPtr.Zero);
                    int before = moves; await Task.Delay(220);
                    Require(!drag.IsDragging && releases == 1 && moves == before, "Native capture loss left movement running.");
                }
                finally { drag.End(); }
            });
            await Check("Hardware H264/H265 decoding continues while digital zoom is enabled", () => {
                foreach (var (extension, codec) in new[] { ("h264", 1), ("h265", 2) })
                {
                    VideoNative.xcv_set_view(renderer, 4, 0.3, 0.6);
                    byte[] sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "DiagnosticSamples", "test." + extension));
                    Require(VideoNative.xcv_push(renderer, sample, sample.Length, codec, 0, out var stats) > 0 && stats.Frames > 0,
                        "Zoom stopped " + extension + " hardware decoding: " + VideoNative.Error(renderer));
                }
                return Task.CompletedTask;
            });
        }
        catch (Exception ex) { results.Add(new("Gesture diagnostic fixture", false, ex.Message)); }
        finally
        {
            if (renderer != IntPtr.Zero) VideoNative.xcv_destroy(renderer);
            fixture.Close(); window.EnterPreview("Two lenses"); window.Activate(); await Settle(window);
        }
        return results;
    }

    private static IntPtr Pack(int x, int y) => new((long)(ushort)x | ((long)(ushort)y << 16));
    [StructLayout(LayoutKind.Sequential)] private struct PixelRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr window, out PixelRect rectangle);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
}
