using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using XCam.Services;

// Isolated, CPU-only model comparison. No product code, camera connections or preferences are changed.
internal static class ModelComparison
{
    internal sealed record Sample(string Name, string Path, int[]? Crop, bool OneCat, string Note);
    private sealed record Input(Sample Sample, AiFrame Frame);
    public static void Run(string profile, string manifest, string modelPath, string reportPath) {
        bool yolox = profile.StartsWith("yolox"), detailed = profile.EndsWith("detailed");
        var options = new AiOptions { Mode = profile == "yolox-nano" ? "economy" : detailed ? "detailed" : "balanced", Confidence = .1f }.Validated();
        var samples = JsonSerializer.Deserialize<Sample[]>(File.ReadAllText(manifest))!;
        int edge = yolox ? options.CaptureEdge : 1280;
        var images = samples.Select(sample => new Input(sample, Load(sample, edge))).ToArray();
        using var process = Process.GetCurrentProcess();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        process.Refresh(); long initialPrivate = process.PrivateMemorySize64;
        using var settings = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(modelPath, settings);
        Console.WriteLine($"{profile}: input {string.Join(',', session.InputMetadata.First().Value.Dimensions)}, output {string.Join(',', session.OutputMetadata.First().Value.Dimensions)}");
        // Reuse the exact production YOLOX buffers/core without editing or copying its implementation.
        Type? buffersType = yolox ? typeof(PersonDetection).GetNestedType("ModelBuffers", BindingFlags.NonPublic) : null;
        object? productionBuffers = buffersType == null ? null : Activator.CreateInstance(buffersType, BindingFlags.NonPublic | BindingFlags.Instance, null, [session, false], null);
        var analyzeCore = typeof(PersonDetection).GetMethod("AnalyzeCore", BindingFlags.NonPublic | BindingFlags.Static)!;
        using var alternative = yolox ? null : new V10(session);
        IReadOnlyList<DetectionBox> Analyze(AiFrame frame) => yolox
            ? ((AiAnalysis)analyzeCore.Invoke(null, [productionBuffers, frame, options, CancellationToken.None, false])!).Boxes
            : alternative!.Analyze(frame, detailed);
        try {
            // Warm the model and all preprocessing paths; input decoding and model loading are excluded.
            foreach (var image in images) Analyze(image.Frame);
            Analyze(images[0].Frame);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            process.Refresh(); long warmPrivate = process.PrivateMemorySize64;
            long peakPrivate = warmPrivate, peakWorking = process.WorkingSet64;
            var latency = new List<double>();
            var analyses = new List<object>();
            TimeSpan initialCpu = process.TotalProcessorTime;
            var total = Stopwatch.StartNew();
            for (int repeat = 0; repeat < 3; repeat++) foreach (var image in images) {
                var timer = Stopwatch.StartNew();
                var boxes = Analyze(image.Frame);
                latency.Add(timer.Elapsed.TotalMilliseconds);
                process.Refresh(); peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64); peakWorking = Math.Max(peakWorking, process.WorkingSet64);
                if (repeat != 0) continue;
                foreach (float threshold in new[] { .1f, .2f, .3f, .5f, .7f, .85f }) {
                    // The descending-score suppression result is monotone: weaker boxes cannot suppress stronger ones.
                    var accepted = boxes.Where(b => b.Score >= threshold).ToArray();
                    var counts = PersonDetection.Summarize(accepted);
                    int trueCats = Math.Min(1, counts.Cats);
                    analyses.Add(new {
                        sample = image.Sample.Name, threshold,
                        countAudit = image.Sample.OneCat ? new { correctCat = trueCats, missedCat = 1 - trueCats,
                            falsePredictions = accepted.Length - trueCats, wrongDogs = counts.Dogs, falseVehicles = counts.Vehicles,
                            exactCounts = counts.Cats == 1 && accepted.Length == 1 } : null,
                        counts = new { counts.People, counts.Cats, counts.Dogs, counts.AnimalCount, counts.Vehicles },
                        boxes = accepted.Select(b => new { label = AiAnalysis.Label(b.Class), confidence = b.Score,
                            x = b.X / image.Frame.Width, y = b.Y / image.Frame.Height, width = b.W / image.Frame.Width, height = b.H / image.Frame.Height })
                    });
                }
            }
            double cpuSeconds = (process.TotalProcessorTime - initialCpu).TotalSeconds;
            var result = new {
                profile, modelPath, modelSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(modelPath))),
                modelMiB = new FileInfo(modelPath).Length / 1048576.0, runtime = typeof(InferenceSession).Assembly.GetName().Version?.ToString(),
                provider = "CPUExecutionProvider", intraThreads = 1, interThreads = 1, logicalProcessors = Environment.ProcessorCount,
                inputShape = session.InputMetadata.First().Value.Dimensions, outputShape = session.OutputMetadata.First().Value.Dimensions,
                scansPerFrame = detailed ? 4 : 1, measuredFrames = latency.Count,
                averageScanMs = latency.Average(), medianScanMs = latency.Order().ElementAt(latency.Count / 2), maxScanMs = latency.Max(),
                cpuMsPerAnalyzedFrame = cpuSeconds * 1000 / latency.Count, wallSeconds = total.Elapsed.TotalSeconds,
                initialPrivateMiB = initialPrivate / 1048576.0, warmPrivateMiB = warmPrivate / 1048576.0,
                warmIncrementMiB = (warmPrivate - initialPrivate) / 1048576.0, peakPrivateMiB = peakPrivate / 1048576.0,
                peakWorkingMiB = peakWorking / 1048576.0,
                methodology = "Fresh process per profile; four fixed images; 5 warmup analyses; 3 timed passes (12 analyses). 1 CPU inference thread. Reused input/output buffers. Loading/JPEG decode excluded. Harness memory includes WPF imaging, runtime, loaded frames and one session. CPU includes harness bookkeeping. Not whole-app performance, live-video tracking, or mAP. YOLOX uses untouched production preprocessing/core via reflection. Alternatives use RGB/255, bilinear resize, centered 114 letterbox, end-to-end xyxy/score/class or raw xywh/class output depending on model, and the same suppression as XCam. Class/category filters match the app. GC only before measurement, never during it.",
                analyses
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            File.WriteAllText(reportPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Saved {profile}: mean {latency.Average():F1} ms, private {warmPrivate / 1048576.0:F1} MiB");
        } finally { (productionBuffers as IDisposable)?.Dispose(); foreach (var image in images) image.Frame.Dispose(); }
    }

    private static AiFrame Load(Sample sample, int edge) {
        var source = BitmapDecoder.Create(new Uri(sample.Path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        BitmapSource crop = sample.Crop is { } r ? new CroppedBitmap(source, new Int32Rect(r[0], r[1], r[2], r[3])) : source;
        double scale = Math.Min((double)edge / crop.PixelWidth, (double)edge / crop.PixelHeight);
        var image = new FormatConvertedBitmap(new TransformedBitmap(crop, new ScaleTransform(scale, scale)), PixelFormats.Bgr24, null, 0);
        var compact = new byte[image.PixelWidth * image.PixelHeight * 3]; image.CopyPixels(compact, image.PixelWidth * 3, 0);
        var pixels = Enumerable.Repeat((byte)114, edge * edge * 3).ToArray();
        for (int y = 0; y < image.PixelHeight; y++) Buffer.BlockCopy(compact, y * image.PixelWidth * 3, pixels, y * edge * 3, image.PixelWidth * 3);
        return new(pixels, image.PixelWidth, image.PixelHeight, Environment.TickCount64, edge);
    }

    private sealed class V10 : IDisposable
    {
        private readonly InferenceSession session;
        private readonly float[] input, output;
        private readonly OrtValue[] inputs, outputs;
        private readonly string[] inputNames, outputNames;
        private readonly RunOptions run = new();
        private readonly int size;
        private readonly bool raw;
        private readonly int rows;
        public V10(InferenceSession session) {
            this.session = session;
            int[] shape = session.InputMetadata.First().Value.Dimensions;
            int[] result = session.OutputMetadata.First().Value.Dimensions;
            // Official Ultralytics exports allow dynamic batch/spatial dimensions; compare at a fixed 640px.
            if (shape.Length == 4 && shape.Any(d => d < 0)) shape = [1, 3, 640, 640];
            if (result.Length == 3 && result.Any(d => d < 0)) result = result[1] == 84 ? [1, 84, 8400] : [1, 300, 6];
            if (shape.Length != 4 || shape[0] != 1 || shape[1] != 3 || shape[2] != shape[3] || result.Length != 3 || result[0] != 1 || (result[2] != 6 && result[1] != 84))
                throw new InvalidDataException("Expected static NCHW input with end-to-end [1,N,6] or raw [1,84,N] COCO output.");
            raw = result[1] == 84; rows = raw ? result[2] : result[1];
            size = shape[2]; input = new float[3 * size * size]; output = new float[result.Aggregate(1, (a,b) => a*b)];
            inputs = [OrtValue.CreateTensorValueFromMemory(input, shape.Select(x => (long)x).ToArray())];
            outputs = [OrtValue.CreateTensorValueFromMemory(output, result.Select(x => (long)x).ToArray())];
            inputNames = session.InputNames.ToArray(); outputNames = session.OutputNames.ToArray();
        }
        public IReadOnlyList<DetectionBox> Analyze(AiFrame frame, bool detailed) {
            var views = new List<(int X, int Y, int W, int H)> { (0, 0, frame.Width, frame.Height) };
            if (detailed) {
                int side = Math.Min(frame.Width, frame.Height), dx = frame.Width - side, dy = frame.Height - side;
                views.Add((0,0,side,side)); views.Add((dx/2,dy/2,side,side)); views.Add((dx,dy,side,side));
            }
            var boxes = new List<DetectionBox>();
            foreach (var view in views.Distinct()) {
                double ratio = Math.Min((double)size / view.W, (double)size / view.H);
                int w = (int)Math.Round(view.W * ratio), h = (int)Math.Round(view.H * ratio);
                int padX = (size - w) / 2, padY = (size - h) / 2;
                Array.Fill(input, 114 / 255f);
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) {
                    double fx = Math.Clamp((x + .5) * view.W / w - .5, 0, view.W - 1), fy = Math.Clamp((y + .5) * view.H / h - .5, 0, view.H - 1);
                    int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(x0 + 1, view.W - 1), y1 = Math.Min(y0 + 1, view.H - 1);
                    float ax = (float)(fx-x0), ay = (float)(fy-y0);
                    int destination = (y + padY) * size + x + padX;
                    for (int c = 0; c < 3; c++) {
                        float a = frame.Pixels[((view.Y+y0)*frame.Side+view.X+x0)*3+2-c];
                        float b = frame.Pixels[((view.Y+y0)*frame.Side+view.X+x1)*3+2-c];
                        float d = frame.Pixels[((view.Y+y1)*frame.Side+view.X+x0)*3+2-c];
                        float e = frame.Pixels[((view.Y+y1)*frame.Side+view.X+x1)*3+2-c];
                        input[c*size*size+destination] = MathF.Round((a+(b-a)*ax)*(1-ay)+(d+(e-d)*ax)*ay)/255;
                    }
                }
                session.Run(run, inputNames, inputs, outputNames, outputs);
                for (int row = 0; row < rows; row++) {
                    int p = row * 6;
                    float score; int category;
                    float x1, y1, x2, y2;
                    if (raw) {
                        category = 0; score = output[4*rows+row];
                        for (int c = 1; c < 80; c++) if (output[(4+c)*rows+row] > score) { category = c; score = output[(4+c)*rows+row]; }
                        float cx = output[row], cy = output[rows+row], bw = output[2*rows+row], bh = output[3*rows+row];
                        x1 = cx-bw/2; y1 = cy-bh/2; x2 = cx+bw/2; y2 = cy+bh/2;
                    } else { score = output[p+4]; category = (int)output[p+5]; x1 = output[p]; y1 = output[p+1]; x2 = output[p+2]; y2 = output[p+3]; }
                    if (!float.IsFinite(score) || score < .1f || (category != 0 && category is not (1 or 2 or 3 or 5 or 7) && category is not (>=14 and <=23))) continue;
                    float x = (float)(((x1+x2)/2-padX)/ratio+view.X), y = (float)(((y1+y2)/2-padY)/ratio+view.Y);
                    if (x < 0 || y < 0 || x >= frame.Width || y >= frame.Height) continue;
                    boxes.Add(new(x, y, (float)((x2-x1)/ratio), (float)((y2-y1)/ratio), score, category));
                }
            }
            return PersonDetection.Suppress(boxes);
        }
        public void Dispose() { foreach(var value in inputs) value.Dispose(); foreach(var value in outputs) value.Dispose(); run.Dispose(); }
    }
}
