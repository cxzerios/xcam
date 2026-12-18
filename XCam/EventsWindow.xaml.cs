using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using XCam.Services;
namespace XCam;
public partial class EventsWindow : Window
{
    private readonly bool preview;
    private readonly Func<List<AiClipEntry>>? source;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Ready => ready.Task;
    private List<AiClipEntry> events = [];
    private bool loading;
    internal EventsWindow(bool isPreview = false, Func<List<AiClipEntry>>? entriesSource = null) {
        InitializeComponent(); preview = isPreview; source = entriesSource;
        Loaded += async (_, _) => { await RefreshAsync(); ready.TrySetResult(); };
    }
    private async Task RefreshAsync() {
        if (loading) return; loading = true; StatusText.Text = "Loading recordings…";
        try { events = source != null ? await Task.Run(source) : preview ? [] : await Task.Run(() => AiClipLibrary.Read(AiEventRecorder.Folder)); Filter(); }
        catch (Exception ex) { StatusText.Text = "Could not load recordings: " + ex.Message; }
        finally { loading = false; }
    }
    private void Filter() {
        if (!IsInitialized || EventList == null || EventTitle == null || EmptyState == null) return;
        string search = SearchInput.Text.Trim();
        DateTime earliest = PeriodInput.SelectedIndex switch { 0 => DateTime.Today, 1 => DateTime.Today.AddDays(-6), _ => DateTime.MinValue };
        var matches = events.Where(e => e.Info.StartedUtc.ToLocalTime() >= earliest && (e.Camera.Contains(search, StringComparison.OrdinalIgnoreCase) || e.Summary.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
        string? selected = (EventList.SelectedItem as AiClipEntry)?.Path;
        EventList.ItemsSource = matches; EventList.SelectedItem = matches.FirstOrDefault(e => e.Path == selected) ?? matches.FirstOrDefault();
        EmptyState.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = preview ? "Preview · no personal recordings are loaded" : $"{matches.Length} events · latest 500 recordings";
    }
    private void Filter_Changed(object sender, TextChangedEventArgs e) => Filter();
    private void Period_Changed(object sender, SelectionChangedEventArgs e) => Filter();
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void Event_Selected(object sender, SelectionChangedEventArgs e) {
        var entry = EventList.SelectedItem as AiClipEntry;
        EventTitle.Text = entry?.Camera ?? "Select an event"; EventSummary.Text = entry == null ? "Inspect the detection and play its recorded clip." : entry.Time + "\n" + entry.Summary;
        PlayClipButton.IsEnabled = entry?.Info.Completed == true; PreviewImage.Source = null;
        if (entry != null && File.Exists(entry.ThumbnailPath)) try {
            var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.UriSource = new Uri(entry.ThumbnailPath); image.DecodePixelWidth = 800; image.EndInit(); image.Freeze(); PreviewImage.Source = image;
        } catch (Exception ex) { StatusText.Text = "Thumbnail unavailable: " + ex.Message; }
    }
    private void Play_Click(object sender, RoutedEventArgs e) { if (EventList.SelectedItem is AiClipEntry entry) Open(entry.Path); }
    private void Folder_Click(object sender, RoutedEventArgs e) { if (preview) { StatusText.Text = "Preview does not access your recording folders."; return; } try { Directory.CreateDirectory(AiEventRecorder.Folder); Open(AiEventRecorder.Folder); } catch (Exception ex) { StatusText.Text = ex.Message; } }
    private void Open(string path) { try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception ex) { StatusText.Text = ex.Message; } }
}
