using System.IO;
using XCam.Interop;
using XCam.Models;

namespace XCam.Services;

internal sealed record LiveStatus(string Message, bool IsLive = false, bool HasEnded = false,
    string Detail = "", ulong Frames = 0, int Width = 0, int Height = 0);

internal sealed class LiveStream(AccountSession account, CameraDevice camera, string quality, IntPtr window)
{
    private readonly object handleGate = new();
    private readonly CancellationTokenSource cancellation = new();
    private IntPtr handle;
    private Task? worker;
    internal readonly PersonDetection Ai = new();
    internal readonly AiEventRecorder AiRecorder = new();
    private long nextAiSample;
    private PanTiltController? panTilt;
    private VideoView videoView = new();
    public void SetVideoView(VideoView value) => Volatile.Write(ref videoView, value);
    private int recordingRequested, recordingActive, listeningRequested, audioCodec, audioRate;
    private long recordedMilliseconds;
    private volatile string recordingPath = "", recordingError = "", audioError = "", controlError = "";
    public bool RecordingRequested => Volatile.Read(ref recordingRequested) != 0;
    public bool RecordingActive => Volatile.Read(ref recordingActive) != 0;
    public bool Listening => Volatile.Read(ref listeningRequested) != 0;
    public bool AudioAvailable => Volatile.Read(ref audioCodec) != 0;
    public string RecordingPath => recordingPath;
    public string MediaError => controlError.Length > 0 ? controlError : recordingError.Length > 0 ? recordingError : audioError;
    public long RecordedMilliseconds => Interlocked.Read(ref recordedMilliseconds);
    public event Action? MediaChanged;
    public event Action<LiveStatus>? StatusChanged;

