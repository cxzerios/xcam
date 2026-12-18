using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using XCam.Controls;
using XCam.Models;
using XCam.Services;

namespace XCam;

public partial class CameraSettingsWindow : Window
{
    private readonly Func<CameraDevice, CameraSettingsClient> clientFor;
    private readonly bool readOnly;
    private CameraSettingsClient? client;
    private CameraAction? pending;
    private bool closed;
    private int renderedRevision = -1;

    internal CameraSettingsWindow(IEnumerable<CameraDevice> cameras, CameraDevice selected,
        Func<CameraDevice, CameraSettingsClient> factory, bool preview)
    {
        clientFor = factory; readOnly = preview;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 32);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 32);
        CameraPicker.ItemsSource = cameras.GroupBy(camera => camera.Id).Select(group => group.First()).ToArray();
        CameraPicker.SelectedItem = CameraPicker.Items.Cast<CameraDevice>().FirstOrDefault(camera => camera.Id == selected.Id);
        if (preview) ScopeText.Text = "OFFLINE PREVIEW · Example values only. Camera writes and actions are disabled.";
    }

    private async void Settings_Loaded(object sender, RoutedEventArgs e) => await ReadAsync();
    private void Camera_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (client != null) client.Changed -= Client_Changed;
        pending = null; ConfirmationPanel.Visibility = Visibility.Collapsed;
        if (CameraPicker.SelectedItem is not CameraDevice camera) return;
        client = clientFor(camera); client.Changed += Client_Changed;
        renderedRevision = -1;
        CameraInfoText.Text = camera.Model + " · " + (readOnly ? "Illustrated preview" : string.IsNullOrWhiteSpace(camera.Ip) ? "Local address discovered on connection" : camera.Ip);
        BuildRows();
        Client_Changed();
        if (IsLoaded) _ = ReadAsync();
    }

    private async Task ReadAsync()
    {
        var target = client;
        if (target == null || target.Busy) return;
        try { await target.RefreshAsync(); if (client == target && !closed) Status(readOnly ? "Preview values · no camera commands are sent." : "Settings refreshed. Unsupported properties are hidden."); }
        catch (Exception ex) { if (client == target && !closed) Status(ex.Message, true); }
    }

    private void Client_Changed()
    {
        if (closed || client == null) return;
        ReloadButton.IsEnabled = !client.Busy;
        CameraPicker.IsEnabled = !client.Busy;
        SettingsGroups.IsEnabled = ActionsPanel.IsEnabled = !client.Busy;
        if (client.Busy) Status("Updating camera settings…");
        else if (renderedRevision != client.ReadRevision) BuildRows();
    }

    private void BuildRows()
    {
        SettingsGroups.Children.Clear(); ActionsPanel.Children.Clear();
        StorageCard.Visibility = Visibility.Collapsed;
        if (client == null) return;
        renderedRevision = client.ReadRevision;
        if (client.Profile == null || client.Loaded && client.Values.Count == 0)
        {
            var empty = new TextBlock { Text = client.Profile == null ? "Settings for this camera model are not available yet." : "This camera did not report any supported settings.", Margin = new Thickness(8, 20, 8, 30) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); SettingsGroups.Children.Add(empty);
        }
        if (client.Profile == null) return;
        foreach (var group in client.Profile.Properties.Where(property => client.Supports(property.Key)).GroupBy(property => property.Group))
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = group.Key, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
            foreach (var property in group)
            {
                var row = new CameraSettingRow(property, client.Values[property.Key], readOnly);
                row.ApplyRequested += ApplySetting;
                content.Children.Add(row);
            }
            var card = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(18), Margin = new Thickness(0, 0, 0, 16), BorderThickness = new Thickness(1), Child = content };
            card.SetResourceReference(Border.BackgroundProperty, "Panel"); card.SetResourceReference(Border.BorderBrushProperty, "Stroke");
            SettingsGroups.Children.Add(card);
        }
        foreach (var action in client.Profile.Actions.Where(client.CanInvoke))
        {
            var button = new Button { Content = action.Name, Tag = action, Margin = new Thickness(0, 0, 8, 8), FontSize = 11, ToolTip = action.Help, IsEnabled = !readOnly };
            if (action.Destructive) button.SetResourceReference(Button.ForegroundProperty, "Danger");
            button.Click += Action_Click; ActionsPanel.Children.Add(button);
        }
        int? total = client.Number("sd-total"), used = client.Number("sd-used");
        StorageCard.Visibility = total > 0 && used.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (total > 0 && used.HasValue) { StorageUsage.Value = Math.Clamp(used.Value * 100.0 / total.Value, 0, 100); StorageText.Text = $"{used.Value / 1048576.0:F1} GB used of {total.Value / 1048576.0:F1} GB"; }
    }

    private async void ApplySetting(CameraSettingRow row, object value)
    {
        var target = client;
        if (readOnly || target == null || target.Busy) return;
        try { await target.WriteAsync(row.Definition.Key, value); if (!closed) Status(row.Definition.Name + " applied."); }
        catch (Exception ex) { if (!closed) Status(ex.Message, true); }
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly || client == null || client.Busy || sender is not Button { Tag: CameraAction action }) return;
        pending = action;
        ConfirmationText.Text = $"{action.Name} on {client.Camera.Name}? {action.Help}";
        ConfirmButton.Content = action.Name;
        ConfirmationPanel.Visibility = Visibility.Visible;
    }
    private async void ConfirmAction_Click(object sender, RoutedEventArgs e)
    {
        var target = client; var action = pending;
        if (readOnly || target == null || target.Busy || action == null) return;
        pending = null; ConfirmationPanel.Visibility = Visibility.Collapsed;
        try { await target.InvokeAsync(action); if (!closed) Status(action.Name + " requested. Refresh settings after the camera is ready."); }
        catch (Exception ex) { if (!closed) Status(ex.Message, true); }
    }
    private void CancelAction_Click(object sender, RoutedEventArgs e) { pending = null; ConfirmationPanel.Visibility = Visibility.Collapsed; }
    internal void CancelPendingDiagnostic() => CancelAction_Click(this, new());
    private void Status(string message, bool error = false) { SettingsStatusText.Text = message; SettingsStatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "Muted"); }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReadAsync();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Settings_KeyDown(object sender, KeyEventArgs e) { if (e.Key != Key.Escape) return; if (pending != null) CancelAction_Click(this, new()); else Close(); e.Handled = true; }
    private void Settings_Closed(object? sender, EventArgs e) { closed = true; if (client != null) client.Changed -= Client_Changed; }
}
