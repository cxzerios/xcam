using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
namespace XCam.Services;
internal sealed record AiClipInfo(string Camera, string Summary, DateTime StartedUtc, int TargetSeconds, bool Completed);
internal sealed record AiClipEntry(string Path, AiClipInfo Info)
{
    public string Camera => Info.Camera;
    public string Summary => Info.Summary;
    public string Time => Info.StartedUtc.ToLocalTime().ToString("ddd, dd MMM · HH:mm:ss");
    public string State => Info.Completed ? "Ready to play" : AiClipLibrary.Active.ContainsKey(Path) ? "Recording" : "Incomplete clip";
    public string ThumbnailPath => System.IO.Path.ChangeExtension(Path, ".jpg");
    private BitmapImage? thumbnail;
    public BitmapImage? Thumbnail {
        get {
            if (thumbnail != null || !File.Exists(ThumbnailPath)) return thumbnail;
            try {
                using var stream = File.OpenRead(ThumbnailPath);
                var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 180; image.StreamSource = stream; image.EndInit(); image.Freeze(); thumbnail = image;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
            return thumbnail;
        }
    }
}
internal static class AiClipLibrary
{
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Active = new(StringComparer.OrdinalIgnoreCase);
    internal static List<AiClipEntry> Read(string folder) {
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "*.mkv").Select(path => {
            AiClipInfo info;
            try {
                info = JsonSerializer.Deserialize<AiClipInfo>(File.ReadAllText(System.IO.Path.ChangeExtension(path, ".json"))) ?? throw new JsonException();
                if (string.IsNullOrWhiteSpace(info.Camera) || info.Summary == null) throw new JsonException();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
                info = new(System.IO.Path.GetFileNameWithoutExtension(path), "Recording metadata is unavailable", File.GetCreationTimeUtc(path), 0, true);
            }
            return new AiClipEntry(path, info);
        }).OrderByDescending(e => e.Info.StartedUtc).Take(500).ToList();
    }
}
