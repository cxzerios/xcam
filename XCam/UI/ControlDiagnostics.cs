using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XCam.Controls;
using XCam.Interop;
using XCam.Models;
using XCam.Services;

namespace XCam.UI;

internal static class ControlDiagnostics
{
    internal static async Task<List<DiagnosticResult>> RunAsync(MainWindow window, string? captures)
    {
        var results = new List<DiagnosticResult>();
        async Task Check(string name, Func<Task> action)
        {
            try { await action(); results.Add(new(name, true, "Passed")); }
            catch (Exception ex) { results.Add(new(name, false, ex.Message)); }
        }
        static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        async Task Settle() { window.UpdateLayout(); await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); }
        void Capture(FrameworkElement root, string name)
        {
            if (captures == null) return;
            Directory.CreateDirectory(captures); root.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 2), (int)Math.Ceiling(root.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
            bitmap.Render(root); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(captures, name + ".png")); encoder.Save(file);
        }
        await Check("Camera summaries wrap below controls and reset to AI off", async () => {
            window.EnterPreview("Demo data");
            await Settle();
            var tiles = window.LensBoard.VisibleTiles.ToArray();
            try {
                foreach (var tile in tiles) {
                    var status = (TextBlock)tile.FindName("AiStatusText");
                    Require(status.Text == "AI off", "A new tile did not default to AI off.");
                    status.Text = new SceneCounts(0, 1, 0, 5).Summary + " · Updated 12:34:56";
                }
                await Settle();
                foreach (var tile in tiles) {
                    var status = (TextBlock)tile.FindName("AiStatusText");
                    var bounds = status.TransformToAncestor(tile).TransformBounds(new Rect(status.RenderSize));
                    Require(status.TextWrapping == TextWrapping.Wrap && bounds.Right <= tile.ActualWidth + 1 && bounds.Bottom <= tile.ActualHeight + 1,
                        "Summary extended outside its camera tile.");
                }
                Capture(window, "16-ai-summary-example");
            } finally {
                foreach (var tile in tiles) ((TextBlock)tile.FindName("AiStatusText")).Text = "AI off";
            }
        });
        await Check("AI settings are readable and event recording defaults to off", async () => {
            var options = new AiOptions();
            Require(!options.AutoRecord && options.ClipSeconds == 15 && options.Mode == "detailed" && options.SmallObjectScan && options.ModelFile == "yolov10s.onnx", "Unexpected AI defaults.");
            var dialog = new AiSettingsWindow("diagnostic-only", "Test camera · Main lens", options, _ => throw new InvalidOperationException("Preview saved settings.")) { Owner = window };
            try {
                dialog.Show(); await Settle(); dialog.UpdateLayout();
                Require(((CheckBox)dialog.FindName("AutoRecordInput")).IsChecked == false, "Automatic recording defaulted to on.");
                Require((int)((ComboBox)dialog.FindName("DurationInput")).SelectedItem == 15, "Default clip duration is not 15s.");
                dialog.ModeInput.SelectedIndex = 0;
                Require((int)dialog.IntervalInput.SelectedItem == 5 && dialog.SmallObjectsInput.IsChecked == false && !dialog.IntervalInput.IsEnabled && dialog.ModeDescription.Text.Contains("miss"),
                    "Economy does not explain or apply its detection tradeoff.");
                Capture(dialog, "ai-economy-settings");
                dialog.ModeInput.SelectedIndex = 2;
                Require(dialog.SmallObjectsInput.IsChecked == true && (int)dialog.IntervalInput.SelectedItem == 3, "Detailed did not restore overlapping scans.");
                dialog.ModeInput.SelectedIndex = 3;
                Require(dialog.SmallObjectsInput.IsEnabled && dialog.IntervalInput.IsEnabled, "Custom mode does not allow existing scan rules.");
                Capture(dialog, "17-ai-settings");
            } finally { dialog.Close(); }
        });
        var camera = new CameraDevice("test-camera", "Test dual camera", "isa.camera.500dh", "", "");
        var profile = CameraModelProfile.ForModel(camera.Model)!;
        int writes = 0, actions = 0;
        bool reject = false;
        JsonElement lastWrite = default;
        Task<JsonElement> Transport(string method, object request)
        {
            var payload = JsonSerializer.SerializeToElement(request);
            Require(payload.GetProperty("did").GetString() == camera.Id, "A command targeted the wrong physical camera.");
            Require(!payload.TryGetProperty("channel", out _), "Physical settings incorrectly targeted a stream channel.");
            if (method == "miot.get")
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = profile.Properties.Select(property => new {
                    siid = property.Siid, piid = property.Piid, code = property.Key == "hdr-mode" ? -4001 : 0,
                    value = property.Key switch { "sd-total" => (object)124806608, "sd-used" => 124192544, "sd-free" => 614063, _ => property.Kind switch {
                        CameraSettingKind.Boolean => (object)false, CameraSettingKind.Choice => property.Options!.First().Value,
                        CameraSettingKind.Number => property.Minimum, _ => property.Writable ? "00:00:00" : "[]"
                    }}
                }).ToArray() }));
            if (method == "miot.set")
            {
                writes++; lastWrite = payload.Clone(); var property = payload.GetProperty("props")[0];
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = new[] { new { siid = property.GetProperty("siid").GetInt32(), piid = property.GetProperty("piid").GetInt32(), code = reject ? -704220043 : 0 } } }));
            }
            if (method == "miot.action") { actions++; return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = new { code = reject ? -1 : 0 } })); }
            throw new InvalidOperationException("Unexpected settings method.");
        }
        var client = new CameraSettingsClient(new("test-account", "sg", "unused"), camera, Transport);
        await Check("Model-specific camera settings avoid overlapping MIoT identifiers", () => {
            var cw300 = CameraModelProfile.ForModel("mxiang.camera.moc006")!;
            var cw700 = CameraModelProfile.ForModel("isa.camera.700sa")!;
            Require(cw300.Properties.Single(p => p.Key == "indicator-light").Siid == 4 && cw300.Properties.Single(p => p.Key == "human-detection").Piid == 22, "CW300 ids were replaced by CW500 ids.");
            Require(cw700.Properties.Single(p => p.Key == "recording-mode").Options!.Single(o => o.Name == "Continuous").Value == 2 && !cw700.Properties.Any(p => p.Group == "Dual lens"), "CW700 recording or dual lens mapping is incorrect.");
            Require(CameraModelProfile.ForModel("unknown.camera.model") == null, "Unknown models were offered guessed writes.");
            return Task.CompletedTask;
        });
        await Check("Settings reads hide rejected properties and never write", async () => {
            await client.RefreshAsync(); Require(client.Supports("night-shot") && !client.Supports("hdr-mode") && writes == 0 && actions == 0, "Loading settings wrote values or exposed rejected properties.");
        });
        await Check("Settings writes validate values and target the physical camera", async () => {
            await client.WriteAsync("night-shot", 2);
            Require(lastWrite.GetProperty("props")[0].GetProperty("siid").GetInt32() == 2 && lastWrite.GetProperty("props")[0].GetProperty("piid").GetInt32() == 3 && client.Number("night-shot") == 2, "Night vision targeted the wrong property.");
            int previous = writes;
            foreach (var invalid in new[] { (Key: "night-shot", Value: (object)99), (Key: "alarm-interval", Value: (object)100), (Key: "motion-detection-start-time", Value: (object)"25:99:00"), (Key: "sd-total", Value: (object)0), (Key: "hdr-mode", Value: (object)true) })
            {
                try { await client.WriteAsync(invalid.Key, invalid.Value); throw new InvalidOperationException("An invalid setting was accepted."); }
                catch (Exception ex) when (ex is ArgumentException or BridgeException) { }
            }
            Require(writes == previous, "An invalid or unsupported setting reached the bridge.");
        });
        await Check("Per-property camera rejection is not reported as success", async () => {
            reject = true;
            try { await client.WriteAsync("night-shot", 1); throw new InvalidOperationException("Camera rejection was ignored."); }
            catch (BridgeException) { Require(client.Number("night-shot") == 2, "The rejected value was cached as applied."); }
            finally { reject = false; }
        });
        await Check("Camera inspector docks controls and monitor mode floats them above native video", async () => {
            window.Width = 1420; window.Height = 900; window.EnterPreview("Two lenses"); window.Activate(); await Settle();
            Require(window.QuickPanelDock.Content == window.QuickPanel && !window.QuickControlsPopup.IsOpen && window.QuickPtzPanel.Visibility == Visibility.Visible && !window.QuickPtzPanel.IsEnabled, "The preview motorised-lens controls are missing or executable.");
            Require(PresentationSource.FromVisual(window.QuickPanel) == PresentationSource.FromVisual(window), "Docked controls are not part of the inspector.");
            window.ToggleFocusView(); await Settle();
            Require(window.QuickControlsPopup.IsOpen && PresentationSource.FromVisual(window.QuickPanel) is HwndSource popupHost && PresentationSource.FromVisual(window) is HwndSource ownerHost && popupHost.Handle != ownerHost.Handle, "Monitor controls are not above native video.");
            Require(window.QuickPanel.ActualHeight <= 220 && window.QuickPanel.ActualWidth * window.QuickPanel.ActualHeight < 210 * 356 * 0.8, "The compact overlay still occupies too much viewing area.");
            Capture(window.QuickPanel, "13-quick-controls");
            await window.LensBoard.SelectAsync(window.LensBoard.VisibleTiles[1].Camera); await Settle();
            Require(window.QuickPtzPanel.Visibility == Visibility.Collapsed && window.QuickControlsPopup.PlacementTarget == window.LensBoard.SelectedTile!.PictureArea, "The fixed lens has arrows or the controls target the old lens.");
            Require(!window.QuickRecordButton.IsEnabled && !window.QuickListenButton.IsEnabled && !window.QuickSirenButton.IsEnabled, "Offline preview permits camera or media commands.");
            Capture(window.QuickPanel, "14-fixed-lens-controls");
            window.ToggleFocusView(); await Settle();
            Require(window.QuickPanelDock.Content == window.QuickPanel && !window.QuickControlsPopup.IsOpen, "Returning from Monitor did not restore docked controls.");
        });
        await Check("Camera settings show supported groups and preview is read-only", async () => {
            var previewClient = CameraSettingsPreview.Create(camera);
            var settings = new CameraSettingsWindow([camera], camera, _ => previewClient, true) { Owner = window };
            try
            {
                settings.Show(); await Settle();
                Require(settings.SettingsGroups.Children.Count >= 7 && settings.StorageCard.Visibility == Visibility.Visible && settings.ActionsPanel.Children.Cast<Button>().All(button => !button.IsEnabled), "Preview settings groups, SD status or disabled actions are missing.");
                Capture((FrameworkElement)settings.Content, "15-camera-settings");
            }
            finally { settings.Close(); window.Activate(); }
        });
        await Check("Camera maintenance requires explicit confirmation and cancel sends nothing", async () => {
            var settings = new CameraSettingsWindow([camera], camera, _ => client, false) { Owner = window };
            try
            {
                settings.Show(); await Settle();
                var rows = settings.SettingsGroups.Children.Cast<Border>().SelectMany(card => ((StackPanel)card.Child).Children.OfType<CameraSettingRow>()).ToArray();
                var schedule = rows.Single(row => row.Definition.Key == "motion-detection-start-time");
                schedule.ValueInput.Text = "08:15:00";
                await client.WriteAsync("night-shot", 1);
                Require(schedule.ValueInput.Text == "08:15:00" && settings.SettingsGroups.Children.Cast<Border>().Any(card => ((StackPanel)card.Child).Children.Contains(schedule)), "Applying one setting discarded another row's pending edit.");
                var format = settings.ActionsPanel.Children.Cast<Button>().Single(button => button.Tag is CameraAction { Key: "sd-format" });
                int previous = actions;
                format.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(settings.ConfirmationPanel.Visibility == Visibility.Visible && actions == previous, "Clicking Format immediately sent a destructive command.");
                settings.CancelPendingDiagnostic();
                Require(actions == previous && settings.ConfirmationPanel.Visibility == Visibility.Collapsed, "Cancel sent a camera action.");
                format.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                settings.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Settle();
                Require(actions == previous + 1, "Confirmed maintenance did not send exactly one mock action.");
            }
            finally { settings.Close(); window.Activate(); }
        });
        await Check("Shipped bridge recognizes MIoT settings methods without an account", async () => {
            var bridge = new XiaomiBridge();
            foreach (string method in new[] { "miot.get", "miot.set", "miot.action" })
            {
                try { await bridge.CallAsync(method, new { user_id = "self-test-no-account", did = "" }); throw new InvalidOperationException("Missing camera was accepted."); }
                catch (BridgeException ex) { Require(!ex.Message.Contains("unknown method", StringComparison.OrdinalIgnoreCase), "The pinned bridge does not implement camera settings."); }
            }
        });
        await Check("Camera audio decodes PCMA, PCMU, PCM and Opus without opening speakers", () => {
            byte[] error = new byte[4096];
            foreach (int codec in new[] { 3, 4, 5, 6 })
            {
                IntPtr audio = MediaNative.xca_create(codec, 8000, 0, error, error.Length);
                Require(audio != IntPtr.Zero, MediaNative.Error(error));
                try { byte[] silence = codec == 4 ? [0xF8, 0xFF, 0xFE] : Enumerable.Repeat(codec == 3 ? (byte)0xD5 : codec == 6 ? (byte)0xFF : (byte)0, codec == 5 ? 320 : 160).ToArray(); Require(MediaNative.xca_push(audio, silence, silence.Length, error, error.Length) > 0, MediaNative.Error(error)); }
                finally { MediaNative.xca_destroy(audio); }
            }
            return Task.CompletedTask;
        });
        await Check("Local MKV recording writes H264/H265 and an audio track", () => {
            byte[] error = new byte[4096];
            foreach (var video in new[] { (Extension: "h264", Codec: 1), (Extension: "h265", Codec: 2) })
            {
                string path = Path.Combine(Path.GetTempPath(), "xcam-recording-摄像机-" + Guid.NewGuid() + ".mkv");
                IntPtr recorder = IntPtr.Zero;
                try
                {
                    byte[] sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "DiagnosticSamples", "test." + video.Extension));
                    recorder = MediaNative.xcr_open(path, video.Codec, 640, 360, sample, sample.Length, 3, 8000, error, error.Length);
                    Require(recorder != IntPtr.Zero, MediaNative.Error(error));
                    Require(MediaNative.xcr_push(recorder, sample, sample.Length, 1, 1000, 1, error, error.Length) == 0, MediaNative.Error(error));
                    byte[] silence = Enumerable.Repeat((byte)0xD5, 160).ToArray();
                    Require(MediaNative.xcr_push(recorder, silence, silence.Length, 2, 1000, 1, error, error.Length) == 0, MediaNative.Error(error));
                    int closed = MediaNative.xcr_close(recorder, error, error.Length); recorder = IntPtr.Zero;
                    Require(closed >= 0, MediaNative.Error(error));
                    Require(MediaNative.xcr_probe(path, out int width, out int height, out int audioTracks, error, error.Length) == 1 && width == 640 && height == 360 && audioTracks == 1 && new FileInfo(path).Length > 1000, MediaNative.Error(error));
                }
                finally { if (recorder != IntPtr.Zero) MediaNative.xcr_close(recorder, error, error.Length); if (File.Exists(path)) File.Delete(path); }
            }
            return Task.CompletedTask;
        });
        return results;
    }
}

