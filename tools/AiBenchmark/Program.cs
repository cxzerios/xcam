using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XCam.Services;
using Microsoft.ML.OnnxRuntime;

if (args.Contains("--video")) {
    Exception? failure = null;
    var thread = new Thread(() => { try { VideoReplay.Run(args); } catch(Exception ex) { failure = ex; } });
    thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
    if (failure != null) throw failure; return;
}
string Arg(string key, string fallback) { int p = Array.IndexOf(args, key); return p >= 0 ? args[p + 1] : fallback; }
int lenses = int.Parse(Arg("--lenses", "1")), seconds = int.Parse(Arg("--seconds", "18"));
string mode = Arg("--mode", "detailed"), report = Arg("--report", "benchmark.json");
const int side = 1280;
int width = side, height = 720;
var bgr = Enumerable.Repeat((byte)114, side * side * 3).ToArray();
string path = Arg("--image", "");
if (path.Length > 0) {
    var source = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
    var crop = Arg("--crop", "0,0," + source.PixelWidth + "," + source.PixelHeight).Split(',').Select(int.Parse).ToArray();
    var image = new CroppedBitmap(source, new Int32Rect(crop[0], crop[1], crop[2], crop[3]));
    double scale = Math.Min((double)side / image.PixelWidth, (double)side / image.PixelHeight);
    var resized = new FormatConvertedBitmap(new TransformedBitmap(image, new ScaleTransform(scale, scale)), PixelFormats.Bgr24, null, 0);
    width = resized.PixelWidth; height = resized.PixelHeight;
    var compact = new byte[width * height * 3]; resized.CopyPixels(compact, width * 3, 0);
    for (int y = 0; y < height; y++) Array.Copy(compact, y * width * 3, bgr, y * side * 3, width * 3);
}
#if BASELINE
string implementation = "baseline";
var floats = new float[3 * side * side];
for (int p = 0; p < side * side; p++) for (int c = 0; c < 3; c++) floats[c * side * side + p] = bgr[p * 3 + c];
AiOptions options = new() { SmallObjectScan = mode == "detailed", IntervalSeconds = 3 };
#else
string implementation = "optimized";
AiOptions options = new AiOptions { Mode = mode }.Validated();
#endif
#if !BASELINE
if (args.Contains("--accuracy")) {
    var measurements = new List<object>();
    foreach (string profile in new[] { "economy", "balanced", "detailed" }) {
        var configuration = new AiOptions { Mode = profile }.Validated();
        using var settings = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(System.IO.Path.Combine(AppContext.BaseDirectory, "Models", "AI", configuration.ModelFile), settings);
        int edge = configuration.CaptureEdge;
        var pixels = new byte[edge * edge * 3];
        for (int y = 0; y < edge; y++) for (int x = 0; x < edge; x++) for (int c = 0; c < 3; c++)
            pixels[(y * edge + x) * 3 + c] = bgr[((y * side / edge) * side + x * side / edge) * 3 + c];
        using var frame = new AiFrame(pixels, width * edge / side, height * edge / side, Environment.TickCount64, edge);
        var analysis = PersonDetection.AnalyzeDetailed(session, frame, configuration, CancellationToken.None);
        measurements.Add(new { profile, summary = analysis.Counts.Summary,
            accepted = analysis.Boxes.Select(b => new { label = AiAnalysis.Label(b.Class), confidence = b.Score }),
            weakCandidates = analysis.Candidates.Select(b => new { label = AiAnalysis.Label(b.Class), confidence = b.Score }) });
    }
    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(report))!);
    await File.WriteAllTextAsync(report, JsonSerializer.Serialize(measurements, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(measurements)); return;
}
#endif
using var process = Process.GetCurrentProcess();
process.Refresh(); long initialPrivate = process.PrivateMemorySize64;
var detectors = Enumerable.Range(0, lenses).Select(_ => new PersonDetection()).ToArray();
long completed = 0, totalAge = 0; long maxAge = 0; string? error = null;
var ready = new bool[lenses];
for (int i = 0; i < lenses; i++) {
    int index = i;
    detectors[i].Configure(options);
    detectors[i].Changed += message => { if (message.StartsWith("AI unavailable")) error = message; };
    detectors[i].Detected += (_, at) => {
        long age = Environment.TickCount64 - at; Interlocked.Add(ref totalAge, age); Interlocked.Increment(ref completed);
        Interlocked.Exchange(ref maxAge, Math.Max(Interlocked.Read(ref maxAge), age)); ready[index] = true;
    };
}
void Submit(PersonDetection detector) {
#if BASELINE
    detector.Submit((float[])floats.Clone(), width, height);
#else
    if (detector.TryAcquireFrame(out var frame)) {
        if (frame.Side == side) bgr.CopyTo(frame.Pixels, 0);
        else for (int y = 0; y < frame.Side; y++) for (int x = 0; x < frame.Side; x++) for (int c = 0; c < 3; c++)
            frame.Pixels[(y * frame.Side + x) * 3 + c] = bgr[((y * side / frame.Side) * side + x * side / frame.Side) * 3 + c];
        frame.Width = width * frame.Side / side; frame.Height = height * frame.Side / side; detector.Submit(frame);
    }
#endif
}
if (mode != "off") {
    foreach (var detector in detectors) { detector.SetEnabled(true); Submit(detector); }
    var warm = Stopwatch.StartNew();
    while (!ready.All(r => r) && warm.Elapsed.TotalSeconds < 45 && error == null) await Task.Delay(100);
    if (!ready.All(r => r)) throw new Exception(error ?? "Warm-up timed out.");
}
long beforeCount = completed, beforeAge = totalAge;
maxAge = 0;
GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
process.Refresh(); long warmPrivate = process.PrivateMemorySize64;
long allocated = GC.GetTotalAllocatedBytes(true);
TimeSpan cpu = process.TotalProcessorTime;
var clock = Stopwatch.StartNew();
long peakPrivate = warmPrivate, peakWorking = process.WorkingSet64;
long next = 0;
while (clock.Elapsed.TotalSeconds < seconds && error == null) {
    if (mode != "off" && clock.ElapsedMilliseconds >= next) {
        next += options.IntervalSeconds * 1000;
        foreach (var detector in detectors) Submit(detector);
    }
    process.Refresh(); peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64); peakWorking = Math.Max(peakWorking, process.WorkingSet64);
    await Task.Delay(100);
}
double wall = clock.Elapsed.TotalSeconds, cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds;
long allocations = GC.GetTotalAllocatedBytes(true) - allocated;
#if BASELINE
int? activeSessions = null;
#else
int? activeSessions = PersonDetection.ActiveSessions;
#endif
foreach (var detector in detectors) detector.SetEnabled(false);
#if !BASELINE
await PersonDetection.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(15));
if (PersonDetection.ActiveSessions != 0) throw new Exception("AI off retained a model session.");
#endif
await Task.Delay(2500);
GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
process.Refresh();
var result = new {
    implementation, mode, lenses, logicalProcessors = Environment.ProcessorCount, measuredSeconds = wall,
    results = completed - beforeCount, activeSessions, cpuSeconds, cpuPercentOfOneCore = cpuSeconds / wall * 100,
    cpuPercentOfMachine = cpuSeconds / wall * 100 / Environment.ProcessorCount,
    allocatedMiB = allocations / 1048576.0, initialPrivateMiB = initialPrivate / 1048576.0,
    warmPrivateMiB = warmPrivate / 1048576.0, peakPrivateMiB = peakPrivate / 1048576.0,
    peakWorkingMiB = peakWorking / 1048576.0, afterOffPrivateMiB = process.PrivateMemorySize64 / 1048576.0,
    averageResultAgeMs = (completed - beforeCount) > 0 ? (totalAge - beforeAge) / (double)(completed - beforeCount) : 0,
    maxResultAgeMs = maxAge, error,
    methodology = "Isolated local AI service replay. Same frame is supplied to each lens. Excludes UI, live decode and network. Warm-up excluded; explicit GC only before measurement and after AI off."
};
Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(report))!);
await File.WriteAllTextAsync(report, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(result));
foreach (var detector in detectors) detector.Dispose();
if (error != null) Environment.ExitCode = 1;