    public void Start()
    {
        Ai.Detected += (counts, capturedAt) => {
            if (Ai.Enabled && Ai.Options.AutoRecord && Ai.Options.Matches(counts) && Ai.LatestAnalysis is { } analysis) AiRecorder.Trigger(analysis);
        };
        if (camera.SupportsPtz) panTilt = new PanTiltController(SendPan, error => {
            controlError = "Camera control: " + error.Message; MediaChanged?.Invoke();
        });
        // Native reads block for incoming packets: keep them out of the CLR pool.
        worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Run()
    {
        IntPtr renderer = IntPtr.Zero;
        IntPtr recorder = IntPtr.Zero, audio = IntPtr.Zero;
        byte[] mediaError = new byte[4096];
        int recordingCodec = 0, recordingAudioCodec = 0, playingCodec = 0, playingRate = 0;
        long recordingStart = 0;
        void CloseRecorder()
        {
            if (recorder == IntPtr.Zero) return;
            if (MediaNative.xcr_close(recorder, mediaError, mediaError.Length) < 0) recordingError = MediaNative.Error(mediaError);
            recorder = IntPtr.Zero; Volatile.Write(ref recordingActive, 0); MediaChanged?.Invoke();
        }
        try
        {
            StatusChanged?.Invoke(new("Connecting to camera…"));
            renderer = VideoNative.Create(window);
            var opened = XiaomiBridge.Open(new {
                user_id = account.UserId, did = camera.Id, model = camera.Model,
                ip = camera.Ip, channel = camera.Channel, quality, audio = true
            });
            lock (handleGate)
            {
                handle = opened.Handle;
                if (cancellation.IsCancellationRequested)
                {
                    XiaomiNative.xmb_stream_close(handle);
                    handle = IntPtr.Zero;
                    return;
                }
            }
            IntPtr session = opened.Handle;
            StatusChanged?.Invoke(new("Connected · waiting for a keyframe…"));
            byte[] buffer = new byte[1024 * 1024];
            bool haveKeyframe = false;
            int reportedWidth = 0, reportedHeight = 0, reportedCodec = 0;
            VideoView? appliedView = null;
            AiAnalysis? appliedAnalysis = null;
            AiOptions? appliedBoxOptions = null;
            long reportedRecordingSecond = -1;
            while (!cancellation.IsCancellationRequested)
            {
                int length = XiaomiNative.xmb_stream_read(session, buffer, buffer.Length, out var frame);
                if (length == -2)
                {
                    if (frame.Size > 32 * 1024 * 1024) throw new BridgeException("The camera sent an unexpectedly large frame.");
                    buffer = new byte[checked((int)frame.Size + 65536)];
                    continue; // This packet was dropped by the bridge; use the next one.
                }
                if (length < 0)
                {
                    if (cancellation.IsCancellationRequested) break;
                    throw new BridgeException("The camera connection ended. Press Play to reconnect.");
                }
                AiRecorder.Tick(Ai.Enabled, Ai.Options);
                if (!RecordingRequested) CloseRecorder();
                if (!Listening && audio != IntPtr.Zero) { MediaNative.xca_destroy(audio); audio = IntPtr.Zero; }
                if (length == 0) continue;
                if (frame.Kind == 2)
                {
                    if (recorder != IntPtr.Zero && recordingAudioCodec != 0 && recordingAudioCodec != frame.Codec)
                    {
                        recordingError = "Recording ended because the audio codec changed.";
                        Volatile.Write(ref recordingRequested, 0); CloseRecorder();
                    }
                    bool firstAudio = !AudioAvailable;
                    Volatile.Write(ref audioCodec, frame.Codec); Volatile.Write(ref audioRate, frame.SampleRate);
                    if (firstAudio) MediaChanged?.Invoke();
                    if (Listening)
                    {
                        if (audio != IntPtr.Zero && (playingCodec != frame.Codec || playingRate != frame.SampleRate)) { MediaNative.xca_destroy(audio); audio = IntPtr.Zero; }
                        if (audio == IntPtr.Zero)
                        {
                            audio = MediaNative.xca_create(frame.Codec, frame.SampleRate, 1, mediaError, mediaError.Length);
                            playingCodec = frame.Codec; playingRate = frame.SampleRate;
                        }
                        if (audio == IntPtr.Zero || MediaNative.xca_push(audio, buffer, length, mediaError, mediaError.Length) < 0)
                        {
                            audioError = MediaNative.Error(mediaError); Volatile.Write(ref listeningRequested, 0);
                            if (audio != IntPtr.Zero) { MediaNative.xca_destroy(audio); audio = IntPtr.Zero; }
                            MediaChanged?.Invoke();
                        }
                    }
                    if (recorder != IntPtr.Zero && MediaNative.xcr_push(recorder, buffer, length, 2, frame.PresentationTimeMs, 1, mediaError, mediaError.Length) < 0)
                    {
                        recordingError = MediaNative.Error(mediaError); Volatile.Write(ref recordingRequested, 0); CloseRecorder();
                    }
                    continue;
                }
                if (frame.Kind != 1) continue;
                if (!haveKeyframe && frame.Keyframe == 0) continue;
                haveKeyframe = true;
                var view = Volatile.Read(ref videoView);
                if (view != appliedView)
                {
                    if (VideoNative.xcv_set_view(renderer, view.Zoom, view.CenterX, view.CenterY) < 0)
                        throw new InvalidOperationException("The video view is invalid.");
                    appliedView = view;
                }
                AiFrame? aiFrame = null;
                var analysis = Ai.Enabled ? Ai.LatestAnalysis : null;
                if (analysis != null && Environment.TickCount64 - analysis.CapturedAt > 10000) analysis = null;
                var boxOptions = Ai.Options;
                if (!ReferenceEquals(analysis, appliedAnalysis) || boxOptions != appliedBoxOptions) {
                    var overlays = VideoNative.Overlays(analysis, boxOptions, Ai.Enabled, Environment.TickCount64);
                    if (VideoNative.xcv_set_boxes(renderer, overlays, overlays.Length) < 0)
                        throw new InvalidOperationException("Could not update detection boxes.");
                    appliedAnalysis = analysis; appliedBoxOptions = boxOptions;
                }
                bool sampleAi = Ai.Enabled && Environment.TickCount64 >= nextAiSample && Ai.TryAcquireFrame(out aiFrame);
                VideoNative.xcv_ai_request(renderer, !Ai.Enabled ? -1 : sampleAi ? 1 : 0);
                int decoded = VideoNative.xcv_push(renderer, buffer, length, frame.Codec,
                    frame.PresentationTimeMs, out var stats);
                if (aiFrame != null) {
                    if (sampleAi && decoded > 0) {
                        nextAiSample = Environment.TickCount64 + Ai.Options.SampleMilliseconds;
                        double scale = Math.Min((double)aiFrame.Side / stats.Width, (double)aiFrame.Side / stats.Height);
                        aiFrame.Width = (int)(stats.Width * scale); aiFrame.Height = (int)(stats.Height * scale);
                        if (VideoNative.xcv_ai_input_bgr(renderer, aiFrame.Pixels, aiFrame.Pixels.Length, aiFrame.Side) > 0 && Ai.Enabled) Ai.Submit(aiFrame);
                        else aiFrame.Dispose();
                    } else aiFrame.Dispose();
                }
                if (decoded < 0) throw new InvalidOperationException(VideoNative.Error(renderer));
                AiRecorder.Process(buffer, length, frame, stats, Ai.Enabled, Ai.Options, camera.Name + "_" + camera.Channel);
                if (RecordingRequested && recorder == IntPtr.Zero && frame.Keyframe != 0 && stats.Width > 0 && stats.Height > 0)
                {
                    try
                    {
                        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "XCam");
                        Directory.CreateDirectory(directory);
                        string label = string.Concat(camera.Name.Take(48).Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
                        recordingPath = Path.Combine(directory, $"{label}_{(camera.Channel == "" ? "0" : camera.Channel)}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid().ToString("N")[..6]}.mkv");
                        recorder = MediaNative.xcr_open(recordingPath, frame.Codec, stats.Width, stats.Height, buffer, length,
                            Volatile.Read(ref audioCodec), Volatile.Read(ref audioRate), mediaError, mediaError.Length);
                        if (recorder == IntPtr.Zero) throw new IOException(MediaNative.Error(mediaError));
                        recordingStart = frame.PresentationTimeMs; recordingCodec = frame.Codec;
                        recordingAudioCodec = Volatile.Read(ref audioCodec);
                        Volatile.Write(ref recordingActive, 1); MediaChanged?.Invoke();
                    }
                    catch (Exception ex) { recordingError = ex.Message; Volatile.Write(ref recordingRequested, 0); MediaChanged?.Invoke(); }
                }
                if (recorder != IntPtr.Zero)
                {
                    if (recordingCodec != frame.Codec || MediaNative.xcr_push(recorder, buffer, length, 1, frame.PresentationTimeMs, frame.Keyframe, mediaError, mediaError.Length) < 0)
                    {
                        recordingError = recordingCodec != frame.Codec ? "Recording ended because the video codec changed." : MediaNative.Error(mediaError);
                        Volatile.Write(ref recordingRequested, 0); CloseRecorder();
                    }
                    else
                    {
                        long milliseconds = Math.Max(0, frame.PresentationTimeMs - recordingStart);
                        Interlocked.Exchange(ref recordedMilliseconds, milliseconds);
                        if (milliseconds / 1000 != reportedRecordingSecond)
                        {
                            reportedRecordingSecond = milliseconds / 1000; MediaChanged?.Invoke();
                        }
                    }
                }
                if (stats.Frames > 0 && (stats.Width != reportedWidth || stats.Height != reportedHeight || frame.Codec != reportedCodec))
                {
                    reportedWidth = stats.Width; reportedHeight = stats.Height; reportedCodec = frame.Codec;
                    string codec = frame.Codec == 2 ? "H.265" : "H.264";
                    StatusChanged?.Invoke(new("Live", true, Detail: $"{stats.Width} × {stats.Height}  ·  {codec}  ·  GPU decoding", Frames: stats.Frames, Width: stats.Width, Height: stats.Height));
                }
            }
            StatusChanged?.Invoke(new("Stopped", HasEnded: true));
        }
        catch (Exception exception)
        {
            if (!cancellation.IsCancellationRequested)
                StatusChanged?.Invoke(new(exception.Message, HasEnded: true));
        }
        finally
        {
            Ai.Dispose(); AiRecorder.Dispose();
            _ = panTilt?.StopAsync();
            CloseRecorder();
            if (audio != IntPtr.Zero) MediaNative.xca_destroy(audio);
            Volatile.Write(ref recordingRequested, 0); Volatile.Write(ref listeningRequested, 0);
            CloseSession();
            if (renderer != IntPtr.Zero) VideoNative.xcv_destroy(renderer);
        }
    }

    public void ToggleRecording()
    {
        recordingError = "";
        if (!RecordingRequested && RecordingActive) return;
        Volatile.Write(ref recordingRequested, RecordingRequested ? 0 : 1);
        if (RecordingRequested) Interlocked.Exchange(ref recordedMilliseconds, 0);
        MediaChanged?.Invoke();
    }

    public void SetListening(bool listen)
    {
        audioError = ""; Volatile.Write(ref listeningRequested, listen && AudioAvailable ? 1 : 0); MediaChanged?.Invoke();
    }

    public void Pan(string direction, bool hold)
    {
        if (cancellation.IsCancellationRequested) return;
        Ai.PeopleCounting.Suspend();
        controlError = ""; panTilt?.Press(direction, hold);
    }

    public void ReleasePan(bool cancelPending = true) => panTilt?.Release(cancelPending);

    private void SendPan(string direction)
    {
        Ai.PeopleCounting.Suspend();
        lock (handleGate)
        {
            if (handle != IntPtr.Zero && !cancellation.IsCancellationRequested)
                XiaomiBridge.Command(handle, new { method = "ptz.step", direction });
        }
    }

    private void CloseSession()
    {
        IntPtr old;
        lock (handleGate) { old = handle; handle = IntPtr.Zero; }
        // close unblocks the reader; never hold a managed lock while awaiting it.
        if (old != IntPtr.Zero) XiaomiNative.xmb_stream_close(old);
    }

    public async Task StopAsync()
    {
        cancellation.Cancel();
        Task? controlsStopped = panTilt?.StopAsync();
        // A MISS command may hold handleGate while waiting for its reply.
        // Closing must also run off the UI thread.
        await Task.Run(CloseSession);
        if (worker != null) await worker;
        if (controlsStopped != null) await controlsStopped;
    }
}




