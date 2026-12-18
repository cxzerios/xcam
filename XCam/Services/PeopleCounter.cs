using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XCam.Services;

internal sealed record DailyPeopleCount(DateOnly Date, int In, int Out);

// Tracks anonymous foot points in normalized, unzoomed source coordinates.
// Deliberately drops tracks after gaps rather than inferring unseen crossings.
internal sealed class PeopleTracker
{
    private sealed class Track(double x, double y, long time)
    {
        public double X = x, Y = y, StableX = x, StableY = y;
        public long Time = time;
        public int Side, PendingSide, PendingHits, Hits;
    }
    private readonly List<Track> tracks = [];
    private long lastTime = -1;
    private int width, height;
    public void Reset() { tracks.Clear(); lastTime = -1; }
    public (int In, int Out) Update(AiAnalysis frame, AiOptions options)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return (0, 0);
        if (lastTime >= 0 && frame.CapturedAt <= lastTime) return (0, 0);
        if (lastTime >= 0 && (frame.CapturedAt - lastTime > 1500 || width != frame.Width || height != frame.Height)) Reset();
        lastTime = frame.CapturedAt; width = frame.Width; height = frame.Height;
        tracks.RemoveAll(t => frame.CapturedAt - t.Time > 1500);
        var points = frame.Boxes.Where(b => b.Class == 0 && b.Score >= options.Confidence && b.W > 0 && b.H > 0)
            .Select(b => (X: (double)b.X / frame.Width, Y: (b.Y + b.H / 2d) / frame.Height))
            .Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y) && p.X >= 0 && p.X <= 1 && p.Y >= 0 && p.Y <= 1).Take(128).ToArray();
        var pairs = (from t in tracks from i in Enumerable.Range(0, points.Length)
                     let distance = Math.Pow(t.X - points[i].X, 2) + Math.Pow(t.Y - points[i].Y, 2)
                     where distance <= .15 * .15 orderby distance select (Track: t, Index: i)).ToArray();
        var usedTracks = new HashSet<Track>(); var usedPoints = new HashSet<int>();
        int incoming = 0, outgoing = 0;
        void Observe(Track t, (double X, double Y) p) {
            t.X = p.X; t.Y = p.Y; t.Time = frame.CapturedAt; t.Hits++;
            double axis = options.CountingVertical ? p.X : p.Y;
            int side = axis < options.CountingPosition - .025 ? -1 : axis > options.CountingPosition + .025 ? 1 : 0;
            if (side == 0) { t.PendingHits = 0; return; }
            if (side != t.PendingSide) { t.PendingSide = side; t.PendingHits = 0; }
            if (++t.PendingHits < 2) return;
            if (t.Side != 0 && t.Side != side && t.Hits >= 3) {
                double oldAxis = options.CountingVertical ? t.StableX : t.StableY;
                double fraction = (options.CountingPosition - oldAxis) / (axis - oldAxis);
                double along = options.CountingVertical ? t.StableY + fraction * (p.Y - t.StableY) : t.StableX + fraction * (p.X - t.StableX);
                if (along >= options.CountingStart && along <= options.CountingEnd) {
                    if ((side > 0) != options.CountingReverse) incoming++; else outgoing++;
                }
            }
            t.Side = side; t.StableX = p.X; t.StableY = p.Y;
        }
        foreach (var pair in pairs) {
            if (usedTracks.Contains(pair.Track) || usedPoints.Contains(pair.Index)) continue;
            usedTracks.Add(pair.Track); usedPoints.Add(pair.Index); Observe(pair.Track, points[pair.Index]);
        }
        for (int i = 0; i < points.Length; i++) if (!usedPoints.Contains(i)) {
            var t = new Track(points[i].X, points[i].Y, frame.CapturedAt); tracks.Add(t); Observe(t, points[i]);
        }
        return (incoming, outgoing);
    }
}

internal sealed class PeopleCountStore(string lens, string? root = null)
{
    private static readonly object gate = new();
    private readonly string path = Path.Combine(root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XCam", "people-counts"),
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lens))) + ".json");
    private List<DailyPeopleCount> ReadCore() {
        if (!File.Exists(path)) return [];
        var rows = JsonSerializer.Deserialize<List<DailyPeopleCount>>(File.ReadAllText(path));
        if (rows == null || rows.Any(r => r == null || r.In < 0 || r.Out < 0) || rows.Select(r => r.Date).Distinct().Count() != rows.Count)
            throw new InvalidDataException("Counting history is invalid. Restore the history file before continuing.");
        return rows;
    }
    public IReadOnlyList<DailyPeopleCount> Read() { lock (gate) return ReadCore().OrderByDescending(d => d.Date).ToArray(); }
    public void Add(DateOnly day, int incoming, int outgoing) {
        lock (gate) {
            var rows = ReadCore(); var old = rows.SingleOrDefault(d => d.Date == day) ?? new(day, 0, 0);
            rows.RemoveAll(d => d.Date == day);
            rows.Add(old with { In = checked(old.In + incoming), Out = checked(old.Out + outgoing) });
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(rows)); File.Move(temporary, path, true);
        }
    }
}

internal sealed class PeopleCounter
{
    private readonly object gate = new();
    private readonly PeopleTracker tracker = new();
    private PeopleCountStore? store;
    private long suspendedUntil;
    public string Error { get; private set; } = "";
    public void Initialize(string lens) { lock (gate) { store = new(lens); tracker.Reset(); } }
    public void Reset() { lock (gate) tracker.Reset(); }
    public void Suspend() { lock (gate) { suspendedUntil = Environment.TickCount64 + 5000; tracker.Reset(); } }
    public void Process(AiAnalysis analysis, AiOptions options) {
        lock (gate) {
            long now = Environment.TickCount64;
            if (!options.CountingEnabled || store == null || analysis.CapturedAt < suspendedUntil || now - analysis.CapturedAt > 1500) { tracker.Reset(); return; }
            var count = tracker.Update(analysis, options);
            if (count.In + count.Out == 0) return;
            try {
                var captured = DateTime.Now.AddMilliseconds(analysis.CapturedAt - now);
                store.Add(DateOnly.FromDateTime(captured), count.In, count.Out); Error = "";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or OverflowException) {
                Error = "Count could not be saved: " + ex.Message;
            }
        }
    }
}
