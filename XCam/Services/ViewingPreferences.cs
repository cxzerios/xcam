using System.IO;
using System.Text.Json;
using XCam.Models;

namespace XCam.Services;

// Only viewing preferences live here. Authentication tokens stay in SessionStore.
internal sealed class ViewingPreferences
{
    public bool AutoSignIn { get; set; } = true;
    public bool AutoPlaySelected { get; set; } = true;
    public bool MonitorMode { get; set; }
    public string Layout { get; set; } = "auto";
    public string Quality { get; set; } = "hd";
    public string SelectionUserId { get; set; } = "";
    public string[] SelectedLenses { get; set; } = [];
    public bool SelectionOnly { get; set; }

    internal CameraDevice[] ResolveSelection(string userId, IEnumerable<CameraDevice> available) =>
        SelectionUserId == userId
            ? available.Where(camera => SelectedLenses.Contains(camera.LensKey, StringComparer.Ordinal)).DistinctBy(camera => camera.LensKey).ToArray()
            : [];

    internal CameraDevice[] LensesToReopen(string userId, IEnumerable<CameraDevice> available) =>
        AutoSignIn && AutoPlaySelected ? ResolveSelection(userId, available) : [];
}

internal sealed class ViewingPreferencesStore
{
    private readonly string path;
    internal ViewingPreferencesStore(string? filePath = null) => path = filePath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XCam", "preferences.json");

    internal ViewingPreferences Load()
    {
        try
        {
            if (!File.Exists(path)) return new();
            string json = File.ReadAllText(path);
            var value = JsonSerializer.Deserialize<ViewingPreferences>(json) ?? new();
            value.Layout = value.Layout is "two" or "three" ? value.Layout : "auto";
            value.SelectedLenses ??= [];
            // Migrate the old opt-in "reopen last live views" setting. An old
            // disabled setting never turns past streams into a new selection.
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new();
            if (!root.TryGetProperty(nameof(ViewingPreferences.SelectedLenses), out _) &&
                root.TryGetProperty("ReopenLiveViews", out var reopen) && reopen.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("LastUserId", out var owner) && owner.ValueKind == JsonValueKind.String &&
                root.TryGetProperty("LastLiveLenses", out var lenses) && lenses.ValueKind == JsonValueKind.Array)
            {
                value.SelectionUserId = owner.GetString() ?? "";
                value.SelectedLenses = lenses.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray();
                value.SelectionOnly = value.SelectedLenses.Length > 0;
            }
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return new(); }
    }

    internal void Save(ViewingPreferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(preferences, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, true);
    }
}
