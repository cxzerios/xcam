using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using XCam.Services;

namespace XCam;
public partial class PeopleCountingWindow : Window
{
    private readonly string lens;
    private readonly AiOptions original;
    private readonly Action<AiOptions> apply;
    private readonly Func<PersonDetection?> source;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private PersonDetection? attached;
    private bool previousInspection, ready;
    internal PeopleCountingWindow(string lensKey, string name, AiOptions options, Action<AiOptions> onApply, Func<PersonDetection?> detector) {
        InitializeComponent(); lens = lensKey; original = options; apply = onApply; source = detector;
        LensText.Text = name; EnabledInput.IsChecked = options.CountingEnabled;
        OrientationInput.SelectedIndex = options.CountingVertical ? 1 : 0; ReverseInput.IsChecked = options.CountingReverse;
        PositionInput.Value = options.CountingPosition * 100; StartInput.Value = options.CountingStart * 100; EndInput.Value = options.CountingEnd * 100;
        ready = true; timer.Tick += (_, _) => Refresh(); Loaded += (_, _) => { Refresh(); timer.Start(); };
        Closed += (_, _) => { timer.Stop(); Detach(); };
    }
    private void Detach() { if (attached != null) attached.InspectionActive = previousInspection; attached = null; }
    private void Refresh() {
        var detector = source();
        if (detector != attached) { Detach(); attached = detector; if (attached != null) { previousInspection = attached.InspectionActive; attached.InspectionActive = true; } }
        var analysis = attached?.LatestAnalysis;
        FrameImage.Source = analysis?.Image(); PreviewMessage.Visibility = FrameImage.Source == null ? Visibility.Visible : Visibility.Collapsed;
        if (analysis != null) { FrameHost.Width = analysis.Width; FrameHost.Height = analysis.Height; }
        DrawLine();
        StatusText.Text = attached?.Enabled != true ? "Paused — start live video and enable AI detection." : original.CountingEnabled ? "Counting enabled · confirmed crossings only" : "Counting is off. Configure the line and Save to enable it.";
        if (analysis != null && Environment.TickCount64 - analysis.CapturedAt > 1500) StatusText.Text += " · Analysis delayed; tracking may reset.";
        try {
            var rows = new PeopleCountStore(lens).Read();
            History.ItemsSource = rows.Count == 0 ? new[] { "No crossings recorded yet." } : rows.Select(r => $"{r.Date:yyyy-MM-dd}     IN {r.In:N0}     OUT {r.Out:N0}").ToArray();
            if (!string.IsNullOrEmpty(attached?.PeopleCounting.Error)) ErrorText.Text = attached.PeopleCounting.Error;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { ErrorText.Text = "History unavailable: " + ex.Message; }
    }
    private void Line_Changed(object sender, RoutedEventArgs e) { if (ready) DrawLine(); }
    private void DrawLine() {
        bool vertical = OrientationInput.SelectedIndex == 1;
        double position = PositionInput.Value / 100, start = StartInput.Value / 100, end = EndInput.Value / 100;
        double w = FrameHost.Width, h = FrameHost.Height;
        LineCanvas.Children.Clear();
        LineCanvas.Children.Add(new Line { X1 = (vertical ? position : start) * w, Y1 = (vertical ? start : position) * h,
            X2 = (vertical ? position : end) * w, Y2 = (vertical ? end : position) * h, Stroke = Brushes.DeepSkyBlue, StrokeThickness = Math.Max(w, h) / 180 });
        var label = new TextBlock { Text = "IN " + (vertical ? (ReverseInput.IsChecked == true ? "←" : "→") : (ReverseInput.IsChecked == true ? "↑" : "↓")),
            FontSize = Math.Max(w, h) / 32, Foreground = Brushes.White, Background = Brushes.Black, Padding = new Thickness(4) };
        Canvas.SetLeft(label, (vertical ? position : start) * w + 8); Canvas.SetTop(label, (vertical ? start : position) * h + 8);
        LineCanvas.Children.Add(label);
        string direction = vertical ? "left → right" : "top → bottom";
        DirectionText.Text = $"{direction}: {(ReverseInput.IsChecked == true ? "OUT" : "IN")} · opposite direction: {(ReverseInput.IsChecked == true ? "IN" : "OUT")}";
        if (end - start < .1) ErrorText.Text = "Line end must be at least 10 percentage points after its start.";
        else ErrorText.Text = "";
    }
    private void Save_Click(object sender, RoutedEventArgs e) {
        if (EndInput.Value - StartInput.Value < 10) { ErrorText.Text = "Line end must be at least 10 percentage points after its start."; return; }
        var value = (original with { CountingEnabled = EnabledInput.IsChecked == true, CountingVertical = OrientationInput.SelectedIndex == 1,
            CountingReverse = ReverseInput.IsChecked == true, CountingPosition = PositionInput.Value / 100,
            CountingStart = StartInput.Value / 100, CountingEnd = EndInput.Value / 100 }).Validated();
        try { AiOptionsStore.Save(lens, value); apply(value); Close(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ErrorText.Text = "Could not save: " + ex.Message; }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
