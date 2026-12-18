using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using XCam.Interop;
using XCam.Models;
using XCam.Services;

namespace XCam;

internal sealed record DiagnosticResult(string Name, bool Passed, string Detail);

internal static class Diagnostics
{
    [StructLayout(LayoutKind.Sequential)] private struct PixelRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out PixelRect rect);
    internal static async Task<List<DiagnosticResult>> RunAsync(MainWindow window)
    {
        var results = new List<DiagnosticResult>();
        void Check(string name, Action check)
        {
            try { check(); results.Add(new(name, true, "Passed")); }
            catch (Exception ex) { results.Add(new(name, false, ex.Message)); }
        }
        async Task CheckAsync(string name, Func<Task> check)
        {
            try { await check(); results.Add(new(name, true, "Passed")); }
            catch (Exception ex) { results.Add(new(name, false, ex.Message)); }
        }
        static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        Check("People counting settings render at minimum size and reject an invalid line", () => {
            var settings = new PeopleCountingWindow("diagnostic-counting:" + Guid.NewGuid(), "Diagnostic lens", new AiOptions(),
                _ => throw new InvalidOperationException("An invalid line was applied."), () => null) { Owner = window };
            try {
                settings.Show(); settings.UpdateLayout();
                var start = (System.Windows.Controls.Slider)settings.FindName("StartInput");
                var end = (System.Windows.Controls.Slider)settings.FindName("EndInput");
                start.Value = 70; end.Value = 30;
                var save = (System.Windows.Controls.Button)settings.FindName("SaveButton");
                save.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var error = (System.Windows.Controls.TextBlock)settings.FindName("ErrorText");
                Require(error.Text.Contains("Line end"), "Invalid segment did not show inline validation.");
                start.Value = 10; end.Value = 90;
                foreach (var size in new[] { (Width:780d,Height:850d), (Width:550d,Height:600d) }) {
                    settings.Width = size.Width; settings.Height = size.Height; settings.UpdateLayout();
                    var content = (System.Windows.FrameworkElement)settings.Content;
                    Require(content.ActualWidth > 0 && content.ActualHeight > 0, "Counting window failed layout.");
                    var saveBounds = save.TransformToAncestor(content).TransformBounds(new System.Windows.Rect(0,0,save.ActualWidth,save.ActualHeight));
                    Require(saveBounds.Bottom <= content.ActualHeight + 1 && saveBounds.Right <= content.ActualWidth + 1 && saveBounds.Top >= 0, "Save button clipped at minimum window size.");
                    var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)settings.ActualWidth,(int)settings.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);
                    image.Render(settings); var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                    string captures = Path.Combine(Environment.CurrentDirectory,"artifacts","counting-ui"); Directory.CreateDirectory(captures);
                    using var file = File.Create(Path.Combine(captures,$"settings-{size.Width}.png")); encoder.Save(file);
                }
            }
            finally { settings.Close(); }
        });
        Check("People counting: direction, jitter, returns, line bounds, gaps and multiple people", () => {
            var options = new AiOptions { CountingEnabled = true };
            static AiAnalysis Frame(long time, params (float X, float Y)[] people) {
                var boxes = people.Select(p => new DetectionBox(p.X * 1000, p.Y * 1000 - 80, 80, 160, .9f, 0)).ToArray();
                return new(PersonDetection.Summarize(boxes), boxes, 1000, 1000, time, null);
            }
            static (int In, int Out) Walk(PeopleTracker tracker, AiOptions options, float x, params float[] ys) {
                int incoming = 0, outgoing = 0; long time = 0;
                foreach (float y in ys) { var n = tracker.Update(Frame(time, (x,y)), options); incoming += n.In; outgoing += n.Out; time += 200; }
                return (incoming, outgoing);
            }
            float[] route = [.35f,.36f,.43f,.49f,.55f,.57f,.60f,.56f,.48f,.43f,.40f];
            Require(Walk(new(), options, .5f, route) == (1,1), "Crossing or return counted incorrectly.");
            Require(Walk(new(), options, .5f, [.48f,.51f,.49f,.52f,.48f]) == (0,0), "Line jitter counted as a crossing.");
            Require(Walk(new(), options, .95f, route) == (0,0), "Crossing outside the line segment counted.");
            Require(Walk(new(), options with { CountingReverse = true }, .5f, [.35f,.36f,.43f,.49f,.55f,.57f]) == (0,1), "Reverse direction ignored.");
            var gap = new PeopleTracker(); gap.Update(Frame(0,(.5f,.4f)), options); gap.Update(Frame(200,(.5f,.4f)), options);
            Require(gap.Update(Frame(3000,(.5f,.55f)), options) == (0,0) && gap.Update(Frame(3200,(.5f,.57f)), options) == (0,0), "Gap fabricated a crossing.");
            var multiple = new PeopleTracker(); int total = 0; long tick = 0;
            foreach (float y in new[] { .35f,.36f,.43f,.49f,.55f,.57f }) {
                total += multiple.Update(Frame(tick,(.3f,y),(.7f,y)),options).In; tick += 200;
            }
            Require(total == 2, "Two separated people were merged or duplicated.");
            var vertical = new PeopleTracker(); total = 0; tick = 0;
            foreach (float x in new[] { .35f,.36f,.43f,.49f,.55f,.57f }) {
                total += vertical.Update(Frame(tick,(x,.5f)),options with { CountingVertical = true }).In; tick += 200;
            }
            Require(total == 1, "Vertical line did not count.");
        });
        Check("People counting: persistent day rollover, restart, lens isolation and corrupt history", () => {
            string folder = Path.Combine(Path.GetTempPath(), "XCam-count-test-" + Guid.NewGuid().ToString("N"));
            try {
                var day = new DateOnly(2026,11,27); var store = new PeopleCountStore("test:0",folder);
                store.Add(day,2,1); new PeopleCountStore("test:0",folder).Add(day,1,0); store.Add(day.AddDays(1),0,1);
                var rows = store.Read();
                Require(rows.Count == 2 && rows.Single(r => r.Date == day) == new DailyPeopleCount(day,3,1) && rows[0].Date == day.AddDays(1), "Restart or date rollover lost totals.");
                Require(new PeopleCountStore("test:10",folder).Read().Count == 0, "Lens histories mixed.");
                string file = Directory.GetFiles(folder,"*.json").Single(); File.WriteAllText(file,"corrupt");
                bool rejected = false; try { store.Add(day,1,0); } catch (System.Text.Json.JsonException) { rejected = true; }
                Require(rejected && File.ReadAllText(file) == "corrupt", "Corrupt history was silently overwritten.");
                var counting = new AiOptions { CountingEnabled = true }.Validated();
                Require(counting.SampleMilliseconds == 200 && counting.ModelSize == 416 && counting.ModelFile == "yolox_nano.onnx", "Counting does not use the fast path.");
            }
            finally { if (Directory.Exists(folder)) Directory.Delete(folder,true); }
        });
        Check("Accuracy upgrade preserves recording rules and migrates low-confidence legacy profiles", () => {
            var old = AiOptionsStore.FromJson("{\"Mode\":\"custom\",\"Confidence\":0.1,\"SmallObjectScan\":true,\"IntervalSeconds\":7,\"AutoRecord\":true,\"RecordPeople\":false,\"ClipSeconds\":20,\"ShowAnimalBoxes\":false}");
            Require(old.Mode == "detailed" && old.SmallObjectScan && old.IntervalSeconds == 3 && old.Confidence == .3f && old.ModelFile == "yolov10s.onnx" &&
                old.AutoRecord && !old.RecordPeople && old.RecordAnimals && old.ClipSeconds == 20 && !old.ShowAnimalBoxes, "Accuracy migration lost recording or display choices.");
            var custom = AiOptionsStore.FromJson("{\"DetectorRevision\":2,\"Mode\":\"custom\",\"Confidence\":0.2,\"SmallObjectScan\":false,\"IntervalSeconds\":7}");
            Require(custom.Mode == "custom" && custom.Confidence == .2f && !custom.SmallObjectScan && custom.IntervalSeconds == 7, "A saved new custom configuration was reset.");
            Require(AiOptionsStore.FromJson("{\"Mode\":\"economy\"}").Mode == "economy", "An explicit Economy choice was lost.");
            var economy = new AiOptions { Mode = "economy" }.Validated();
            Require(economy.ModelSize == 416 && economy.CaptureEdge == 640 && economy.IntervalSeconds == 5 && !economy.SmallObjectScan, "Economy configuration is not lightweight.");
            Require(new AiOptions().Validated().SmallObjectScan && !new AiOptions { Mode = "balanced" }.Validated().SmallObjectScan, "Detailed and Balanced have the same scan cost.");
        });
        Check("End-to-end detector decodes xyxy classes and rejects corrupt boxes", () => {
            float[] output = [10,20,50,80,.8f,15, 100,50,200,150,.9f,0, 20,30,10,40,.9f,2, 0,0,10,10,float.NaN,16, 0,0,10,10,.9f,15.5f, 0,0,10,10,.1f,2];
            var boxes = PersonDetection.DecodeEndToEnd(output, .3f);
            Require(boxes.Count == 2 && boxes[0] == new DetectionBox(30,50,40,60,.8f,15) && boxes[1].Class == 0, "End-to-end coordinates, class IDs or score filtering are incorrect.");
        });
        Check("Complete vehicle boxes suppress high-confidence crop halves, preserving adjacent vehicles", () => {
            var full = new DetectionBox(500,300,400,220,.8f,2);
            var left = new DetectionBox(410,300,220,220,.95f,2) { CropTruncated = true };
            var right = new DetectionBox(590,300,220,220,.9f,7) { CropTruncated = true };
            var adjacent = new DetectionBox(850,300,200,220,.9f,2);
            var result = PersonDetection.Suppress([left,right,full,adjacent]);
            Require(result.Count == 2 && result.Contains(full) && result.Contains(adjacent), "Crop fragments survived or an adjacent vehicle was merged.");
            Require(PersonDetection.Suppress([left,adjacent]).Count == 2, "A crop-only vehicle was discarded without a complete alternative.");
        });
        Check("Category boxes filter independently, expire and obey AI off", () => {
            var options = new AiOptions();
            var boxes = new DetectionBox[] { new(100, 50, 40, 20, .9f, 0), new(200, 80, 60, 30, .52f, 16), new(300, 90, 80, 40, .9f, 2) };
            var analysis = new AiAnalysis(PersonDetection.Summarize(boxes), boxes, 400, 200, 1000, null);
            Require(VideoNative.Overlays(analysis, options, true, 1001).Length == 3, "Default category boxes missing.");
            foreach (int category in new[] { 0, 16, 2 }) {
                var filter = options with { ShowPeopleBoxes = category == 0, ShowAnimalBoxes = category == 16, ShowVehicleBoxes = category == 2 };
                var result = VideoNative.Overlays(analysis, filter, true, 1001);
                Require(result.Length == 1 && result[0].Category == category, "A category filter leaked another category.");
            }
            Require(VideoNative.Overlays(analysis, options, false, 1001).Length == 0 && VideoNative.Overlays(analysis, options, true, 11001).Length == 0, "Off or stale boxes survived.");
            Require(boxes[1].Label == "Possible Dog" && analysis.Counts.TentativeAnimals == 1, "Weak species estimate was asserted as certain.");
            using var detector = new PersonDetection(); detector.SetEnabled(true);
            int version = detector.Version;
            detector.Configure(options with { ShowPeopleBoxes = false });
            Require(detector.Version == version && detector.Enabled, "A display filter restarted inference.");
        });
        await CheckAsync("Shared model, reusable frames, lazy previews and AI-off release", async () => {
            static async Task WaitUntil(Func<bool> condition) {
                var timeout = System.Diagnostics.Stopwatch.StartNew();
                while (!condition()) { if (timeout.Elapsed.TotalSeconds > 30) throw new TimeoutException("AI lifecycle check timed out."); await Task.Delay(20); }
            }
            var detectors = Enumerable.Range(0, 3).Select(_ => new PersonDetection()).ToArray();
            int[] results = new int[3];
            var storage = new byte[3][];
            try {
                for (int i = 0; i < detectors.Length; i++) {
                    int index = i; detectors[i].Detected += (_, _) => Interlocked.Increment(ref results[index]);
                    detectors[i].SetEnabled(true);
                    Require(detectors[i].TryAcquireFrame(out var frame), "Missing first frame lease.");
                    storage[i] = frame.Pixels; Array.Fill(frame.Pixels, (byte)114);
                    Require(!detectors[i].TryAcquireFrame(out _), "A lens can queue unbounded frames.");
                    detectors[i].Submit(frame);
                }
                await WaitUntil(() => results.All(count => count >= 1));
                Require(PersonDetection.ActiveSessions == 1, "Each lens loaded another copy of the same model.");
                Require(detectors.All(d => d.LatestAnalysis?.PreviewBgr == null), "Normal detection copied inspection images.");
                for (int i = 0; i < detectors.Length; i++) {
                    AiFrame frame = null!;
                    await WaitUntil(() => detectors[i].TryAcquireFrame(out frame));
                    Require(ReferenceEquals(storage[i], frame.Pixels), "Frame storage was reallocated after inference.");
                    detectors[i].InspectionActive = true; detectors[i].Submit(frame);
                }
                await WaitUntil(() => results.All(count => count >= 2));
                Require(detectors.All(d => d.LatestAnalysis?.PreviewBgr != null), "Inspection did not capture its next analyzed frame.");
                foreach (var detector in detectors) detector.InspectionActive = false;
                Require(detectors.All(d => d.LatestAnalysis?.PreviewBgr == null), "Closing inspection retained its image copies.");
                detectors[2].Configure(new AiOptions { Mode = "economy" });
                Require(detectors[2].TryAcquireFrame(out var small) && small.Pixels.Length == 3 * 640 * 640, "Economy retained a large capture buffer.");
                Array.Fill(small.Pixels, (byte)114); detectors[2].Submit(small);
                await WaitUntil(() => results[2] >= 3);
                Require(PersonDetection.ActiveSessions == 2, "Mixed profiles did not share one session per required model.");
                detectors[0].SetEnabled(false); detectors[1].SetEnabled(false);
                await WaitUntil(() => PersonDetection.ActiveSessions == 1);
                detectors[2].SetEnabled(false); await PersonDetection.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Require(PersonDetection.ActiveSessions == 0 && detectors.All(d => !d.Enabled && d.LatestAnalysis == null && !d.TryAcquireFrame(out _)), "AI off retained models, results or capture leases.");
                for (int i = 0; i < 8; i++) {
                    detectors[0].SetEnabled(true); Require(detectors[0].TryAcquireFrame(out var cancelled), "Restart did not acquire a frame.");
                    Array.Fill(cancelled.Pixels, (byte)114); detectors[0].Submit(cancelled); detectors[0].SetEnabled(false);
                }
                await PersonDetection.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Require(PersonDetection.ActiveSessions == 0 && detectors[0].LatestAnalysis == null, "Rapid toggles leaked a session or republished an old result.");
            } finally {
                foreach (var detector in detectors) detector.Dispose();
                await PersonDetection.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
        });
        await CheckAsync("Local AI model and off switch", async () => {
            using var ai = new PersonDetection();
            Require(!ai.Enabled, "AI must default to off.");
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            ai.Changed += message => { if (message.StartsWith("Estimated:") || message.Contains("unavailable")) completion.TrySetResult(message); };
            ai.SetEnabled(true);
            Require(ai.TryAcquireFrame(out var input), "AI did not supply a reusable frame.");
            Array.Fill(input.Pixels, (byte)114); ai.Submit(input);
            string result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Require(result.StartsWith("Estimated: 0 people · 0 animals · 0 vehicles"), result);
            ai.SetEnabled(false);
            Require(!ai.Enabled, "AI did not switch off.");
            ai.SetEnabled(true); ai.SetEnabled(false);
        });
        Check("Person detection suppression", () => {
            var tensor = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(new[] { 1, 3549, 85 });
            tensor[0, 0, 4] = tensor[0, 0, 5] = .9f;
            tensor[0, 1, 0] = -1;
            tensor[0, 1, 4] = tensor[0, 1, 5] = .8f;
            Require(PersonDetection.CountPeople(tensor) == 1, "Duplicate detections were not suppressed.");
        });
        Check("Scene counts group vehicles and suppress duplicate animals", () => {
            var tensor = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(new[] { 1, 3549, 85 });
            void Box(int row, int category, float center, float score = .9f) {
                tensor[0, row, 0] = center / 8 - row;
                tensor[0, row, 4] = 1;
                tensor[0, row, 5 + category] = score;
            }
            Box(0, 15, 0); Box(1, 15, 0); // Duplicate cat.
            Box(2, 16, 32); // A separate dog survives suppression.
            int row = 3;
            foreach (int category in new[] { 1, 2, 3, 5, 7 }) Box(row++, category, row * 24);
            Box(8, 0, 200, .49f); // Below threshold.
            Box(9, 56, 220); tensor[0, 9, 5] = .8f; // Chair wins over person.
            var counts = PersonDetection.CountScene(tensor);
            Require(counts.People == 0 && counts.Cats == 1 && counts.Dogs == 1 && counts.Vehicles == 5, counts.Summary);
            Require(counts.Summary == "Estimated: 0 people · 2 animals (1 cat, 1 dog) · 5 vehicles", counts.Summary);
            Require(new SceneCounts(1, 0, 0, 1).Summary == "Estimated: 1 person · 0 animals · 1 vehicle", "Incorrect singular labels.");
        });
        Check("AI recording requires opt-in, a fresh detection and cooldown", () => {
            var options = new AiOptions { AutoRecord = true };
            Require(!AiEventRecorder.Eligible(false, options, 100, 200, 0), "AI off allowed a clip.");
            Require(!AiEventRecorder.Eligible(true, new(), 100, 200, 0), "Recording defaulted to on.");
            Require(!AiEventRecorder.Eligible(true, options, 100, 20000, 0), "Stale detection allowed a clip.");
            Require(!AiEventRecorder.Eligible(true, options, 100, 200, 300), "Cooldown was ignored.");
            Require(AiEventRecorder.Eligible(true, options, 100, 200, 0), "A valid trigger was rejected.");
            Require(options.Matches(new SceneCounts(0, 1, 0, 0)), "Animal trigger failed.");
            Require(!options.Matches(new SceneCounts(0, 0, 0, 5)), "Vehicles triggered living-subject recording.");
            var summary = new SceneCounts(0, 1, 0, 0) { OtherAnimals = new Dictionary<string, int> { ["bird"] = 2 } };
            Require(summary.Summary.Contains("3 animals (1 cat, 2 birds)") && !summary.Summary.Contains("0 dogs"), summary.Summary);
        });
        Check("AI clips finalize at 15 seconds, respect cooldown and stop when AI is off", () => {
            string folder = Path.Combine(Path.GetTempPath(), "XCam-ai-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            long now = 1000;
            using var recorder = new AiEventRecorder(folder, () => now);
            try {
                byte[] packet = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "DiagnosticSamples", "test.h264"));
                var stats = new VideoStatistics { Width = 640, Height = 360, Frames = 1 };
                var options = new AiOptions { AutoRecord = true };
                var frame = new CameraFrame { Kind = 1, Codec = 1, Keyframe = 1, PresentationTimeMs = 0 };
                recorder.Trigger(now);
                recorder.Process(packet, packet.Length, frame, stats, false, options, "Test");
                Require(Directory.GetFiles(folder, "*.mkv").Length == 0, "AI off wrote a clip.");
                recorder.Trigger(now);
                frame.Keyframe = 0;
                recorder.Process(packet, packet.Length, frame, stats, true, options, "Test");
                Require(Directory.GetFiles(folder, "*.mkv").Length == 0, "Clip began before a keyframe.");
                frame.Keyframe = 1;
                recorder.Trigger(new AiAnalysis(new SceneCounts(0, 1, 0, 0), [], 1280, 720, now, new byte[1280 * 1280 * 3]));
                for (int second = 0; second <= 15; second++) {
                    frame.PresentationTimeMs = second * 1000;
                    recorder.Process(packet, packet.Length, frame, stats, true, options, "Test");
                    now += 1000;
                }
                Require(recorder.Status.StartsWith("AI clip saved"), recorder.Status);
                var saved = AiClipLibrary.Read(folder).Single();
                Require(saved.Info.Completed && saved.Summary.Contains("1 animal (1 cat)") && saved.Thumbnail != null,
                    "Recorded event lost its summary, thumbnail or completion state.");
                recorder.Trigger(now);
                recorder.Process(packet, packet.Length, frame, stats, true, options, "Test");
                Require(Directory.GetFiles(folder, "*.mkv").Length == 1, "Cooldown created a second clip.");
                now += 30000; recorder.Trigger(now);
                frame.PresentationTimeMs += 1000;
                recorder.Process(packet, packet.Length, frame, stats, true, options, "Test");
                Require(recorder.Status.StartsWith("AI recording ·"), recorder.Status);
                recorder.Process(packet, packet.Length, frame, stats, false, options, "Test");
                Require(recorder.Status.StartsWith("AI clip saved"), "Disabling AI did not finalize the clip.");
                foreach (string path in Directory.GetFiles(folder, "*.mkv")) {
                    byte[] error = new byte[4096];
                    Require(MediaNative.xcr_probe(path, out int width, out _, out int audioTracks, error, error.Length) == 1 && width == 640 && audioTracks == 0,
                        "AI clip could not be read: " + MediaNative.Error(error));
                }
            } finally { recorder.Dispose(); foreach (string path in Directory.GetFiles(folder)) File.Delete(path); Directory.Delete(folder); }
        });
        var bridge = new XiaomiBridge();
        Check("Load Xiaomi bridge", () => Require(bridge.Version == "0.7.0", "Unexpected bridge version."));
        Check("Native frame layout", () => Require(Marshal.SizeOf<CameraFrame>() == 32 && Marshal.OffsetOf<CameraFrame>(nameof(CameraFrame.PresentationTimeMs)).ToInt32() == 16, "Frame layout does not match xmbridge_types.h."));
        Check("Error response across UTF-8 boundary", () => {
            try { bridge.Call("diagnostic.摄像机", new { }); }
            catch (BridgeException ex) { Require(ex.Message.Contains("摄像机"), "UTF-8 response was corrupted."); return; }
            throw new InvalidOperationException("Unknown method was accepted.");
        });
        Check("Bridge oversized response", () => {
            var buffer = new byte[] { 0x55, 0x55, 0x55, 0x55 };
            int needed = XiaomiNative.xmb_call("unknown.method", "{}", buffer, buffer.Length);
            Require(needed > buffer.Length && buffer.All(b => b == 0x55), "Small-buffer convention was violated.");
        });
        Check("Invalid session fails cleanly", () => {
            try { XiaomiBridge.Open(new { user_id = "self-test", did = "" }); }
            catch (BridgeException) { return; }
            throw new InvalidOperationException("An invalid session was opened.");
        });
        Check("Invalid stream read fails cleanly", () => Require(XiaomiNative.xmb_stream_read(IntPtr.Zero, new byte[8], 8, out _) == -4, "Invalid stream read did not return -4."));
        Check("Windows session encryption round trip", () => {
            string path = Path.Combine(Path.GetTempPath(), "xcam-session-test-" + Guid.NewGuid() + ".bin");
            var store = new SessionStore(path);
            try
            {
                var account = new AccountSession("self-test", "sg", "test-token-摄像机");
                store.Save(account);
                Require(store.Load() == account, "Saved session did not round-trip.");
                Require(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(account.Token), "Session file contains a plaintext token.");
            }
            finally { store.Delete(); }
        });
        Check("Saved lens selection round trips independently of live stream state", () => {
            string path = Path.Combine(Path.GetTempPath(), "xcam-preferences-test-" + Guid.NewGuid() + ".json");
            var store = new ViewingPreferencesStore(path);
            try
            {
                Require(store.Load().AutoSignIn && store.Load().AutoPlaySelected && store.Load().LensesToReopen("owner", []).Length == 0, "First run must not open an unselected lens.");
                var settings = new ViewingPreferences { AutoPlaySelected = true, MonitorMode = true, Layout = "two", SelectionUserId = "owner", SelectedLenses = ["camera:0", "camera:1"], SelectionOnly = true };
                store.Save(settings);
                var restored = store.Load();
                Require(restored.AutoPlaySelected && restored.SelectionOnly && restored.MonitorMode && restored.Layout == "two" && restored.SelectedLenses.SequenceEqual(settings.SelectedLenses), "Preferences failed to round-trip.");
                var cameras = new[] { new XCam.Models.CameraDevice("other", "Other camera", "", "", ""), new("camera", "Renamed main lens", "", "", ""), new("camera", "Renamed fixed lens", "", "", "", "1") };
                Require(restored.LensesToReopen("owner", cameras).Select(camera => camera.LensKey).SequenceEqual(settings.SelectedLenses), "A fresh launch lost the main/fixed lens pair or used camera names as identity.");
                restored.AutoPlaySelected = false; store.Save(restored);
                Require(store.Load().ResolveSelection("owner", cameras).Length == 2 && store.Load().LensesToReopen("owner", cameras).Length == 0, "Disabling automatic playback erased the saved wall.");
                File.WriteAllText(path, "invalid json");
                Require(store.Load().SelectedLenses.Length == 0, "Damaged preferences recovered an arbitrary selection.");
                File.WriteAllText(path, "null");
                Require(store.Load().SelectedLenses.Length == 0, "Null preferences are not handled.");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        });
        Check("Automatic playback requires selected lenses, the same account and known lens keys", () => {
            var main = new XCam.Models.CameraDevice("camera", "Main", "", "", "");
            var secondary = main with { Channel = "1" };
            var settings = new ViewingPreferences { SelectionUserId = "owner" };
            Require(settings.LensesToReopen("owner", [main, secondary]).Length == 0, "An unselected lens was scheduled for automatic playback.");
            settings.SelectedLenses = [secondary.LensKey, "removed:0"];
            Require(settings.LensesToReopen("owner", [main, secondary]).SequenceEqual([secondary]), "Saved lens identity was not respected.");
            Require(settings.LensesToReopen("another-owner", [main, secondary]).Length == 0, "Another account inherited a saved live view.");
            settings.AutoSignIn = false;
            Require(settings.LensesToReopen("owner", [main, secondary]).Length == 0, "Disabled automatic sign-in reopened cameras.");
        });
        Check("Old startup settings migrate only previously enabled live views", () => {
            string path = Path.Combine(Path.GetTempPath(), "xcam-migration-test-" + Guid.NewGuid() + ".json");
            try
            {
                var store = new ViewingPreferencesStore(path);
                File.WriteAllText(path, "{\"ReopenLiveViews\":false,\"LastUserId\":\"owner\",\"LastLiveLenses\":[\"camera:0\"]}");
                Require(store.Load().SelectedLenses.Length == 0, "Previously disabled playback created a selected wall.");
                File.WriteAllText(path, "{\"ReopenLiveViews\":true,\"LastUserId\":\"owner\",\"LastLiveLenses\":[\"camera:0\",\"camera:1\"]}");
                var migrated = store.Load();
                Require(migrated.SelectionUserId == "owner" && migrated.SelectionOnly && migrated.SelectedLenses.Length == 2, "An enabled old saved wall did not migrate.");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        });
        IntPtr hwnd = window.PrepareDiagnosticVideo();
        IntPtr renderer = IntPtr.Zero;
        Check("Create Direct3D 11 video surface", () => renderer = VideoNative.Create(hwnd));
        if (renderer != IntPtr.Zero)
        {
            try
            {
                Check("GPU NV12 presentation", () => Require(VideoNative.xcv_test_pattern(renderer) == 0, VideoNative.Error(renderer)));
                Check("GPU boxes render, follow zoom, clear and survive resize", () => {
                    // Compare a source-aligned edge with the same pixel before/after drawing.
                    GetClientRect(hwnd, out var client);
                    double w = client.Right - client.Left, h = client.Bottom - client.Top;
                    double scale = Math.Min(w / 640, h / 360);
                    int x = (int)Math.Round(w / 2 - 160 * scale), y = (int)Math.Round(h / 2);
                    Require(VideoNative.xcv_test_pixel(renderer, x, y, out uint before) == 0, "Missing baseline pixel.");
                    VideoNative.DetectionOverlay[] boxes = [new() { X = .5f, Y = .5f, Width = .5f, Height = .5f, Score = .52f, Category = 16 }];
                    Require(VideoNative.xcv_set_boxes(renderer, boxes, 1) == 0 && VideoNative.xcv_test_pattern(renderer) == 0, VideoNative.Error(renderer));
                    Require(VideoNative.xcv_test_pixel(renderer, x, y, out uint after) == 0 && before != after, "GPU detection edge did not render.");
                    Require(VideoNative.xcv_set_view(renderer, 2, .5, .5) == 0 && VideoNative.xcv_test_pattern(renderer) == 0, VideoNative.Error(renderer));
                    Require(VideoNative.xcv_set_boxes(renderer, [], 0) == 0 && VideoNative.xcv_set_view(renderer, 1, .5, .5) == 0 && VideoNative.xcv_test_pattern(renderer) == 0, VideoNative.Error(renderer));
                    Require(VideoNative.xcv_test_pixel(renderer, x, y, out uint cleared) == 0 && cleared == before, "Clearing boxes left a stale overlay.");
                });
                double previousWidth = window.Width;
                window.Width += 80;
                window.UpdateLayout();
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Check("Resize GPU swap chain", () => Require(VideoNative.xcv_test_pattern(renderer) == 0, VideoNative.Error(renderer)));
                window.Width = previousWidth;
                window.UpdateLayout();
            }
            finally { VideoNative.xcv_destroy(renderer); }
        }
        foreach ((string extension, int codec) in new[] { ("h264", 1), ("h265", 2) })
        {
            Check($"Hardware decode {extension.ToUpperInvariant()} sample", () => {
                IntPtr decoder = VideoNative.Create(hwnd);
                try
                {
                    byte[] sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "DiagnosticSamples", "test." + extension));
                    VideoNative.xcv_ai_request(decoder, 1);
                    int count = VideoNative.xcv_push(decoder, sample, sample.Length, codec, 0, out var stats);
                    Require(count > 0 && stats.Width == 640 && stats.Height == 360 && stats.Frames > 0,
                        $"No decoded 640×360 frame: {VideoNative.Error(decoder)} (frames={stats.Frames}).");
                    var pixels = new byte[3 * 1280 * 1280];
                    Require(VideoNative.xcv_ai_input_bgr(decoder, pixels, pixels.Length, 1280) == 1 && pixels.Any(p => p != 114), "AI byte-frame capture failed.");
                    VideoNative.xcv_ai_request(decoder, -1);
                    Require(VideoNative.xcv_ai_input_bgr(decoder, pixels, pixels.Length, 1280) == 0, "Disabled AI retained a frame.");
                    VideoNative.xcv_ai_request(decoder, 1);
                    VideoNative.xcv_push(decoder, sample, sample.Length, codec, 1000, out _);
                    var small = new byte[3 * 640 * 640];
                    Require(VideoNative.xcv_ai_input_bgr(decoder, small, small.Length, 640) == 1, "Economy frame capture failed after restart.");
                }
                finally { VideoNative.xcv_destroy(decoder); }
            });
        }
        window.EnterPreview("Demo data");
        window.LensBoard.ShowAll();
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await CheckAsync("GPU lenses survive selection filtering, focus, monitor and fullscreen", async () => {
            var tiles = window.LensBoard.VisibleTiles;
            var renderers = new List<IntPtr>();
            var handles = new List<IntPtr>();
            try
            {
                for (int i = 0; i < tiles.Count; i++)
                {
                    IntPtr tileWindow = tiles[i].PrepareDiagnostic();
                    handles.Add(tileWindow);
                    IntPtr rendererForTile = VideoNative.Create(tileWindow);
                    renderers.Add(rendererForTile);
                    string extension = i % 2 == 0 ? "h264" : "h265";
                    byte[] sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "DiagnosticSamples", "test." + extension));
                    int decoded = VideoNative.xcv_push(rendererForTile, sample, sample.Length, i % 2 == 0 ? 1 : 2, 0, out var stats);
                    Require(decoded > 0 && stats.Frames > 0, $"Lens {i + 1} did not decode: {VideoNative.Error(rendererForTile)}");
                }
                Require(handles.Count == 4 && handles.Distinct().Count() == 4, "Each lens needs its own video HWND.");
                foreach (string theme in new[] { "light", "dark" }) {
                    XCam.UI.ThemeManager.Apply(theme); window.UpdateLayout();
                    for (int i = 0; i < tiles.Count; i++)
                        Require(tiles[i].Surface.WindowHandle == handles[i] && VideoNative.xcv_test_pattern(renderers[i]) == 0, "Theme switching replaced a live GPU surface.");
                }
                window.LensBoard.ShowSelected(); window.UpdateLayout();
                window.LensBoard.ShowAll(); window.UpdateLayout();
                window.ToggleFocusView(); window.UpdateLayout();
                window.ToggleFullScreen(); window.UpdateLayout();
                window.ToggleFullScreen(); window.UpdateLayout();
                window.ToggleFocusView(); window.UpdateLayout();
                for (int i = 0; i < tiles.Count; i++)
                    Require(tiles[i].Surface.WindowHandle == handles[i] && VideoNative.xcv_test_pattern(renderers[i]) == 0,
                        $"Lens {i + 1} lost its GPU surface after focus changed.");
                for (int i = 2; i < renderers.Count; i++) { VideoNative.xcv_destroy(renderers[i]); renderers[i] = IntPtr.Zero; }
                await window.LensBoard.ApplySelectionAsync(tiles.Take(2).Select(tile => tile.Camera.LensKey));
                window.UpdateLayout();
                Require(window.LensBoard.VisibleTiles.Count == 2, "Filtering did not remove unselected video tiles.");
                for (int i = 0; i < 2; i++)
                    Require(window.LensBoard.VisibleTiles[i] == tiles[i] && tiles[i].Surface.WindowHandle == handles[i] && VideoNative.xcv_test_pattern(renderers[i]) == 0,
                        $"Selected lens {i + 1} was detached from its native video surface.");
                await window.LensBoard.ApplySelectionAsync(null);
                window.UpdateLayout();
                Require(window.LensBoard.VisibleTiles.Count == 4 && tiles[0].Surface.WindowHandle == handles[0] && tiles[1].Surface.WindowHandle == handles[1], "Restoring all lenses replaced a retained video surface.");
            }
            finally { foreach (IntPtr value in renderers.Where(value => value != IntPtr.Zero)) VideoNative.xcv_destroy(value); }
        });
        return results;
    }
}








