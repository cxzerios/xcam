using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XCam.Services;

internal sealed record AiOptions
{
    public int DetectorRevision { get; init; } = 2;
    public string Mode { get; init; } = "detailed";
    public bool CountingEnabled { get; init; }
    public bool CountingVertical { get; init; }
    public bool CountingReverse { get; init; }
    public double CountingPosition { get; init; } = .5;
    public double CountingStart { get; init; } = .1;
    public double CountingEnd { get; init; } = .9;
    [System.Text.Json.Serialization.JsonIgnore] public int SampleMilliseconds => CountingEnabled ? 200 : IntervalSeconds * 1000;
    [System.Text.Json.Serialization.JsonIgnore] public int ModelSize => CountingEnabled || Mode == "economy" ? 416 : 640;
    [System.Text.Json.Serialization.JsonIgnore] public int CaptureEdge => CountingEnabled || Mode == "economy" ? 640 : 1280;
    [System.Text.Json.Serialization.JsonIgnore] public string ModelFile => CountingEnabled || Mode == "economy" ? "yolox_nano.onnx" : "yolov10s.onnx";
    public bool AutoRecord { get; init; }
    public bool ShowPeopleBoxes { get; init; } = true;
    public bool ShowAnimalBoxes { get; init; } = true;
    public bool ShowVehicleBoxes { get; init; } = true;
    public bool ShowsBox(int category) => category == 0 ? ShowPeopleBoxes : category is >= 14 and <= 23 ? ShowAnimalBoxes : category is 1 or 2 or 3 or 5 or 7 && ShowVehicleBoxes;
    public bool RecordPeople { get; init; } = true;
    public bool RecordAnimals { get; init; } = true;
    public int ClipSeconds { get; init; } = 15;
    public int CooldownSeconds { get; init; } = 30;
    public float Confidence { get; init; } = .30f;
    public bool SmallObjectScan { get; init; } = true;
    public int IntervalSeconds { get; init; } = 3;
    public AiOptions Validated() {
        var value = this with {
            DetectorRevision = 2,
            CountingPosition = double.IsFinite(CountingPosition) ? Math.Clamp(CountingPosition, .1, .9) : .5,
            CountingStart = double.IsFinite(CountingStart) ? Math.Clamp(CountingStart, 0, .8) : .1,
            CountingEnd = double.IsFinite(CountingEnd) ? Math.Clamp(CountingEnd, .2, 1) : .9,
            Mode = Mode is "economy" or "balanced" or "custom" ? Mode : "detailed",
            ClipSeconds = Math.Clamp(ClipSeconds, 5, 60), CooldownSeconds = Math.Clamp(CooldownSeconds, 0, 300),
            Confidence = float.IsFinite(Confidence) ? Math.Clamp(Confidence, .1f, .9f) : .3f,
            IntervalSeconds = Math.Clamp(IntervalSeconds, 1, 10)
        };
        if (value.CountingEnd - value.CountingStart < .1) value = value with { CountingStart = .1, CountingEnd = .9 };
        return value.Mode switch {
            "economy" => value with { SmallObjectScan = false, IntervalSeconds = 5 },
            "balanced" => value with { SmallObjectScan = false, IntervalSeconds = 3 },
            "detailed" => value with { SmallObjectScan = true, IntervalSeconds = 3 },
            _ => value
        };
    }
    public bool Matches(SceneCounts counts) => (RecordPeople && counts.People > 0) || (RecordAnimals && counts.AnimalCount > 0);
}

internal static class AiOptionsStore
{
    private static string PathFor(string lens) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XCam", "ai",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lens))) + ".json");
    public static AiOptions Load(string lens) {
        try { return FromJson(File.ReadAllText(PathFor(lens))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    internal static AiOptions FromJson(string json) {
        var value = JsonSerializer.Deserialize<AiOptions>(json) ?? new();
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return new AiOptions().Validated();
        if (!document.RootElement.TryGetProperty(nameof(AiOptions.Mode), out _)) {
            value = value with { Mode = "custom" };
            if (!document.RootElement.TryGetProperty(nameof(AiOptions.SmallObjectScan), out _)) value = value with { SmallObjectScan = true };
        }
        if (!document.RootElement.TryGetProperty(nameof(AiOptions.DetectorRevision), out var revision) || revision.ValueKind != JsonValueKind.Number || !revision.TryGetInt32(out int number) || number < 2) {
            value = value with { DetectorRevision = 2, Mode = value.Mode == "economy" ? "economy" : "detailed", Confidence = Math.Max(.3f, value.Confidence) };
        }
        return value.Validated();
    }
    public static void Save(string lens, AiOptions options) {
        string path = PathFor(lens); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(options.Validated(), new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, true);
    }
}

