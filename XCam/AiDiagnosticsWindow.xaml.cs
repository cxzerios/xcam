using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using XCam.Services;
namespace XCam;
public partial class AiDiagnosticsWindow : Window
{
    private readonly Func<PersonDetection?> detector;
    private AiAnalysis? rendered;
    private PersonDetection? attached;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    internal AiDiagnosticsWindow(string name, Func<PersonDetection?> source) {
        InitializeComponent(); LensText.Text = name; detector = source;
        timer.Tick += (_, _) => Refresh(); Loaded += (_, _) => { Refresh(); timer.Start(); };
        Closed += (_, _) => { timer.Stop(); if (attached != null) attached.InspectionActive = false; attached = null; };
    }
    private void Refresh() {
        var next = detector();
        if (next != attached) { if (attached != null) attached.InspectionActive = false; attached = next; if (attached != null) attached.InspectionActive = true; }
        Render(attached?.LatestAnalysis);
    }
    private void Candidates_Changed(object sender, RoutedEventArgs e) { if (IsInitialized) Render(rendered, true); }
    internal void Render(AiAnalysis? analysis, bool force = false) {
        AgeText.Text = analysis == null ? "Enable AI detection and wait for a frame." : $"Frame captured {Math.Max(0, (Environment.TickCount64 - analysis.CapturedAt) / 1000)} seconds ago · {analysis.Counts.Summary}";
        if (analysis == rendered && !force) return;
        rendered = analysis; BoxesCanvas.Children.Clear(); FrameImage.Source = analysis?.Image();
        PreviewMessageText.Visibility = FrameImage.Source == null ? Visibility.Visible : Visibility.Collapsed;
        PreviewMessageText.Text = analysis == null ? "Enable AI detection and wait for a frame." : "Waiting for the next AI scan to capture an inspection image…";
        if (analysis != null) { FrameHost.Width = analysis.Width; FrameHost.Height = analysis.Height; }
        var candidates = CandidatesInput.IsChecked == true ? analysis?.Candidates ?? [] : [];
        Predictions.ItemsSource = (analysis?.Boxes.Select(b => $"{b.Label}  {b.Score:P0}") ?? [])
            .Concat(candidates.Select(b => $"Candidate: {b.Label}  {b.Score:P0} (below threshold)")).ToArray();
        foreach (var box in (analysis?.Boxes ?? []).Concat(candidates)) {
            if (FrameImage.Source == null) break;
            var rect = new Rectangle { Width = Math.Max(1, box.W), Height = Math.Max(1, box.H), Stroke = Brushes.DeepSkyBlue, StrokeThickness = 4 };
            if (candidates.Contains(box)) { rect.Stroke = Brushes.Goldenrod; rect.StrokeDashArray = new DoubleCollection([3, 2]); }
            Canvas.SetLeft(rect, box.X - box.W / 2); Canvas.SetTop(rect, box.Y - box.H / 2); BoxesCanvas.Children.Add(rect);
            var label = new TextBlock { Text = $"{box.Label} {box.Score:P0}", Foreground = Brushes.White, Background = Brushes.Black, FontSize = 25, Padding = new Thickness(5) };
            Canvas.SetLeft(label, Math.Max(0, box.X - box.W / 2)); Canvas.SetTop(label, Math.Max(0, box.Y - box.H / 2 - 38)); BoxesCanvas.Children.Add(label);
        }
    }
}

