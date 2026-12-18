using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Threading.Channels;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace XCam.Services;

internal sealed record SceneCounts(int People, int Cats, int Dogs, int Vehicles)
{
    public IReadOnlyDictionary<string, int> OtherAnimals { get; init; } = new Dictionary<string, int>();
    public int AnimalCount => Cats + Dogs + OtherAnimals.Values.Sum();
    private static string Quantity(int n, string singular, string plural) => $"{n} {(n == 1 ? singular : plural)}";
    public string Summary {
        get {
            var animals = new List<string>();
            if (Cats > 0) animals.Add(Quantity(Cats, "cat", "cats"));
            if (Dogs > 0) animals.Add(Quantity(Dogs, "dog", "dogs"));
            foreach (var animal in OtherAnimals.Where(a => a.Value > 0))
                animals.Add(Quantity(animal.Value, animal.Key, animal.Key is "sheep" ? "sheep" : animal.Key + "s"));
            string detail = animals.Count > 0 ? " (" + string.Join(", ", animals) + ")" : "";
            return $"Estimated: {Quantity(People, "person", "people")} · {Quantity(AnimalCount, "animal", "animals")}{detail} · {Quantity(Vehicles, "vehicle", "vehicles")}";
        }
    }
}

internal sealed record DetectionBox(float X, float Y, float W, float H, float Score, int Class);
internal sealed record AiAnalysis(SceneCounts Counts, IReadOnlyList<DetectionBox> Boxes, int Width, int Height, long CapturedAt, byte[] PreviewBgr)
{
    public IReadOnlyList<DetectionBox> Candidates { get; init; } = [];
    public BitmapSource Image() {
        var bitmap = BitmapSource.Create(PersonDetection.CaptureSize, PersonDetection.CaptureSize, 96, 96, PixelFormats.Bgr24, null, PreviewBgr, PersonDetection.CaptureSize * 3);
        var image = new CroppedBitmap(bitmap, new System.Windows.Int32Rect(0, 0, Width, Height));
        image.Freeze(); return image;
    }
    public static string Label(int category) => category switch {
        0 => "Person", 1 => "Bicycle", 2 => "Car", 3 => "Motorcycle", 5 => "Bus", 7 => "Truck",
        >= 14 and <= 23 => new[] { "Bird", "Cat", "Dog", "Horse", "Sheep", "Cow", "Elephant", "Bear", "Zebra", "Giraffe" }[category - 14], _ => "Object"
    };
}
internal sealed record AiFrame(float[] Pixels, int Width, int Height, long CapturedAt);

