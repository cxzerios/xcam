using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using XCam.Services;

namespace XCam;
public partial class AiSettingsWindow : Window
{
    private readonly string lens;
    private readonly Action<AiOptions> apply;
    private readonly AiOptions original;
    internal AiSettingsWindow(string lensKey, string name, AiOptions options, Action<AiOptions> onApply)
    {
        options = options.Validated();
        original = options;
        InitializeComponent(); lens = lensKey; apply = onApply; LensText.Text = name;
        ConfidenceInput.Value = options.Confidence * 100;
        SmallObjectsInput.IsChecked = options.SmallObjectScan;
        AutoRecordInput.IsChecked = options.AutoRecord;
        PeopleInput.IsChecked = options.RecordPeople; AnimalsInput.IsChecked = options.RecordAnimals;
        IntervalInput.ItemsSource = Enumerable.Range(1, 10); IntervalInput.SelectedItem = options.IntervalSeconds;
        DurationInput.ItemsSource = Enumerable.Range(5, 56); DurationInput.SelectedItem = options.ClipSeconds;
        CooldownInput.ItemsSource = Enumerable.Range(0, 301); CooldownInput.SelectedItem = options.CooldownSeconds;
        ModeInput.SelectedItem = ModeInput.Items.Cast<ComboBoxItem>().First(item => (string)item.Tag == options.Mode);
    }
    private void Mode_Changed(object sender, SelectionChangedEventArgs e) {
        if (!IsInitialized || ModeInput.SelectedItem is not ComboBoxItem item) return;
        string mode = (string)item.Tag;
        bool custom = mode == "custom";
        SmallObjectsInput.IsEnabled = IntervalInput.IsEnabled = custom;
        if (!custom) { var value = new AiOptions { Mode = mode }.Validated(); SmallObjectsInput.IsChecked = value.SmallObjectScan; IntervalInput.SelectedItem = value.IntervalSeconds; }
        ModeDescription.Text = mode switch {
            "economy" => "YOLOX Nano: lowest processing cost, one scan every 5 seconds. Small or obscured subjects are easier to miss.",
            "balanced" => "YOLOv10 Small: one full-frame scan every 3 seconds. Lower load than Detailed; small animals may be missed.",
            "detailed" => "YOLOv10 Small with overlapping scans every 3 seconds. Accuracy-first default; found all three cats in the local comparison. Uses more CPU and can still make mistakes.",
            _ => "YOLOv10 Small with your own scan interval and small-object setting. Changes apply only while this lens's AI checkbox is checked."
        };
        if (original.CountingEnabled) ModeDescription.Text = "People counting is enabled: this lens uses YOLOX Nano with a target interval of 200 ms and no crop scans. Disable counting to use the performance mode below.";
    }
    private void Save_Click(object sender, RoutedEventArgs e) {
        if (AutoRecordInput.IsChecked == true && PeopleInput.IsChecked != true && AnimalsInput.IsChecked != true) {
            ErrorText.Text = "Choose at least one recording trigger."; return;
        }
        var value = (original with {
            Mode = (string)((ComboBoxItem)ModeInput.SelectedItem).Tag,
            Confidence = (float)ConfidenceInput.Value / 100, SmallObjectScan = SmallObjectsInput.IsChecked == true,
            AutoRecord = AutoRecordInput.IsChecked == true, RecordPeople = PeopleInput.IsChecked == true, RecordAnimals = AnimalsInput.IsChecked == true,
            IntervalSeconds = (int)IntervalInput.SelectedItem, ClipSeconds = (int)DurationInput.SelectedItem, CooldownSeconds = (int)CooldownInput.SelectedItem
        }).Validated();
        try { AiOptionsStore.Save(lens, value); apply(value); Close(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ErrorText.Text = "Could not save AI settings: " + ex.Message; }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private void OpenFolder_Click(object sender, RoutedEventArgs e) {
        try { Directory.CreateDirectory(AiEventRecorder.Folder); Process.Start(new ProcessStartInfo(AiEventRecorder.Folder) { UseShellExecute = true }); }
        catch (Exception ex) { ErrorText.Text = ex.Message; }
    }
}
