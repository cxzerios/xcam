using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XCam.Services;

namespace XCam.UI;
internal static class WorkspaceDiagnostics
{
    internal static async Task<List<DiagnosticResult>> RunAsync(MainWindow window, string? captures)
    {
        var results = new List<DiagnosticResult>();
        async Task Check(string name, Func<Task> action) {
            try { await action(); results.Add(new(name, true, "Passed")); }
            catch (Exception ex) { results.Add(new(name, false, ex.Message)); }
        }
        static void Require(bool condition, string error) { if (!condition) throw new InvalidOperationException(error); }
        async Task Settle() { window.UpdateLayout(); await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); }
        void Capture(FrameworkElement surface, string name) {
            if (captures == null) return;
            Directory.CreateDirectory(captures); surface.UpdateLayout();
            var root = surface;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 1.5), (int)Math.Ceiling(root.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
            bitmap.Render(root); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(captures, name + ".png")); encoder.Save(output);
        }
        window.EnterPreview("Two lenses");
        if (window.LibraryPanel.Visibility != Visibility.Visible) window.ToggleFocusView();
        window.Width = 1460; window.Height = 900; window.Activate(); await Settle();
        await Check("Dark and light themes retain readable text and independent video surfaces", async () => {
            foreach (string mode in new[] { "dark", "light" }) {
                ThemeManager.Apply(mode); await Settle();
                Color ColorFor(string key) => ((SolidColorBrush)Application.Current.FindResource(key)).Color;
                static double Luminance(Color color) {
                    double Linear(byte channel) { double c = channel / 255.0; return c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4); }
                    return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
                }
                foreach (var pair in new[] { ("Ink", "Panel"), ("Muted", "Panel"), ("Accent", "AccentWash"), ("AccentInk", "Accent") }) {
                    double a = Luminance(ColorFor(pair.Item1)), b = Luminance(ColorFor(pair.Item2));
                    Require((Math.Max(a, b) + .05) / (Math.Min(a, b) + .05) >= 4.5, $"Insufficient {mode} contrast for {pair}.");
                }
                Require(window.LensBoard.VisibleTiles.All(t => t.Surface.Visibility == Visibility.Collapsed), "Theme switching opened a camera in preview.");
                Capture(window, "workspace-" + mode);
            }
            ThemeManager.Apply("dark");
        });
        await Check("Settings preview cancels cleanly and Save applies startup choices", async () => {
            bool called = false;
            var dialog = new AppSettingsWindow(true, true, (_, _, _) => called = true) { Owner = window };
            dialog.Show(); await Settle();
            Capture(dialog, "settings-dark");
            dialog.ThemeInput.SelectedIndex = 1;
            Require(ThemeManager.Mode == "light", "Theme selection did not preview immediately.");
            dialog.SignInInput.IsChecked = false;
            Require(!dialog.PlayInput.IsEnabled, "Startup playback remains enabled without automatic sign-in.");
            Capture(dialog, "settings-light"); dialog.Close();
            Require(!called && ThemeManager.Mode == "dark", "Cancel saved choices or retained its preview theme.");
            dialog = new AppSettingsWindow(true, true, (signIn, play, theme) => {
                called = true; Require(!signIn && !play && theme == "dark", "Save applied incorrect options.");
            }) { Owner = window };
            dialog.Show(); dialog.SignInInput.IsChecked = false; dialog.PlayInput.IsChecked = false;
            dialog.SaveSettingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(called && !dialog.IsVisible, "Save did not apply and close settings.");
        });
        await Check("Narrow windows prioritize video and keep the inspector available", async () => {
            window.Width = window.MinWidth; window.Height = window.MinHeight; await Settle();
            Require(window.InspectorColumn.Width.Value == 0 && window.LensBoard.ActualWidth > 650,
                "The inspector still occupies the video area in a narrow window.");
            window.InspectorToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Settle();
            Require(window.InspectorPanel.Visibility == Visibility.Visible, "Inspector toggle did not restore controls.");
            window.InspectorToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Settle();
            ThemeManager.Apply("light"); await Settle(); Capture(window, "workspace-compact-light");
            window.Width = 1460; window.Height = 900;
            window.InspectorToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ThemeManager.Apply("dark"); await Settle();
        });
        await Check("Events browse saved details, search, dates and older recordings", async () => {
            string folder = Path.Combine(Path.GetTempPath(), "XCam-events-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try {
                void Entry(string file, string camera, string summary, DateTime time) {
                    File.WriteAllBytes(Path.Combine(folder, file + ".mkv"), [0]);
                    File.WriteAllText(Path.Combine(folder, file + ".json"), JsonSerializer.Serialize(new AiClipInfo(camera, summary, time, 15, true)));
                    var art = new SceneArtwork { Width = 1000, Height = 660 }; art.Measure(new Size(1000, 660)); art.Arrange(new Rect(0, 0, 1000, 660));
                    var image = new RenderTargetBitmap(500, 330, 48, 48, PixelFormats.Pbgra32); image.Render(art);
                    var encoder = new JpegBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var output = File.Create(Path.Combine(folder, file + ".jpg")); encoder.Save(output);
                }
                Entry("first", "Front entrance", "Estimated: 1 person · 0 animals · 2 vehicles", DateTime.UtcNow);
                Entry("second", "Courtyard", "Estimated: 0 people · 1 animal (1 cat) · 0 vehicles", DateTime.UtcNow.AddDays(-9));
                File.WriteAllBytes(Path.Combine(folder, "old.mkv"), [0]); // Existing clips have no sidecars.
                var entries = AiClipLibrary.Read(folder);
                Require(entries.Count == 3 && entries.Single(e => e.Path.EndsWith("old.mkv")).Info.Completed, "Older recordings were excluded.");
                var dialog = new EventsWindow(true, () => entries) { Owner = window };
                try {
                    dialog.Show(); await dialog.Ready; await Settle();
                    Require(dialog.EventList.Items.Count == 3 && dialog.PlayClipButton.IsEnabled, "Events did not load/select completed clips.");
                    dialog.SearchInput.Text = "cat"; await Settle();
                    Require(dialog.EventList.Items.Count == 1 && dialog.EventTitle.Text == "Courtyard" && dialog.PreviewImage.Source != null, "Subject search or thumbnail failed.");
                    Capture(dialog, "events-dark");
                    ThemeManager.Apply("light"); await Settle(); Capture(dialog, "events-light");
                    dialog.PeriodInput.SelectedIndex = 0;
                    Require(dialog.EventList.Items.Count == 0 && dialog.EmptyState.Visibility == Visibility.Visible && !dialog.PlayClipButton.IsEnabled, "Date filtering did not clear playback selection.");
                    dialog.SearchInput.Text = ""; Require(dialog.EventList.Items.Count == 2, "Today filter excluded current recordings.");
                } finally { dialog.Close(); ThemeManager.Apply("dark"); }
            } finally {
                foreach (string path in Directory.GetFiles(folder)) File.Delete(path); Directory.Delete(folder);
            }
        });
        await Check("AI inspection shows frame boxes and retains no results after AI off", async () => {
            using var detector = new PersonDetection();
            var dialog = new AiDiagnosticsWindow("Preview lens", () => detector) { Owner = window };
            dialog.Show(); await Settle();
            try {
                Require(dialog.AgeText.Text.Contains("Enable AI"), "AI off incorrectly displays a current result.");
                var pixels = new byte[1280 * 1280 * 3]; Array.Fill(pixels, (byte)100);
                var analysis = new AiAnalysis(new SceneCounts(0, 1, 0, 0), [new(500, 350, 220, 160, .82f, 15)], 1280, 720, Environment.TickCount64 - 4000, pixels) {
                    Candidates = [new(1000, 350, 200, 150, .15f, 2)]
                };
                dialog.Render(analysis); await Settle();
                Require(dialog.BoxesCanvas.Children.Count == 2 && dialog.Predictions.Items.Count == 1 && dialog.AgeText.Text.Contains("4 seconds"), "Inspection lost labels, confidence or frame age.");
                Require(dialog.FrameImage.Source.Width == 1280 && dialog.FrameImage.Source.Height == 720, "Inspection retained padded black borders.");
                Capture(dialog, "ai-inspection-dark");
                dialog.CandidatesInput.IsChecked = true;
                Require(dialog.BoxesCanvas.Children.Count == 4 && dialog.Predictions.Items.Count == 2 && analysis.Counts.Vehicles == 0,
                    "Weak candidates were counted as confirmed detections or did not appear in inspection.");
                dialog.Render(null); Require(dialog.FrameImage.Source == null && dialog.BoxesCanvas.Children.Count == 0, "AI off retained the old frame.");
            } finally { dialog.Close(); }
        });
        await Check("Vehicle duplicates merge across crops without merging adjacent cars", () => {
            var counts = PersonDetection.Summarize([
                new(250, 200, 200, 160, .8f, 2), new(250, 200, 100, 80, .7f, 7),
                new(500, 200, 180, 160, .9f, 2)
            ]);
            Require(counts.Vehicles == 2, counts.Summary);
            return Task.CompletedTask;
        });
        return results;
    }
}