// One latest-frame queue per lens; inference is serialized across the wall.
internal sealed class PersonDetection : IDisposable
{
    internal const int CaptureSize = 1280;
    private static readonly SemaphoreSlim inferenceGate = new(1);
    private volatile CancellationTokenSource? cancellation;
    private volatile bool faulted;
    private readonly object stateGate = new();
    private AiOptions options = new();
    public AiOptions Options => Volatile.Read(ref options);
    public void Configure(AiOptions value) {
        bool restart = Enabled;
        if (restart) SetEnabled(false);
        Volatile.Write(ref options, value.Validated());
        if (restart) SetEnabled(true);
    }
    public int Version => Volatile.Read(ref generation);
    private Channel<AiFrame>? frames;
    private int generation;
    private AiAnalysis? latestAnalysis;
    public AiAnalysis? LatestAnalysis => Volatile.Read(ref latestAnalysis);
    public bool Enabled => cancellation != null && !faulted;
    public event Action<string>? Changed;
    public event Action<SceneCounts, long>? Detected;
    public void SetEnabled(bool enabled)
    {
        lock (stateGate) SetEnabledCore(enabled);
    }
    private void SetEnabledCore(bool enabled)
    {
        if ((cancellation != null) == enabled) return;
        int version = Interlocked.Increment(ref generation);
        Volatile.Write(ref latestAnalysis, null);
        cancellation?.Cancel(); cancellation?.Dispose(); cancellation = null;
        frames?.Writer.TryComplete(); frames = null;
        if (!enabled) { Changed?.Invoke("AI off"); return; }
        var stop = new CancellationTokenSource(); cancellation = stop; faulted = false;
        var token = stop.Token;
        var queue = Channel.CreateBounded<AiFrame>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        frames = queue; Changed?.Invoke("AI on · waiting for video");
        _ = Task.Run(async () => {
            InferenceSession? session = null;
            try {
                await foreach (var frame in queue.Reader.ReadAllAsync(token)) {
                    await inferenceGate.WaitAsync(token);
                    AiAnalysis analysis;
                    try {
                        token.ThrowIfCancellationRequested();
                        if (Environment.TickCount64 - frame.CapturedAt > 10000) continue;
                        if (session == null) {
                            using var settings = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
                            session = new InferenceSession(Path.Combine(AppContext.BaseDirectory, "Models", "AI", "yolox_s.onnx"), settings);
                        }
                        analysis = AnalyzeDetailed(session, frame, Options, token);
                    } finally { inferenceGate.Release(); }
                    lock (stateGate) {
                        if (version == Version && !token.IsCancellationRequested) {
                            Volatile.Write(ref latestAnalysis, analysis);
                            Changed?.Invoke(analysis.Counts.Summary);
                            if (Environment.TickCount64 - frame.CapturedAt <= 10000) Detected?.Invoke(analysis.Counts, frame.CapturedAt);
                        }
                    }
                }
            } catch (OperationCanceledException) { }
            catch (Exception ex) {
                lock (stateGate) if (version == Version) { faulted = true; Volatile.Write(ref latestAnalysis, null); Changed?.Invoke("AI unavailable · " + ex.Message); }
            } finally { session?.Dispose(); }
        });
    }
    public void Submit(float[] pixels, int width = CaptureSize, int height = CaptureSize) =>
        frames?.Writer.TryWrite(new(pixels, width, height, Environment.TickCount64));
    public void Dispose() => SetEnabled(false);

