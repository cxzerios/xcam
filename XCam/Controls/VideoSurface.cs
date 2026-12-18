using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace XCam.Controls;

public sealed class VideoSurface : HwndHost
{
    public IntPtr WindowHandle { get; private set; }
    public event Action? Clicked;
    internal event Func<Point, int, bool, bool>? WheelInput;
    internal event Func<Point, bool>? PointerPressed;
    internal event Action<Point>? PointerMoved;
    internal event Action? PointerReleased;
    private PixelRect? appliedClip;
    private bool dragging;
    private IntPtr gestureCursor;
    internal void SetGestureCursor(bool draggable, bool cameraPan)
        => gestureCursor = draggable ? LoadCursor(IntPtr.Zero, new IntPtr(cameraPan ? 32646 : 32649)) : IntPtr.Zero;

    public VideoSurface()
    {
        LayoutUpdated += (_, _) => UpdateViewportClip();
        IsVisibleChanged += (_, _) => UpdateViewportClip();
    }

    protected override IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0020 && gestureCursor != IntPtr.Zero) { SetCursor(gestureCursor); handled = true; return new IntPtr(1); }
        if (message == 0x0201) // WM_LBUTTONDOWN: select first, then start an explicitly available gesture.
        {
            Clicked?.Invoke();
            if (PointerPressed?.Invoke(LocalPoint(lParam)) == true)
            {
                dragging = true; SetCapture(hwnd); handled = true; return IntPtr.Zero;
            }
        }
        if (message == 0x0200 && dragging)
        {
            if ((wParam.ToInt64() & 1) == 0) CancelPointer();
            else PointerMoved?.Invoke(LocalPoint(lParam));
            handled = true; return IntPtr.Zero;
        }
        if (message == 0x0202 && dragging) { CancelPointer(); handled = true; return IntPtr.Zero; }
        if (message is 0x0215 or 0x001F or 0x0008) CancelPointer(); // capture loss, cancel, focus loss
        if (message == 0x020A) // WM_MOUSEWHEEL: let the surrounding WPF scroll viewer handle it.
        {
            int delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xffff));
            Point screen = new(unchecked((short)(lParam.ToInt64() & 0xffff)), unchecked((short)((lParam.ToInt64() >> 16) & 0xffff)));
            bool control = (wParam.ToInt64() & 8) != 0 || Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            if (WheelInput?.Invoke(PointFromScreen(screen), delta, control) == true) { handled = true; return IntPtr.Zero; }
            RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount,
                delta) { RoutedEvent = Mouse.MouseWheelEvent });
            handled = true;
            return IntPtr.Zero;
        }
        return base.WndProc(hwnd, message, wParam, lParam, ref handled);
    }

    private Point LocalPoint(IntPtr packed)
    {
        // Win32 mouse positions are client pixels; gesture distances are DIPs.
        var point = new PixelPoint { X = unchecked((short)(packed.ToInt64() & 0xffff)), Y = unchecked((short)((packed.ToInt64() >> 16) & 0xffff)) };
        ClientToScreen(WindowHandle, ref point);
        return PointFromScreen(new Point(point.X, point.Y));
    }
    internal void CancelPointer()
    {
        if (!dragging) return;
        dragging = false;
        if (GetCapture() == WindowHandle) ReleaseCapture();
        PointerReleased?.Invoke();
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        UpdateViewportClip();
    }

    private void UpdateViewportClip()
    {
        if (WindowHandle == IntPtr.Zero) return;
        var clip = new PixelRect();
        Rect visible = ViewportClipping.VisibleBounds(this);
        if (!visible.IsEmpty && PresentationSource.FromVisual(this) != null && GetClientRect(WindowHandle, out var client))
        {
            var origin = new PixelPoint();
            if (!ClientToScreen(WindowHandle, ref origin)) return;
            Point topLeft = PointToScreen(visible.TopLeft), bottomRight = PointToScreen(visible.BottomRight);
            clip = new PixelRect {
                Left = Math.Clamp((int)Math.Ceiling(topLeft.X - origin.X), 0, client.Right),
                Top = Math.Clamp((int)Math.Ceiling(topLeft.Y - origin.Y), 0, client.Bottom),
                Right = Math.Clamp((int)Math.Floor(bottomRight.X - origin.X), 0, client.Right),
                Bottom = Math.Clamp((int)Math.Floor(bottomRight.Y - origin.Y), 0, client.Bottom)
            };
            if (clip.Right <= clip.Left || clip.Bottom <= clip.Top) clip = new PixelRect();
        }
        if (appliedClip == clip) return;
        IntPtr region = CreateRectRgn(clip.Left, clip.Top, clip.Right, clip.Bottom);
        if (region == IntPtr.Zero) return;
        // Windows owns the region after a successful call. Keep the full video
        // size/aspect ratio; only mask pixels outside the current viewport.
        if (SetWindowRgn(WindowHandle, region, true) == 0) { DeleteObject(region); return; }
        appliedClip = clip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct PixelRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PixelPoint { public int X, Y; }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr value);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr window, out PixelRect rectangle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(IntPtr window, ref PixelPoint point);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetCapture();
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursor);
    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ReleaseCapture();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int extendedStyle, string className, string windowName,
        int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr window);

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        WindowHandle = CreateWindowEx(0, "static", "XCam video", 0x50000000 | 0x04000000 | 0x02000000,
            0, 0, Math.Max(1, (int)ActualWidth), Math.Max(1, (int)ActualHeight),
            hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (WindowHandle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        appliedClip = null;
        UpdateViewportClip();
        return new HandleRef(this, WindowHandle);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        CancelPointer();
        DestroyWindow(hwnd.Handle);
        WindowHandle = IntPtr.Zero;
        appliedClip = null;
    }
}
