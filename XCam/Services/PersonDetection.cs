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
    public int TentativeAnimals { get; init; }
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
            if (TentativeAnimals > 0) detail += " · species tentative";
            return $"Estimated: {Quantity(People, "person", "people")} · {Quantity(AnimalCount, "animal", "animals")}{detail} · {Quantity(Vehicles, "vehicle", "vehicles")}";
        }
    }
}

internal sealed record DetectionBox(float X, float Y, float W, float H, float Score, int Class)
{
    // A crop ending in the middle of a vehicle can produce a confident half-vehicle box.
    public bool CropTruncated { get; init; }
    public bool TentativeSpecies => Class is >= 14 and <= 23 && Score < .65f;
    public string Label => (TentativeSpecies ? "Possible " : "") + AiAnalysis.Label(Class);
}
internal sealed record AiAnalysis(SceneCounts Counts, IReadOnlyList<DetectionBox> Boxes, int Width, int Height, long CapturedAt, byte[]? PreviewBgr)
{
    public IReadOnlyList<DetectionBox> Candidates { get; init; } = [];
    public BitmapSource? Image() {
        if (PreviewBgr == null) return null;
        var image = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr24, null, PreviewBgr, Width * 3);
        image.Freeze(); return image;
    }
    public static string Label(int category) => category switch {
        0 => "Person", 1 => "Bicycle", 2 => "Car", 3 => "Motorcycle", 5 => "Bus", 7 => "Truck",
        >= 14 and <= 23 => new[] { "Bird", "Cat", "Dog", "Horse", "Sheep", "Cow", "Elephant", "Bear", "Zebra", "Giraffe" }[category - 14], _ => "Object"
    };
}

// One reusable byte frame per enabled lens. Ownership transfers to the shared worker on Submit.
internal sealed class AiFrame : IDisposable
{
    private readonly Action<AiFrame>? release;
    private int returned;
    internal int Generation;
    public byte[] Pixels { get; }
    public int Side { get; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long CapturedAt { get; set; }
    public AiFrame(byte[] pixels, int width, int height, long capturedAt, int side = 1280, Action<AiFrame>? returnFrame = null) {
        Pixels = pixels; Width = width; Height = height; CapturedAt = capturedAt; Side = side; release = returnFrame;
    }
    internal void Renew(int generation) { Generation = generation; returned = 0; CapturedAt = Environment.TickCount64; }
    public void Dispose() { if (Interlocked.Exchange(ref returned, 1) == 0) release?.Invoke(this); }
}

internal sealed class PersonDetection : IDisposable
{
    internal readonly PeopleCounter PeopleCounting = new();
    internal const int CaptureSize = 1280;
    private readonly object stateGate = new();
    private CancellationTokenSource? cancellation;
    private Engine? engine;
    private AiFrame? reusable;
    private bool frameBusy, faulted;
    private int generation, inspection;
    private AiOptions options = new();
    private AiAnalysis? latestAnalysis;
    public AiOptions Options => Volatile.Read(ref options);
    public AiAnalysis? LatestAnalysis => Volatile.Read(ref latestAnalysis);
    public int Version => Volatile.Read(ref generation);
    public bool Enabled { get { lock (stateGate) return cancellation != null && !faulted; } }
    public bool InspectionActive {
        get => Volatile.Read(ref inspection) != 0;
        set {
            Volatile.Write(ref inspection, value ? 1 : 0);
            if (!value) lock (stateGate) {
                if (latestAnalysis != null && !Options.AutoRecord)
                    Volatile.Write(ref latestAnalysis, latestAnalysis with { PreviewBgr = null, Candidates = [] });
            }
        }
    }
    public event Action<string>? Changed;
    public event Action<SceneCounts, long>? Detected;

