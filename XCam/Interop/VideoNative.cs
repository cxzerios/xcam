using System.Runtime.InteropServices;
using System.Text;

namespace XCam.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct VideoStatistics
{
    public int Width;
    public int Height;
    public ulong Frames;
}

internal static class VideoNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct DetectionOverlay
    {
        public float X, Y, Width, Height, Score;
        public int Category;
    }
    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcv_set_boxes(IntPtr renderer, DetectionOverlay[] boxes, int count);

    internal static DetectionOverlay[] Overlays(Services.AiAnalysis? analysis, Services.AiOptions options, bool enabled, long now) =>
        !enabled || analysis == null || analysis.Width <= 0 || analysis.Height <= 0 || now - analysis.CapturedAt > 10000
            ? [] : analysis.Boxes.Where(b => options.ShowsBox(b.Class)).Take(256).Select(b => new DetectionOverlay {
                X = b.X / analysis.Width, Y = b.Y / analysis.Height, Width = b.W / analysis.Width, Height = b.H / analysis.Height,
                Score = b.Score, Category = b.Class
            }).ToArray();
    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcv_ai_input_bgr(IntPtr renderer, [Out] byte[] input, int count, int edge);
    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void xcv_ai_request(IntPtr renderer, int enabled);
    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcv_ai_input(IntPtr renderer, [Out] float[] input, int count);
    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr xcv_create(IntPtr window, [Out] byte[] error, int capacity);

    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcv_push(IntPtr renderer, byte[] data, int length, int codec, long pts, out VideoStatistics stats);

    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcv_test_pattern(IntPtr renderer);

    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcv_set_view(IntPtr renderer, double zoom, double centerX, double centerY);

    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcv_test_pixel(IntPtr renderer, int x, int y, out uint color);

    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcv_error(IntPtr renderer, [Out] byte[] error, int capacity);

    [DllImport("xcam_video.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void xcv_destroy(IntPtr renderer);

    internal static string Error(IntPtr renderer)
    {
        byte[] buffer = new byte[4096];
        int length = xcv_error(renderer, buffer, buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, Math.Clamp(length, 0, buffer.Length));
    }

    internal static IntPtr Create(IntPtr window)
    {
        byte[] buffer = new byte[4096];
        IntPtr renderer = xcv_create(window, buffer, buffer.Length);
        if (renderer == IntPtr.Zero)
        {
            int end = Array.IndexOf(buffer, (byte)0);
            throw new InvalidOperationException(Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end));
        }
        return renderer;
    }
}