    internal static SceneCounts Analyze(InferenceSession session, AiFrame frame, AiOptions options, CancellationToken token) => AnalyzeDetailed(session, frame, options, token).Counts;
    internal static AiAnalysis AnalyzeDetailed(InferenceSession session, AiFrame frame, AiOptions options, CancellationToken token)
    {
        var views = new List<(int X, int Y, int Side)> { (0, 0, CaptureSize) };
        if (options.SmallObjectScan) {
            int side = Math.Min(frame.Width, frame.Height);
            int dx = frame.Width - side, dy = frame.Height - side;
            if (side > 0 && side < CaptureSize) {
                views.Add((0, 0, side)); views.Add((dx / 2, dy / 2, side)); views.Add((dx, dy, side));
            }
        }
        var boxes = new List<DetectionBox>();
        foreach (var view in views.Distinct()) {
            token.ThrowIfCancellationRequested();
            var pixels = new float[3 * 640 * 640];
            for (int c = 0; c < 3; c++) for (int y = 0; y < 640; y++) for (int x = 0; x < 640; x++) {
                int sx = view.X + x * view.Side / 640, sy = view.Y + y * view.Side / 640;
                pixels[c * 640 * 640 + y * 640 + x] = frame.Pixels[c * CaptureSize * CaptureSize + sy * CaptureSize + sx];
            }
            using var run = new RunOptions();
            using var registration = token.Register(() => run.Terminate = true);
            using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(session.InputMetadata.Keys.First(),
                new DenseTensor<float>(pixels, new[] { 1, 3, 640, 640 })) }, session.OutputMetadata.Keys.ToArray(), run);
            boxes.AddRange(Decode(results.First().AsTensor<float>(), Math.Min(.1f, options.Confidence)).Select(b => b with {
                X = b.X * view.Side / 640 + view.X, Y = b.Y * view.Side / 640 + view.Y,
                W = b.W * view.Side / 640, H = b.H * view.Side / 640
            }));
        }
        var valid = boxes.Where(b => b.X >= 0 && b.Y >= 0 && b.X < frame.Width && b.Y < frame.Height).ToArray();
        var kept = Suppress(valid.Where(b => b.Score >= options.Confidence));
        var preview = new byte[CaptureSize * CaptureSize * 3];
        for (int p = 0; p < CaptureSize * CaptureSize; p++) for (int c = 0; c < 3; c++) preview[p * 3 + c] = (byte)Math.Clamp(frame.Pixels[c * CaptureSize * CaptureSize + p], 0, 255);
        return new(Summarize(kept), kept, frame.Width, frame.Height, frame.CapturedAt, preview) {
            Candidates = Suppress(valid).Where(b => b.Score < options.Confidence).ToArray()
        };
    }
    internal static int CountPeople(Tensor<float> output) => CountScene(output).People;
    internal static SceneCounts CountScene(Tensor<float> output, float threshold = .5f) => Summarize(Decode(output, threshold));
    private static List<DetectionBox> Decode(Tensor<float> output, float threshold)
    {
        if (output.Dimensions.Length != 3 || output.Dimensions[2] != 85 || output.Dimensions[1] is not (3549 or 8400))
            throw new InvalidDataException("Unexpected YOLOX output shape.");
        int size = output.Dimensions[1] == 8400 ? 640 : 416;
        var boxes = new List<DetectionBox>(); int row = 0;
        foreach (int stride in new[] { 8, 16, 32 })
            for (int y = 0; y < size / stride; y++) for (int x = 0; x < size / stride; x++, row++) {
                int category = 0;
                for (int c = 1; c < 80; c++) if (output[0, row, 5 + c] > output[0, row, 5 + category]) category = c;
                if (category != 0 && category is not (1 or 2 or 3 or 5 or 7) && (category < 14 || category > 23)) continue;
                float score = output[0, row, 4] * output[0, row, 5 + category];
                if (!float.IsFinite(score) || score < threshold) continue;
                float w = MathF.Exp(output[0, row, 2]) * stride, h = MathF.Exp(output[0, row, 3]) * stride;
                if (!float.IsFinite(w) || !float.IsFinite(h)) continue;
                boxes.Add(new((output[0, row, 0] + x) * stride, (output[0, row, 1] + y) * stride, w, h, score, category));
            }
        return boxes;
    }
    internal static List<DetectionBox> Suppress(IEnumerable<DetectionBox> boxes)
    {
        var kept = new List<DetectionBox>();
        foreach (var box in boxes.Where(b => float.IsFinite(b.X) && float.IsFinite(b.Y) && b.W > 0 && b.H > 0).OrderByDescending(b => b.Score)) {
            bool overlap = kept.Any(b => {
                bool animals = b.Class is >= 14 and <= 23 && box.Class is >= 14 and <= 23;
                bool vehicles = b.Class is 1 or 2 or 3 or 5 or 7 && box.Class is 1 or 2 or 3 or 5 or 7;
                if (b.Class != box.Class && !animals && !vehicles) return false;
                float w = MathF.Max(0, MathF.Min(b.X + b.W / 2, box.X + box.W / 2) - MathF.Max(b.X - b.W / 2, box.X - box.W / 2));
                float h = MathF.Max(0, MathF.Min(b.Y + b.H / 2, box.Y + box.H / 2) - MathF.Max(b.Y - b.H / 2, box.Y - box.H / 2));
                float intersection = w * h;
                bool nested = intersection / MathF.Min(b.W * b.H, box.W * box.H) > .85f && MathF.Abs(b.X - box.X) < MathF.Max(b.W, box.W) * .4f && MathF.Abs(b.Y - box.Y) < MathF.Max(b.H, box.H) * .4f;
                return intersection / (b.W * b.H + box.W * box.H - intersection) > .45f || nested;
            });
            if (!overlap) kept.Add(box);
        }
        return kept;
    }
    internal static SceneCounts Summarize(IEnumerable<DetectionBox> boxes) {
        var kept = Suppress(boxes);
        string[] names = { "bird", "cat", "dog", "horse", "sheep", "cow", "elephant", "bear", "zebra", "giraffe" };
        return new(kept.Count(b => b.Class == 0), kept.Count(b => b.Class == 15), kept.Count(b => b.Class == 16),
            kept.Count(b => b.Class is 1 or 2 or 3 or 5 or 7)) {
            OtherAnimals = kept.Where(b => b.Class is >= 14 and <= 23 && b.Class is not (15 or 16))
                .GroupBy(b => names[b.Class - 14]).ToDictionary(g => g.Key, g => g.Count())
        };
    }
}




