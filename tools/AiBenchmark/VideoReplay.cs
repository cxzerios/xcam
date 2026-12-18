using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using XCam.Controls;
using XCam.Interop;
using XCam.Services;

internal static class VideoReplay
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);
    internal static void Run(string[] args) {
        string Arg(string key, string fallback) { int p = Array.IndexOf(args, key); return p >= 0 ? args[p + 1] : fallback; }
        int lenses = int.Parse(Arg("--lenses", "3")), seconds = int.Parse(Arg("--seconds", "12"));
        string mode = Arg("--mode", "detailed"), report = Arg("--report", "video-replay.json");
        var app = new Application();
        var wall = new UniformGrid { Columns = lenses };
        var surfaces = Enumerable.Range(0, lenses).Select(_ => new VideoSurface()).ToArray();
        foreach(var surface in surfaces) wall.Children.Add(surface);
        var label = new TextBlock { Text = "Local video replay", Foreground = Brushes.White };
        var layout = new DockPanel(); DockPanel.SetDock(label, Dock.Top); layout.Children.Add(label); layout.Children.Add(wall);
        var window = new Window { Width = 1100, Height = 650, Content = layout, Background = Brushes.Black, ShowInTaskbar = false, ShowActivated = false };
        window.ContentRendered += async (_, _) => {
            // Hide the test helper after creating its native surfaces; the dispatcher keeps running.
            ShowWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle, 0);
            using var stop = new CancellationTokenSource();
            var detectors = Enumerable.Range(0, lenses).Select(_ => new PersonDetection()).ToArray();
            var tasks = new List<Task>(); long decodedFrames = 0, results = 0; string? error = null;
            var ready = new bool[lenses];
#if BASELINE
            string implementation = "baseline";
            AiOptions options = new() { SmallObjectScan = mode == "detailed", IntervalSeconds = 3 };
#else
            string implementation = "optimized";
            AiOptions options = new AiOptions { Mode = mode }.Validated();
#endif
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
            double maxUiDelay = 0; long uiTicks = 0, lastUi = Environment.TickCount64;
            timer.Tick += (_, _) => { long now = Environment.TickCount64; maxUiDelay = Math.Max(maxUiDelay, Math.Max(0, now - lastUi - 100)); lastUi = now; uiTicks++; label.Text = "Frames: " + Interlocked.Read(ref decodedFrames); };
            try {
                window.UpdateLayout();
                for (int i = 0; i < lenses; i++) {
                    int index = i; IntPtr handle = surfaces[i].WindowHandle;
                    detectors[i].Configure(options); if (mode != "off") detectors[i].SetEnabled(true);
                    detectors[i].Detected += (_, _) => { ready[index] = true; Interlocked.Increment(ref results); };
                    detectors[i].Changed += message => { if(message.StartsWith("AI unavailable")) error = message; };
                    tasks.Add(Task.Factory.StartNew(() => {
                        IntPtr renderer = VideoNative.Create(handle); long nextAi = 0, frameIndex = 0;
                        byte[] packet = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "DiagnosticSamples", index % 2 == 0 ? "test.h264" : "test.h265"));
                        int codec = index % 2 == 0 ? 1 : 2;
                        var cadence = Stopwatch.StartNew();
                        try {
                            while (!stop.IsCancellationRequested) {
#if BASELINE
                                bool sample = detectors[index].Enabled && Environment.TickCount64 >= nextAi;
#else
                                AiFrame? lease = null;
                                bool sample = detectors[index].Enabled && Environment.TickCount64 >= nextAi && detectors[index].TryAcquireFrame(out lease);
#endif
                                VideoNative.xcv_ai_request(renderer, sample ? 1 : mode == "off" ? -1 : 0);
                                int count = VideoNative.xcv_push(renderer, packet, packet.Length, codec, frameIndex * 67, out var stats);
                                if(count < 0) throw new Exception(VideoNative.Error(renderer));
                                Interlocked.Add(ref decodedFrames, count); frameIndex++;
                                if(sample && count > 0) {
                                    nextAi = Environment.TickCount64 + options.IntervalSeconds * 1000;
#if BASELINE
                                    var pixels = new float[3 * 1280 * 1280];
                                    if(VideoNative.xcv_ai_input(renderer, pixels, pixels.Length) == 1) detectors[index].Submit(pixels, 1280, 720);
#else
                                    lease!.Width = lease.Side; lease.Height = lease.Side * 360 / 640;
                                    if(VideoNative.xcv_ai_input_bgr(renderer, lease.Pixels, lease.Pixels.Length, lease.Side) == 1) detectors[index].Submit(lease); else lease.Dispose();
#endif
                                }
#if !BASELINE
                                else lease?.Dispose();
#endif
                                long delay = frameIndex * 67 - cadence.ElapsedMilliseconds;
                                if(delay > 0) stop.Token.WaitHandle.WaitOne((int)delay);
                            }
                        } catch(Exception ex) { error = ex.Message; }
                        finally { VideoNative.xcv_destroy(renderer); }
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
                }
                var warm = Stopwatch.StartNew();
                while((mode == "off" ? warm.Elapsed.TotalSeconds < 2 : !ready.All(x => x)) && warm.Elapsed.TotalSeconds < 30 && error == null) await Task.Delay(100);
                if(mode != "off" && !ready.All(x => x)) throw new Exception(error ?? "Warm-up timed out.");
                using var process = Process.GetCurrentProcess(); process.Refresh();
                long peakPrivate = process.PrivateMemorySize64, peakWorking = process.WorkingSet64;
                TimeSpan cpu = process.TotalProcessorTime; long allocated = GC.GetTotalAllocatedBytes(true), firstFrames = decodedFrames, firstResults = results;
                var watch = Stopwatch.StartNew(); lastUi = Environment.TickCount64; timer.Start();
                while(watch.Elapsed.TotalSeconds < seconds && error == null) {
                    process.Refresh(); peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64); peakWorking = Math.Max(peakWorking, process.WorkingSet64); await Task.Delay(100);
                }
                timer.Stop(); double wallSeconds = watch.Elapsed.TotalSeconds, cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds;
                var measurement = new { implementation, mode, lenses, seconds = wallSeconds, cpuSeconds,
                    cpuPercentOfMachine = cpuSeconds / wallSeconds * 100 / Environment.ProcessorCount,
                    peakPrivateMiB = peakPrivate / 1048576.0, peakWorkingMiB = peakWorking / 1048576.0,
                    allocatedMiB = (GC.GetTotalAllocatedBytes(true) - allocated) / 1048576.0,
                    decodedFrames = decodedFrames - firstFrames, targetFramesPerSecondPerLens = 1000.0 / 67,
                    analysisResults = results - firstResults, uiTicks, maxUiDelayMs = maxUiDelay, error,
                    methodology = "Synthetic 640x360 H.264/H.265 replay at ~15 fps per lens in a hidden WPF test wall. Includes GPU decode, native AI readback, inference and dispatcher heartbeat; excludes Xiaomi networking, 2.5K video and the full XCam shell." };
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!);
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(measurement, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine(JsonSerializer.Serialize(measurement)); if(error != null) Environment.ExitCode = 1;
            } catch(Exception ex) { Console.WriteLine(ex); Environment.ExitCode = 1; }
            finally {
                timer.Stop(); stop.Cancel(); await Task.WhenAll(tasks);
                foreach(var detector in detectors) detector.Dispose();
#if !BASELINE
                await PersonDetection.WhenIdleAsync();
#endif
                window.Close(); app.Shutdown();
            }
        };
        app.Run(window);
    }
}


