using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XCam.Services;

internal sealed record AiOptions
{
    public bool AutoRecord { get; init; }
    public bool RecordPeople { get; init; } = true;
    public bool RecordAnimals { get; init; } = true;
    public int ClipSeconds { get; init; } = 15;
    public int CooldownSeconds { get; init; } = 30;
    public float Confidence { get; init; } = .30f;
    public bool SmallObjectScan { get; init; } = true;
    public int IntervalSeconds { get; init; } = 3;
    public AiOptions Validated() => this with {
        ClipSeconds = Math.Clamp(ClipSeconds, 5, 60), CooldownSeconds = Math.Clamp(CooldownSeconds, 0, 300),
        Confidence = float.IsFinite(Confidence) ? Math.Clamp(Confidence, .1f, .9f) : .3f,
        IntervalSeconds = Math.Clamp(IntervalSeconds, 1, 10)
    };
    public bool Matches(SceneCounts counts) => (RecordPeople && counts.People > 0) || (RecordAnimals && counts.AnimalCount > 0);
}

internal static class AiOptionsStore
{
    private static string PathFor(string lens) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XCam", "ai",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lens))) + ".json");
    public static AiOptions Load(string lens) {
        try { return (JsonSerializer.Deserialize<AiOptions>(File.ReadAllText(PathFor(lens))) ?? new()).Validated(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    public static void Save(string lens, AiOptions options) {
        string path = PathFor(lens); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(options.Validated(), new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, true);
    }
}
