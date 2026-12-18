using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using XCam.Services;
if (args[0] == "--compare") { ModelComparison.Run(args[1], args[2], args[3], args[4]); return; }
if (args[0] == "--measure") { Measurement.Run(args[1], args[2], args[3]); return; }
var source = BitmapDecoder.Create(new Uri(args[0]), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
BitmapSource crop = args.Length > 2 ? new CroppedBitmap(source, new Int32Rect(int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5]))) : source;
double ratio = Math.Min(1280.0 / crop.PixelWidth, 1280.0 / crop.PixelHeight);
var image = new FormatConvertedBitmap(new TransformedBitmap(crop, new ScaleTransform(ratio, ratio)), PixelFormats.Bgr24, null, 0);
int w = image.PixelWidth, h = image.PixelHeight;
var bytes = new byte[w*h*3]; image.CopyPixels(bytes, w*3, 0);
var input = Enumerable.Repeat((byte)114,3*1280*1280).ToArray();
for(int y=0;y<h;y++) Buffer.BlockCopy(bytes,y*w*3,input,y*1280*3,w*3);
using var settings = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
using var session = new InferenceSession(args[1], settings);
float threshold = args.Length > 6 ? float.Parse(args[6], System.Globalization.CultureInfo.InvariantCulture) : .3f;
foreach(bool scan in new[]{false,true}) {
var watch=System.Diagnostics.Stopwatch.StartNew();
var analysis=PersonDetection.AnalyzeDetailed(session,new(input,w,h,Environment.TickCount64),new AiOptions {Mode="custom", SmallObjectScan=scan, Confidence=threshold},CancellationToken.None);
foreach(var box in analysis.Boxes) Console.WriteLine($"{AiAnalysis.Label(box.Class)} {box.Score:P1} center=({box.X:F0},{box.Y:F0}) size=({box.W:F0},{box.H:F0})");
Console.WriteLine($"Small-object scan={scan}: {analysis.Counts.Summary} ({watch.ElapsedMilliseconds} ms)");
}


