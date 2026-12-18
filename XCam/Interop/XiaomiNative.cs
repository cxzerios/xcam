using System.Runtime.InteropServices;

namespace XCam.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct CameraFrame
{
    public int Kind;
    public int Codec;
    public int Keyframe;
    public int SampleRate;
    public long PresentationTimeMs;
    public uint Sequence;
    public uint Size;
}

internal static class XiaomiNative
{
    private const string Library = "xmbridge.dll";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr xmb_version();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xmb_call(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string method,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string request,
        [Out] byte[] output, int capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr xmb_stream_open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string request,
        [Out] byte[] output, int capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xmb_stream_read(IntPtr handle, [Out] byte[] buffer,
        int capacity, out CameraFrame frame);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int xmb_stream_command(IntPtr handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string request,
        [Out] byte[] output, int capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void xmb_stream_close(IntPtr handle);
}
