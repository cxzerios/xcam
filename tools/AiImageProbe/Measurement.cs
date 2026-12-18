using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using XCam.Services;

// Offline evaluation only; linked product sources are read, never modified.
internal static class Measurement
{
    internal sealed record Sample(string Name, string Path, int[]? Crop, bool OneCat, string Note);
    public static void Run(string manifest, string models, string destination) {
        var samples = JsonSerializer.Deserialize<Sample[]>(File.ReadAllText(manifest))!;
        var results = new List<object>();
        foreach (string mode in new[] { "economy", "balanced", "detailed" }) {
            var options = new AiOptions { Mode = mode }.Validated();
            using var settings = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            using var session = new InferenceSession(Path.Combine(models, options.ModelFile), settings);
            foreach (var sample in samples) {
                var source = BitmapDecoder.Create(new Uri(sample.Path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                BitmapSource crop = sample.Crop is { } r ? new CroppedBitmap(source, new Int32Rect(r[0], r[1], r[2], r[3])) : source;
                int edge = options.CaptureEdge;
                double scale = Math.Min((double)edge / crop.PixelWidth, (double)edge / crop.PixelHeight);
                var image = new FormatConvertedBitmap(new TransformedBitmap(crop, new ScaleTransform(scale, scale)), PixelFormats.Bgr24, null, 0);
                var compact = new byte[image.PixelWidth * image.PixelHeight * 3];
                image.CopyPixels(compact, image.PixelWidth * 3, 0);
                var pixels = Enumerable.Repeat((byte)114, edge * edge * 3).ToArray();
                for (int y = 0; y < image.PixelHeight; y++) Buffer.BlockCopy(compact, y * image.PixelWidth * 3, pixels, y * edge * 3, image.PixelWidth * 3);
                using var frame = new AiFrame(pixels, image.PixelWidth, image.PixelHeight, Environment.TickCount64, edge);
                foreach (float confidence in new[] { .1f, .2f, .3f, .5f, .7f, .85f }) {
                    var watch = Stopwatch.StartNew();
                    var analysis = PersonDetection.AnalyzeDetailed(session, frame, options with { Confidence = confidence }, CancellationToken.None);
                    var counts = analysis.Counts;
                    // Count/class audit: all manually reviewed OneCat images contain one cat and zero people/vehicles/other animals.
                    // This is NOT an IoU-based object-detection benchmark or mAP.
                    int trueCats = Math.Min(1, counts.Cats), falsePredictions = analysis.Boxes.Count - trueCats;
                    results.Add(new {
                        sample = sample.Name, sample.Note, mode, confidence, elapsedMs = watch.Elapsed.TotalMilliseconds,
                        width = frame.Width, height = frame.Height,
                        countAudit = sample.OneCat ? new { expectedCats = 1, trueCats, missedCats = 1 - trueCats,
                            falsePredictions, wrongDogs = counts.Dogs, falseVehicles = counts.Vehicles,
                            animalCountCorrect = counts.AnimalCount == 1, exactClassCountsCorrect = counts.Cats == 1 && analysis.Boxes.Count == 1 } : null,
                        counts = new { counts.People, counts.Cats, counts.Dogs, counts.AnimalCount, counts.Vehicles },
                        boxes = analysis.Boxes.Select(b => new { label = AiAnalysis.Label(b.Class), confidence = b.Score,
                            x = b.X / frame.Width, y = b.Y / frame.Height, width = b.W / frame.Width, height = b.H / frame.Height })
                    });
                    Console.WriteLine($"{sample.Name} | {mode} | {confidence:P0}: {counts.Summary}");
                }
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        File.WriteAllText(destination, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    }
}