    public void Configure(AiOptions value) {
        lock (stateGate) {
            value = value.Validated();
            // Display filters do not affect inference or require reloading the shared model.
            if ((value with { ShowPeopleBoxes = options.ShowPeopleBoxes, ShowAnimalBoxes = options.ShowAnimalBoxes, ShowVehicleBoxes = options.ShowVehicleBoxes }) == options) {
                Volatile.Write(ref options, value); return;
            }
            bool restart = cancellation != null;
            if (restart) SetEnabled(false);
            Volatile.Write(ref options, value.Validated());
            if (restart) SetEnabled(true);
        }
    }
    public void SetEnabled(bool enabled) {
        lock (stateGate) {
            if ((cancellation != null) == enabled) return;
            generation++; Volatile.Write(ref latestAnalysis, null); reusable = null; frameBusy = false;
            PeopleCounting.Reset();
            if (!enabled) {
                cancellation?.Cancel(); cancellation?.Dispose(); cancellation = null;
                if (engine != null) Engine.Release(engine, Options.ModelFile);
                engine = null; Changed?.Invoke("AI off"); return;
            }
            cancellation = new(); faulted = false;
            engine = Engine.Acquire(Options.ModelFile);
            Changed?.Invoke("AI on · waiting for video");
        }
    }
    public bool TryAcquireFrame(out AiFrame frame) {
        lock (stateGate) {
            if (cancellation == null || faulted || frameBusy) { frame = null!; return false; }
            int side = Options.CaptureEdge;
            frame = reusable ?? new AiFrame(new byte[side * side * 3], side, side, 0, side, ReturnFrame);
            reusable = null; frameBusy = true; frame.Renew(generation); return true;
        }
    }
    public void Submit(AiFrame frame) {
        lock (stateGate) {
            if (cancellation == null || frame.Generation != generation || faulted || engine == null ||
                !engine.Queue.Writer.TryWrite(new(this, frame, Options, cancellation.Token))) frame.Dispose();
        }
    }
    private void ReturnFrame(AiFrame frame) {
        lock (stateGate) {
            if (frame.Generation != generation) return;
            frameBusy = false;
            if (cancellation != null && !faulted) reusable = frame;
        }
    }
    private void Publish(AiFrame frame, AiAnalysis analysis) {
        lock (stateGate) {
            if (cancellation == null || faulted || frame.Generation != generation) return;
            Volatile.Write(ref latestAnalysis, analysis); Changed?.Invoke(analysis.Counts.Summary);
            PeopleCounting.Process(analysis, Options);
            if (Environment.TickCount64 - frame.CapturedAt <= 10000) Detected?.Invoke(analysis.Counts, frame.CapturedAt);
        }
    }
    private void Fail(AiFrame frame, Exception error) {
        lock (stateGate) {
            if (frame.Generation != generation || cancellation == null) return;
            faulted = true; Volatile.Write(ref latestAnalysis, null); reusable = null;
            Changed?.Invoke("AI unavailable · " + error.Message);
        }
    }
    public void Dispose() => SetEnabled(false);
    internal static int ActiveSessions => Volatile.Read(ref ModelBuffers.SessionCount);
    internal static Task WhenIdleAsync() => Engine.WhenIdle();

