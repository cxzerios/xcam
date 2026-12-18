using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using XCam.Interop;
using XCam.Models;

namespace XCam.Services;

// Called only by the stream reader; the detector only publishes a trigger timestamp.
internal sealed class AiEventRecorder(string? outputFolder = null, Func<long>? clock = null) : IDisposable
{
    private IntPtr recorder;
    private AiAnalysis? pendingAnalysis;
    private string? clipPath;
    private AiClipInfo? clipInfo;
    public void Trigger(AiAnalysis analysis) { Volatile.Write(ref pendingAnalysis, analysis); Trigger(analysis.CapturedAt); }
    private int reset;
    private long Now => clock?.Invoke() ?? Environment.TickCount64;
    public void Cancel() { Interlocked.Exchange(ref pendingAt, -1); Interlocked.Exchange(ref pendingAnalysis, null); Interlocked.Exchange(ref reset, 1); }
    private long startPts, openedAt, nextAllowed, pendingAt = -1;
    private int duration, codec;
    private readonly byte[] error = new byte[4096];
    public string Status { get; private set; } = "";
    public event Action? Changed;
    public void Trigger(long capturedAt) => Interlocked.Exchange(ref pendingAt, capturedAt);
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "XCam", "AI events");
    public void Tick(bool enabled, AiOptions options) {
        if (Interlocked.Exchange(ref reset, 0) != 0) Close(options.CooldownSeconds);
        if (!enabled || !options.AutoRecord) {
            Interlocked.Exchange(ref pendingAt, -1); Interlocked.Exchange(ref pendingAnalysis, null); Close(options.CooldownSeconds);
        } else if (recorder != IntPtr.Zero && Now - openedAt >= duration * 1000L) Close(options.CooldownSeconds);
    }
    internal static bool Eligible(bool aiEnabled, AiOptions options, long detectedAt, long now, long cooldownUntil) =>
        aiEnabled && options.AutoRecord && detectedAt >= 0 && now - detectedAt is >= 0 and <= 10000 && now >= cooldownUntil;
    public void Process(byte[] packet, int length, CameraFrame frame, VideoStatistics stats, bool enabled, AiOptions options, string lens)
    {
        long now = Now;
        Tick(enabled, options);
        if (!enabled || !options.AutoRecord) { Interlocked.Exchange(ref pendingAt, -1); Close(options.CooldownSeconds); return; }
        try {
            if (recorder == IntPtr.Zero && frame.Keyframe != 0 && stats.Width > 0 &&
                Eligible(enabled, options, Interlocked.Read(ref pendingAt), now, nextAllowed)) {
                Interlocked.Exchange(ref pendingAt, -1);
                string destination = outputFolder ?? Folder;
                Directory.CreateDirectory(destination);
                string name = string.Concat(lens.Take(60).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                string path = Path.Combine(destination, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.mkv");
                recorder = MediaNative.xcr_open(path, frame.Codec, stats.Width, stats.Height, packet, length, 0, 0, error, error.Length);
                if (recorder == IntPtr.Zero) throw new IOException(MediaNative.Error(error));
                startPts = frame.PresentationTimeMs; openedAt = now; codec = frame.Codec; duration = options.ClipSeconds;
                clipPath = path;
                AiClipLibrary.Active.TryAdd(path, 0);
                var analysis = Interlocked.Exchange(ref pendingAnalysis, null);
                clipInfo = new(lens, analysis?.Counts.Summary ?? "AI detection", DateTime.UtcNow, duration, false);
                File.WriteAllText(Path.ChangeExtension(path, ".json"), JsonSerializer.Serialize(clipInfo));
                if (analysis?.Image() is { } image) {
                    var encoder = new JpegBitmapEncoder { QualityLevel = 80 }; encoder.Frames.Add(BitmapFrame.Create(image));
                    using var thumbnail = File.Create(Path.ChangeExtension(path, ".jpg")); encoder.Save(thumbnail);
                }
                Status = $"AI recording · {duration}s clip"; Changed?.Invoke();
            }
            if (recorder == IntPtr.Zero) return;
            if (codec != frame.Codec) throw new IOException("Camera video codec changed.");
            if (MediaNative.xcr_push(recorder, packet, length, 1, frame.PresentationTimeMs, frame.Keyframe, error, error.Length) < 0)
                throw new IOException(MediaNative.Error(error));
            if (frame.PresentationTimeMs - startPts >= duration * 1000L) Close(options.CooldownSeconds);
        } catch (Exception ex) {
            Close(options.CooldownSeconds);
            nextAllowed = now + Math.Max(5, options.CooldownSeconds) * 1000L;
            Status = "AI recording failed · " + ex.Message; Changed?.Invoke();
        }
    }
    private void Close(int cooldown) {
        if (recorder == IntPtr.Zero) return;
        var old = recorder; recorder = IntPtr.Zero;
        int result = MediaNative.xcr_close(old, error, error.Length);
        if (clipPath != null) AiClipLibrary.Active.TryRemove(clipPath, out _);
        nextAllowed = Now + cooldown * 1000L;
        Interlocked.Exchange(ref pendingAt, -1);
        Interlocked.Exchange(ref pendingAnalysis, null);
        if (clipPath != null && clipInfo != null) {
            try { File.WriteAllText(Path.ChangeExtension(clipPath, ".json"), JsonSerializer.Serialize(clipInfo with { Completed = result >= 0 })); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status = "Clip saved · could not update its event details: " + ex.Message; Changed?.Invoke(); return; }
        }
        Status = result < 0 ? "AI recording failed · " + MediaNative.Error(error) : "AI clip saved · Videos / XCam / AI events";
        Changed?.Invoke();
    }
    public void Dispose() => Close(0);
}


