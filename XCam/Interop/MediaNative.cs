using System.Runtime.InteropServices;
using System.Text;

namespace XCam.Interop;

internal static class MediaNative
{
    private const string Library = "xcam_video.dll";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr xcr_open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int codec, int width, int height, byte[] data, int length, int audioCodec, int rate, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcr_push(IntPtr recorder, byte[] data, int length, int kind, long pts, int key, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcr_close(IntPtr recorder, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xcr_probe([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out int width, out int height, out int audioTracks, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr xca_create(int codec, int rate, int play, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xca_push(IntPtr audio, byte[] data, int length, [Out] byte[] error, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void xca_destroy(IntPtr audio);
    internal static string Error(byte[] buffer)
    {
        int end = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
    }
}