    private sealed record Work(PersonDetection? Owner, AiFrame? Frame, AiOptions? Options, CancellationToken Token);
    // A fair FIFO worker shared by all cameras. Each lens can have only one frame in flight.
    private sealed class Engine
    {
        private static readonly object managerGate = new();
        private static Engine? current;
        private static Task lastShutdown = Task.CompletedTask;
        private readonly object usersGate = new();
        private readonly Dictionary<string, int> users = [];
        private int references;
        internal readonly Channel<Work> Queue = Channel.CreateUnbounded<Work>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Task completion;
        private Engine(Task predecessor) => completion = Task.Run(async () => { await predecessor; await Run(); });
        internal static Engine Acquire(string model) {
            lock (managerGate) {
                var result = current ??= new Engine(lastShutdown);
                lock (result.usersGate) { result.references++; result.users[model] = result.users.GetValueOrDefault(model) + 1; }
                return result;
            }
        }
        internal static void Release(Engine engine, string model) {
            lock (managerGate) {
                lock (engine.usersGate) { engine.references--; engine.users[model]--; }
                engine.Queue.Writer.TryWrite(new(null, null, null, default));
                if (engine.references == 0) {
                    engine.Queue.Writer.TryComplete(); lastShutdown = engine.completion;
                    if (current == engine) current = null;
                }
            }
        }
        internal static Task WhenIdle() { lock (managerGate) return lastShutdown; }
        private async Task Run() {
            var models = new Dictionary<string, ModelBuffers>();
            void ReleaseUnused() {
                foreach (string model in models.Keys.ToArray()) {
                    bool active; lock (usersGate) active = users.GetValueOrDefault(model) > 0;
                    if (!active) { models[model].Dispose(); models.Remove(model); }
                }
            }
            try {
                await foreach (var work in Queue.Reader.ReadAllAsync()) {
                    if (work.Frame == null || work.Owner == null || work.Options == null) { ReleaseUnused(); continue; }
                    using var frame = work.Frame;
                    try {
                        work.Token.ThrowIfCancellationRequested();
                        if (Environment.TickCount64 - frame.CapturedAt > 10000) continue;
                        string key = work.Options.ModelFile;
                        if (!models.TryGetValue(key, out var buffers)) {
                            buffers = ModelBuffers.Create(work.Options); models.Add(key, buffers);
                        }
                        var analysis = AnalyzeCore(buffers, frame, work.Options, work.Token, work.Owner.InspectionActive);
                        work.Token.ThrowIfCancellationRequested(); work.Owner.Publish(frame, analysis);
                    } catch (Exception ex) {
                        if (!work.Token.IsCancellationRequested) work.Owner.Fail(frame, ex);
                    } finally { ReleaseUnused(); }
                }
            } finally { foreach (var model in models.Values) model.Dispose(); }
        }
    }
    // Pinned input/output tensors and scratch space are allocated once per model, not per camera/crop.
    private sealed class ModelBuffers : IDisposable
    {
        internal static int SessionCount;
        internal readonly InferenceSession Session;
        internal readonly int Size, Rows;
        internal readonly bool EndToEnd;
        internal readonly float[] Input, Output;
        private readonly OrtValue[] inputs, outputs;
        private readonly string[] inputNames, outputNames;
        private readonly bool ownsSession;
        private readonly RunOptions run = new();
        internal ModelBuffers(InferenceSession session, bool owns = false) {
            Session = session; ownsSession = owns;
            var inputShape = session.InputMetadata.First().Value.Dimensions;
            var outputShape = session.OutputMetadata.First().Value.Dimensions;
            if (inputShape.Length != 4 || inputShape[0] != 1 || inputShape[1] != 3 || inputShape[2] != inputShape[3] || inputShape[2] is not (416 or 640) ||
                outputShape.Length != 3 || outputShape[0] != 1 || !((outputShape[1] == 300 && outputShape[2] == 6) || (outputShape[1] == (inputShape[2] == 416 ? 3549 : 8400) && outputShape[2] == 85)))
                throw new InvalidDataException("Unsupported object detector input/output shape.");
            Size = inputShape[2]; Rows = outputShape[1]; EndToEnd = outputShape[2] == 6;
            Input = new float[3 * Size * Size]; Output = new float[Rows * outputShape[2]];
            inputs = [OrtValue.CreateTensorValueFromMemory(Input, new long[] { 1, 3, Size, Size })];
            outputs = [OrtValue.CreateTensorValueFromMemory(Output, outputShape.Select(d => (long)d).ToArray())];
            inputNames = session.InputNames.ToArray(); outputNames = session.OutputNames.ToArray();
            if (owns) Interlocked.Increment(ref SessionCount);
        }
        internal static ModelBuffers Create(AiOptions options) {
            using var settings = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            var session = new InferenceSession(Path.Combine(AppContext.BaseDirectory, "Models", "AI", options.ModelFile), settings);
            try { return new(session, true); } catch { session.Dispose(); throw; }
        }
        internal void Run(CancellationToken token) {
            run.Terminate = false;
            using var registration = token.Register(() => run.Terminate = true);
            token.ThrowIfCancellationRequested(); Session.Run(run, inputNames, inputs, outputNames, outputs);
        }
        public void Dispose() {
            foreach (var value in inputs) value.Dispose(); foreach (var value in outputs) value.Dispose(); run.Dispose();
            if (ownsSession) { Session.Dispose(); Interlocked.Decrement(ref SessionCount); }
        }
    }
    internal static SceneCounts Analyze(InferenceSession session, AiFrame frame, AiOptions options, CancellationToken token) => AnalyzeDetailed(session, frame, options, token).Counts;
    internal static AiAnalysis AnalyzeDetailed(InferenceSession session, AiFrame frame, AiOptions options, CancellationToken token) {
        using var buffers = new ModelBuffers(session);
        return AnalyzeCore(buffers, frame, options, token, true);
    }
    private static AiAnalysis AnalyzeCore(ModelBuffers buffers, AiFrame frame, AiOptions options, CancellationToken token, bool inspectionActive) {
        int edge = frame.Side, size = buffers.Size;
            var views = new List<(int X, int Y, int W, int H)> { buffers.EndToEnd ? (0, 0, frame.Width, frame.Height) : (0, 0, edge, edge) };
        if (options.SmallObjectScan && !options.CountingEnabled) {
            int side = Math.Min(frame.Width, frame.Height), dx = frame.Width - side, dy = frame.Height - side;
            if (side > 0 && side < edge) { views.Add((0, 0, side, side)); views.Add((dx / 2, dy / 2, side, side)); views.Add((dx, dy, side, side)); }
        }
        var boxes = new List<DetectionBox>();
        foreach (var view in views.Distinct()) {
            token.ThrowIfCancellationRequested();
            if (buffers.EndToEnd) {
                double ratio = Math.Min((double)size / view.W, (double)size / view.H);
                int w = (int)Math.Round(view.W * ratio), h = (int)Math.Round(view.H * ratio);
                int padX = (size - w) / 2, padY = (size - h) / 2;
                FillRgbInput(frame, buffers.Input, size, view.X, view.Y, view.W, view.H, w, h, padX, padY);
                buffers.Run(token);
                foreach (var box in DecodeEndToEnd(buffers.Output, Math.Min(.1f, options.Confidence))) {
                    var mapped = box with { X = (float)((box.X-padX)/ratio+view.X), Y = (float)((box.Y-padY)/ratio+view.Y), W = (float)(box.W/ratio), H = (float)(box.H/ratio) };
                    bool clipped = IsVehicle(mapped.Class) && (
                        (view.X > 0 && mapped.X-mapped.W/2 <= view.X+view.W*.02f) ||
                        (view.Y > 0 && mapped.Y-mapped.H/2 <= view.Y+view.H*.02f) ||
                        (view.X+view.W < frame.Width && mapped.X+mapped.W/2 >= view.X+view.W*.98f) ||
                        (view.Y+view.H < frame.Height && mapped.Y+mapped.H/2 >= view.Y+view.H*.98f));
                    boxes.Add(mapped with { CropTruncated = clipped });
                }
                continue;
            }
            for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) {
                int source = ((view.Y + y * view.H / size) * edge + view.X + x * view.W / size) * 3;
                int destination = y * size + x;
                buffers.Input[destination] = frame.Pixels[source];
                buffers.Input[size * size + destination] = frame.Pixels[source + 1];
                buffers.Input[2 * size * size + destination] = frame.Pixels[source + 2];
            }
            buffers.Run(token);
            foreach (var box in Decode(buffers.Output, size, Math.Min(.1f, options.Confidence)))
                boxes.Add(box with { X = box.X * view.W / size + view.X, Y = box.Y * view.H / size + view.Y, W = box.W * view.W / size, H = box.H * view.H / size });
        }
        var valid = boxes.Where(b => b.X >= 0 && b.Y >= 0 && b.X < frame.Width && b.Y < frame.Height).ToArray();
        var kept = Suppress(valid.Where(b => b.Score >= options.Confidence));
        var counts = Summarize(kept);
        byte[]? preview = null;
        if (inspectionActive || (options.AutoRecord && options.Matches(counts))) {
            preview = new byte[frame.Width * frame.Height * 3];
            for (int y = 0; y < frame.Height; y++) Buffer.BlockCopy(frame.Pixels, y * edge * 3, preview, y * frame.Width * 3, frame.Width * 3);
        }
        return new(counts, kept, frame.Width, frame.Height, frame.CapturedAt, preview) {
            Candidates = inspectionActive ? Suppress(valid).Where(b => b.Score < options.Confidence).ToArray() : []
        };
    }
    private static bool IsVehicle(int category) => category is 1 or 2 or 3 or 5 or 7;
    private static void FillRgbInput(AiFrame frame, float[] input, int size, int left, int top, int width, int height, int w, int h, int padX, int padY) {
        Array.Fill(input, 114/255f);
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) {
            double fx = Math.Clamp((x+.5)*width/w-.5, 0, width-1), fy = Math.Clamp((y+.5)*height/h-.5, 0, height-1);
            int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(x0+1,width-1), y1 = Math.Min(y0+1,height-1);
            float ax = (float)(fx-x0), ay = (float)(fy-y0);
            int destination = (y+padY)*size+x+padX;
            for (int c = 0; c < 3; c++) {
                float a = frame.Pixels[((top+y0)*frame.Side+left+x0)*3+2-c], b = frame.Pixels[((top+y0)*frame.Side+left+x1)*3+2-c];
                float d = frame.Pixels[((top+y1)*frame.Side+left+x0)*3+2-c], e = frame.Pixels[((top+y1)*frame.Side+left+x1)*3+2-c];
                input[c*size*size+destination] = MathF.Round((a+(b-a)*ax)*(1-ay)+(d+(e-d)*ax)*ay)/255;
            }
        }
    }
    internal static List<DetectionBox> DecodeEndToEnd(ReadOnlySpan<float> output, float threshold) {
        if (output.Length % 6 != 0) throw new InvalidDataException("Unexpected end-to-end detector output.");
        var boxes = new List<DetectionBox>();
        for (int p = 0; p < output.Length; p += 6) {
            float score = output[p+4], label = output[p+5];
            if (!float.IsFinite(score) || score < threshold || score > 1 || !float.IsFinite(label) || label != MathF.Truncate(label)) continue;
            int category = (int)label;
            if (category != 0 && !IsVehicle(category) && category is not (>=14 and <=23)) continue;
            float x1 = output[p], y1 = output[p+1], x2 = output[p+2], y2 = output[p+3];
            if (!float.IsFinite(x1) || !float.IsFinite(y1) || !float.IsFinite(x2) || !float.IsFinite(y2) || x2 <= x1 || y2 <= y1) continue;
            boxes.Add(new((x1+x2)/2, (y1+y2)/2, x2-x1, y2-y1, score, category));
        }
        return boxes;
    }
    internal static int CountPeople(Tensor<float> output) => CountScene(output).People;
    internal static SceneCounts CountScene(Tensor<float> output, float threshold = .5f) {
        if (output.Dimensions.Length != 3 || output.Dimensions[2] != 85 || output.Dimensions[1] is not (3549 or 8400))
            throw new InvalidDataException("Unexpected YOLOX output shape.");
        return Summarize(Decode(output.ToArray(), output.Dimensions[1] == 3549 ? 416 : 640, threshold));
    }
    private static List<DetectionBox> Decode(ReadOnlySpan<float> output, int size, float threshold) {
        var boxes = new List<DetectionBox>(); int row = 0;
        foreach (int stride in new[] { 8, 16, 32 })
            for (int y = 0; y < size / stride; y++) for (int x = 0; x < size / stride; x++, row++) {
                int offset = row * 85;
                // Reject low objectness before examining 80 classes; no params-array tensor indexing.
                if (output[offset + 4] < threshold) continue;
                int category = 0;
                for (int c = 1; c < 80; c++) if (output[offset + 5 + c] > output[offset + 5 + category]) category = c;
                if (category != 0 && category is not (1 or 2 or 3 or 5 or 7) && (category < 14 || category > 23)) continue;
                float score = output[offset + 4] * output[offset + 5 + category];
                if (!float.IsFinite(score) || score < threshold) continue;
                float w = MathF.Exp(output[offset + 2]) * stride, h = MathF.Exp(output[offset + 3]) * stride;
                if (!float.IsFinite(w) || !float.IsFinite(h)) continue;
                boxes.Add(new((output[offset] + x) * stride, (output[offset + 1] + y) * stride, w, h, score, category));
            }
        return boxes;
    }
    internal static List<DetectionBox> Suppress(IEnumerable<DetectionBox> boxes)
    {
        var kept = new List<DetectionBox>();
        foreach (var box in boxes.Where(b => float.IsFinite(b.X) && float.IsFinite(b.Y) && float.IsFinite(b.W) && float.IsFinite(b.H) && float.IsFinite(b.Score) && b.W > 0 && b.H > 0)
            .OrderBy(b => IsVehicle(b.Class) && b.CropTruncated).ThenByDescending(b => b.Score)) {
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
                .GroupBy(b => names[b.Class - 14]).ToDictionary(g => g.Key, g => g.Count()),
            TentativeAnimals = kept.Count(b => b.TentativeSpecies)
        };
    }
}





