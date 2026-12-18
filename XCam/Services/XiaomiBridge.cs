using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using XCam.Interop;

namespace XCam.Services;

internal sealed class BridgeException(string message) : Exception(message);

internal sealed class XiaomiBridge
{
    // The Go runtime must remain loaded for the lifetime of the process.
    public string Version => Marshal.PtrToStringUTF8(XiaomiNative.xmb_version()) ?? "unknown";

    public Task<JsonElement> CallAsync(string method, object request) =>
        Task.Run(() => Call(method, request));

    public JsonElement Call(string method, object request)
    {
        string json = JsonSerializer.Serialize(request);
        return Invoke((buffer, capacity) => XiaomiNative.xmb_call(method, json, buffer, capacity));
    }

    internal static JsonElement Invoke(Func<byte[], int, int> call)
    {
        byte[] buffer = new byte[256 * 1024];
        int needed = call(buffer, buffer.Length);
        // Retrying executes the operation again. Use a generous initial buffer
        // and never automatically repeat a login, motor command or other write.
        if (needed > buffer.Length)
            throw new BridgeException($"Bridge response requires {needed:N0} bytes; operation was not repeated.");
        if (needed < 0)
            throw new BridgeException($"Bridge call failed ({needed}).");
        return Parse(buffer, needed);
    }

    internal static JsonElement Parse(byte[] buffer, int length)
    {
        if (length <= 0) throw new BridgeException("The camera bridge returned an empty response.");
        using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
        JsonElement response = document.RootElement.Clone();
        if (!response.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            throw new BridgeException(response.TryGetProperty("error", out var error)
                ? error.GetString() ?? "Camera bridge error." : "Camera bridge error.");
        return response;
    }

    internal static (IntPtr Handle, JsonElement Info) Open(object request)
    {
        byte[] buffer = new byte[64 * 1024];
        IntPtr handle = XiaomiNative.xmb_stream_open(JsonSerializer.Serialize(request), buffer, buffer.Length);
        try
        {
            int length = Array.IndexOf(buffer, (byte)0);
            var info = Parse(buffer, length < 0 ? buffer.Length : length);
            if (handle == IntPtr.Zero) throw new BridgeException("The camera session could not be opened.");
            return (handle, info);
        }
        catch
        {
            if (handle != IntPtr.Zero) XiaomiNative.xmb_stream_close(handle);
            throw;
        }
    }

    internal static JsonElement Command(IntPtr handle, object request)
    {
        string json = JsonSerializer.Serialize(request);
        return Invoke((buffer, capacity) => XiaomiNative.xmb_stream_command(handle, json, buffer, capacity));
    }
}
